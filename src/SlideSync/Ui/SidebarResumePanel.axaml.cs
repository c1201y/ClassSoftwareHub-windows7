using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.SlideSync;
using ClassSoftwareHub.Desktop.Views;

namespace ClassSoftwareHub.Desktop.SlideSync.Ui
{
    /// <summary>
    /// 「课件续页」的侧边栏悬浮卡（Avalonia 控件实现，替代 Win32 GDI 的 <see cref="NativeOverlayCard"/>）。
    ///
    /// 定位：贴着 CSH 自带的 <see cref="ToolSidebarWindow"/> 长出来的一栏，位置关系与 VolumeWindow 相同
    /// （<see cref="EdgeGeometry.BesideAnchor"/> + 显隐时 HoldSidebar/ReleaseSidebar），但**不用** FlyoutChrome：
    /// 本卡需要「可点击但不抢焦点」—— FlyoutChrome 的 PointerEntered→Activate 会在鼠标掠过时抢走全屏放映的
    /// 键盘焦点。因此窗口壳自己搭：
    ///   · SystemDecorations=None、ShowInTaskbar=false、Topmost=true、ShowActivated=false；
    ///   · Show 之后补 WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW，并在构造期用
    ///     <c>Win32Properties.AddWndProcHookCallback</c> 拦截 WM_MOUSEACTIVATE → MA_NOACTIVATE；
    ///   · 隐藏走 Avalonia 的 Hide()（不走裸 ShowWindow，否则 Avalonia 侧仍以为可见，下次 Show 会被跳过）；
    ///   · 底色用不透明成品色（深 #202020 / 浅 #FCFCFC，与 FlyoutChrome.ApplyMaterial 一致）+ 圆角 8；
    ///   · 尺寸/位置一律用 <see cref="NativeMethods.SetWindowPos"/> 按物理像素设置（与 EdgeGeometry 的像素计算一致）。
    ///
    /// 不自动因鼠标离开而收：放映时卡片要一直显示。收起只有显式 HidePanel() / CloseRequested；
    /// 无人操作时由 sink 调 <see cref="SetCompact"/> 收成窄条（只显示大页码 + 进度条），点窄条内部切回展开
    /// 并触发 <see cref="ExpandRequested"/>（不会触发 JumpRequested）。
    /// </summary>
    public sealed partial class SidebarResumePanel : Window
    {
        // ── 尺寸（dip）───────────────────────────────────────────────────────
        private const double PanelWidthDip = 280;
        private const double CompactWidthDip = 176;
        private const double MinPanelHeightDip = 96;
        private const double CompactMinHeightDip = 64;
        private const double CornerRadiusDip = 8;
        private const int MaxHistoryRows = 6;

        // ── Win32 ────────────────────────────────────────────────────────────
        private const uint WmMouseActivate = 0x0021;
        private const int MaNoActivate = 3;
        private const uint SWP_NOREDRAW = 0x0008;

        private enum PanelMode
        {
            None,
            History,
            Files,
            SameName,
        }

        // 必须留字段：委托一旦被 GC，原生回调就指向野指针（同 Core/SelfDrawnFrame）。
        private readonly Win32Properties.CustomWndProcHookCallback _wndProcHook;

        // ── 窗口壳 / 动画 ────────────────────────────────────────────────────
        private IntPtr _hwnd;
        private RoundedCorners? _corners;
        private DispatcherTimer? _slideTimer;
        private DispatcherTimer? _slideWatchdog;
        private int _slideEpoch;
        private bool _slideRunning;
        private bool _visible;
        private string _lastEdge = "right";
        private PixelSize _sizePx;
        private PixelRect? _lastPlaced;

        // ── 卡片数据 ─────────────────────────────────────────────────────────
        private CardAppearance _look = new CardAppearance();
        private CardState? _state;
        private bool _showPanelButton = true;
        private bool _compact;
        private string _statusText = "";
        private string _lastEngineStatus = "";

        // ── 子面板状态 ───────────────────────────────────────────────────────
        private PanelMode _panel = PanelMode.None;
        private CardFileItem? _panelFile;
        private string _panelFileKey = "";
        private bool _historyFromFiles;
        private string _sameNameKey = "";
        private string _fileFilter = "";
        private int _filePage;
        private string _historySig = "";
        private string _filesSig = "";
        private string _sameNameSig = "";

        // ══════════════════════════════════════════════════════════════════
        //  公开 API
        // ══════════════════════════════════════════════════════════════════

        /// <summary>「从第 N 页接着讲」/「从开头开始」/ 整卡点击跳页。</summary>
        public event Action? JumpRequested;

        /// <summary>历史 / 文件 / 同名候选面板里点某条 → 文件路径 + 要跳到的页。</summary>
        public event Action<string, int>? HistoryJumpRequested;

        /// <summary>课前预备态「打开并接着讲」→ 要打开的课件路径 + 上次停下的页。</summary>
        public event Action<string, int>? OpenDeckRequested;

        /// <summary>齿轮 → 打开控制面板。</summary>
        public event Action? PanelRequested;

        /// <summary>权限不一致时的「切换到课件窗口」。</summary>
        public event Action? SwitchToSuiteRequested;

        /// <summary>右上角收起 → 请 sink 收卡片（sink 未接时本卡自行 HidePanel）。</summary>
        public event Action? CloseRequested;

        /// <summary>卡片内任意按下（含开关子面板、点击按钮、滚动）触发一次，给 sink 的自动隐藏计时器续期用。</summary>
        public event Action? Activity;

        /// <summary>紧凑窄条被点击、本卡已自行切回展开态后触发。</summary>
        public event Action? ExpandRequested;

        /// <summary>卡片现在是否显示在屏幕上。</summary>
        public bool IsPanelVisible => _visible;

        public SidebarResumePanel()
        {
            InitializeComponent();
            ShowActivated = false;

            _wndProcHook = OnWndProc;
            try
            {
                // 必须在 Show 之前挂：WM_MOUSEACTIVATE 要在第一次点击时就拦住，否则会抢走放映焦点。
                Win32Properties.AddWndProcHookCallback(this, _wndProcHook);
            }
            catch (Exception ex)
            {
                AppLog.Catch("ui", "挂载侧栏续页卡窗口钩子", ex, LogLevel.Debug);
            }

            try { ThemeCompat.Apply(Root, external: true); }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡应用主题", ex, LogLevel.Debug); }

            ConfigureEvents();
            ApplyThemeColors();
        }

        /// <summary>外观 + 初始状态配置（sink 建卡后调一次）。</summary>
        public void Configure(CardAppearance look, CardState? initial, bool showPanelButton = true)
        {
            if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(() => Configure(look, initial, showPanelButton)); return; }

            _look = look ?? new CardAppearance();
            _showPanelButton = showPanelButton;
            if (initial != null)
            {
                _state = initial;
                _lastEngineStatus = initial.Status ?? "";
                _statusText = _lastEngineStatus;
                NormalizePanels(initial);
            }
            ApplyThemeColors();
            Render();
        }

        /// <summary>只换外观（ClassIsland 换主题 / 设置页改颜色时）。</summary>
        public void SetAppearance(CardAppearance look)
        {
            if (look == null) return;
            if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(() => SetAppearance(look)); return; }
            _look = look;
            Render();
        }

        /// <summary>推一帧完整状态。sink 保证在 UI 线程调用；非 UI 线程也不抛，自动 Post 回 UI 线程。</summary>
        public void Update(CardState state)
        {
            if (state == null) return;
            if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(() => Update(state)); return; }
            try
            {
                // 状态行只由 SetStatus（服务层 / 引擎状态变化时）驱动 —— 等价于旧卡里 statusText 的语义：
                // Update 只换整帧数据，不覆盖临时状态（「正在跳转…」这类）。
                _state = state;
                NormalizePanels(state);
                Render();
            }
            catch (Exception ex)
            {
                AppLog.Catch("ui", "更新侧栏续页卡", ex, LogLevel.Debug);
            }
        }

        /// <summary>临时状态行（「正在跳转…」「打不开课件」这类），不覆盖整帧数据。</summary>
        public void SetStatus(string text)
        {
            if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(() => SetStatus(text)); return; }
            _statusText = text ?? "";
            Render();
        }

        /// <summary>控制右上角齿轮显隐。</summary>
        public void SetShowPanelButton(bool on)
        {
            if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(() => SetShowPanelButton(on)); return; }
            _showPanelButton = on;
            Render();
        }

        /// <summary>
        /// 在侧边栏旁显示；已经显示则不重播滑入，只按当前侧边栏位置/尺寸重新定位
        /// （换边、缩放、侧边栏展开高度变化都靠这里跟上）。
        /// </summary>
        public void ShowBesideSidebar()
        {
            if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(ShowBesideSidebar); return; }
            try
            {
                ApplyThemeColors();

                if (_visible && IsVisible)
                {
                    Render();
                    Reposition(force: true);
                    RaiseTopmost();
                    return;
                }

                Render();
                var m = ComputeMetrics();
                var edge = EdgeNow();
                var anchor = AnchorFor(edge, m.Work);
                var (start, final) = EdgeGeometry.BesideAnchor(edge, anchor, m.Work, m.W, m.H, m.Scale);

                StopSlide();
                _lastEdge = edge;
                _sizePx = new PixelSize(m.W, m.H);
                _lastPlaced = new PixelRect(final.X, final.Y, m.W, m.H);

                if (!IsVisible)
                {
                    // 首次/隐藏后显示：先把尺寸、起点按 DIP 摆好再 Show（避免默认尺寸闪一帧）。
                    try
                    {
                        Width = m.W / m.Scale;
                        Height = m.H / m.Scale;
                        Position = start;
                    }
                    catch { }
                    Show();
                }

                _hwnd = Backdrop.TryGetHwnd(this);
                ApplyNoActivateStyles();

                var hwnd = EnsureHwnd();
                if (hwnd != IntPtr.Zero)
                {
                    try { WindowChrome.RemoveBorder(hwnd, rounded: true, dark: IsDarkTheme()); }
                    catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡去边框", ex, LogLevel.Debug); }
                    ApplyNoActivateStyles();
                    try { _corners ??= RoundedCorners.Attach(this, CornerRadiusDip, force: true); }
                    catch { }
                    _corners?.Refresh();
                }

                RaiseTopmost();
                MoveResizePx(start, m.W, m.H);
                _corners?.Refresh();

                _visible = true;
                try { VolumeFlyoutGroup.HoldSidebar(); } catch { }
                SlideTo(start, final, 220, easeIn: false, done: null);
            }
            catch (Exception ex)
            {
                AppLog.Catch("ui", "显示侧栏续页卡", ex);
                try { if (IsVisible) Hide(); } catch { }
                _visible = false;
                try { VolumeFlyoutGroup.ReleaseSidebar(); } catch { }
            }
        }

        /// <summary>
        /// 隐藏本卡（只隐藏自己 + ReleaseSidebar，不强制收起侧边栏；侧边栏收起由 sink 的轮询决定）。
        /// 同时复位子面板与紧凑态，下次显示是完整卡片。
        /// </summary>
        public void HidePanel()
        {
            if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(HidePanel); return; }
            if (!_visible)
            {
                if (!_slideRunning)
                {
                    try { if (IsVisible) Hide(); } catch { }
                }
                return;
            }

            _visible = false;
            StopSlide();
            _compact = false;
            ResetPanels();
            _lastPlaced = null;

            try
            {
                var hwnd = EnsureHwnd();
                if (hwnd == IntPtr.Zero || !IsVisible)
                {
                    FinishHide();
                    return;
                }

                var from = CurrentPositionPx();
                var size = _sizePx;
                if (size.Width <= 0 || size.Height <= 0)
                {
                    try { if (NativeMethods.GetWindowRect(hwnd, out var r)) size = new PixelSize(r.Width, r.Height); } catch { }
                }
                var edge = string.IsNullOrEmpty(_lastEdge) ? EdgeNow() : _lastEdge;
                var to = EdgeGeometry.FullyOut(from, edge, EdgeGeometry.Thickness(edge, size.Width, size.Height));
                SlideTo(from, to, 150, easeIn: true, done: FinishHide);
            }
            catch (Exception ex)
            {
                AppLog.Catch("ui", "隐藏侧栏续页卡", ex, LogLevel.Debug);
                FinishHide();
            }
        }

        /// <summary>
        /// 紧凑窄条（无人操作自动收起）：只显示大页码 + 进度条，点窄条自行切回展开并触发
        /// <see cref="ExpandRequested"/>；compact 状态下点击绝不触发 JumpRequested。
        /// </summary>
        public void SetCompact(bool compact)
        {
            if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(() => SetCompact(compact)); return; }
            if (_compact == compact) return;
            _compact = compact;
            if (compact) ResetPanels();
            Render();
        }

        // ══════════════════════════════════════════════════════════════════
        //  窗口壳 / 生命周期
        // ══════════════════════════════════════════════════════════════════

        private void ConfigureEvents()
        {
            try
            {
                // 任意按下都算一次活动（含按钮、子面板、空白处）。隧道阶段 + handledEventsToo：
                // Button 会把事件标 handled，普通冒泡订阅收不到。
                Root.AddHandler(InputElement.PointerPressedEvent,
                    new EventHandler<PointerPressedEventArgs>((_, _) => RaiseActivity()),
                    RoutingStrategies.Tunnel, handledEventsToo: true);
                Root.PointerWheelChanged += (_, _) => RaiseActivity();
                Root.Tapped += Root_Tapped;
                Root.ActualThemeVariantChanged += (_, _) => OnThemeVariantChanged();
                Closed += (_, _) =>
                {
                    _visible = false;
                    StopSlide();
                    _hwnd = IntPtr.Zero;
                    try { VolumeFlyoutGroup.ReleaseSidebar(); } catch { }
                };
            }
            catch (Exception ex)
            {
                AppLog.Catch("ui", "初始化侧栏续页卡事件", ex, LogLevel.Debug);
            }
        }

        /// <summary>
        /// 拦截 WM_MOUSEACTIVATE：返回 MA_NOACTIVATE，点卡片不把全屏放映的键盘焦点抢走。
        /// （钩子在 Avalonia 的 WndProc 之前调用，handled=true 完全接管这条消息。）
        /// </summary>
        private IntPtr OnWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WmMouseActivate)
            {
                handled = true;
                return new IntPtr(MaNoActivate);
            }
            return IntPtr.Zero;
        }

        /// <summary>WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW：不抢焦点、不进 Alt+Tab。每次 Show 之后都要补（Avalonia 会重写扩展样式）。</summary>
        private void ApplyNoActivateStyles()
        {
            var hwnd = EnsureHwnd();
            if (hwnd == IntPtr.Zero) return;
            try
            {
                var ex = NativeMethodsEx.GetWindowLongPtr(hwnd, NativeMethodsEx.GWL_EXSTYLE).ToInt64();
                ex |= (long)NativeMethods.WS_EX_NOACTIVATE | (long)NativeMethods.WS_EX_TOOLWINDOW;
                ex &= ~(long)NativeMethods.WS_EX_APPWINDOW;
                NativeMethodsEx.SetWindowLongPtr(hwnd, NativeMethodsEx.GWL_EXSTYLE, new IntPtr(ex));
            }
            catch (Exception ex)
            {
                AppLog.Catch("ui", "设置侧栏续页卡窗口样式", ex, LogLevel.Debug);
            }
        }

        private void RaiseTopmost()
        {
            var hwnd = EnsureHwnd();
            if (hwnd == IntPtr.Zero) return;
            try
            {
                NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            }
            catch { }
        }

        private void FinishHide()
        {
            try { if (IsVisible) Hide(); } catch { }
            _lastPlaced = null;
            try { VolumeFlyoutGroup.ReleaseSidebar(); } catch { }
        }

        private void OnThemeVariantChanged()
        {
            try
            {
                ApplyThemeColors();
                Render();
                if (_visible)
                {
                    var hwnd = EnsureHwnd();
                    if (hwnd != IntPtr.Zero)
                    {
                        try { WindowChrome.RemoveBorder(hwnd, rounded: true, dark: IsDarkTheme()); } catch { }
                        ApplyNoActivateStyles();
                        RaiseTopmost();
                        _corners?.Refresh();
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Catch("ui", "侧栏续页卡主题切换", ex, LogLevel.Debug);
            }
        }

        private void ApplyThemeColors()
        {
            try
            {
                var dark = IsDarkTheme();
                var color = dark
                    ? Color.FromRgb(0x20, 0x20, 0x20)   // 与 FlyoutChrome.ApplyMaterial / ToolSidebarWindow.ApplyPanelBrush 逐字一致
                    : Color.FromRgb(0xFC, 0xFC, 0xFC);
                var brush = new SolidColorBrush(color);
                Background = brush;
                Panel.Background = brush;
            }
            catch { }
        }

        private bool IsDarkTheme()
        {
            try
            {
                var v = Root.ActualThemeVariant;
                if (v == ThemeVariant.Dark) return true;
                if (v == ThemeVariant.Light) return false;
            }
            catch { }
            try { return ThemeBrush.IsDark(this); } catch { return false; }
        }

        private IntPtr EnsureHwnd()
        {
            if (_hwnd != IntPtr.Zero) return _hwnd;
            try { _hwnd = Backdrop.TryGetHwnd(this); } catch { _hwnd = IntPtr.Zero; }
            return _hwnd;
        }

        private double Scale()
        {
            try { return RenderScaling > 0 ? RenderScaling : 1.0; } catch { return 1.0; }
        }

        private PixelRect WorkArea()
        {
            try
            {
                var s = Screens.Primary;
                if (s != null)
                {
                    var wa = s.WorkingArea;
                    if (wa.Width > 0 && wa.Height > 0) return wa;
                }
            }
            catch { }
            return new PixelRect(0, 0, 1920, 1040);
        }

        private static string EdgeNow()
        {
            try
            {
                var e = ToolSidebarWindow.CurrentEdge;
                if (e is "left" or "top" or "bottom" or "right") return e;
            }
            catch { }
            return "right";
        }

        private static PixelRect AnchorFor(string edge, PixelRect work)
        {
            try { return ToolSidebarWindow.CurrentRect ?? EdgeGeometry.EdgeBar(edge, work); }
            catch { return EdgeGeometry.EdgeBar(edge, work); }
        }

        private PixelPoint CurrentPositionPx()
        {
            var hwnd = EnsureHwnd();
            if (hwnd != IntPtr.Zero)
            {
                try { if (NativeMethods.GetWindowRect(hwnd, out var r)) return new PixelPoint(r.Left, r.Top); } catch { }
            }
            try { return Position; } catch { return default; }
        }

        /// <summary>按物理像素设置位置与尺寸（不激活、不改 Z 序；置顶由 RaiseTopmost 单独补）。</summary>
        private void MoveResizePx(PixelPoint p, int w, int h)
        {
            var hwnd = EnsureHwnd();
            if (hwnd != IntPtr.Zero)
            {
                try
                {
                    NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, p.X, p.Y, w, h,
                        NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
                    return;
                }
                catch { }
            }
            try
            {
                var scale = Scale();
                Position = p;
                Width = w / scale;
                Height = h / scale;
            }
            catch { }
        }

        private void RaiseActivity()
        {
            var h = Activity;
            if (h == null) return;
            try { h(); }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡 Activity", ex, LogLevel.Debug); }
        }

        // ── 尺寸 / 定位 ──────────────────────────────────────────────────────

        /// <summary>按当前内容实测高度（dip）；宽度固定（展开 280 / 窄条 176）。</summary>
        private Size MeasureDip()
        {
            var widthDip = _compact ? CompactWidthDip : PanelWidthDip;
            double h;
            try
            {
                Panel.InvalidateMeasure();
                Panel.Measure(new Size(widthDip, double.PositiveInfinity));
                h = Panel.DesiredSize.Height;
            }
            catch
            {
                h = _compact ? 72 : 180;
            }
            if (!(h > 0)) h = _compact ? 72 : 180;
            h = Math.Ceiling(h);
            var min = _compact ? CompactMinHeightDip : MinPanelHeightDip;
            if (h < min) h = min;
            return new Size(widthDip, h);
        }

        private (int W, int H, PixelRect Work, double Scale) ComputeMetrics()
        {
            var scale = Scale();
            var dip = MeasureDip();
            var work = WorkArea();
            var w = Math.Max(1, (int)Math.Round(dip.Width * scale));
            var h = Math.Max(1, (int)Math.Round(dip.Height * scale));
            if (work.Height > 0 && h > work.Height) h = work.Height;
            return (w, h, work, scale);
        }

        /// <summary>按当前锚点与尺寸重排（已显示时）；尺寸/位置都没变就不动窗口。返回是否真的挪了。</summary>
        private bool Reposition(bool force = false)
        {
            if (!_visible || !IsVisible) return false;
            try
            {
                var m = ComputeMetrics();
                var edge = EdgeNow();
                var anchor = AnchorFor(edge, m.Work);
                var (_, final) = EdgeGeometry.BesideAnchor(edge, anchor, m.Work, m.W, m.H, m.Scale);
                var rect = new PixelRect(final.X, final.Y, m.W, m.H);

                if (!force && _sizePx.Width == m.W && _sizePx.Height == m.H
                    && _lastPlaced == rect && string.Equals(_lastEdge, edge, StringComparison.Ordinal))
                    return false;

                if (_slideRunning) StopSlide();
                _lastEdge = edge;
                _sizePx = new PixelSize(m.W, m.H);
                _lastPlaced = rect;
                MoveResizePx(final, m.W, m.H);
                _corners?.Refresh();
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Catch("ui", "重排侧栏续页卡", ex, LogLevel.Debug);
                return false;
            }
        }

        // ── 滑入 / 滑出（与 FlyoutSlider 同一套按帧 SetWindowPos；只用 Platform.NativeMethods）──

        private void StopSlide()
        {
            _slideEpoch++;
            try { _slideTimer?.Stop(); } catch { }
            try { _slideWatchdog?.Stop(); } catch { }
            _slideTimer = null;
            _slideWatchdog = null;
            _slideRunning = false;
        }

        private void SlideTo(PixelPoint from, PixelPoint to, double ms, bool easeIn, Action? done)
        {
            StopSlide();
            _slideRunning = true;
            var epoch = ++_slideEpoch;
            var hwnd = EnsureHwnd();
            var sw = Stopwatch.StartNew();
            DispatcherTimer? timer = null;

            void Finish()
            {
                if (epoch != _slideEpoch) return;
                try { timer?.Stop(); } catch { }
                try { _slideWatchdog?.Stop(); } catch { }
                _slideTimer = null;
                _slideWatchdog = null;
                _slideRunning = false;
                if (hwnd != IntPtr.Zero)
                {
                    try
                    {
                        NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, to.X, to.Y, 0, 0,
                            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | SWP_NOREDRAW | NativeMethods.SWP_NOACTIVATE);
                    }
                    catch { }
                }
                try { done?.Invoke(); }
                catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡滑动收尾", ex, LogLevel.Debug); }
            }

            if (hwnd == IntPtr.Zero || ms <= 0 || from == to)
            {
                Finish();
                return;
            }

            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(8) };
            timer.Tick += (_, _) =>
            {
                if (epoch != _slideEpoch) { try { timer?.Stop(); } catch { } return; }
                var t = Math.Clamp(sw.Elapsed.TotalMilliseconds / ms, 0, 1);
                var e = easeIn ? t * t * t : 1 - Math.Pow(1 - t, 3);
                try
                {
                    NativeMethods.SetWindowPos(hwnd, IntPtr.Zero,
                        (int)Math.Round(from.X + (to.X - from.X) * e),
                        (int)Math.Round(from.Y + (to.Y - from.Y) * e),
                        0, 0,
                        NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | SWP_NOREDRAW | NativeMethods.SWP_NOACTIVATE);
                }
                catch { }
                if (t >= 1) Finish();
            };
            _slideTimer = timer;
            timer.Start();

            // 计时器万一停摆：到点直接落位收尾，绝不卡在半路。
            var wd = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms + 400) };
            wd.Tick += (_, _) =>
            {
                wd.Stop();
                if (epoch == _slideEpoch) Finish();
            };
            _slideWatchdog = wd;
            wd.Start();
        }

        // ══════════════════════════════════════════════════════════════════
        //  渲染
        // ══════════════════════════════════════════════════════════════════

        private void Render()
        {
            try { RenderCore(); }
            catch (Exception ex)
            {
                AppLog.Catch("ui", "渲染侧栏续页卡", ex, LogLevel.Debug);
                return;
            }
            if (_visible) Reposition();
        }

        private void RenderCore()
        {
            var st = _state ?? new CardState();
            var ready = st.ReadyOnly;

            CompactHost.IsVisible = _compact;
            FullHost.IsVisible = !_compact;

            // 预备态与面板不共存（引擎切到预备态时旧面板立即让位）。
            if (ready && _panel != PanelMode.None) ResetPanels();
            var panel = ready ? PanelMode.None : _panel;

            CardView.IsVisible = !_compact && panel == PanelMode.None && !ready;
            ReadyView.IsVisible = !_compact && panel == PanelMode.None && ready;
            HistoryView.IsVisible = !_compact && panel == PanelMode.History;
            FileView.IsVisible = !_compact && panel == PanelMode.Files;
            SameNameView.IsVisible = !_compact && panel == PanelMode.SameName;

            HeaderRow.IsVisible = !_compact;
            TitleText.IsVisible = _look.ShowFileName && panel == PanelMode.None;
            GearButton.IsVisible = _showPanelButton;
            CloseButton.IsVisible = true;

            var total = st.SlideCount;
            var page = ready ? st.ReadySlide : (st.Showing ? st.Current : st.Previous);
            var progress = 0.0;
            if (!ready && total > 0 && page > 0)
                progress = Math.Clamp(page * 100.0 / total, 0.0, 100.0);

            if (_compact)
            {
                CompactPageText.Text = CompactPageLabel(st, ready, page, total);
                CompactBar.Value = progress;
                return;
            }

            if (panel == PanelMode.None)
            {
                TitleText.Text = ready
                    ? (st.FileName.Length > 0 ? st.FileName : "课件续页")
                    : (st.FileName.Length > 0 ? st.FileName : (st.Showing ? "正在放映" : "课件续页"));
            }

            if (panel == PanelMode.History) { RenderHistoryPanel(st); return; }
            if (panel == PanelMode.Files) { RenderFilesPanel(st); return; }
            if (panel == PanelMode.SameName) { RenderSameNamePanel(st); return; }

            if (ready) { RenderReady(st); return; }
            RenderCard(st, page, total, progress);
        }

        private static string CompactPageLabel(CardState st, bool ready, int page, int total)
        {
            if (ready) return st.ReadySlide > 0 ? st.ReadySlide.ToString(CultureInfo.InvariantCulture) : "—";
            if (total > 0)
            {
                var p = page > 0 ? page.ToString(CultureInfo.InvariantCulture) : "—";
                return p + "/" + total.ToString(CultureInfo.InvariantCulture);
            }
            return page > 0 ? page.ToString(CultureInfo.InvariantCulture) : "—";
        }

        private void RenderCard(CardState st, int page, int total, double progress)
        {
            PageText.Text = page > 0 ? page.ToString(CultureInfo.InvariantCulture) : "—";
            TotalText.Text = total > 0 ? "共 " + total.ToString(CultureInfo.InvariantCulture) + " 页" : "页数未知";
            TotalText.IsVisible = _look.ShowSlideCount;
            RemainText.Text = RemainTextFor(st);
            Progress.Value = progress;

            // 科目 / 课节
            var subject = PillSubject(st);
            var ctx = (st.Context ?? "").Trim();
            var ctxRest = ctx;
            if (subject.Length > 0 && ctx.StartsWith(subject, StringComparison.Ordinal))
                ctxRest = ctx.Substring(subject.Length).TrimStart(' ', '·', '-', '—', '：', ':', '/').Trim();

            if (!_look.ShowContext)
            {
                ContextRow.IsVisible = false;
            }
            else
            {
                var showPill = subject.Length > 0;
                SubjectPill.IsVisible = showPill;
                if (showPill)
                {
                    SubjectText.Text = subject;
                    ApplySubjectPill(subject);
                }
                ContextText.Text = ctxRest;
                ContextText.IsVisible = ctxRest.Length > 0;
                ContextRow.IsVisible = showPill || ctxRest.Length > 0;
            }

            // 主按钮
            var blocked = !string.IsNullOrWhiteSpace(st.BlockedNotice);
            if (blocked)
            {
                JumpButton.Content = "切换到课件窗口";
                JumpButton.IsEnabled = true;
            }
            else if (_look.ShowJumpLine && st.Previous > 0)
            {
                JumpButton.Content = st.Finished
                    ? "从头开始"
                    : "从第 " + st.Previous.ToString(CultureInfo.InvariantCulture) + " 页接着讲";
                JumpButton.IsEnabled = true;
            }
            else
            {
                JumpButton.Content = st.SuiteOnly ? "正在识别课件…" : (st.Showing ? "还没讲到下一页" : "还没有上次的进度");
                JumpButton.IsEnabled = false;
            }

            // 提示 / 状态 / RemapNote / BlockedNotice
            var notice = (st.BlockedNotice ?? "").Trim();
            if (notice.Length == 0) notice = (st.RemapNote ?? "").Trim();
            NoticeText.Text = notice;
            NoticeText.IsVisible = notice.Length > 0;

            var hint = (st.Hint ?? "").Trim();
            if (hint.Length > 0 && string.Equals(hint, notice, StringComparison.Ordinal)) hint = "";
            HintText.Text = hint;
            HintText.IsVisible = _look.ShowStatusLine && hint.Length > 0;

            var statusLine = (_statusText ?? "").Trim();
            StatusText.Text = statusLine;
            StatusText.IsVisible = _look.ShowStatusLine && statusLine.Length > 0;

            // 底部入口
            var histTotal = HistoryTotal(st);
            var hasHist = histTotal > 0 || (st.History != null && st.History.Count > 0);
            HistoryButton.IsVisible = hasHist;
            HistoryButton.Content = histTotal > 0
                ? "历史记录 · " + histTotal.ToString(CultureInfo.InvariantCulture) + " 次 ›"
                : "历史记录 ›";
        }

        private void RenderReady(CardState st)
        {
            ReadyPageText.Text = "上次停在第 " + st.ReadySlide.ToString(CultureInfo.InvariantCulture) + " 页";
            var rem = st.ReadyRemaining;
            ReadyRemainText.Text = rem > 0 ? "还有 " + rem.ToString(CultureInfo.InvariantCulture) + " 页没讲" : "";
            ReadyRemainText.IsVisible = rem > 0;
            ReadyButton.IsEnabled = st.ReadyFile.Length > 0 && st.ReadySlide > 0;

            var statusLine = (_statusText ?? "").Trim();
            ReadyStatusText.Text = statusLine;
            ReadyStatusText.IsVisible = statusLine.Length > 0;
        }

        private void RenderHistoryPanel(CardState st)
        {
            List<CardHistoryItem> items;
            int total;
            string head;
            if (_historyFromFiles && _panelFile != null)
            {
                items = _panelFile.History ?? new List<CardHistoryItem>();
                total = _panelFile.Total > 0 ? _panelFile.Total : items.Count;
                head = !string.IsNullOrEmpty(_panelFile.DisplayName)
                    ? _panelFile.DisplayName
                    : (total > 0 ? "本课件历史 · " + total.ToString(CultureInfo.InvariantCulture) + " 次" : "本课件历史");
            }
            else
            {
                items = st.History ?? new List<CardHistoryItem>();
                total = HistoryTotal(st);
                head = total > 0 ? "本课件历史 · " + total.ToString(CultureInfo.InvariantCulture) + " 次" : "本课件历史";
            }
            HistoryHead.Text = head;

            var rows = Math.Min(items.Count, MaxHistoryRows);
            var sig = HistorySig(head, items, rows);
            if (!string.Equals(sig, _historySig, StringComparison.Ordinal))
            {
                _historySig = sig;
                HistoryList.Children.Clear();
                for (var i = 0; i < rows; i++)
                {
                    var item = items[i];
                    if (item == null) continue;
                    var label = ResolveHistoryLabel(item);
                    var btn = new Button();
                    btn.Classes.Add("row");
                    btn.Padding = new Thickness(8, 5);
                    btn.IsEnabled = item.Slide > 0;
                    var tb = new TextBlock
                    {
                        Text = label,
                        FontSize = 11.5,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        Foreground = ThemeBrush.Get(this, item.IsLatest ? "AccentTextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush"),
                    };
                    btn.Content = tb;
                    if (label.Length > 0) ToolTip.SetTip(btn, label);
                    var captured = item;
                    btn.Click += (_, _) => OnHistoryItemClicked(captured);
                    HistoryList.Children.Add(btn);
                }
            }
            HistoryEmpty.IsVisible = rows == 0;
        }

        private void RenderFilesPanel(CardState st)
        {
            var files = st.Files ?? new List<CardFileItem>();
            ClampFileView(st);

            var subjects = CardFileGroups.Subjects(files);
            var showFilter = subjects.Count >= 2;
            FilterBar.IsVisible = showFilter;

            var filtered = CardFileGroups.Filter(files, _fileFilter);
            const int pageSize = CardFileList.MaxFiles;
            var pages = CardFileGroups.PageCount(filtered.Count, pageSize);
            _filePage = CardFileGroups.ClampPage(_filePage, filtered.Count, pageSize);
            var pageGroups = CardFileGroups.Page(filtered, _filePage, pageSize);
            var rows = CardFileGroups.CountItems(pageGroups);

            var sig = FilesSig(_fileFilter, _filePage, pages, showFilter, subjects, pageGroups);
            if (!string.Equals(sig, _filesSig, StringComparison.Ordinal))
            {
                _filesSig = sig;

                FilterBar.Children.Clear();
                if (showFilter)
                {
                    var keys = new List<string> { "" };
                    keys.AddRange(subjects);
                    for (var i = 0; i < keys.Count; i++)
                    {
                        var key = keys[i];
                        var chip = new Button();
                        chip.Classes.Add("chip");
                        if (string.Equals(key, _fileFilter, StringComparison.Ordinal)) chip.Classes.Add("on");
                        chip.Content = key.Length == 0 ? "全部" : key;
                        chip.Margin = new Thickness(0, 0, 4, 4);
                        ToolTip.SetTip(chip, key.Length == 0 ? "全部科目" : key);
                        chip.Click += (_, _) => OnFilterChipClicked(key);
                        FilterBar.Children.Add(chip);
                    }
                }

                FileList.Children.Clear();
                for (var gi = 0; gi < pageGroups.Count; gi++)
                {
                    var grp = pageGroups[gi];
                    if (grp == null) continue;
                    var groupHead = new TextBlock
                    {
                        Text = grp.Subject,
                        FontSize = 10.5,
                        Margin = new Thickness(8, 6, 8, 2),
                        Foreground = ThemeBrush.Get(this, "TextFillColorTertiaryBrush"),
                    };
                    FileList.Children.Add(groupHead);

                    for (var k = 0; k < grp.Items.Count; k++)
                    {
                        var f = grp.Items[k];
                        if (f == null) continue;
                        var capturedKey = f.Key ?? "";
                        var row = BuildFileRow(f);
                        row.Click += (_, _) => OnFileItemClicked(capturedKey);
                        FileList.Children.Add(row);
                    }
                }
            }

            FileEmpty.IsVisible = rows == 0;
            FileEmpty.Text = _fileFilter.Length > 0 ? "这个科目还没有记录" : "还没有记录";

            PagerRow.IsVisible = pages > 1;
            if (pages > 1)
            {
                PageLabel.Text = (_filePage + 1).ToString(CultureInfo.InvariantCulture) + "/" + pages.ToString(CultureInfo.InvariantCulture);
                PagePrevButton.IsEnabled = _filePage > 0;
                PageNextButton.IsEnabled = _filePage < pages - 1;
            }
        }

        private Button BuildFileRow(CardFileItem f)
        {
            var accentText = ThemeBrush.Get(this, "AccentTextFillColorPrimaryBrush");
            var primary = ThemeBrush.Get(this, "TextFillColorPrimaryBrush");
            var secondary = ThemeBrush.Get(this, "TextFillColorSecondaryBrush");

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            if (f.IsCurrent)
            {
                var bar = new Border
                {
                    Width = 3,
                    Height = 20,
                    CornerRadius = new CornerRadius(2),
                    Background = accentText,
                    Margin = new Thickness(0, 0, 7, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                grid.Children.Add(bar);
            }

            var name = new TextBlock
            {
                Text = f.DisplayName ?? "",
                FontSize = 12.5,
                FontWeight = f.IsCurrent ? FontWeight.SemiBold : FontWeight.Normal,
                Foreground = f.IsCurrent ? accentText : primary,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(name, 1);
            grid.Children.Add(name);

            var detail = new TextBlock
            {
                Text = f.Detail ?? "",
                FontSize = 10.5,
                Margin = new Thickness(8, 0, 0, 0),
                Foreground = secondary,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(detail, 2);
            grid.Children.Add(detail);

            var btn = new Button();
            btn.Classes.Add("row");
            btn.Content = grid;
            var full = (f.DisplayName ?? "") + (string.IsNullOrEmpty(f.FolderHint) ? "" : "  ·  " + f.FolderHint) + (string.IsNullOrEmpty(f.Detail) ? "" : "  ·  " + f.Detail);
            if (full.Length > 0) ToolTip.SetTip(btn, full);
            return btn;
        }

        private void RenderSameNamePanel(CardState st)
        {
            var same = FindFile(st, _sameNameKey);
            if (same == null || same.SameName == null || same.SameName.Count < 2)
            {
                SameNameHead.Text = "哪一份？";
                SameNameList.Children.Clear();
                _sameNameSig = "";
                return;
            }

            var head = "哪一份？（同名 " + same.SameName.Count.ToString(CultureInfo.InvariantCulture) + " 份）";
            SameNameHead.Text = head;

            var rows = Math.Min(same.SameName.Count, CardFileList.MaxSameName);
            var sig = SameNameSig(head, same, rows);
            if (!string.Equals(sig, _sameNameSig, StringComparison.Ordinal))
            {
                _sameNameSig = sig;
                SameNameList.Children.Clear();
                var accentText = ThemeBrush.Get(this, "AccentTextFillColorPrimaryBrush");
                var primary = ThemeBrush.Get(this, "TextFillColorPrimaryBrush");
                var secondary = ThemeBrush.Get(this, "TextFillColorSecondaryBrush");

                for (var i = 0; i < rows; i++)
                {
                    var cand = same.SameName[i];
                    if (cand == null) continue;
                    var isDefault = string.Equals(cand.FilePath, same.FilePath, StringComparison.OrdinalIgnoreCase);

                    var stack = new StackPanel { Spacing = 1 };
                    var folder = new TextBlock
                    {
                        Text = cand.FolderHint ?? "",
                        FontSize = 12.5,
                        FontWeight = isDefault ? FontWeight.SemiBold : FontWeight.Normal,
                        Foreground = isDefault ? accentText : primary,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    };
                    stack.Children.Add(folder);
                    var detail = new TextBlock
                    {
                        Text = cand.Detail ?? "",
                        FontSize = 10.5,
                        Foreground = secondary,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    };
                    stack.Children.Add(detail);

                    var btn = new Button();
                    btn.Classes.Add("row");
                    btn.Padding = new Thickness(8, 6);
                    btn.Content = stack;
                    btn.IsEnabled = cand.Slide > 0 && (cand.FilePath ?? "").Length > 0;
                    var tip = (cand.FolderHint ?? "") + (string.IsNullOrEmpty(cand.Detail) ? "" : "  ·  " + cand.Detail);
                    if (tip.Length > 0) ToolTip.SetTip(btn, tip);
                    var captured = cand;
                    btn.Click += (_, _) => OnSameNameItemClicked(captured);
                    SameNameList.Children.Add(btn);
                }
            }
        }

        // ── 信号（列表内容没变就不重建，避免每帧刷新把按下的行抽走）────────────

        private static string HistorySig(string head, List<CardHistoryItem> items, int rows)
        {
            var sb = new StringBuilder(head);
            sb.Append('\u001f').Append(rows);
            for (var i = 0; i < rows; i++)
            {
                var it = items[i];
                if (it == null) { sb.Append('\u001d'); continue; }
                sb.Append('\u001d').Append(it.FilePath ?? "").Append('\u001f').Append(it.Slide)
                  .Append('\u001f').Append(ResolveHistoryLabel(it)).Append('\u001f').Append(it.IsLatest ? '1' : '0');
            }
            return sb.ToString();
        }

        private static string FilesSig(string filter, int page, int pages, bool showFilter,
                                       List<string> subjects, List<CardFileGroups.FileGroup> groups)
        {
            var sb = new StringBuilder();
            sb.Append(filter ?? "").Append('\u001f').Append(page).Append('\u001f').Append(pages)
              .Append('\u001f').Append(showFilter ? '1' : '0');
            for (var i = 0; i < subjects.Count; i++) sb.Append('\u001e').Append(subjects[i]);
            for (var g = 0; g < groups.Count; g++)
            {
                var grp = groups[g];
                if (grp == null) continue;
                sb.Append('\u001d').Append(grp.Subject ?? "");
                for (var i = 0; i < grp.Items.Count; i++)
                {
                    var f = grp.Items[i];
                    if (f == null) { sb.Append('\u001c'); continue; }
                    sb.Append('\u001c').Append(f.Key ?? "").Append('\u001f').Append(f.DisplayName ?? "")
                      .Append('\u001f').Append(f.Detail ?? "").Append('\u001f').Append(f.IsCurrent ? '1' : '0')
                      .Append('\u001f').Append(f.SameName != null ? f.SameName.Count : 0)
                      .Append('\u001f').Append(f.FolderHint ?? "");
                }
            }
            return sb.ToString();
        }

        private static string SameNameSig(string head, CardFileItem same, int rows)
        {
            var sb = new StringBuilder(head);
            sb.Append('\u001f').Append(same.FilePath ?? "").Append('\u001f').Append(rows);
            for (var i = 0; i < rows; i++)
            {
                var c = same.SameName[i];
                if (c == null) { sb.Append('\u001d'); continue; }
                sb.Append('\u001d').Append(c.FilePath ?? "").Append('\u001f').Append(c.FolderHint ?? "")
                  .Append('\u001f').Append(c.Detail ?? "").Append('\u001f').Append(c.Slide);
            }
            return sb.ToString();
        }

        private static string ResolveHistoryLabel(CardHistoryItem? item)
        {
            if (item == null) return "";
            if (!string.IsNullOrEmpty(item.Label)) return item.Label;
            if (item.Labels != null)
            {
                for (var i = 0; i < item.Labels.Length; i++)
                    if (!string.IsNullOrEmpty(item.Labels[i])) return item.Labels[i];
            }
            return "";
        }

        // ══════════════════════════════════════════════════════════════════
        //  面板状态 / 数据辅助
        // ══════════════════════════════════════════════════════════════════

        private void ResetPanels()
        {
            _panel = PanelMode.None;
            _panelFile = null;
            _panelFileKey = "";
            _historyFromFiles = false;
            _sameNameKey = "";
            _fileFilter = "";
            _filePage = 0;
            _historySig = "";
            _filesSig = "";
            _sameNameSig = "";
        }

        private void NormalizePanels(CardState st)
        {
            if (st.ReadyOnly && _panel != PanelMode.None)
            {
                ResetPanels();
                return;
            }

            if (_panel == PanelMode.SameName)
            {
                // 正在问「哪一份？」的那一行如果变了（另一份被删掉、已经不用问了），收回课件库。
                var t = FindFile(st, _sameNameKey);
                if (t == null || t.SameName == null || t.SameName.Count < 2)
                {
                    _panel = PanelMode.Files;
                    _sameNameKey = "";
                }
            }

            if (_panel == PanelMode.Files)
            {
                ClampFileView(st);
            }
            else if (_panel == PanelMode.History)
            {
                if (_historyFromFiles)
                {
                    // 台账刷新会造一批新的 CardFileItem；按 key 取最新那份，候选/历史不落后。
                    var f = FindFile(st, _panelFileKey);
                    if (f != null) _panelFile = f;
                }
                else if (HistoryTotal(st) == 0)
                {
                    _panel = PanelMode.None;
                    _panelFile = null;
                    _panelFileKey = "";
                    _historyFromFiles = false;
                }
            }
        }

        private void ClampFileView(CardState st)
        {
            var files = st.Files;
            if (files == null)
            {
                _fileFilter = "";
                _filePage = 0;
                return;
            }
            if (_fileFilter.Length > 0)
            {
                var subjects = CardFileGroups.Subjects(files);
                if (!subjects.Contains(_fileFilter)) _fileFilter = "";
            }
            var all = CardFileGroups.Filter(files, _fileFilter);
            _filePage = CardFileGroups.ClampPage(_filePage, all.Count, CardFileList.MaxFiles);
        }

        private static CardFileItem? FindFile(CardState? st, string? key)
        {
            if (st?.Files == null || string.IsNullOrEmpty(key)) return null;
            for (var i = 0; i < st.Files.Count; i++)
            {
                var f = st.Files[i];
                if (f != null && string.Equals(f.Key, key, StringComparison.OrdinalIgnoreCase)) return f;
            }
            return null;
        }

        private static int HistoryTotal(CardState? st)
        {
            if (st == null) return 0;
            if (st.HistoryTotal > 0) return st.HistoryTotal;
            return st.History != null ? st.History.Count : 0;
        }

        /// <summary>当前课件属于哪一科（与旧卡 NativeOverlayCard.PillSubject 同一套判定）。</summary>
        private static string PillSubject(CardState? st)
        {
            if (st == null) return "";
            var files = st.Files;
            if (files != null)
            {
                for (var i = 0; i < files.Count; i++)
                {
                    var f = files[i];
                    if (f == null || !f.IsCurrent) continue;
                    var subject = (f.Subject ?? "").Trim();
                    // 「未标注科目」不是真科目，别拿它染色；但别放弃，往 Context 里找。
                    if (string.Equals(subject, CardFileGroups.Unmarked, StringComparison.Ordinal)) break;
                    if (subject.Length > 0) return subject;
                }
            }
            var ctx = (st.Context ?? "").Trim();
            var cut = ctx.IndexOf(" · ", StringComparison.Ordinal);
            if (cut > 0) return ctx.Substring(0, cut).Trim();
            if (ctx.Length > 0 && CardFileList.LooksLikeSubject(ctx)) return ctx;
            return "";
        }

        private static string RemainTextFor(CardState st)
        {
            if (st.Finished) return "上次已讲完";
            if (!st.Showing && st.Previous > 0) return "上次停在这一页";
            if (st.RemainingPages > 0)
                return "还剩 " + st.RemainingPages.ToString(CultureInfo.InvariantCulture)
                       + " 页 · 约 " + st.RemainingMinutes.ToString(CultureInfo.InvariantCulture) + " 分钟";
            if (st.Showing && st.SlideCount > 0) return "已经讲到最后一页";
            if (!string.IsNullOrEmpty(st.BlockedNotice)) return "权限不一致·读不到页码";
            return st.SuiteOnly ? "正在识别课件…" : "等待放映";
        }

        private void ApplySubjectPill(string subject)
        {
            try
            {
                SubjectText.Foreground = ThemeBrush.Get(this, "AccentTextFillColorPrimaryBrush");
                SubjectPill.Background = ThemeBrush.Get(this, "SubtleFillColorSecondaryBrush");
                int r, g, b;
                if (_look.PillAccentFor(subject, out r, out g, out b))
                {
                    // 用科目色的淡底做强调，文字仍用主题强调色 —— 深色底上也读得清。
                    SubjectPill.Background = new SolidColorBrush(Color.FromArgb(0x33, (byte)r, (byte)g, (byte)b));
                }
            }
            catch { }
        }

        // ══════════════════════════════════════════════════════════════════
        //  交互
        // ══════════════════════════════════════════════════════════════════

        private void Root_Tapped(object? sender, TappedEventArgs e)
        {
            try
            {
                // 紧凑窄条：点任意处 = 展开（内部切回 compact=false + 触发 ExpandRequested），绝不跳页。
                if (_compact)
                {
                    ExpandFromCompact();
                    return;
                }

                // 按钮自己会处理 Click，别让整卡点击再叠一次。
                if (IsInsideButton(e.Source as Visual)) return;
                if (_panel != PanelMode.None) return;

                var st = _state;
                if (st == null) return;

                if (st.ReadyOnly)
                {
                    // 预备态整张卡都是「打开并接着讲」（齿轮/收起/按钮已排除），不受 ClickToJump 限制。
                    if (st.ReadyFile.Length > 0 && st.ReadySlide > 0)
                    {
                        var open = OpenDeckRequested;
                        if (open != null) open(st.ReadyFile, st.ReadySlide);
                    }
                    return;
                }

                if (!_look.ClickToJump) return;                    // 关掉整卡点击跳页（显式按钮仍可点）
                if (!string.IsNullOrWhiteSpace(st.BlockedNotice)) return;
                if (st.Showing || st.SuiteOnly) return;            // 放映中/等课件时只有显式按钮能跳
                if (!_look.ShowJumpLine || st.Previous <= 0) return;

                var jump = JumpRequested;
                if (jump != null) jump();
            }
            catch (Exception ex)
            {
                AppLog.Catch("ui", "侧栏续页卡点击", ex, LogLevel.Debug);
            }
        }

        private void ExpandFromCompact()
        {
            if (!_compact) return;
            _compact = false;
            Render();
            var h = ExpandRequested;
            if (h == null) return;
            try { h(); }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡展开回调", ex, LogLevel.Debug); }
        }

        private static bool IsInsideButton(Visual? v)
        {
            var cur = v;
            var guard = 0;
            while (cur != null && guard++ < 64)
            {
                if (cur is Button) return true;
                cur = cur.GetVisualParent();
            }
            return false;
        }

        private void Primary_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                var st = _state;
                if (st == null) return;

                if (!string.IsNullOrWhiteSpace(st.BlockedNotice))
                {
                    var sw = SwitchToSuiteRequested;
                    if (sw != null) sw();
                    return;
                }

                if (!_look.ShowJumpLine || st.Previous <= 0) return;
                // 显式按钮不受 ClickToJump 限制（该开关只管整卡点击）。
                var jump = JumpRequested;
                if (jump != null) jump();
            }
            catch (Exception ex)
            {
                AppLog.Catch("ui", "侧栏续页卡主按钮", ex, LogLevel.Debug);
            }
        }

        private void Ready_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                var st = _state;
                if (st == null || !st.ReadyOnly) return;
                if (st.ReadyFile.Length == 0 || st.ReadySlide <= 0) return;
                var open = OpenDeckRequested;
                if (open != null) open(st.ReadyFile, st.ReadySlide);
            }
            catch (Exception ex)
            {
                AppLog.Catch("ui", "侧栏续页卡打开并接着讲", ex, LogLevel.Debug);
            }
        }

        private void Gear_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                if (!_showPanelButton) return;
                var h = PanelRequested;
                if (h != null) h();
            }
            catch (Exception ex)
            {
                AppLog.Catch("ui", "侧栏续页卡打开控制面板", ex, LogLevel.Debug);
            }
        }

        private void Close_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                var h = CloseRequested;
                if (h != null)
                {
                    try { h(); }
                    catch (Exception ex)
                    {
                        AppLog.Catch("ui", "侧栏续页卡收起回调", ex, LogLevel.Debug);
                        HidePanel();
                    }
                }
                else
                {
                    HidePanel();
                }
            }
            catch (Exception ex)
            {
                AppLog.Catch("ui", "侧栏续页卡收起", ex, LogLevel.Debug);
            }
        }

        private void History_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                if (_state == null) return;
                _panel = PanelMode.History;
                _panelFile = null;
                _panelFileKey = "";
                _historyFromFiles = false;
                _sameNameKey = "";
                Render();
            }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡打开历史", ex, LogLevel.Debug); }
        }

        private void Files_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                _panel = PanelMode.Files;
                _panelFile = null;
                _panelFileKey = "";
                _historyFromFiles = false;
                _sameNameKey = "";
                _fileFilter = "";   // 每次从「课件库」入口进来都从「全部 / 第 1 页」开始
                _filePage = 0;
                Render();
            }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡打开课件库", ex, LogLevel.Debug); }
        }

        private void HistoryBack_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                if (_panel != PanelMode.History) return;
                if (_historyFromFiles)
                {
                    // 从课件库点进来的：返回回课件库，筛选/页码原样保留。
                    _panel = PanelMode.Files;
                    _panelFile = null;
                    _panelFileKey = "";
                    _historyFromFiles = false;
                }
                else
                {
                    _panel = PanelMode.None;
                    _panelFile = null;
                    _panelFileKey = "";
                }
                Render();
            }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡历史返回", ex, LogLevel.Debug); }
        }

        private void FileBack_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                if (_panel != PanelMode.Files) return;
                _panel = PanelMode.None;
                _panelFile = null;
                _panelFileKey = "";
                _historyFromFiles = false;
                Render();
            }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡课件库返回", ex, LogLevel.Debug); }
        }

        private void SameNameBack_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                if (_panel != PanelMode.SameName) return;
                _panel = PanelMode.Files;
                _sameNameKey = "";
                Render();
            }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡同名候选返回", ex, LogLevel.Debug); }
        }

        private void PagePrev_Click(object? sender, RoutedEventArgs e) => TurnFilePage(-1);

        private void PageNext_Click(object? sender, RoutedEventArgs e) => TurnFilePage(+1);

        private void TurnFilePage(int delta)
        {
            try
            {
                var st = _state;
                if (st?.Files == null) return;
                var all = CardFileGroups.Filter(st.Files, _fileFilter);
                const int size = CardFileList.MaxFiles;
                var page = CardFileGroups.ClampPage(_filePage + delta, all.Count, size);
                if (page == _filePage) return;
                _filePage = page;
                Render();
            }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡翻页", ex, LogLevel.Debug); }
        }

        private void OnFilterChipClicked(string key)
        {
            try
            {
                if (string.Equals(key, _fileFilter, StringComparison.Ordinal)) return;
                _fileFilter = key ?? "";
                _filePage = 0;   // 换筛选回第一页，否则可能停在对方没有的页码上
                Render();
            }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡筛选", ex, LogLevel.Debug); }
        }

        private void OnFileItemClicked(string key)
        {
            try
            {
                var st = _state;
                if (st == null) return;
                var f = FindFile(st, key);
                if (f == null) return;

                // 同名且内容可能不同的多份文件：先问「哪一份？」，不替老师猜。
                if (f.SameName != null && f.SameName.Count > 1)
                {
                    _sameNameKey = key;
                    _panel = PanelMode.SameName;
                    _panelFile = null;
                    _panelFileKey = "";
                    _historyFromFiles = false;
                    Render();
                    return;
                }

                // 否则打开这份课件自己的历史；返回时回课件库（筛选/页码不动）。
                _panel = PanelMode.History;
                _panelFile = f;
                _panelFileKey = f.Key ?? "";
                _historyFromFiles = true;
                _sameNameKey = "";
                Render();
            }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡打开课件历史", ex, LogLevel.Debug); }
        }

        private void OnHistoryItemClicked(CardHistoryItem item)
        {
            try
            {
                if (item == null) return;
                var path = item.FilePath ?? "";
                var slide = item.Slide;
                if (slide <= 0) return;

                // 先收面板再发事件（和旧卡一致）：避免面板还开着、卡片正文已经换了的一帧。
                _panel = PanelMode.None;
                _panelFile = null;
                _panelFileKey = "";
                _historyFromFiles = false;
                _sameNameKey = "";
                Render();

                var jump = HistoryJumpRequested;
                if (jump != null) jump(path, slide);
            }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡历史跳转", ex, LogLevel.Debug); }
        }

        private void OnSameNameItemClicked(CardSameNameItem cand)
        {
            try
            {
                if (cand == null) return;
                var path = cand.FilePath ?? "";
                var slide = cand.Slide;
                if (path.Length == 0 || slide <= 0) return;

                ResetPanels();
                Render();

                var jump = HistoryJumpRequested;
                if (jump != null) jump(path, slide);
            }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡同名候选跳转", ex, LogLevel.Debug); }
        }
    }
}
