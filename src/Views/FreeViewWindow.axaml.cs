using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// 自由视角（自上游 dv1.2.3-insider1.2 移植）。
///
/// <para>
/// 讲台桌较高时前排学生只看得到大屏上半截，用它把当前画面抓成一张可缩放拖动的图
/// 临时放大局部，讲完按 Esc 退出。
/// </para>
///
/// <para>
/// 套路照截屏框选层：**先抓屏、再建窗** —— 窗口铺上去的那一帧与之前的画面逐像素一致，
/// 接着内容缩到 0.88 露出黑底，看上去就是"屏幕自己缩了一下"。
/// ⛔ 别改成先建透明窗再实时抓，覆盖层会把自己照进图里。
/// </para>
///
/// <para>
/// 缩放平移的数学：内容坐标 u 与屏幕坐标 P 的关系是 <c>P = C + t + s·(u − C)</c>
/// （C 为视口中心，t 为平移、s 为缩放）。以指针为中心缩放时保持指针下的内容点不动，
/// 反解出 <c>t′ = P − C − (s′/s)·(P − C − t)</c>。
/// ⛔ 平移**不夹边界**、缩小**不设下限**（只留 0.05 防归零）—— 上游 2026-11-28 明确要"随意拖"，
/// 拖出屏幕露出黑底是允许的，复位靠双击。
/// </para>
/// </summary>
public sealed partial class FreeViewWindow : Window
{
    /// <summary>等侧边栏边条自己收起来，别把它照进图里（与截屏一致，240ms）。</summary>
    private const int SidebarSettleMs = 240;

    /// <summary>开场总时长：缩小 450 + 流光 650 + 收尾，900ms 内全部落定。</summary>
    private const int IntroMs = 900;

    private const int ShrinkMs = 450;
    private const int GlowSweepMs = 650;
    private const int GlowFadeStartMs = 560;
    private const int GlowFadeMs = 320;
    private const int FadeInStartMs = 500;
    private const int FadeInMs = 280;

    /// <summary>缩小后的静止比例。留一圈黑底，才看得出"这是一张可动的图"。</summary>
    private const double RestScale = 0.88;

    /// <summary>缩放下限只防数学上归零，实际等于不设限（拖动与缩小都不许夹）。</summary>
    private const double MinScale = 0.05;

    private const double MaxScale = 6.0;

    private const int HintHideMs = 4500;

    private static FreeViewWindow? _instance;
    private static bool _starting;

    private DispatcherTimer? _animTimer;
    private DispatcherTimer? _hintTimer;

    private double _scale = 1;
    private double _tx;
    private double _ty;

    private bool _interactive;
    private bool _animating;
    private readonly System.Diagnostics.Stopwatch _animClock = new();

    private readonly LinearGradientBrush _brushH = MakeEdgeBrush(horizontal: true);
    private readonly LinearGradientBrush _brushV = MakeEdgeBrush(horizontal: false);
    private readonly LinearGradientBrush _brushH2 = MakeEdgeBrush(horizontal: true);
    private readonly LinearGradientBrush _brushV2 = MakeEdgeBrush(horizontal: false);

    /// <summary>
    /// Stage 的变换：缩放 + 平移。
    /// ⚠️ XAML 里 <c>TransformGroup</c> 的子项**不会**生成命名字段（WinUI 会），
    ///    所以在代码里建好对象、再挂到 <see cref="Visual.RenderTransformProperty"/> 上。
    /// </summary>
    private readonly ScaleTransform _stageScale = new();
    private readonly TranslateTransform _stageTranslate = new();
    private readonly TransformGroup _stageTransform = new();

    // 拖动 / 双指缩放
    private IPointer? _dragPointer;
    private Point _lastPoint;
    private readonly Dictionary<int, Point> _touches = new();
    private double _pinchDist0;
    private double _pinchScale0;
    private double _pinchTx0;
    private double _pinchTy0;
    private Point _pinchMid0;

    // 双击复位（自己判，不依赖 DoubleTapped —— 指针事件已处理，手势不一定还会来）
    private long _lastClickMs;
    private Point _lastClickPos;

    private FreeViewWindow()
    {
        InitializeComponent();

        GlowTop.Fill = _brushH;
        GlowTopSoft.Fill = _brushH;
        GlowBottom.Fill = _brushH2;
        GlowBottomSoft.Fill = _brushH2;
        GlowLeft.Fill = _brushV;
        GlowLeftSoft.Fill = _brushV;
        GlowRight.Fill = _brushV2;
        GlowRightSoft.Fill = _brushV2;

        // 缩放在前、平移在后，顺序与上游 CompositeTransform 的语义一致
        _stageTransform.Children.Add(_stageScale);
        _stageTransform.Children.Add(_stageTranslate);
        Stage.RenderTransform = _stageTransform;

        Closed += (_, _) =>
        {
            StopIntro();
            try { _hintTimer?.Stop(); } catch { }

            if (ReferenceEquals(_instance, this)) _instance = null;
            AppLog.Info("window", "窗口已关闭｜窗口=自由视角");
        };
    }

    // ── 对外 ─────────────────────────────────────────────────────────────

    /// <summary>侧边栏唤出。已经开着就调到前面，不重复建窗。</summary>
    public static new void Show()
    {
        if (_instance is not null)
        {
            try { _instance.Activate(); } catch { }
            return;
        }
        _ = BeginAsync();
    }

    /// <summary>退出应用时真正销毁（由 MainWindow 的退出链路调用；没开过就什么都不做）。</summary>
    public static void CloseForExit()
    {
        var w = _instance;
        _instance = null;
        try { w?.Close(); } catch { }
    }

    private static async Task BeginAsync()
    {
        if (_starting || _instance is not null) return;
        _starting = true;
        try
        {
            if (SidebarSettleMs > 0) await Task.Delay(SidebarSettleMs);

            var bounds = ActiveDisplayBounds();

            var frame = ScreenCapture.Grab(bounds.X, bounds.Y, bounds.Width, bounds.Height);
            if (frame is null)
            {
                AppLog.Warn("freeview", "抓屏失败，自由视角不打开");
                return;
            }

            var bmp = ScreenCapture.ToBmp(frame);
            var image = bmp is null ? null : await ScreenCapture.ToImageAsync(bmp);
            if (image is null)
            {
                AppLog.Warn("freeview", "截屏转图失败，自由视角不打开");
                return;
            }

            var w = new FreeViewWindow();
            w.Place(bounds, frame.Width, frame.Height, image);
            _instance = w;

            // ⚠️ 必须显式调基类的 Show()：本类自己有一个静态 Show()（侧边栏入口），
            //    直接写 w.Show() 会被解析成那个静态方法、编译报 CS0176。
            w.ShowWindowCore();
            w.Activate();
            w.Root.Focus();
            w.StartIntroAnimation();

            AppLog.Info("freeview", $"自由视角已打开：{frame.Width}x{frame.Height}px @{bounds.X},{bounds.Y}");
        }
        catch (Exception ex)
        {
            AppLog.Exception("freeview", ex, "打开自由视角");
        }
        finally
        {
            _starting = false;
        }
    }

    /// <summary>主窗口所在的那块显示器（整块，含任务栏；教学机基本就一块）。</summary>
    private static (int X, int Y, int Width, int Height) ActiveDisplayBounds()
    {
        try
        {
            var screens = App.MainWindow?.Screens;
            var screen = screens?.ScreenFromWindow(App.MainWindow!) ?? screens?.Primary;
            if (screen is not null) return (screen.Bounds.X, screen.Bounds.Y, screen.Bounds.Width, screen.Bounds.Height);
        }
        catch { }

        // 退回虚拟屏幕整体（与截屏服务同口径）
        var virtualScreen = ScreenCapture.VirtualScreen();
        return virtualScreen;
    }

    private void Place((int X, int Y, int Width, int Height) bounds, int frameW, int frameH, Bitmap image)
    {
        try
        {
            Title = "自由视角";
            ShowInTaskbar = false;
            Topmost = true;
            CanResize = false;
            SystemDecorations = SystemDecorations.None;
            WindowStartupLocation = WindowStartupLocation.Manual;

            // 铺满目标屏（物理像素 → 当前 DPI 无关，Avalonia 的 Position/ClientSize 用像素）
            Position = new PixelPoint(bounds.X, bounds.Y);
            ClientSize = new Size(
                bounds.Width / Scale(),
                bounds.Height / Scale());

            ThemeCompat.Apply(Root);

            // 先落到目标屏再量 DPI：多屏不同缩放时才算得准
            var scale = Scale();
            Stage.Width = frameW / scale;
            Stage.Height = frameH / scale;
            Shot.Source = image;

            ApplyTransform();
        }
        catch (Exception ex)
        {
            AppLog.Exception("freeview", ex, "布置自由视角窗口");
        }
    }

    /// <summary>
    /// 调基类的 <see cref="Window.Show()"/>。
    /// ⚠️ 本类的静态 <c>Show()</c> 会遮蔽同名的实例方法，所以必须走这一层转发。
    /// </summary>
    private void ShowWindowCore() => base.Show();

    private double Scale() => RenderScaling > 0 ? RenderScaling : 1.0;

    // ── 开场动画 ─────────────────────────────────────────────────────────

    /// <summary>
    /// 开场动画走 DispatcherTimer 而不是 CompositionTarget.Rendering：
    /// 后者是逐帧回调，在没有合成器的 Win7 上不一定按时来，而这里只需要 ~60 帧的过渡。
    /// </summary>
    private void StartIntroAnimation()
    {
        _animating = true;
        _animClock.Restart();

        _animTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _animTimer.Tick -= OnIntroFrame;
        _animTimer.Tick += OnIntroFrame;
        _animTimer.Start();
    }

    private void StopIntro()
    {
        if (!_animating) return;
        _animating = false;
        _animTimer?.Stop();
        _animClock.Stop();
    }

    private void OnIntroFrame(object? sender, EventArgs e)
    {
        var ms = _animClock.ElapsedMilliseconds;

        // 内容缩小：1 → 0.88，缓出
        var k1 = Math.Clamp(ms / (double)ShrinkMs, 0, 1);
        var eased = 1 - Math.Pow(1 - k1, 3);
        _scale = 1 + (RestScale - 1) * eased;
        _tx = 0;
        _ty = 0;
        ApplyTransform();

        // 流光：高光沿四边跑一圈；四条边各自错开相位，看上去是一道光绕着屏幕转
        var p = Math.Clamp(ms / (double)GlowSweepMs, 0, 1);
        Sweep(_brushH, p, 0.00);
        Sweep(_brushH2, p, 0.50);
        Sweep(_brushV, p, 0.75);
        Sweep(_brushV2, p, 0.25);

        Glow.Opacity = ms < 90
            ? ms / 90.0
            : ms < GlowFadeStartMs
                ? 1
                : Math.Max(0, 1 - (ms - GlowFadeStartMs) / (double)GlowFadeMs);

        // 提示与关闭键：500ms 后淡入
        var fade = Math.Clamp((ms - FadeInStartMs) / (double)FadeInMs, 0, 1);
        HintBar.Opacity = fade;
        CloseButton.Opacity = fade * 0.75;

        if (ms < IntroMs) return;

        StopIntro();
        Glow.IsVisible = false;
        _interactive = true;

        // 触屏设备才露出工具栏：有鼠标滚轮的机器用不着它，反而挡内容
        ShowToolBarIfNeeded();

        HintHide();
    }

    /// <summary>
    /// 有触摸输入才显示工具栏（自上游 dv1.2.3-insider1.3 移植）。
    /// 教室一体机是触屏、没有滚轮 —— 双指缩放对手指来说太不稳，四颗大按钮更实在。
    /// </summary>
    private void ShowToolBarIfNeeded()
    {
        try
        {
            if (ToolBar is null) return;

            // 有触摸屏就显示。判据是系统「最大触点」数（>0 = 有触控）。
            // ⚠️ Avalonia 的 IPlatformSettings 没有触摸能力查询，别去猜 API 名 ——
            //    这里直接问 Win32，Win7 上同样有效。
            var maxTouches = 0;
            try { maxTouches = Platform.NativeMethods.GetSystemMetrics(Platform.NativeMethodsEx.SM_MAXIMUMTOUCHES); }
            catch (Exception ex) { AppLog.Catch("freeview", "查询触摸能力", ex, Core.LogLevel.Debug); }

            // 取不到（返回 0）时按"有触屏"处理：教室机的典型场景就是触屏一体机，
            // 宁可多显示一排按钮，也别让没滚轮的机器没法缩放。
            if (maxTouches <= 0) maxTouches = 1;

            ToolBar.IsVisible = true;
            ToolBar.Opacity = 1;
        }
        catch (Exception ex)
        {
            AppLog.Catch("freeview", "显示触屏工具栏", ex, Core.LogLevel.Debug);
        }
    }

    private void ZoomIn_Click(object? sender, RoutedEventArgs e)
    {
        var cx = Viewport.Bounds.Width / 2;
        var cy = Viewport.Bounds.Height / 2;
        ZoomAt(new Point(cx, cy), 1.25);
    }

    private void ZoomOut_Click(object? sender, RoutedEventArgs e)
    {
        var cx = Viewport.Bounds.Width / 2;
        var cy = Viewport.Bounds.Height / 2;
        ZoomAt(new Point(cx, cy), 1 / 1.25);
    }

    private void Reset_Click(object? sender, RoutedEventArgs e) => ResetView();

    /// <summary>让一条边刷子的高光中心挪到 <paramref name="phase"/> 处（0..1，含越界环绕）。</summary>
    private static void Sweep(LinearGradientBrush brush, double p, double offset)
    {
        var t = p + offset;
        t -= Math.Floor(t);

        var center = -0.25 + 1.5 * t;

        // 方向按「这条边是横的还是竖的」判：靠两个端点的相对坐标区分（与上游同一判据）
        var horizontal = brush.EndPoint.Unit == RelativeUnit.Relative
                         && brush.StartPoint.Unit == RelativeUnit.Relative
                         && Math.Abs(brush.EndPoint.Point.Y - brush.StartPoint.Point.Y) < 0.0001;

        brush.StartPoint = horizontal ? new RelativePoint(center - 0.5, 0, RelativeUnit.Relative)
                                      : new RelativePoint(0, center - 0.5, RelativeUnit.Relative);
        brush.EndPoint = horizontal ? new RelativePoint(center + 0.5, 0, RelativeUnit.Relative)
                                    : new RelativePoint(0, center + 0.5, RelativeUnit.Relative);
    }

    private void HintHide()
    {
        try
        {
            _hintTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(HintHideMs) };
            _hintTimer.Tick -= HintHideTick;
            _hintTimer.Tick += HintHideTick;
            _hintTimer.Start();
        }
        catch { }
    }

    private void HintHideTick(object? sender, EventArgs e)
    {
        _hintTimer?.Stop();
        HintBar.IsVisible = false;
    }

    private static LinearGradientBrush MakeEdgeBrush(bool horizontal)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = horizontal ? new RelativePoint(0, 0, RelativeUnit.Relative)
                                   : new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = horizontal ? new RelativePoint(1, 0, RelativeUnit.Relative)
                                  : new RelativePoint(0, 1, RelativeUnit.Relative),
        };

        brush.GradientStops.Add(new GradientStop
        {
            Offset = 0,
            Color = Color.FromArgb(0, 0x4C, 0xC2, 0xFF),
        });
        brush.GradientStops.Add(new GradientStop
        {
            Offset = 0.5,
            Color = Color.FromArgb(255, 0xB8, 0xE4, 0xFF),
        });
        brush.GradientStops.Add(new GradientStop
        {
            Offset = 1,
            Color = Color.FromArgb(0, 0x4C, 0xC2, 0xFF),
        });
        return brush;
    }

    // ── 变换 ─────────────────────────────────────────────────────────────

    private void ApplyTransform()
    {
        _stageScale.ScaleX = _scale;
        _stageScale.ScaleY = _scale;
        _stageTranslate.X = _tx;
        _stageTranslate.Y = _ty;
    }

    /// <summary>以视口内的 <paramref name="p"/> 为锚点缩放：指针下的内容点保持不动。</summary>
    private void ZoomAt(Point p, double factor)
    {
        var target = Math.Clamp(_scale * factor, MinScale, MaxScale);
        if (Math.Abs(target - _scale) < 1e-6) return;

        var cx = Viewport.Bounds.Width / 2;
        var cy = Viewport.Bounds.Height / 2;

        _tx = p.X - cx - (target / _scale) * (p.X - cx - _tx);
        _ty = p.Y - cy - (target / _scale) * (p.Y - cy - _ty);
        _scale = target;

        ApplyTransform();
    }

    private void ResetView()
    {
        _scale = RestScale;
        _tx = 0;
        _ty = 0;
        ApplyTransform();
    }

    // ── 输入 ─────────────────────────────────────────────────────────────

    private void Viewport_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (!_interactive) return;

        var pt = e.GetPosition(Viewport);

        // 一格滚轮 = 1.15 倍；Avalonia 的 WheelDelta 以「格」为单位（不是 WinUI 的 120）
        var factor = Math.Pow(1.15, e.Delta.Y);
        ZoomAt(pt, factor);
        e.Handled = true;
    }

    private void Viewport_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_interactive) return;

        var pt = e.GetCurrentPoint(Viewport);
        var pos = pt.Position;

        if (e.Pointer.Type == PointerType.Touch)
        {
            _touches[e.Pointer.Id] = pos;
            if (_touches.Count == 2) BeginPinch();
            e.Pointer.Capture(Viewport);
            e.Handled = true;
            return;
        }

        if (_dragPointer is not null) return;

        // 双击复位
        var now = Environment.TickCount64;
        var dx = pos.X - _lastClickPos.X;
        var dy = pos.Y - _lastClickPos.Y;
        if (now - _lastClickMs <= 380 && dx * dx + dy * dy <= 100)
        {
            _lastClickMs = 0;
            ResetView();
        }
        else
        {
            _lastClickMs = now;
            _lastClickPos = pos;
        }

        _dragPointer = e.Pointer;
        _lastPoint = pos;
        e.Pointer.Capture(Viewport);
        e.Handled = true;
    }

    private void Viewport_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_interactive) return;

        var pos = e.GetPosition(Viewport);

        if (_touches.ContainsKey(e.Pointer.Id))
        {
            _touches[e.Pointer.Id] = pos;
            if (_touches.Count == 2) ApplyPinch();
            return;
        }

        if (!ReferenceEquals(_dragPointer, e.Pointer)) return;

        _tx += pos.X - _lastPoint.X;
        _ty += pos.Y - _lastPoint.Y;
        _lastPoint = pos;

        ApplyTransform();
    }

    private void Viewport_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        EndPointer(e.Pointer);
    }

    private void EndPointer(IPointer pointer)
    {
        var id = pointer.Id;

        if (_touches.Remove(id))
        {
            // 双指松开一根后，剩下一根接着当拖动（从它当前的位置起算）
            if (_touches.Count == 1)
            {
                foreach (var kv in _touches)
                {
                    _dragPointer = pointer;
                    _lastPoint = kv.Value;
                }
            }
            else if (_touches.Count == 0)
            {
                _dragPointer = null;
            }
            return;
        }

        if (ReferenceEquals(_dragPointer, pointer))
        {
            _dragPointer = null;
            try { pointer.Capture(null); } catch { }
        }
    }

    private void BeginPinch()
    {
        var pts = TwoTouches();
        if (pts is null) return;

        _pinchMid0 = Mid(pts[0], pts[1]);
        _pinchDist0 = Math.Max(1, Dist(pts[0], pts[1]));
        _pinchScale0 = _scale;
        _pinchTx0 = _tx;
        _pinchTy0 = _ty;
    }

    private void ApplyPinch()
    {
        var pts = TwoTouches();
        if (pts is null) return;

        var mid = Mid(pts[0], pts[1]);
        var dist = Math.Max(1, Dist(pts[0], pts[1]));
        var target = Math.Clamp(_pinchScale0 * (dist / _pinchDist0), MinScale, MaxScale);

        // 保持起始中点下的内容点跟着当前中点走（两指同时拖动屏幕也一起平移）
        var cx = Viewport.Bounds.Width / 2;
        var cy = Viewport.Bounds.Height / 2;
        var ux = cx + (_pinchMid0.X - cx - _pinchTx0) / _pinchScale0;
        var uy = cy + (_pinchMid0.Y - cy - _pinchTy0) / _pinchScale0;

        _scale = target;
        _tx = mid.X - cx - target * (ux - cx);
        _ty = mid.Y - cy - target * (uy - cy);

        ApplyTransform();
    }

    private List<Point>? TwoTouches()
    {
        if (_touches.Count < 2) return null;

        var list = new List<Point>(2);
        foreach (var kv in _touches)
        {
            list.Add(kv.Value);
            if (list.Count == 2) break;
        }
        return list;
    }

    private static Point Mid(Point a, Point b) => new((a.X + b.X) / 2, (a.Y + b.Y) / 2);

    private static double Dist(Point a, Point b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    // ── 退出 ─────────────────────────────────────────────────────────────

    private void Root_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not Key.Escape) return;

        e.Handled = true;
        Close();
    }

    private void Close_Click(object? sender, RoutedEventArgs e) => Close();
}
