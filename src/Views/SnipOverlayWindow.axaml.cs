using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Controls.Shapes;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// 截屏的**框选层**（上游 2026-12-06 重做，Avalonia 移植）。
///
/// <para>
/// 套路没变，还是「先冻屏再在图上裁」，理由见本地上一版：
/// ① 打开时先把整屏抓成 ScreenFrame 冻住当背景，用户看到的是暂停的画面；
/// ② 框选只是在这张已经抓好的图上裁，不用 live BitBlt，绕开"覆盖层会不会把自己照进去"那堆坑；
/// ③ 不用把窗口做成真透明，因为背景本来就是那张图。
/// </para>
///
/// <para>
/// 这一版（上游 insider1.5）解决三件事：
/// <b>默认矩形</b>（打开就能拖，不用先点一次）、<b>选区可再调整</b>（八把手 / 拖动 / 方向键）、
/// <b>放大镜</b>（8 倍逐像素 + 坐标 + 取色）；外加**长截屏**方式
/// （框一块区域 → ScrollCaptureBar 接手 → 用户自己滚）。
/// </para>
///
/// <para>
/// ⚠️ 全程**必须异步**：曾经在 UI 线程上 `.GetAwaiter().GetResult()` 同步等建图 → 死锁、整个程序卡死。
/// </para>
///
/// <para>
/// ⚠️ 移植说明（WinUI → Avalonia）：
///   · 跨屏铺虚拟桌面：先设 Position 再 Show，显示后按实测缩放再精铺一次（沿用本地既有写法）；
///   · 上游 Root.RightTapped → PointerReleased 里判右键（Avalonia 没有便捷事件，本地既有）；
///   · InputKeyboardSource.GetKeyStateForCurrentThread → e.KeyModifiers + KeyModifiers 里现成
///     的修饰位（Avalonia 的 KeyEventArgs 自带，无需查键盘状态）；
///   · WriteableBitmap.PixelBuffer.AsStream() → Lock() 直接写帧缓冲（照 QrCodeImage）；
///   · UIElement.ProtectedCursor → CursorGrid.SetCursor（公开属性包装，形态与上游一致）；
///   · InputSystemCursor.Cross → new Cursor(StandardCursorType.Cross)。
/// </para>
/// </summary>
public sealed partial class SnipOverlayWindow : Window
{
    private enum SnipMode
    {
        None,
        Rect,
        Window,
        Full,
        Scroll,          // 长截屏：框一块区域，用户自己滚（上游 2026-12-06）
    }

    /// <summary>当前这一拖是在干什么（上游 2026-12-06）：新框 / 整体移动 / 拖某个把手。</summary>
    private enum DragKind
    {
        None,
        New,
        Move,
        NW,
        N,
        NE,
        E,
        SE,
        S,
        SW,
        W,
    }

    private static readonly DragKind[] HandleKinds =
    {
        DragKind.NW, DragKind.N, DragKind.NE, DragKind.E,
        DragKind.SE, DragKind.S, DragKind.SW, DragKind.W,
    };

    // ── 放大镜参数 ───────────────────────────────────────────────
    private const int LensSrc = 15;                       // 取 15×15 个物理像素
    private const int LensZoom = 8;                        // 每个放大成 8×8
    private const int LensPx = LensSrc * LensZoom;          // 120

    private static SnipOverlayWindow? _instance;
    private static bool _starting;

    private ScreenFrame? _frame;
    private double _scale = 1.0;                 // DIP → 物理像素

    private SnipMode _mode = SnipMode.Rect;

    /// <summary>当前选区（DIP）。null = 还没框 / 已清空。</summary>
    private Rect? _sel;

    private DragKind _drag = DragKind.None;
    private Point _pressDip;
    private Rect _selAtPress;

    /// <summary>「窗口」方式下，光标底下那个窗口的框（DIP，相对本窗口）。</summary>
    private Rect? _hoverDip;

    private readonly Rectangle[] _handles = new Rectangle[8];
    private WriteableBitmap? _lensBmp;
    private byte[] _lensBuf = Array.Empty<byte>();
    private int _lensFx = int.MinValue;
    private int _lensFy = int.MinValue;

    private static readonly SolidColorBrush ActiveFill = new(Color.FromArgb(40, 0x4C, 0xC2, 0xFF));
    private static readonly SolidColorBrush ActiveStroke = new(Color.FromArgb(255, 0x4C, 0xC2, 0xFF));
    private static readonly SolidColorBrush HandleFill = new(Color.FromArgb(255, 0xFF, 0xFF, 0xFF));

    private SnipOverlayWindow()
    {
        InitializeComponent();

        Title = "截屏";

        StickerWindow.KillSystemBorder(Backdrop.TryGetHwnd(this));   // 无边框窗那一圈系统边也去掉（跟贴图一致）
        ThemeCompat.Apply(Root);                          // 深浅色跟「设置」走（不只是跟系统走）

        BuildHandles();

        Root.PointerPressed += Root_PointerPressed;
        Root.PointerMoved += Root_PointerMoved;
        Root.PointerReleased += Root_PointerReleased;
        Root.PointerCaptureLost += (_, _) => _drag = DragKind.None;
        Root.KeyDown += Root_KeyDown;
        // ⚠️ 上游 Root.RightTapped（Avalonia 没有便捷事件）→ PointerReleased 里判右键，语义一样
        Root.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton == MouseButton.Right) Cancel();
        };
        Root.Loaded += (_, _) =>
        {
            EnsureLens();
            Redraw();
        };

        // 工具栏与收尾按钮上的按下别当成"开始框选"
        Toolbar.PointerPressed += (_, e) => e.Handled = true;
        ActionBar.PointerPressed += (_, e) => e.Handled = true;

        ApplyMode(SnipMode.Rect);                       // 上游 2026-12-06：默认矩形，打开就能拖

        Closed += (_, _) =>
        {
            if (ReferenceEquals(_instance, this)) _instance = null;
        };
    }

    /// <summary>
    /// 打开框选层。<paramref name="delayMs"/> 给边条收起留点时间 —— 别把边条一起照进图里。
    /// </summary>
    public static void Begin(int delayMs = 0) => _ = BeginAsync(delayMs);

    private static async Task BeginAsync(int delayMs)
    {
        try
        {
            if (_instance is not null || _starting)
            {
                Log("已经开着（或在开）框选层了，忽略这次");
                return;
            }

            _starting = true;

            if (delayMs > 0) await Task.Delay(delayMs);      // 等边条收起来

            var (vx, vy, vw, vh) = ScreenCapture.VirtualScreen();
            var frame = ScreenCapture.Grab(vx, vy, vw, vh);
            if (frame is null)
            {
                Log("抓全屏失败，截屏中止");
                return;
            }

            var w = new SnipOverlayWindow();
            w._frame = frame;

            // 覆盖整个虚拟桌面：先落位再显示，显示后按实测缩放再精铺一次（本地既有写法）
            w.Position = new PixelPoint(vx, vy);
            w.Show();
            w._scale = w.DpiScale();
            w.MoveResizeWin(vx, vy, vw, vh);
            _instance = w;

            // 冻屏背景：整屏图铺满窗口（**await**，不能同步等）
            var bmp = ScreenCapture.ToBmp(frame);
            if (bmp is not null)
            {
                var img = await ScreenCapture.ToImageAsync(bmp);
                if (img is not null) w.Frozen.Source = img;
            }

            w.Reset();
            try { w.KeyCatcher.Focus(); } catch { }

            Log($"框选层已开: 虚拟屏={vx},{vy} {vw}x{vh} 缩放={w._scale:0.##}");
        }
        catch (Exception ex)
        {
            Log("框选层打开失败: " + ex);
        }
        finally
        {
            _starting = false;
        }
    }

    // ── 顶部工具栏：切方式 ───────────────────────────────────

    private void Mode_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string tag) return;

        switch (tag)
        {
            case "rect":
                ApplyMode(SnipMode.Rect);
                break;

            case "window":
                ApplyMode(SnipMode.Window);
                break;

            case "full":
                ApplyMode(SnipMode.Full);
                CommitFullscreen();                        // 全屏不用框，直接拍
                break;

            case "scroll":
                ApplyMode(SnipMode.Scroll);
                break;
        }
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Cancel();

    private void ApplyMode(SnipMode mode)
    {
        _mode = mode;
        _drag = DragKind.None;
        _hoverDip = null;
        _sel = null;

        HintText.Text = mode switch
        {
            SnipMode.Rect => "拖动框选 · 松手后仍可拖把手调整 · 方向键微调 · 回车完成 · Esc 取消",
            SnipMode.Window => "将鼠标移至目标窗口后单击 · Esc 取消",
            SnipMode.Full => "正在截取全屏",
            SnipMode.Scroll => "拖动框选要长截的区域 · 松手后可调整 · 回车或「开始」后，自己用滚轮滚，随时点完成",
            _ => "选择截取方式：矩形 / 窗口 / 全屏 / 长截屏 · Esc 取消",
        };

        // 矩形方式给个十字光标，框起来才有"对准了"的手感（上游 2026-12-06）。
        // ⚠️ Avalonia 的 Cursor 是公开属性，不设自绘指针；Windows 下 StandardCursorType.Cross 直接可用。
        try
        {
            Root.SetCursor(mode is SnipMode.Rect or SnipMode.Scroll
                ? new Cursor(StandardCursorType.Cross)
                : null);
        }
        catch { }

        Highlight(ModeRect, mode == SnipMode.Rect);
        Highlight(ModeWindow, mode == SnipMode.Window);
        Highlight(ModeFull, mode == SnipMode.Full);
        Highlight(ModeScroll, mode == SnipMode.Scroll);

        // 长截屏模式下这颗按钮是「开始」，点了才进入滚动截取
        try { DoneText.Text = mode == SnipMode.Scroll ? "开始" : "完成"; } catch { }

        Redraw();
    }

    private static void Highlight(Button b, bool on)
    {
        try
        {
            if (on)
            {
                b.Background = ActiveFill;
                b.BorderBrush = ActiveStroke;
                b.BorderThickness = new Thickness(1);
            }
            else
            {
                b.Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
                b.BorderBrush = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
                b.BorderThickness = new Thickness(1);
            }
        }
        catch { }
    }

    // ── 指针 ─────────────────────────────────────────────────

    private void Root_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_frame is null) return;
        var pt = e.GetPosition(Root);

        switch (_mode)
        {
            case SnipMode.Rect:
            case SnipMode.Scroll:
                BeginDrag(pt, e);
                break;

            case SnipMode.Window:
                UpdateHover(pt);
                CommitHover();
                break;

            default:
                break;
        }
    }

    /// <summary>
    /// 按下时决定这一拖是"新框 / 移动 / 拖把手"（上游 2026-12-06）。
    /// ⚠️ 把手判定**不用元素命中测试**：视觉上只有 10px，手指按不准；
    ///    这里按到中心点的距离算，触屏放到 26 DIP。
    /// </summary>
    private void BeginDrag(Point pt, PointerPressedEventArgs e)
    {
        var touch = e.Pointer.Type == PointerType.Touch;
        var slop = touch ? 26.0 : 13.0;

        if (_sel is Rect s)
        {
            var handle = HitHandle(s, pt, slop);
            if (handle != DragKind.None)
            {
                _drag = handle;
                _pressDip = pt;
                _selAtPress = s;
            }
            else if (pt.X >= s.X && pt.X <= s.X + s.Width && pt.Y >= s.Y && pt.Y <= s.Y + s.Height)
            {
                _drag = DragKind.Move;
                _pressDip = pt;
                _selAtPress = s;
            }
            else
            {
                _sel = null;
                _drag = DragKind.New;
                _pressDip = pt;
                Redraw();
            }
        }
        else
        {
            _drag = DragKind.New;
            _pressDip = pt;
        }

        try { e.Pointer.Capture(Root); } catch { }
        HideLens();
    }

    private void Root_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_frame is null) return;
        var pt = e.GetPosition(Root);

        if (_mode == SnipMode.Window)
        {
            UpdateHover(pt);
            return;
        }

        if (_mode is not (SnipMode.Rect or SnipMode.Scroll)) return;

        if (_drag != DragKind.None)
        {
            _sel = _drag switch
            {
                DragKind.New => NewRectAt(pt),
                DragKind.Move or DragKind.NW or DragKind.N or DragKind.NE
                    or DragKind.E or DragKind.SE or DragKind.S or DragKind.SW or DragKind.W => ResizeByHandle(pt),
                _ => _sel,
            };
            Redraw();
            return;
        }

        UpdateLens(pt);
    }

    private void Root_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_mode is not (SnipMode.Rect or SnipMode.Scroll)) return;

        // 右键轻点 = 取消（上游 RightTapped 的等价判定，本地既有写法）
        if (e.InitialPressMouseButton == MouseButton.Right) return;

        if (_drag == DragKind.None) return;

        var wasNew = _drag == DragKind.New;
        _drag = DragKind.None;
        try { e.Pointer.Capture(null); } catch { }

        if (_sel is Rect s && (s.Width < 4 || s.Height < 4))
        {
            _sel = wasNew ? null : s;
            if (wasNew) Log($"框选太小，忽略这次拖拽（{s.Width:0.#}×{s.Height:0.#}）");
        }

        Redraw();
    }

    private void Root_KeyDown(object? sender, KeyEventArgs e)
    {
        var sel = _sel;
        var step = (e.KeyModifiers & KeyModifiers.Control) != 0 ? 10.0 : 1.0;

        // 方向键：默认整块移动，按住 Shift 改尺寸（跟 Flameshot 一样）。
        var dx = 0.0;
        var dy = 0.0;
        switch (e.Key)
        {
            case Key.Left: dx = -step; break;
            case Key.Right: dx = step; break;
            case Key.Up: dy = -step; break;
            case Key.Down: dy = step; break;
        }

        if (dx != 0 || dy != 0)
        {
            e.Handled = true;
            if (sel is Rect s)
            {
                _sel = (e.KeyModifiers & KeyModifiers.Shift) != 0
                    ? ClampRect(new Rect(s.X, s.Y, Math.Max(1, s.Width + dx), Math.Max(1, s.Height + dy)))
                    : ClampRect(new Rect(s.X + dx, s.Y + dy, s.Width, s.Height));
                Redraw();
            }
            return;
        }

        switch (e.Key)
        {
            case Key.Escape:
                e.Handled = true;
                Cancel();
                break;

            case Key.Enter:
            case Key.Space:
                e.Handled = true;
                if (sel is Rect r && r.Width >= 4 && r.Height >= 4) CommitRect(r);
                break;
        }
    }

    // ── 选区几何 ─────────────────────────────────────────────

    /// <summary>新框：从按下点拖到当前点（Shift 正方形 / Alt 以起点为中心）。
    /// ⚠️ Avalonia 的 KeyEventArgs 只在 KeyDown 里有修饰键，Pointer 事件拿不到 ——
    ///    这里读键盘实际状态（user32 GetAsyncKeyState，Win7 可用）。</summary>
    private Rect? NewRectAt(Point pt)
    {
        var dx = pt.X - _pressDip.X;
        var dy = pt.Y - _pressDip.Y;

        if (KeyReallyDown(VkShift))
        {
            var side = Math.Max(Math.Abs(dx), Math.Abs(dy));
            dx = dx < 0 ? -side : side;
            dy = dy < 0 ? -side : side;
        }

        if (KeyReallyDown(VkMenu))
        {
            var x0 = _pressDip.X - Math.Abs(dx);
            var y0 = _pressDip.Y - Math.Abs(dy);
            return ClampRect(new Rect(x0, y0, Math.Abs(dx) * 2, Math.Abs(dy) * 2));
        }

        return ClampRect(new Rect(
            Math.Min(_pressDip.X, _pressDip.X + dx),
            Math.Min(_pressDip.Y, _pressDip.Y + dy),
            Math.Abs(dx),
            Math.Abs(dy)));
    }

    /// <summary>拖动已有选区：整体挪位或拖某个把手改尺寸。
    /// ⚠️ 名字不能叫 Resized —— 与 WindowBase.Resized 事件撞名（编译警告 CS0108）。</summary>
    private Rect ResizeByHandle(Point pt)
    {
        var dx = pt.X - _pressDip.X;
        var dy = pt.Y - _pressDip.Y;
        var r = _selAtPress;

        if (_drag == DragKind.Move)
            return ClampRect(new Rect(r.X + dx, r.Y + dy, r.Width, r.Height));

        var left = r.X;
        var top = r.Y;
        var right = r.X + r.Width;
        var bottom = r.Y + r.Height;

        switch (_drag)
        {
            case DragKind.W:
            case DragKind.NW:
            case DragKind.SW:
                left += dx;
                break;
        }

        switch (_drag)
        {
            case DragKind.E:
            case DragKind.NE:
            case DragKind.SE:
                right += dx;
                break;
        }

        switch (_drag)
        {
            case DragKind.N:
            case DragKind.NW:
            case DragKind.NE:
                top += dy;
                break;
        }

        switch (_drag)
        {
            case DragKind.S:
            case DragKind.SW:
            case DragKind.SE:
                bottom += dy;
                break;
        }

        return ClampRect(new Rect(
            Math.Min(left, right),
            Math.Min(top, bottom),
            Math.Abs(right - left),
            Math.Abs(bottom - top)));
    }

    /// <summary>夹到窗口内，且至少 1 DIP（0 宽的框后面算像素会除零）。</summary>
    private Rect ClampRect(Rect r)
    {
        var w = Math.Min(Math.Max(1, r.Width), Math.Max(1, Root.Bounds.Width));
        var h = Math.Min(Math.Max(1, r.Height), Math.Max(1, Root.Bounds.Height));
        var x = Math.Clamp(r.X, 0, Math.Max(0, Root.Bounds.Width - w));
        var y = Math.Clamp(r.Y, 0, Math.Max(0, Root.Bounds.Height - h));
        return new Rect(x, y, w, h);
    }

    /// <summary>Pointer 事件里拿不到修饰键，直问键盘（GetAsyncKeyState，最低 Win2000）。</summary>
    private const int VkShift = 0x10;
    private const int VkMenu = 0x12;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private static bool KeyReallyDown(int vk)
    {
        try { return (GetAsyncKeyState(vk) & 0x8000) != 0; }
        catch { return false; }
    }

    /// <summary>「窗口」方式：找光标底下那个窗口的框（DIP）。</summary>
    private void UpdateHover(Point ptDip)
    {
        var frame = _frame;
        if (frame is null) return;

        var px = frame.X + (int)Math.Round(ptDip.X * _scale);
        var py = frame.Y + (int)Math.Round(ptDip.Y * _scale);

        var hit = ScreenCapture.WindowRectUnderPoint(px, py);
        if (hit is null)
        {
            if (_hoverDip is not null)
            {
                _hoverDip = null;
                Redraw();
            }
            return;
        }

        var r = hit.Value;
        _hoverDip = new Rect(
            (r.X - frame.X) / _scale,
            (r.Y - frame.Y) / _scale,
            r.W / _scale,
            r.H / _scale);

        Redraw();
    }

    // ── 画框 ─────────────────────────────────────────────────

    private void BuildHandles()
    {
        for (var i = 0; i < _handles.Length; i++)
        {
            var h = new Rectangle
            {
                Width = 10,
                Height = 10,
                RadiusX = 2,
                RadiusY = 2,
                Fill = HandleFill,
                Stroke = ActiveStroke,
                StrokeThickness = 1,
                IsVisible = false,
            };

            _handles[i] = h;
            HandleLayer.Children.Add(h);
        }
    }

    private void Reset()
    {
        if (Layer is null) return;
        _sel = null;
        Dim.Data = new RectangleGeometry { Rect = new Rect(0, 0, Root.Bounds.Width, Root.Bounds.Height) };
        Redraw();
    }

    /// <summary>按当前状态重画：暗化层挖洞 + 选中框 + 把手 + 尺寸标 + 收尾按钮 + 工具栏显隐。</summary>
    private void Redraw()
    {
        // 「窗口」和「长截屏」都靠悬停高亮告诉用户"点下去会截哪个窗口"
        var rect = _mode == SnipMode.Window ? _hoverDip : _sel;

        if (rect is not Rect r || r.Width <= 0 || r.Height <= 0)
        {
            Dim.Data = new RectangleGeometry { Rect = new Rect(0, 0, Root.Bounds.Width, Root.Bounds.Height) };
            SelBorder.IsVisible = false;
            SizeBadge.IsVisible = false;
            ActionBar.IsVisible = false;
            foreach (var h in _handles) h.IsVisible = false;

            // 没选区时才露工具栏，有选区就收起（别挡住要框的内容）
            Toolbar.IsVisible = true;
            return;
        }

        // 奇偶填充：外面一整块 + 里面选中块 → 中间挖出透明的"洞"
        var group = new GeometryGroup { FillRule = FillRule.EvenOdd };
        group.Children.Add(new RectangleGeometry { Rect = new Rect(0, 0, Root.Bounds.Width, Root.Bounds.Height) });
        group.Children.Add(new RectangleGeometry { Rect = r });
        Dim.Data = group;

        Canvas.SetLeft(SelBorder, r.X);
        Canvas.SetTop(SelBorder, r.Y);
        SelBorder.Width = r.Width;
        SelBorder.Height = r.Height;
        SelBorder.IsVisible = true;

        // 物理像素尺寸（老师关心的是"我截了多大一块"）
        var pxW = (int)Math.Round(r.Width * _scale);
        var pxH = (int)Math.Round(r.Height * _scale);
        SizeText.Text = $"{pxW} × {pxH}";

        SizeBadge.IsVisible = true;
        SizeBadge.Measure(Size.Infinity);
        var badgeW = SizeBadge.DesiredSize.Width;
        var badgeH = SizeBadge.DesiredSize.Height;
        var badgeLeft = Math.Clamp(r.X, 0, Math.Max(0, Root.Bounds.Width - badgeW));
        var badgeTop = r.Y - badgeH - 6;
        if (badgeTop < 0) badgeTop = Math.Min(Root.Bounds.Height - badgeH, r.Y + 6);
        Canvas.SetLeft(SizeBadge, badgeLeft);
        Canvas.SetTop(SizeBadge, badgeTop);

        // 把手：只在矩形方式、且真的有选区时显示
        var showHandles = _mode is SnipMode.Rect or SnipMode.Scroll;
        for (var i = 0; i < _handles.Length; i++)
        {
            var h = _handles[i];
            if (!showHandles)
            {
                h.IsVisible = false;
                continue;
            }

            var c = HandleCenter(r, HandleKinds[i]);
            Canvas.SetLeft(h, c.X - h.Width / 2);
            Canvas.SetTop(h, c.Y - h.Height / 2);
            h.IsVisible = true;
        }

        // 收尾按钮：贴在选区右下角外，放不下就翻到内侧
        if (_mode is SnipMode.Rect or SnipMode.Scroll)
        {
            ActionBar.IsVisible = true;
            ActionBar.Measure(Size.Infinity);
            var barW = ActionBar.DesiredSize.Width;
            var barH = ActionBar.DesiredSize.Height;

            var left = Math.Clamp(r.X + r.Width - barW, 0, Math.Max(0, Root.Bounds.Width - barW));
            var top = r.Y + r.Height + 8;
            if (top + barH > Root.Bounds.Height) top = Math.Max(0, r.Y + r.Height - barH - 8);
            Canvas.SetLeft(ActionBar, left);
            Canvas.SetTop(ActionBar, top);
        }
        else
        {
            ActionBar.IsVisible = false;
        }

        Toolbar.IsVisible = false;
    }

    private static Point HandleCenter(Rect r, DragKind kind)
    {
        var cx = r.X + r.Width / 2;
        var cy = r.Y + r.Height / 2;
        return kind switch
        {
            DragKind.NW => new Point(r.X, r.Y),
            DragKind.N => new Point(cx, r.Y),
            DragKind.NE => new Point(r.X + r.Width, r.Y),
            DragKind.E => new Point(r.X + r.Width, cy),
            DragKind.SE => new Point(r.X + r.Width, r.Y + r.Height),
            DragKind.S => new Point(cx, r.Y + r.Height),
            DragKind.SW => new Point(r.X, r.Y + r.Height),
            DragKind.W => new Point(r.X, cy),
            _ => new Point(cx, cy),
        };
    }

    private DragKind HitHandle(Rect r, Point pt, double slop)
    {
        // 四角优先：角上的判定区重叠时，用户想拉的通常是角
        foreach (var kind in new[] { DragKind.NW, DragKind.NE, DragKind.SE, DragKind.SW,
                                     DragKind.N, DragKind.E, DragKind.S, DragKind.W })
        {
            var c = HandleCenter(r, kind);
            if (Math.Abs(pt.X - c.X) <= slop && Math.Abs(pt.Y - c.Y) <= slop) return kind;
        }

        return DragKind.None;
    }

    // ── 放大镜 ───────────────────────────────────────────────

    private void EnsureLens()
    {
        if (_lensBmp is not null) return;

        try
        {
            _lensBmp = new WriteableBitmap(new PixelSize(LensPx, LensPx), new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Opaque);
            _lensBuf = new byte[LensPx * LensPx * 4];
            LensImage.Source = _lensBmp;
        }
        catch (Exception ex)
        {
            Log("放大镜初始化失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 画放大镜（上游 2026-12-06）：从冻屏帧里取光标周围 15×15 个物理像素，
    /// 每颗放大成 8×8 填进 WriteableBitmap —— 逐像素、不带插值，对齐 1px 用。
    /// 只在光标跨过一颗物理像素时重画，省得移动时不停刷。
    /// </summary>
    private void UpdateLens(Point dip)
    {
        var frame = _frame;
        if (frame is null) return;

        EnsureLens();
        if (_lensBmp is null) return;

        // 指针在工具栏/收尾按钮上时不显示，免得挡住按钮
        if (BoundsOf(Toolbar).Contains(dip) || BoundsOf(ActionBar).Contains(dip))
        {
            HideLens();
            return;
        }

        var fx = Math.Clamp((int)Math.Round(dip.X * _scale), 0, frame.Width - 1);
        var fy = Math.Clamp((int)Math.Round(dip.Y * _scale), 0, frame.Height - 1);

        if (fx != _lensFx || fy != _lensFy)
        {
            _lensFx = fx;
            _lensFy = fy;

            var stride = frame.Width * 4;
            const int half = LensSrc / 2;

            var centerB = (byte)0;
            var centerG = (byte)0;
            var centerR = (byte)0;

            for (var sy = 0; sy < LensSrc; sy++)
            {
                var py = Math.Clamp(fy + sy - half, 0, frame.Height - 1);

                for (var sx = 0; sx < LensSrc; sx++)
                {
                    var px = Math.Clamp(fx + sx - half, 0, frame.Width - 1);
                    var si = py * stride + px * 4;
                    if (si < 0 || si + 3 >= frame.Bgra.Length) continue;

                    var b = frame.Bgra[si];
                    var g = frame.Bgra[si + 1];
                    var r = frame.Bgra[si + 2];

                    if (sx == half && sy == half)
                    {
                        centerB = b;
                        centerG = g;
                        centerR = r;
                    }

                    for (var oy = 0; oy < LensZoom; oy++)
                    {
                        var row = ((sy * LensZoom + oy) * LensPx + sx * LensZoom) * 4;
                        for (var ox = 0; ox < LensZoom; ox++)
                        {
                            var di = row + ox * 4;
                            _lensBuf[di] = b;
                            _lensBuf[di + 1] = g;
                            _lensBuf[di + 2] = r;
                            _lensBuf[di + 3] = 255;
                        }
                    }
                }
            }

            // ⚠️ UIElement.Clip 在 WinUI 3 里只收 RectangleGeometry，圆裁不了；
            //    Border 的 CornerRadius 又不会裁子元素（方块四角会顶出圆外）。
            //    所以干脆把圆画进像素里：圆外的 alpha 置 0，露出来的就是圆的形状。
            //    Avalonia 的 Clip 同样只收矩形几何 —— 这条写法原样保留。
            var cx = LensPx / 2.0;
            var cy = LensPx / 2.0;
            var rr = cx - 1;
            for (var y = 0; y < LensPx; y++)
            {
                for (var x = 0; x < LensPx; x++)
                {
                    var ddx = x + 0.5 - cx;
                    var ddy = y + 0.5 - cy;
                    if (ddx * ddx + ddy * ddy > rr * rr)
                        _lensBuf[(y * LensPx + x) * 4 + 3] = 0;
                }
            }

            try
            {
                using var fb = _lensBmp.Lock();
                for (var y = 0; y < LensPx; y++)
                {
                    var src = y * LensPx * 4;
                    var dst = IntPtr.Add(fb.Address, y * fb.RowBytes);
                    System.Runtime.InteropServices.Marshal.Copy(_lensBuf, src, dst, LensPx * 4);
                }
                // Lock() 写完就是当帧内容；Avalonia 的 WriteableBitmap 无需手动 Invalidate。
            }
            catch (Exception ex)
            {
                Log("放大镜刷图失败: " + ex.Message);
                return;
            }

            LensSwatch.Fill = new SolidColorBrush(Color.FromArgb(255, centerR, centerG, centerB));
            LensHex.Text = $"#{centerR:X2}{centerG:X2}{centerB:X2}";
            LensPoint.Text = $"{frame.X + fx}, {frame.Y + fy}";
        }

        // 摆位：默认贴光标右下方（让开手指/笔尖），靠边就翻到另一侧
        const double gap = 22;
        const double readoutH = 26;

        var lx = dip.X + gap;
        var ly = dip.Y + gap;
        if (lx + Lens.Width > Root.Bounds.Width) lx = dip.X - gap - Lens.Width;
        if (ly + Lens.Height + readoutH + 4 > Root.Bounds.Height)
            ly = dip.Y - gap - Lens.Height - readoutH - 4;

        lx = Math.Clamp(lx, 0, Math.Max(0, Root.Bounds.Width - Lens.Width));
        ly = Math.Clamp(ly, 0, Math.Max(0, Root.Bounds.Height - Lens.Height));

        Lens.IsVisible = true;
        LensReadout.IsVisible = true;
        Lens.Margin = new Thickness(lx, ly, 0, 0);

        var rx = Math.Clamp(lx, 0, Math.Max(0, Root.Bounds.Width - LensReadout.Bounds.Width));
        var ry = ly + Lens.Height + 4;
        if (ry + LensReadout.Bounds.Height > Root.Bounds.Height)
            ry = Math.Max(0, ly - LensReadout.Bounds.Height - 4);
        LensReadout.Margin = new Thickness(rx, ry, 0, 0);
    }

    private void HideLens()
    {
        Lens.IsVisible = false;
        LensReadout.IsVisible = false;
    }

    private Rect BoundsOf(Control el)
    {
        // ⚠️ Avalonia 的 Rect 没有 Empty 静态成员（WinUI 有）；这里用 default(Rect)
        //    （0×0 位于原点）—— Contains 对 0×0 矩形恒为 false，语义与"不可见=不命中"一致。
        try
        {
            if (!el.IsVisible) return default;
            return el.TranslatePoint(new Point(0, 0), Root) is { } p
                ? new Rect(p, new Point(p.X + el.Bounds.Width, p.Y + el.Bounds.Height))
                : default;
        }
        catch
        {
            return default;
        }
    }

    // ── 落地：裁剪 + 进编辑窗 ─────────────────────────────────

    private void Done_Click(object? sender, RoutedEventArgs e)
    {
        if (_sel is Rect s && s.Width >= 4 && s.Height >= 4) CommitRect(s);
    }

    private void CancelSel_Click(object? sender, RoutedEventArgs e) => Cancel();

    private void CommitRect(Rect selDip)
    {
        var px = (int)Math.Round(selDip.X * _scale);
        var py = (int)Math.Round(selDip.Y * _scale);
        var pw = Math.Max(1, (int)Math.Round(selDip.Width * _scale));
        var ph = Math.Max(1, (int)Math.Round(selDip.Height * _scale));

        if (_mode == SnipMode.Scroll)
        {
            CommitScrollRegion(px, py, pw, ph);
            return;
        }

        CommitRegion(px, py, pw, ph, "矩形");
    }

    private void CommitHover()
    {
        var frame = _frame;
        var dip = _hoverDip;
        if (frame is null || dip is null)
        {
            Log("窗口方式：光标下没找到窗口");
            return;
        }

        var px = (int)Math.Round(dip.Value.X * _scale);
        var py = (int)Math.Round(dip.Value.Y * _scale);
        var pw = Math.Max(1, (int)Math.Round(dip.Value.Width * _scale));
        var ph = Math.Max(1, (int)Math.Round(dip.Value.Height * _scale));
        CommitRegion(px, py, pw, ph, "窗口");
    }

    /// <summary>
    /// 长截屏（上游 2026-12-06 重做）：框一块**任意区域**，交出屏幕坐标，之后由用户自己滚。
    ///
    /// <para>
    /// ⚠️ 必须**先关掉框选层**再交给会话：这一层铺满全屏还置顶，
    /// 留着它会吃掉滚轮消息，也会把自己照进每一帧里。
    /// </para>
    /// </summary>
    private void CommitScrollRegion(int px, int py, int pw, int ph)
    {
        var frame = _frame;
        if (frame is null) { Cancel(); return; }

        var screenX = frame.X + px;
        var screenY = frame.Y + py;

        Log($"长截屏区域：{pw}×{ph} @{screenX},{screenY}");
        Close();

        _ = StartScrollAsync(screenX, screenY, pw, ph);
    }

    private static async Task StartScrollAsync(int x, int y, int w, int h)
    {
        try
        {
            // 等框选层真的消失（关窗有淡出，首帧带着遮罩会把固定条判错）
            await Task.Delay(400);
            ScrollCaptureBar.Show(x, y, w, h);
        }
        catch (Exception ex)
        {
            Log("长截屏启动失败: " + ex);
        }
    }

    private void CommitFullscreen()
    {
        var frame = _frame;
        if (frame is null) { Cancel(); return; }
        CommitRegion(0, 0, frame.Width, frame.Height, "全屏");
    }

    /// <summary>裁 frame 上的一块（帧内物理像素）→ 打开编辑窗，然后关掉框选层。</summary>
    private void CommitRegion(int px, int py, int pw, int ph, string how)
    {
        var frame = _frame;
        if (frame is null) { Cancel(); return; }

        var bmp = ScreenCapture.ToBmp(frame, px, py, pw, ph);
        var screenX = frame.X + px;
        var screenY = frame.Y + py;

        Close();

        if (bmp is null)
        {
            Log("裁剪失败");
            return;
        }

        Log($"截屏({how})：{pw}x{ph} @{screenX},{screenY}");
        _ = FinishAsync(frame, px, py, pw, ph);
    }

    private static async Task FinishAsync(ScreenFrame frame, int cropX, int cropY, int cropW, int cropH)
    {
        try
        {
            // 截完直接进编辑窗（涂鸦/几何/文字/马赛克 → 复制 / 保存 / 钉图）
            SnipEditorWindow.Open(frame, cropX, cropY, cropW, cropH);
            await Task.CompletedTask;
            TeachingActions.RefocusPrevious();
        }
        catch (Exception ex)
        {
            Log("打开编辑窗失败: " + ex);
        }
    }

    private void Cancel()
    {
        Log("截屏取消");
        Close();
    }

    private double DpiScale()
    {
        try
        {
            if (RenderScaling > 0) return RenderScaling;
        }
        catch { }
        return 1.0;
    }

    // ── Win32 窗口操作（无边框窗口外框 = 客户区，物理像素）────

    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    private void MoveResizeWin(int x, int y, int w, int h)
    {
        var hwnd = Backdrop.TryGetHwnd(this);
        if (hwnd == IntPtr.Zero) return;
        _ = NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h, SWP_NOZORDER | SWP_NOACTIVATE);
    }

    private static void Log(string msg) => ScreenCapture.Log(msg);
}
