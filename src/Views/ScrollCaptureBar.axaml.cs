using System;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// 长截屏的控制条（上游 2026-12-06，Avalonia 移植）。
///
/// <para>
/// 用户框好区域后它浮在选区外面，负责三件事：显示截到的样子、提醒"接着滚"、随时能停。
/// 抓帧由 <see cref="ScrollCaptureSession"/> 在后台跑，这里只显示和收尾。
/// </para>
///
/// <para>
/// ⚠️ 移植说明（WinUI → Avalonia）：
///   · 窗口壳照本仓库自绘浮窗惯例：SystemDecorations=None + WS_EX_NOACTIVATE/TOOLWINDOW，
///     摆位走 Win32 SetWindowPos（物理像素）；Win7 没有 AppWindow/OverlappedPresenter，
///     上游对 Presenter 的设置由"无边框 + 手动置顶"替代；
///   · 缩略图：上游 WriteableBitmap.PixelBuffer.AsStream() → Avalonia WriteableBitmap.Lock()
///     直接写帧缓冲（照 QrCodeImage 的既有做法），只写一次、不 InvaliDate；
///   · 「不抢焦点」是硬需求（用户在滚页面，控制条抢了焦点滚轮就滚到我们自己身上了），
///     WS_EX_NOACTIVATE 之外 ShowActivated 也置 false（Avalonia Show() 会激活）。
/// </para>
/// </summary>
public sealed partial class ScrollCaptureBar : Window
{
    private const long WsExNoActivate = 0x08000000;
    private const long WsExToolWindow = 0x00000080;

    private static ScrollCaptureBar? _instance;

    private readonly ScrollCaptureSession _session;
    private readonly int _rx, _ry, _rw, _rh;      // 选区（物理像素）
    private IntPtr _hwnd;
    private bool _mustHide;                        // 控制条和选区重叠 → 抓帧时要藏起来
    private bool _closing;

    private ScrollCaptureBar(int x, int y, int w, int h)
    {
        InitializeComponent();

        _rx = x;
        _ry = y;
        _rw = w;
        _rh = h;
        _session = new ScrollCaptureSession(x, y, w, h);

        Title = "长截屏";
        ShowInTaskbar = false;
        ShowActivated = false;                     // Avalonia：Show() 会激活，先挡住
        Topmost = true;

        // 不抢焦点：用户在滚页面，控制条要是抢了焦点，滚轮就滚到我们自己身上了
        //（WS_EX_NOACTIVATE 要等句柄建出来才打得上，Show 之后补一次）
        Opened += (_, _) => ApplyWindowStyles();

        Place();

        _session.Progress += OnProgress;
        _session.BeforeGrab += OnBeforeGrab;
        _session.AfterGrab += OnAfterGrab;

        Closed += (_, _) =>
        {
            if (ReferenceEquals(_instance, this)) _instance = null;
            _session.Progress -= OnProgress;
            _session.BeforeGrab -= OnBeforeGrab;
            _session.AfterGrab -= OnAfterGrab;
            _session.Dispose();
        };
    }

    /// <summary>框选层确认区域后调它。坐标是物理像素。</summary>
    public static void Show(int x, int y, int w, int h)
    {
        try
        {
            if (_instance is not null) return;

            var bar = new ScrollCaptureBar(x, y, w, h);
            _instance = bar;
            bar.Show();                            // ShowActivated=false：不抢前台
            bar._session.Start();

            ScreenCapture.Log($"长截屏会话开始：{w}×{h} @{x},{y}（控制条{(bar._mustHide ? "压住选区，抓帧时隐藏" : "在选区外")}）");
        }
        catch (Exception ex)
        {
            ScreenCapture.Log("长截屏控制条打开失败: " + ex);
        }
    }

    // ── 摆放 ───────────────────────────────────────────────────

    /// <summary>
    /// 摆到选区外的空地上（物理像素，与上游 Place 的落点规则一致）。
    /// ⚠️ 窗口大小不能再量 DesiredSize 了：Avalonia 的布局在窗口隐藏时也量得出来，
    ///    但单位是 DIP —— 这里直接按卡片内容实测宽度折算（宽 436 / 高 106 DIP，和上游兜底值同源），
    ///    乘缩放得物理像素，与 SizeToContent 的实际尺寸一致。
    /// </summary>
    private void Place()
    {
        var scale = DpiScale();

        var bw = (int)Math.Round(436 * scale);
        var bh = (int)Math.Round(106 * scale);
        var gap = (int)Math.Round(12 * scale);

        // 选区所在显示器的工作区（MonitorFromRect 找最近的那块屏）
        var area = WorkAreaOf(_rx, _ry, _rw, _rh);
        var left = area.X;
        var top = area.Y;
        var right = area.X + area.Width;
        var bottom = area.Y + area.Height;

        var bx = _rx;
        var by = _ry + _rh + gap;                      // 优先贴在选区下方

        if (by + bh > bottom)
        {
            by = _ry - bh - gap;                       // 下面放不下就放上面
            if (by < top)
            {
                by = Math.Clamp(_ry + _rh - bh, top, Math.Max(top, bottom - bh));

                var sideX = _rx + _rw + gap;           // 上下都不行就放右边
                if (sideX + bw <= right) bx = sideX;
                else
                {
                    sideX = _rx - bw - gap;            // 再不行放左边
                    bx = sideX >= left ? sideX : Math.Max(left, right - bw);
                }
            }
        }

        bx = Math.Clamp(bx, left, Math.Max(left, right - bw));
        by = Math.Clamp(by, top, Math.Max(top, bottom - bh));

        // 和选区有没有重叠？重叠的话抓帧那几毫秒得把自己藏起来，否则会被截进图里
        _mustHide = bx < _rx + _rw && bx + bw > _rx && by < _ry + _rh && by + bh > _ry;

        // 探测条贴在离控制条最远的那一边：控制条压住上半块时改看下边
        _session.ProbeAtBottom = _mustHide && by < _ry + _rh / 2;

        var hwnd = HwndNow();
        if (hwnd != IntPtr.Zero)
            _ = NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, bx, by, bw, bh,
                NativeMethodsUtil.SWP_NOACTIVATE);
    }

    /// <summary>选区中心落在哪块屏，就取哪块屏的工作区（MonitorFromPoint 最低 Win2000，Win7 可用）。</summary>
    private static PixelRect WorkAreaOf(int x, int y, int w, int h)
    {
        try
        {
            var pt = new NativeMethodsDisplay.POINT { X = x + w / 2, Y = y + h / 2 };
            var hMon = NativeMethodsDisplay.MonitorFromPoint(pt, NativeMethodsDisplay.MONITOR_DEFAULTTOPRIMARY);
            if (hMon != IntPtr.Zero)
            {
                var mi = new NativeMethodsEx.MONITORINFO();
                mi.cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethodsEx.MONITORINFO>();
                if (NativeMethodsEx.GetMonitorInfo(hMon, ref mi))
                {
                    var rc = mi.rcWork;
                    return new PixelRect(rc.Left, rc.Top, rc.Width, rc.Height);
                }
            }
        }
        catch { }

        var (vx, vy, vw, vh) = ScreenCapture.VirtualScreen();
        return new PixelRect(vx, vy, vw, vh);
    }

    // ── 会话反馈 ───────────────────────────────────────────────

    private void OnProgress()
    {
        try { Dispatcher.UIThread.Post(UpdatePreview); } catch { }
    }

    private void UpdatePreview()
    {
        if (_closing) return;

        try
        {
            Counter.Text = _session.Status;

            var thumb = _session.Thumbnail(120 * 2, 84 * 2);
            if (thumb is null) return;

            var (bgra, w, h) = thumb.Value;

            // ⚠️ BGRA 直接写帧缓冲（照 QrCodeImage 的做法）。注意 ScrollCaptureSession.Thumbnail
            //    输出的 alpha 已经刷成 255，直接按 Straight 进 Premul 缓冲视觉一致（255×1）。
            var bmp = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Opaque);
            using (var fb = bmp.Lock())
            {
                var rowBytes = Math.Min(w * 4, fb.RowBytes);
                for (var y = 0; y < h; y++)
                {
                    var src = y * w * 4;
                    var dst = IntPtr.Add(fb.Address, y * fb.RowBytes);
                    System.Runtime.InteropServices.Marshal.Copy(bgra, src, dst, rowBytes);
                }
            }

            ThumbEmpty.IsVisible = false;
            Thumb.Source = bmp;
        }
        catch { }
    }

    /// <summary>
    /// 抓帧前把自己藏起来（只在压住选区时）。
    ///
    /// ⚠️ 这里**直接在调用线程上调**，不能排队到 UI 线程：抓帧就在几毫秒后，
    ///    排队到 UI 线程根本来不及，控制条会被截进长图里。
    ///    藏完等 45ms 让桌面合成刷新一帧，BitBlt 读到的才是没有我们的画面。
    /// </summary>
    private void OnBeforeGrab()
    {
        if (!_mustHide) return;

        try
        {
            var hwnd = HwndNow();
            if (hwnd != IntPtr.Zero) NativeMethods.ShowWindow(hwnd, SwHide);
            Thread.Sleep(45);
        }
        catch { }
    }

    private void OnAfterGrab()
    {
        if (!_mustHide) return;

        try
        {
            var hwnd = HwndNow();
            if (hwnd != IntPtr.Zero) NativeMethods.ShowWindow(hwnd, SwShowNoActivate);
        }
        catch { }
    }

    // ── 收尾 ───────────────────────────────────────────────────

    private void Done_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_closing) return;
        _closing = true;

        try
        {
            var shot = _session.Finish();
            var frame = shot.Frame;

            Close();

            if (frame is null)
            {
                ScreenCapture.Log("长截屏没有结果：" + shot.Note);
                return;
            }

            ScreenCapture.Log($"长截屏完成：{frame.Width}×{frame.Height}（{shot.Note}）");
            SnipEditorWindow.Open(frame, 0, 0, frame.Width, frame.Height, shot.Note);
            TeachingActions.RefocusPrevious();
        }
        catch (Exception ex)
        {
            ScreenCapture.Log("长截屏收尾失败: " + ex);
            Close();
        }
    }

    private void Cancel_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_closing) return;
        _closing = true;

        try
        {
            _session.Cancel();
        }
        catch { }

        ScreenCapture.Log("长截屏取消");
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

    /// <summary>窗口扩展样式：NOACTIVATE（不抢焦点）+ TOOLWINDOW（不进 Alt+Tab），并去掉系统 1px 边。</summary>
    private void ApplyWindowStyles()
    {
        try
        {
            var hwnd = HwndNow();
            if (hwnd == IntPtr.Zero) return;

            var ex = NativeMethodsEx.GetWindowLongPtrW(hwnd, NativeMethodsEx.GWL_EXSTYLE).ToInt64();
            NativeMethodsEx.SetWindowLongPtrW(hwnd, NativeMethodsEx.GWL_EXSTYLE,
                new IntPtr(ex | WsExNoActivate | WsExToolWindow));
            StickerWindow.KillSystemBorder(hwnd);
        }
        catch { }
    }

    /// <summary>窗口句柄没建出来之前是空的（Show 之前），用到时现取。</summary>
    private IntPtr HwndNow()
    {
        if (_hwnd != IntPtr.Zero) return _hwnd;
        _hwnd = Backdrop.TryGetHwnd(this);
        return _hwnd;
    }

    private const int SwHide = 0;
    private const int SwShowNoActivate = 4;
}
