using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// 常用工具窗口：里面塞五个简版工具（随机抽号 / 课堂计时 / 秒表计时 / 全屏时钟 / 桌面留言）。
/// 不需要开主界面，从托盘就能点出来。
///
/// <para>
/// 窗口边框方案：**自绘 32px 标题栏**，整条报 <c>HTCAPTION</c>，
/// 拖动由**系统的 modal move loop** 执行 —— 鼠标、触屏、贴边、双击全都跟原生窗口一模一样。
/// 不要退回「系统标题栏 + 应用内自绘标题栏」的叠层方案（两条标题栏并存）。
/// </para>
///
/// 用法：<c>ToolPaletteWindow.ShowTool("timer")</c> / <c>HidePalette()</c> / <c>TogglePalette()</c>。
///
/// ⚠️ 移植说明（WinUI → Avalonia）：
///   · AppWindow / OverlappedPresenter → Avalonia 窗口属性（ShowInTaskbar / CanResize / Topmost），
///     WS_EX_TOOLWINDOW 由 ShowInTaskbar=false 在 Windows 上代为设置，不再单独 P/Invoke；
///   · ResizeClient(dip×scale) → ClientSize（Avalonia 直接吃逻辑像素，不用再乘 DPI）；
///   · 材质/圆角必须等窗口真显示之后再上（构造期拿不到 HWND），挪进了 ShowPalette；
///   · 标题栏方案：**所有系统**都用 <see cref="Core.SelfDrawnFrame"/> 接管非客户区
///     （系统标题栏/边框/三大金刚键一个像素都不留），关闭键由 AppTitleBar 里那个 Button.caption 承担；
///     不要退回「客户区扩展 + PreferSystemChrome」：那样右上角会顶着原生关闭/最小化/最大化按钮；
///   · UpdateCaptionButtonColors 砍掉了：系统按钮已经不存在了。
/// </summary>
public sealed partial class ToolPaletteWindow : Window
{
    private const int PaletteWidthDip = 400;      // 客户区逻辑像素（dip）
    private const int PaletteHeightDip = 360;

    /// <summary>自绘标题栏高度（dip）。必须和 XAML 里 AppTitleBar 的 Height 一致。</summary>
    private const int TitleBarHeightDip = 32;

    /// <summary>位置记忆的版本号。改了默认位置算法就 +1：老版本存的坐标会被忽略，重新按新默认摆一次。</summary>
    private const int PositionVersion = 2;

    /// <summary>自绘窗口框架（挂载失败时为 null，退回原生标题栏）。</summary>
    private SelfDrawnFrame? _frame;

    /// <summary>圆角：Win11 走 DWM，Win7/10 走窗口区域裁剪（见 Core/RoundedCorners）。</summary>
    private RoundedCorners? _corners;

    private static ToolPaletteWindow? _instance;

    private string _tool = "pick-number";
    private bool _shownOnce;
    private bool _visible;
    private int _fadeEpoch;                              // 淡入/淡出的代次：淡出播完别回头把刚显示的窗藏掉

    /// <summary>构造期算好的背景偏好（等窗口显示后再交给 Backdrop.Apply）。</summary>
    private readonly string _backdropPrefer;

    public new bool IsVisible => _visible;

    private ToolPaletteWindow()
    {
        InitializeComponent();

        var want = App.Settings.Current.Backdrop;
        // 浮窗**优先亚克力**（小浮窗用云母会把字糊在壁纸上，读不清），用户选"纯色"就纯色
        _backdropPrefer = string.Equals(want, "mica", StringComparison.OrdinalIgnoreCase) ? "acrylic" : want;

        Configure();
        ApplySelection();
    }

    /// <summary>
    /// 标题栏那颗按钮：当前这个工具在主界面里的完整页面（全屏时钟没有页面，直接开全屏）。
    /// ⚠️ 移植说明（WinUI → Avalonia）：
    ///   · 元素主题判断 ElementTheme.Dark → Root.ActualThemeVariant == ThemeVariant.Dark；
    ///   · 其余照搬（切页/收起浮窗、打开对应工具页）。
    /// </summary>
    private void OpenPage_Click(object? sender, RoutedEventArgs e)
    {
        switch (_tool)
        {
            case "timer":
            case "stopwatch":
                HidePalette();
                App.MainWindow?.OpenToolSettings(typeof(Pages.Tools.TimerToolPage));
                break;

            case "clock":
                HidePalette();   // 全屏前面不能挡着浮窗（照 MiniClock 全屏的做法）
                try { ClockFullscreenWindow.Show(null, Root.ActualThemeVariant == ThemeVariant.Dark); } catch { }
                break;

            case "message":
                // 留言的「完整页面」就是工具页（内容/底色/全屏倍数都在那儿调），照实打开
                HidePalette();
                App.MainWindow?.OpenToolSettings(typeof(Pages.Tools.MessageToolPage));
                break;

            default:             // 随机抽号
                HidePalette();
                App.MainWindow?.OpenToolSettings(typeof(Pages.Tools.PickNumberToolPage));
                break;
        }
    }

    // ── 对外入口 ─────────────────────────────────────────────

    /// <summary>显示工具窗口；<paramref name="toolId"/> 非空就切到那个工具。</summary>
    public static void ShowTool(string? toolId = null)
    {
        var win = _instance ??= new ToolPaletteWindow();
        win.ShowPalette(toolId);
    }

    public static void HidePalette() => _instance?.Collapse();

    /// <summary>
    /// 退出应用时**真正销毁**实例 —— 和平时"关掉=收起来"（<see cref="HidePalette"/>）是两回事。
    /// 为什么必须有：desktop.Shutdown() / Application.Exit() 会漏窗口，浮窗没被关掉就会把消息循环撑住、
    ///    让进程留在任务管理器里（见 MainWindow.FinishExit 的注释）。
    /// </summary>
    public static void CloseForExit()
    {
        var w = _instance;
        _instance = null;
        try { w?.Close(); } catch { }
        Core.AppLog.Info("window", "窗口关闭请求｜窗口=常用工具浮窗｜触发=程序化 Close");
    }

    public static void TogglePalette()
    {
        if (_instance is { _visible: true }) _instance.Collapse();
        else ShowTool();
    }

    public static bool IsPaletteVisible => _instance is { _visible: true };

    /// <summary>窗口置顶开关变了之后同步一下。</summary>
    public static void ApplyOnTopSetting()
    {
        // 原版走 OverlappedPresenter.IsAlwaysOnTop；Avalonia 对应 Topmost
        if (_instance is { } w) w.Topmost = App.Settings.Current.PaletteOnTop;
        // 置顶开着时，把浮窗也纳入统一的顶层校验（2026-12-06）：
        //   光靠 Topmost 属性，被全屏游戏抢层后不会自己补回来。
        ToolSidebarWindow.NotifyPaletteTopmostChanged();
    }

    /// <summary>
    /// 浮窗此刻是否需要参与顶层校验：实例存在、可见、且用户开了置顶。
    /// 由 <see cref="ToolSidebarWindow"/> 的置顶校验循环调用。
    /// </summary>
    internal static bool WantsTopmostGuard
        => _instance is { _visible: true } && App.Settings.Current.PaletteOnTop;

    /// <summary>
    /// 需要被顶层校验的浮窗句柄；不需要时返回 <see cref="IntPtr.Zero"/>。
    ///
    /// <para>
    /// 2026-12-06：全屏游戏抢层后，光靠 Avalonia 的 <c>Topmost</c> 属性不会自己补回来。
    /// 把浮窗也交给 <see cref="ToolSidebarWindow"/> 那套统一校验，跟侧边栏一起守。
    /// </para>
    /// </summary>
    internal static IntPtr VisibleTopmostHwnd
        => WantsTopmostGuard ? Platform.Backdrop.TryGetHwnd(_instance!) : IntPtr.Zero;

    // ── 窗口本身 ─────────────────────────────────────────────

    private void Configure()
    {
        try
        {
            Title = "常用工具";
            ShowInTaskbar = false;          // 不进任务栏、不进 Alt+Tab（入口是**托盘上它自己的图标**）
            // 放开缩放 —— SelfDrawnFrame 的 ResizeEnabled 一起开，
            //    六条边都能拖（见 AttachSelfDrawnFrame）。内容区是弹性布局，拉大跟着铺开。
            CanResize = true;
            MinWidth = 300;                 // 别让用户缩到工具挤烂
            MinHeight = 240;
            Topmost = App.Settings.Current.PaletteOnTop;

            try
            {
                // 不能走 `ExtendClientAreaToDecorationsHint=true + PreferSystemChrome`：
                //    那是「客户区扩展 + 让系统画标题栏按钮」—— 窗口右上角会顶着三个原生按钮，
                //    和我们自己那条 32px 的 AppTitleBar 两套并存。
                //    **所有系统**都走自绘：系统标题栏/边框一个像素都不留，
                //    拖动/贴边/双击最大化/边缘缩放仍然由系统执行（HTCAPTION / HT*），手感 100% 原生。
                ExtendClientAreaToDecorationsHint = false;
                AttachSelfDrawnFrame();
            }
            catch (Exception ex2)
            {
                Core.AppLog.Catch("ui", "定制浮窗标题栏（保持系统默认标题栏）", ex2, Core.LogLevel.Debug);
            }

            // 圆角：Win11 用 DWM 的 CORNER_PREFERENCE，Win7/8/10 那个属性不认，得靠 SetWindowRgn 裁剪。
            // ⚠️ 窗口可缩放：区域只裁掉四角外侧的弧，缩放边（6dip，在窗口矩形内侧）仍能命中；
            //    只有四角最尖上那一小条弧内的角落抓手感会打折 —— 换来的圆角值这个价。
            try { _corners = RoundedCorners.Attach(this); } catch { }

            Root.ActualThemeVariantChanged += (_, _) => ApplySelection();   // 换主题时按钮配色跟着变
            ThemeCompat.Apply(Root, external: true);                        // 桌面悬浮件：跟「外部组件外观」（分体关着时跟主界面）
            ClientSize = new Size(PaletteWidthDip, PaletteHeightDip);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("ui", "初始化常用工具浮窗", ex);
        }

        Core.AppLog.Info("window", "窗口已创建｜窗口=常用工具浮窗");
        Closed += (_, _) => Core.AppLog.Info("window", "窗口已关闭｜窗口=常用工具浮窗");

        // 关掉 = 收起来，别真销毁。
        // 但**应用正在退出时必须放行**：desktop.Shutdown() 逐个关窗，撞上被取消的关闭会中止整条退出流程
        //    → 只要本窗开着，托盘「退出」后进程就会赖在任务管理器里不走。
        //    App.IsExiting 由 MainWindow.ExitApp / 主窗真的关闭时置位。
        Closing += (_, args) =>
        {
            Core.AppLog.Info("window", $"窗口关闭请求｜窗口=常用工具浮窗｜IsExiting={App.IsExiting}");
            if (App.IsExiting) return;
            args.Cancel = true;
            Core.AppLog.Info("window", "窗口关闭请求｜窗口=常用工具浮窗｜裁决=取消关闭｜处置=收起");
            HidePalette();
        };
    }

    /// <summary>
    /// 自己接管窗口的非客户区，把系统那圈标题栏/边框/三大金刚键吃掉（所有系统都走这条）。
    ///
    /// <para>
    /// 和主窗口是**同一个方案**（见 <see cref="Core.SelfDrawnFrame"/>）：一个字节的窗口样式都不改，
    /// 只在消息层声明「非客户区 0 像素」+ 自己报鼠标命中。所以：
    /// 拖整条 32px 标题栏 = 系统的原生拖动（含贴边、双击、触屏）；六条边报 HT* = 系统原生缩放。
    /// </para>
    ///
    /// <para>
    /// ⚠️ 挂载失败时窗口就是一个普普通通带原生标题栏的窗口 —— 退回原生样式是**完整可用**的，
    ///    不会出现"既没有系统按钮、又没有自绘按钮"的空窗。
    /// </para>
    /// </summary>
    private void AttachSelfDrawnFrame()
    {
        try
        {
            _frame = SelfDrawnFrame.Attach(this);
            // 开边缘缩放 —— 六条边在 NCHITTEST 报 HT*，系统模态缩放循环接管
            _frame.ResizeEnabled = true;
            _frame.TitleBarHeight = TitleBarHeightDip; // 32dip 以内返回 HTCAPTION，拖动交给系统
            _frame.InteractiveRegions = TitleBarInteractiveRegions;
            _frame.EraseColorProvider = SelfDrawnFrame.EraseColorFrom(Root);

            PortLog.Step("ToolPaletteWindow: 已接管非客户区（自绘标题栏 32dip，拖动仍由系统执行）");
        }
        catch (Exception ex)
        {
            _frame = null;
            Core.AppLog.Catch("ui", "挂载自绘窗口框架（已退回原生标题栏）", ex, Core.LogLevel.Debug);
            PortLog.Step("ToolPaletteWindow: 自绘窗口框架挂载失败，退回原生标题栏 - " + ex.Message);
        }
    }

    /// <summary>
    /// 标题栏里「点了不该拖动窗口」的区域（dip，窗口坐标）。
    /// 不挖出来的话，点关闭键会被系统当成拖窗口 —— 点击直接丢失。
    /// </summary>
    private System.Collections.Generic.IReadOnlyList<Rect> TitleBarInteractiveRegions()
    {
        var list = new System.Collections.Generic.List<Rect>(2);

        // 「打开页面」和「关闭」都要挖出来：不挖的话点它们会被系统当成拖窗 —— 点击直接丢失。
        AddInteractiveRegion(list, OpenPageButton);
        AddInteractiveRegion(list, CaptionCloseButton);

        return list;
    }

    private void AddInteractiveRegion(System.Collections.Generic.List<Rect> list, Control button)
    {
        try
        {
            if (button.IsVisible && button.Bounds.Width > 0 && button.Bounds.Height > 0)
            {
                var origin = button.TranslatePoint(new Point(0, 0), this);
                if (origin is { } p)
                    list.Add(new Rect(p.X, p.Y, button.Bounds.Width, button.Bounds.Height));
            }
        }
        catch
        {
            // 控件树正在重建时可能取不到坐标：跳过就行，顶多那一下点不动
        }
    }

    /// <summary>自绘的关闭键。语义跟 Esc 一致：**收起来**（不是退出程序）。</summary>
    private void CaptionClose_Click(object? sender, RoutedEventArgs e) => HidePalette();

    private void ShowPalette(string? toolId)
    {
        if (!string.IsNullOrWhiteSpace(toolId)) _tool = toolId!;
        SelectPane(_tool, reload: true);

        // 淡入：先压透明再露脸，然后淡到不透明（系统 Flyout 那种"浮现"而不是"啪"一下）。
        // ⚠️ 压透明必须在 ShowWindow/Activate **之前**：否则先闪一帧满不透明，再被我压 0 重淡，等于闪了一下。
        _fadeEpoch++;                            // 作废还在跑的淡出（别让它回头把窗藏掉）
        FlyoutFade.Prepare(Root);

        try
        {
            Topmost = App.Settings.Current.PaletteOnTop;

            var hwnd = Backdrop.TryGetHwnd(this);
            var firstShow = !_shownOnce;
            if (firstShow)
            {
                _shownOnce = true;
                Show();                                     // Avalonia 首次显示（原版 Activate）
                ApplyPosition();
            }
            else
            {
                NativeMethods.ShowWindow(hwnd, SW_SHOW);
                NativeMethods.SetForegroundWindow(hwnd);
                Activate();
                ApplyPosition();
            }

            // ⚠️ 每次显示都要重上：主题 / 圆角 / 材质 / 渲染表面。
            //    原来这一整套只在首次显示时做，SW_HIDE 再 SW_SHOW 之后既不重上材质、也不重画表面：
            //      · Windows 会把 accent（亚克力）与逐像素 alpha 状态在隐藏/重显后清掉 →
            //        重开变成一块纯色直角，和首次显示的磨砂圆角完全两个样
            //        （2026-11-27 隐藏桌面实测：首次显示有「[port] 材质: acrylic」日志，
            //          收起再打开不再出现，且 PrintWindow 抓回空白）；
            //      · 只 ShowWindow 不给 Avalonia 重算表面 → 内容一帧都不重画。
            //    两次都是幂等的，重复调用无害。
            ThemeCompat.Apply(Root, external: true);
            ApplySelection();
            _corners?.Refresh();
            BackdropTheme.Apply(this, Root, _backdropPrefer);

            // 图片背景模式下，浮窗也跟着用同一张图（设置里可关）
            BackdropImage.ApplyToFloating(this, Root);
            // 圆角/边框也是"要重新声明"的东西：重开之后不补，Win11 上会退回直角（真机上就是
            //   磨砂圆角 → 纯色直角这一种"两个样"）。侧边栏 Present() 每次显示都补，这里对齐。
            try
            {
                WindowChrome.RemoveBorder(hwnd, rounded: true, dark: Root.ActualThemeVariant == ThemeVariant.Dark);
                WindowChrome.MarkToolWindow(hwnd);
            }
            catch { }
            _frame?.NudgeSurface("常用工具浮窗显示");
            _frame?.RefreshFrame("常用工具浮窗显示");
            try { Root.InvalidateVisual(); } catch { }

            // 首次显示：主题变体要等一轮布局才传播到位，再补一拍
            if (firstShow)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    ThemeCompat.Apply(Root, external: true);
                    ApplySelection();
                }, Avalonia.Threading.DispatcherPriority.Loaded);
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("ui", "显示常用工具浮窗", ex);
        }

        _visible = true;
        ApplySelection();
        try { Root.Focus(); } catch { }     // Esc 收起

        FlyoutFade.In(Root, 150);

        // 里面的表该走的走起来
        try { ClockView.Resume(); TimerView.Resume(); StopwatchView.Resume(); } catch { }
    }

    /// <summary>
    /// 收起来 = 藏到托盘（托盘里那个"常用工具"图标一直在，点一下就回来）。
    /// </summary>
    private void Collapse()
    {
        if (!_visible) return;
        _visible = false;
        SavePosition();

        // 收起后无渲染需求：停掉内部计时器并释放内存
        try { ClockView.Pause(); TimerView.Pause(); StopwatchView.Pause(); } catch { }

        // 先淡出，播完再藏 —— 别"啪"一下消失（系统 Flyout 收起也是淡出）
        var epoch = ++_fadeEpoch;
        FlyoutFade.Out(Root, 150, () =>
        {
            if (epoch != _fadeEpoch) return;             // 淡出期间又点开了：别把刚显示的窗藏掉
            try { NativeMethods.ShowWindow(Backdrop.TryGetHwnd(this), SW_HIDE); }
            catch (Exception ex) { Core.AppLog.Catch("ui", "收起常用工具浮窗", ex, Core.LogLevel.Debug); }

            MemoryTrimmer.Trim();
        });
    }

    // ── 五个工具的切换 ───────────────────────────────────────

    private void SelectPane(string tool, bool reload)
    {
        PanePick.IsVisible = tool == "pick-number";
        PaneTimer.IsVisible = tool == "timer";
        PaneStopwatch.IsVisible = tool == "stopwatch";
        PaneClock.IsVisible = tool == "clock";
        PaneMessage.IsVisible = tool == "message";

        App.Settings.Current.PaletteTool = tool;
        App.Settings.Save();

        if (!reload) return;
        if (tool == "pick-number") PickView.Reload();
        if (tool == "message") MessageView.Reload();   // 存档可能刚在工具页里被改过
    }

    private void ApplySelection()
    {
        var accent = Services.ThemeBrush.Get(Root, "AccentFillColorDefaultBrush");
        var textOnAccent = Services.ThemeBrush.Get(Root, "TextOnAccentFillColorPrimaryBrush");

        foreach (var (chip, tag) in new[]
                 {
                     (ChipPick, "pick-number"),
                     (ChipTimer, "timer"),
                     (ChipStopwatch, "stopwatch"),
                     (ChipClock, "clock"),
                     (ChipMessage, "message"),
                 })
        {
            var on = tag == _tool;
            chip.BorderThickness = new Thickness(1);

            if (on)
            {
                chip.Background = accent;
                chip.Foreground = textOnAccent;
                chip.BorderBrush = accent;
            }
            else
            {
                // ⚠️ 没选中的交给 XAML 里那套 {DynamicResource ...}：主题一变它自己就跟着变，最稳
                chip.ClearValue(Button.BackgroundProperty);
                chip.ClearValue(Button.ForegroundProperty);
                chip.ClearValue(Button.BorderBrushProperty);
            }
        }
    }

    private void Chip_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string tag)
        {
            _tool = tag;
            SelectPane(tag, reload: true);
            ApplySelection();
        }
    }

    private void Root_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) HidePalette();
    }

    // ── 位置 / 尺寸 ──────────────────────────────────────────

    private static string LogPath => System.IO.Path.Combine(SettingsStore.Dir, "palette.log");

    private static void Log(string message)
    {
        try
        {
            System.IO.Directory.CreateDirectory(SettingsStore.Dir);
            System.IO.File.AppendAllText(LogPath, $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] {message}\n");
        }
        catch { }
    }

    private double Scale() => RenderScaling > 0 ? RenderScaling : 1.0;

    private int ClientWidthPx() => (int)Math.Round(ClientSize.Width * Scale());
    private int ClientHeightPx() => (int)Math.Round(ClientSize.Height * Scale());

    /// <summary>
    /// 位置 + 尺寸：用户调整过就沿用其位置（并保证仍在屏幕内）；否则居中显示。
    /// ⚠️ 老版本存在右下角的旧坐标会在 PositionVersion 升级后被忽略一次，重新居中。
    /// ⚠️ 窗口支持拖动缩放：尺寸（dip）与位置一同记忆；未存过时使用默认 400×360。
    /// </summary>
    private void ApplyPosition()
    {
        try
        {
            var s = App.Settings.Current;

            // 先恢复尺寸（拖边缩放过的尺寸要活过"收起再打开"）
            var wDip = s.PaletteW > 0 ? Math.Max(MinWidth, s.PaletteW) : PaletteWidthDip;
            var hDip = s.PaletteH > 0 ? Math.Max(MinHeight, s.PaletteH) : PaletteHeightDip;
            ClientSize = new Size(wDip, hDip);

            var work = Screens.Primary.WorkingArea;    // 物理像素（= 原版 DisplayArea.Primary.WorkArea）
            var sizeW = ClientWidthPx();
            var sizeH = ClientHeightPx();

            var hasSaved = s.PalettePosVersion >= PositionVersion && s.PaletteX > -10000 && s.PaletteY > -10000;

            int x, y;
            if (hasSaved)
            {
                x = Math.Clamp(s.PaletteX, work.X, Math.Max(work.X, work.X + work.Width - sizeW));
                y = Math.Clamp(s.PaletteY, work.Y, Math.Max(work.Y, work.Y + work.Height - sizeH));
            }
            else
            {
                x = work.X + (work.Width - sizeW) / 2;
                y = work.Y + (work.Height - sizeH) / 2;
            }

            // Move 同样是物理像素；迭代几次是为了兜住"换算/贴边被系统挪"的情况，正常一遍就到位
            var target = new PixelPoint(x, y);
            for (var i = 0; i < 4; i++)
            {
                Position = target;
                var now = Position;
                var dx = x - now.X;
                var dy = y - now.Y;
                if (Math.Abs(dx) <= 2 && Math.Abs(dy) <= 2) break;
                target = new PixelPoint(target.X + dx, target.Y + dy);
            }

            var actual = Position;
            Log($"几何：请求 {x},{y} 尺寸 {sizeW}x{sizeH} → 实际 {actual.X},{actual.Y}（scale={Scale():0.##}，用存档={hasSaved}）");
        }
        catch (Exception ex)
        {
            Log("定位失败: " + ex.Message);
        }
    }

    /// <summary>收起之前把当前位置和尺寸记住（用户是用系统标题栏拖的，所以直接读实测位置）。</summary>
    private void SavePosition()
    {
        try
        {
            var pos = Position;
            App.Settings.Current.PaletteX = pos.X;
            App.Settings.Current.PaletteY = pos.Y;
            App.Settings.Current.PaletteW = (int)Math.Round(ClientSize.Width);
            App.Settings.Current.PaletteH = (int)Math.Round(ClientSize.Height);
            App.Settings.Current.PalettePosVersion = PositionVersion;
            App.Settings.Save();
        }
        catch { }
    }

    private const int SW_HIDE = 0;
    private const int SW_SHOW = 5;
}
