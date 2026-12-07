using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// 钉图（贴纸）：把一张图钉在屏幕上。
///
/// 规矩（都是踩出来的）：
///   · **1:1**：初始就是图片的原始像素大小，绝不拉伸铺满屏幕（大图就是大图，小图就是小图）；
///   · 窗口尺寸**就等于**图片尺寸（不再 +2 留边），配合深色底 → 没有白边；
///   · 拖四条边/四个角 = 等比缩放（对角/对边锚住不动），拖中间 = 挪位，滚轮也能缩；
///   · **触屏/笔与鼠标走同一条路**：Avalonia 的指针事件按指针给位置（不像 WinUI 的
///     GetCursorPos 永远只认鼠标），单指拖 = 挪位、单指从边缘/角拖 = 改大小（判定放宽到 30dip），
///     双指捏合走 Gestures.PinchEvent = 缩放 —— 一条路全覆盖，不会互相打架；
///   · 双击或右键（长按）关掉；<c>WS_EX_NOACTIVATE</c> 不抢焦点（上课时别把 PPT 顶掉）。
///
/// ⚠️ 移植说明：窗口摆位 / 尺寸走 <c>Platform.NativeMethods.SetWindowPos</c>（物理像素，
/// 与原版 AppWindow.MoveAndResize 等价）；原版内联的 DllImport 按契约收进 Platform。
/// </summary>
public sealed partial class StickerWindow : Window
{
    private const long WsExNoActivate = 0x08000000L;
    private const long WsExToolWindow = 0x00000080L;

    private const double MinSide = 48;
    private const double MaxSide = 8000;
    private const double EdgeDip = 10;                 // 离边多近算"要拖边框"（鼠标与触屏同一档）

    private static readonly List<StickerWindow> Keep = new();

    private int _pxW;
    private int _pxH;
    private int _origW;                                // 原始像素尺寸，Ctrl+0 复原用（上游 2026-12-06）
    private int _origH;

    // 描边淡出计时器（上游用 XAML Storyboard，Avalonia 移植在代码里跑；必须存字段防 GC 收走）
    private DispatcherTimer? _flashTimer;
    private DateTime _flashStart;

    private enum Mode
    {
        None,
        Move,
        Resize,
    }

    // zone：0=身体 1=左 2=右 3=上 4=下 5=左上 6=右上 7=左下 8=右下
    private Mode _mode = Mode.None;
    private int _zone;
    private Point _startPos;                           // 按下时指针在窗口内的位置（DIP）
    private PixelRect _startRect;                      // 按下时的窗口矩形（物理像素）

    // —— 双指捏合那条路（Gestures.PinchEvent，全走"累计倍率 + 锚点"，不会自激）——
    private bool _pinchActive;
    private PixelRect _pinchStartRect;
    private double _pinchK = 1.0;                      // 累计缩放倍数
    private double _pinchPx;                           // 缩放锚点（窗口内 DIP）
    private double _pinchPy;

    private StickerWindow(int pxW, int pxH, int screenX, int screenY)
    {
        InitializeComponent();

        _pxW = Math.Max(1, pxW);
        _pxH = Math.Max(1, pxH);

        Title = "贴图";
        ShowActivated = false;                         // 显示这一下别抢前台

        // 2026-12-06（上游）：原先只把边框颜色设成"无色"，窗口的 WS 框架还在，系统仍会画那一圈浅色边。
        // 本仓库 KillSystemBorder 就是 DWMWA_BORDER_COLOR=NONE（Win7 上失败被吞，样式已由 SystemDecorations=None 去掉）。
        Root.PointerEntered += (_, _) => ShowEdge(0.9);
        Root.PointerExited += (_, _) => HideEdge();
        Root.Tapped += (_, _) => FlashEdge();
        Root.Loaded += (_, _) => FlashEdge();

        Root.PointerPressed += Root_PointerPressed;
        Root.PointerMoved += Root_PointerMoved;
        Root.PointerReleased += Root_PointerReleased;
        Root.PointerCaptureLost += (_, _) => { _mode = Mode.None; };
        Root.PointerWheelChanged += Root_WheelChanged;
        Root.DoubleTapped += (_, _) => CloseSticker();
        // ⚠️ Avalonia 的「右键轻点」只有 Gestures.RightTappedEvent 路由事件（没有 CLR 便捷事件）
        Root.AddHandler(Gestures.RightTappedEvent,
            new EventHandler<RoutedEventArgs>((_, _) => CloseSticker()), RoutingStrategies.Bubble);

        // 双指捏合 = 缩放（Gestures 走 Tunnel 收；鼠标不存在 pinch，天然互不打架）
        Root.AddHandler(Gestures.PinchEvent, Root_Pinched, RoutingStrategies.Tunnel);

        // Ctrl+0 复原到原始像素、Ctrl+1 切回不透明（上游 2026-12-06）。缩放全靠滚轮时，
        // 放大到很糊之后想回到 1:1 得一下下滑很多次，给个一键。
        KeyDown += (_, e) =>
        {
            if (e.KeyModifiers != KeyModifiers.Control) return;
            switch (e.Key)
            {
                case Key.D0:
                case Key.NumPad0:
                    ResetToOriginal();
                    e.Handled = true;
                    break;
                case Key.D1:
                case Key.NumPad1:
                    try { Opacity = 1.0; } catch { }
                    e.Handled = true;
                    break;
            }
        };

        // 摆到指定位置、按原始像素定尺寸（1:1）
        ApplyRect(screenX, screenY, _pxW, _pxH);
        _origW = _pxW;
        _origH = _pxH;

        Closed += (_, _) =>
        {
            Keep.Remove(this);
            _flashTimer?.Stop();
            _flashTimer = null;
        };
    }

    /// <summary>钉一张图。<paramref name="bmp"/> 可以是 PNG 或 BMP 字节（<see cref="ScreenCapture.ToImageAsync"/> 会自己认）。</summary>
    public static void Pin(byte[] bmp, int screenX, int screenY, int pxW, int pxH)
    {
        try
        {
            var w = new StickerWindow(pxW, pxH, screenX, screenY);
            Keep.Add(w);
            _ = w.LoadAsync(bmp);

            w.Show();                                  // ShowActivated=false：不抢前台地建出窗口
            // ⚠️ 构造期窗口句柄还没建出来，构造函数里那次 ApplyRect 是空转；
            //    Show 之后必须再摆一次，否则贴图会先以系统的默认尺寸/位置出现，
            //    直到用户拖它一下才归位（1:1 和落点全丢）。
            w.ApplyRect(screenX, screenY, pxW, pxH);
            w.ApplyWindowStyles();                     // NOACTIVATE + TOOLWINDOW（句柄就绪后）
            w.SetTopmostNoActivate();

            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    var hwnd = w.HwndNow();
                    if (hwnd != IntPtr.Zero) NativeMethodsUtil.UpdateWindow(hwnd);
                }
                catch { }
            });

            ScreenCapture.Log($"贴图创建｜尺寸={pxW}x{pxH}｜位置={screenX},{screenY}｜当前贴图数={Keep.Count}");
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("snip", ex, "创建贴图窗口");
        }
    }

    /// <summary>窗口扩展样式：NOACTIVATE（不抢焦点）+ TOOLWINDOW（不进 Alt+Tab）。</summary>
    private void ApplyWindowStyles()
    {
        try
        {
            var hwnd = HwndNow();
            if (hwnd == IntPtr.Zero) return;

            var ex = NativeMethodsEx.GetWindowLongPtrW(hwnd, NativeMethodsEx.GWL_EXSTYLE).ToInt64();
            NativeMethodsEx.SetWindowLongPtrW(hwnd, NativeMethodsEx.GWL_EXSTYLE,
                new IntPtr(ex | WsExNoActivate | WsExToolWindow));
            KillSystemBorder(hwnd);
        }
        catch { }
    }

    /// <summary>置顶但不激活（每次显示 / 摆位后调，别让贴图沉到别的窗口底下）。</summary>
    private void SetTopmostNoActivate()
    {
        try
        {
            var hwnd = HwndNow();
            if (hwnd == IntPtr.Zero) return;
            _ = NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }
        catch { }
    }

    private async Task LoadAsync(byte[] bmp)
    {
        try
        {
            var img = await ScreenCapture.ToImageAsync(bmp);
            if (img is not null) Shot.Source = img;
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("snip", ex, "贴图载入像素图");
        }
    }

    private double DpiScale()
    {
        try
        {
            if (RenderScaling > 0) return RenderScaling;
        }
        catch { }
        // GetDpiForWindow 是 Win10 1607+ 的入口点，Win7/8 的 user32 无此导出。
        // 先按系统版本挡一道，避免每次取缩放都依赖异常兜底。
        if (Platform.OsInfo.IsWindows10OrLater)
        {
            try
            {
                var dpi = NativeMethodsUtil.GetDpiForWindow(HwndNow());
                if (dpi > 0) return dpi / 96.0;
            }
            catch { }
        }
        return 1.0;
    }

    /// <summary>当前原生句柄（窗口没起来前可能拿不到，用的时候现取）。</summary>
    private IntPtr HwndNow() => Backdrop.TryGetHwnd(this);

    /// <summary>把窗口摆到 (x,y) 并设成 w×h **物理像素**（1:1 时 w/h 就是图片原始像素）。</summary>
    private void ApplyRect(int x, int y, int w, int h)
    {
        try
        {
            _pxW = Math.Clamp(w, (int)MinSide, (int)MaxSide);
            _pxH = Math.Clamp(h, (int)MinSide, (int)MaxSide);

            var hwnd = HwndNow();
            if (hwnd == IntPtr.Zero) return;
            _ = NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, x, y, _pxW, _pxH,
                NativeMethodsUtil.SWP_NOZORDER);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("snip", "贴图窗口摆位", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>当前窗口矩形（物理像素）。句柄还没就绪时用按下时那个起点。</summary>
    private PixelRect CurrentRect()
    {
        var hwnd = HwndNow();
        if (hwnd != IntPtr.Zero && NativeMethods.GetWindowRect(hwnd, out var r))
            return new PixelRect(r.Left, r.Top, r.Width, r.Height);
        return _startRect;
    }

    // ── 指针 ─────────────────────────────────────────────────

    private void Root_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var dip = e.GetCurrentPoint(Root).Position;
        _zone = ZoneOf(dip);
        _mode = _zone == 0 ? Mode.Move : Mode.Resize;
        _startPos = dip;
        _startRect = CurrentRect();
        try { e.Pointer.Capture(Root); } catch { }
        _pinchActive = false;                          // 新一轮单指操作把捏合状态作废
        e.Handled = true;
    }

    private int ZoneOf(Point dip, double edge = EdgeDip)
    {
        var w = _pxW / DpiScale();
        var h = _pxH / DpiScale();
        var nearL = dip.X <= edge;
        var nearR = dip.X >= w - edge;
        var nearT = dip.Y <= edge;
        var nearB = dip.Y >= h - edge;

        if (nearL && nearT) return 5;
        if (nearR && nearT) return 6;
        if (nearL && nearB) return 7;
        if (nearR && nearB) return 8;
        if (nearL) return 1;
        if (nearR) return 2;
        if (nearT) return 3;
        if (nearB) return 4;
        return 0;
    }

    private void Root_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_mode == Mode.None)
        {
            ShowHover(ZoneOf(e.GetCurrentPoint(Root).Position));
            return;
        }

        var pos = e.GetCurrentPoint(Root).Position;
        var scale = DpiScale();
        var dx = (int)Math.Round((pos.X - _startPos.X) * scale);
        var dy = (int)Math.Round((pos.Y - _startPos.Y) * scale);

        if (_mode == Mode.Move)
        {
            ApplyRect(_startRect.X + dx, _startRect.Y + dy, _startRect.Width, _startRect.Height);
            e.Handled = true;
            return;
        }

        ResizeBy(_zone, dx, dy);
        e.Handled = true;
    }

    /// <summary>等比缩放：角 = 沿主导轴，边 = 只按那条边的方向；锚住对面（边则锚对面边 + 另一轴居中）。</summary>
    private void ResizeBy(int zone, int dx, int dy)
    {
        double w0 = _startRect.Width;
        double h0 = _startRect.Height;
        var aspect = w0 / h0;

        double w;
        double h;
        if (zone is 1 or 2)
        {
            w = w0 + (zone == 2 ? dx : -dx);
            h = w / aspect;
        }
        else if (zone is 3 or 4)
        {
            h = h0 + (zone == 4 ? dy : -dy);
            w = h * aspect;
        }
        else
        {
            // 角：哪个方向动得多按哪个
            var dw = zone is 6 or 8 ? dx : -dx;
            var dh = zone is 7 or 8 ? dy : -dy;
            if (Math.Abs(dw) >= Math.Abs(dh)) { w = w0 + dw; h = w / aspect; }
            else { h = h0 + dh; w = h * aspect; }
        }

        w = Math.Clamp(w, MinSide, MaxSide);
        h = Math.Clamp(h, MinSide, MaxSide);

        // 定位：锚住"对面"
        double x = _startRect.X;
        double y = _startRect.Y;
        var right = _startRect.X + w0;
        var bottom = _startRect.Y + h0;

        if (zone is 1 or 5 or 7) x = right - w;                       // 左边动 → 右边锚住
        else if (zone is 2 or 6 or 8) x = _startRect.X;               // 右边动 → 左边锚住
        else x = _startRect.X + (w0 - w) / 2;                        // 上下边动 → 水平居中

        if (zone is 3 or 5 or 6) y = bottom - h;                     // 上边动 → 下边锚住
        else if (zone is 4 or 7 or 8) y = _startRect.Y;              // 下边动 → 上边锚住
        else y = _startRect.Y + (h0 - h) / 2;                        // 左右边动 → 垂直居中

        ApplyRect((int)Math.Round(x), (int)Math.Round(y), (int)Math.Round(w), (int)Math.Round(h));
    }

    // ── 双指捏合（Gestures.PinchEvent）──────────────────────────
    // 为什么单独一条路：单指的挪位/缩放走指针事件；捏合是第二个手指落下之后的持续手势，
    // Avalonia 给的是「相对上一次的倍率增量」，跟绝对坐标无关，不会自激震荡。

    private void Root_Pinched(object? sender, PinchEventArgs e)
    {
        if (!_pinchActive)
        {
            // 手指刚变多：基准挪到"现在"，别把上一段单指拖的位移带进来
            _pinchActive = true;
            _pinchK = 1.0;
            _pinchStartRect = CurrentRect();
            _pinchPx = e.ScaleOrigin.X;
            _pinchPy = e.ScaleOrigin.Y;
        }

        _pinchK = Math.Clamp(_pinchK * e.Scale, 0.15, 8.0);

        var w = Math.Clamp(_pinchStartRect.Width * _pinchK, MinSide, MaxSide);
        var h = Math.Clamp(_pinchStartRect.Height * _pinchK, MinSide, MaxSide);
        var k = w / _pinchStartRect.Width;                            // 夹过之后的真实倍数

        // 缩放锚点：捏合中心那个点在屏幕上尽量别跑
        var scale = DpiScale();
        var x = _pinchStartRect.X + _pinchPx * scale * (1 - k);
        var y = _pinchStartRect.Y + _pinchPy * scale * (1 - k);

        ApplyRect((int)Math.Round(x), (int)Math.Round(y), (int)Math.Round(w), (int)Math.Round(h));
        e.Handled = true;
    }

    private void Root_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_mode == Mode.None) return;
        _mode = Mode.None;
        try { e.Pointer.Capture(null); } catch { }
        e.Handled = true;
    }

    private void Root_WheelChanged(object? sender, PointerWheelEventArgs e)
    {
        var delta = e.Delta.Y;
        if (delta == 0) return;

        // Alt + 滚轮 = 调不透明度（上游 2026-12-06）：贴图常用来跟对面窗口对照，
        // 半透明才看得见底下那层。步长 10%，范围 20%~100%。
        // ⚠️ Avalonia 的 PointerWheelEventArgs 拿不到修饰键，直问键盘（GetAsyncKeyState，Win7 可用）。
        if (KeyReallyDown(VkMenu))
        {
            var next = Math.Clamp(Opacity + (delta > 0 ? 0.1 : -0.1), 0.2, 1.0);
            Opacity = next;
            e.Handled = true;
            return;
        }

        var factor = delta > 0 ? 1.1 : 1.0 / 1.1;
        var w = _pxW * factor;
        var h = _pxH * factor;
        if (w < MinSide || h < MinSide || w > MaxSide || h > MaxSide) return;

        // 以光标为锚点缩放（上游 2026-12-06）：原来固定从左上角放大，光标指着的那块会跑掉，
        // 想放大看某个字得反复挪窗口。这里把左上角按比例往外推，让光标下的点在屏幕上不动。
        var cursor = e.GetPosition(Root);                      // 窗口内 DIP
        var scale = DpiScale();
        var anchorX = cursor.X * scale;                        // 换算成窗口内物理像素
        var anchorY = cursor.Y * scale;

        var r = CurrentRect();
        var ratioX = anchorX / _pxW;
        var ratioY = anchorY / _pxH;
        var newX = r.X + (int)Math.Round(anchorX - w * ratioX);
        var newY = r.Y + (int)Math.Round(anchorY - h * ratioY);
        ApplyRect(newX, newY, (int)Math.Round(w), (int)Math.Round(h));
        e.Handled = true;
    }

    private const int VkMenu = 0x12;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private static bool KeyReallyDown(int vk)
    {
        try { return (GetAsyncKeyState(vk) & 0x8000) != 0; }
        catch { return false; }
    }

    /// <summary>复原到原始像素尺寸，左上角不动（Ctrl+0，上游 2026-12-06）。</summary>
    private void ResetToOriginal()
    {
        var r = CurrentRect();
        var x = r.X;
        var y = r.Y;
        // 尺寸变回原样时可能超出屏幕右/下边，往回收一点，别让窗口一半在屏幕外。
        var (vx, vy, vw, vh) = ScreenCapture.VirtualScreen();
        if (x + _origW > vx + vw) x = Math.Max(vx, vx + vw - _origW);
        if (y + _origH > vy + vh) y = Math.Max(vy, vy + vh - _origH);
        ApplyRect(x, y, _origW, _origH);
    }

    /// <summary>
    /// 悬停在边上时把**鼠标指针**换成对应方向的双箭头（上游 2026-12-06）。
    ///
    /// <para>
    /// 原来是在那一条边上盖一块 6px 的蓝色带子（本地上一版沿用）。贴图本身没有边框之后
    /// 那条带子太抢眼，而且只在鼠标场景有用 —— 换成指针形状后，提示直接长在光标上，画面干净。
    /// Avalonia 的 Cursor 是公开属性，直接换即可（上游要先子类化 ProtectedCursor）。
    /// </para>
    /// </summary>
    private void ShowHover(int zone)
    {
        try
        {
            if (zone == 0 || _mode != Mode.None)
            {
                Root.Cursor = null;
                return;
            }

            Root.Cursor = zone switch
            {
                1 or 2 => _cursorWE,
                3 or 4 => _cursorNS,
                5 or 8 => _cursorNWSE,
                6 or 7 => _cursorNESW,
                _ => null,
            };
        }
        catch { }
    }

    // ⚠️ Avalonia 的 StandardCursorType 没有 NWSE/NESW 两个对角形状（WinUI 有）：
    //    对角缩放退回 SizeAll（四向箭头），方向提示略糙但语义不丢；水平/垂直两条有原生形状。
    private static readonly Cursor? _cursorWE = MakeCursor(StandardCursorType.SizeWestEast);
    private static readonly Cursor? _cursorNS = MakeCursor(StandardCursorType.SizeNorthSouth);
    private static readonly Cursor? _cursorNWSE = MakeCursor(StandardCursorType.SizeAll);
    private static readonly Cursor? _cursorNESW = MakeCursor(StandardCursorType.SizeAll);

    private static Cursor? MakeCursor(StandardCursorType shape)
    {
        try { return new Cursor(shape); }
        catch { return null; }
    }

    /// <summary>
    /// 显示 / 熄灭贴图描边（上游 2026-12-06）。描边不是常驻的：常驻白边太碍眼，
    /// 全去掉又找不到贴图，所以只在"刚贴上来"和"鼠标/手指在图上"时出现。
    /// </summary>
    private void ShowEdge(double opacity)
    {
        try
        {
            StopFlash();
            EdgeLine.Opacity = opacity;
        }
        catch { }
    }

    private void HideEdge()
    {
        try
        {
            StopFlash();
            EdgeLine.Opacity = 0;
        }
        catch { }
    }

    /// <summary>亮一下再淡出：告诉用户"这里有一张贴图"，之后不再打扰。
    /// 上游用 XAML Storyboard（1.4 秒：亮 0.7 秒 → 淡出 0.7 秒），Avalonia 移植用定时器驱动。</summary>
    private void FlashEdge()
    {
        try
        {
            StopFlash();
            EdgeLine.Opacity = 1;
            _flashStart = DateTime.UtcNow;

            _flashTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            _flashTimer.Tick += (_, _) =>
            {
                try
                {
                    var t = (DateTime.UtcNow - _flashStart).TotalMilliseconds;
                    if (t >= 1400)
                    {
                        EdgeLine.Opacity = 0;
                        StopFlash();
                        return;
                    }
                    // 前 0.7 秒保持全亮，之后线性淡出（与上游关键帧一致）
                    EdgeLine.Opacity = t <= 700 ? 1.0 : Math.Max(0, 1.0 - (t - 700) / 700.0);
                }
                catch { StopFlash(); }
            };
            _flashTimer.Start();
        }
        catch { }
    }

    private void StopFlash()
    {
        try { _flashTimer?.Stop(); } catch { }
    }

    private void CloseSticker()
    {
        ScreenCapture.Log("贴图关闭｜结果=窗口已销毁");
        try { Close(); } catch { }
    }

    /// <summary>去掉系统给无边框窗画的那 1px 边框（DWMWA_BORDER_COLOR = 34 / DWMWA_COLOR_NONE = 0xFFFFFFFE）。
    /// 不去的话，浅色底上那一圈就是肉眼看到的"黑边"。Win10 1809 之前 / Win7 不认识这个属性，调用失败即可忽略。</summary>
    internal static void KillSystemBorder(IntPtr hwnd)
    {
        try
        {
            var none = unchecked((int)0xFFFFFFFE);
            NativeMethods.DwmSetWindowAttribute(hwnd, 34, ref none, sizeof(int));
        }
        catch { }
    }
}
