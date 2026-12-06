using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Pages.Tools;
using ClassSoftwareHub.Desktop.Platform;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// 二维码分享的独立小窗（自上游 dv1.2.3-insider1.1 移植）。
///
/// <para>
/// 三处用到它：侧边栏「二维码分享」模块、右键菜单「生成二维码」、以及主界面的工具页。
/// 前两处都走这扇窗，所以它必须能不经过主界面独立存在。
/// </para>
///
/// <para>
/// 内容是复用 <see cref="QrCodeToolPage"/>（紧凑版式），⛔ 不在这扇窗里另写一套生成逻辑 ——
/// 否则两条入口生成出来的二维码有效期、识别规则会不一致。
/// </para>
///
/// <para>
/// ⚠️ 移植说明（WinUI → Avalonia）：
/// <c>AppWindow.Resize/Move</c> → <c>ClientSize</c> + <c>Screens.Primary.WorkingArea</c>；
/// <c>ModernWindow.ApplyTitleBar</c> → <see cref="SelfDrawnFrame"/> 接管非客户区、关闭键自己画；
/// <c>OverlappedPresenter</c> 的「不可最大化 / 不可缩放」→ <c>CanResize = false</c>
/// （Avalonia 的 Window 没有 CanMaximize / CanMinimize，自绘标题栏本来也没画那两颗）。
/// </para>
/// </summary>
public sealed partial class QrShareWindow : Window
{
    private const int DefaultWidthDip = 860;
    private const int DefaultHeightDip = 660;
    private const int TitleBarHeightDip = 32;

    private static QrShareWindow? _instance;

    private SelfDrawnFrame? _frame;
    private RoundedCorners? _corners;

    private QrCodeToolPage? _page;
    private readonly string _backdropPrefer;

    private QrShareWindow()
    {
        InitializeComponent();

        _backdropPrefer = NormalizeBackdrop(App.Settings.Current.Backdrop);
        Configure();
    }

    // ── 对外 ─────────────────────────────────────────────────────────────
    // ⚠️ 下面两个 Show 与 Window.Show()（实例显示方法）同名，必须显式 new ——
    //    它们是对外入口，不负责实例显示。

    /// <summary>侧边栏调用：不带文件，直接开一个空白分享窗口。</summary>
    public static new void Show() => ShowCore(null);

    /// <summary>右键菜单调用：打开并预选指定文件。</summary>
    public static void Show(string path) => ShowCore(path);

    private static void ShowCore(string? path)
    {
        try
        {
            _instance ??= new QrShareWindow();
            _instance.BringUp();

            if (!string.IsNullOrEmpty(path)) _instance.Load(path!);
        }
        catch (Exception ex)
        {
            AppLog.Exception("qrcode", ex, "打开二维码分享窗口");
        }
    }

    /// <summary>隐藏窗口但保留状态；侧边栏「隐藏」时调用。</summary>
    public static void HideWindow() => _instance?.Hide();

    /// <summary>退出应用时真正销毁（由主窗口的退出链路调用；没开过就什么都不做）。</summary>
    public static void CloseForExit()
    {
        var window = _instance;
        _instance = null;
        try { window?.Close(); } catch { }
        AppLog.Info("window", "窗口关闭请求｜窗口=二维码分享｜触发=程序化 Close");
    }

    // ── 窗口配置 ─────────────────────────────────────────────────────────

    private void Configure()
    {
        try
        {
            Title = "二维码分享";
            ShowInTaskbar = true;

            // 分享窗口是一次性工具，不需要写作窗那么大，也不给缩放
            // （上游 2026-11-21 定：固定尺寸，一屏装得下二维码与三步操作）。
            CanResize = false;

            ExtendClientAreaToDecorationsHint = false;
            AttachSelfDrawnFrame();

            try { _corners = RoundedCorners.Attach(this); } catch { }

            ThemeCompat.Apply(Root);

            _page = new QrCodeToolPage();
            _page.UseCompactLayout();       // 标题栏已有「二维码分享」，页面不再重复大标题
            HostRoot.Content = _page;

            ApplySize();
            CenterOnScreen();

            Closed += (_, _) =>
            {
                _page = null;
                _instance = null;
            };

            AppLog.Step("qrcode", "二维码分享窗口已打开");
        }
        catch (Exception ex)
        {
            AppLog.Exception("qrcode", ex, "二维码分享窗口初始化");
        }
    }

    private void AttachSelfDrawnFrame()
    {
        try
        {
            _frame = SelfDrawnFrame.Attach(this);
            _frame.ResizeEnabled = false;
            _frame.TitleBarHeight = TitleBarHeightDip;
            _frame.InteractiveRegions = TitleBarInteractiveRegions;
            _frame.EraseColorProvider = SelfDrawnFrame.EraseColorFrom(Root);
        }
        catch (Exception ex)
        {
            AppLog.Catch("qrcode", "自绘标题栏接管", ex, Core.LogLevel.Debug);
        }
    }

    private IReadOnlyList<Rect> TitleBarInteractiveRegions()
    {
        var list = new List<Rect>(1);
        try
        {
            var button = CaptionCloseButton;
            if (button is not null && button.IsVisible && button.Bounds.Width > 0 && button.Bounds.Height > 0)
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

        return list;
    }

    private void CaptionClose_Click(object? sender, RoutedEventArgs e)
    {
        try { Close(); } catch { }
    }

    private void Root_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not Key.Escape) return;

        try { Close(); } catch { }
        e.Handled = true;
    }

    private void ApplySize()
    {
        try
        {
            var work = Screens.Primary?.WorkingArea;
            if (work is null) return;

            var scale = Scale();
            var maxW = work.Value.Width / scale - 40;
            var maxH = work.Value.Height / scale - 60;

            var w = Math.Clamp(DefaultWidthDip, 640, Math.Max(640, maxW));
            var h = Math.Clamp(DefaultHeightDip, 480, Math.Max(480, maxH));

            ClientSize = new Size(w, h);
        }
        catch (Exception ex)
        {
            AppLog.Catch("qrcode", "设置窗口尺寸", ex);
        }
    }

    private void CenterOnScreen()
    {
        try
        {
            var work = Screens.Primary?.WorkingArea;
            if (work is null) return;

            var scale = Scale();
            var pw = (int)Math.Round(ClientSize.Width * scale);
            var ph = (int)Math.Round(ClientSize.Height * scale);

            Position = new PixelPoint(
                work.Value.X + Math.Max(0, (work.Value.Width - pw) / 2),
                work.Value.Y + Math.Max(0, (work.Value.Height - ph) / 2));
        }
        catch (Exception ex)
        {
            AppLog.Catch("qrcode", "定位二维码分享窗口", ex, Core.LogLevel.Debug);
        }
    }

    private void BringUp()
    {
        try
        {
            if (!IsVisible) Show();
            _corners?.Refresh();
            ThemeCompat.Apply(Root);
            BackdropTheme.Apply(this, Root, _backdropPrefer);
            BackdropImage.ApplyToFloating(this, Root);

            try
            {
                var frameHwnd = Backdrop.TryGetHwnd(this);
                WindowChrome.RemoveBorder(frameHwnd, rounded: true,
                    dark: Root.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark);
            }
            catch { }

            var hwnd = Backdrop.TryGetHwnd(this);
            try { NativeMethods.SetForegroundWindow(hwnd); } catch { }
            Activate();
        }
        catch (Exception ex)
        {
            AppLog.Exception("qrcode", ex, "激活二维码分享窗口");
        }
    }

    private void Load(string path) => _page?.LoadFile(path);

    private double Scale() => RenderScaling > 0 ? RenderScaling : 1.0;

    /// <summary>主窗口开了 Mica 才在浮窗上退回亚克力（Win7/10 没有 Mica，见 BackdropTheme 的说明）。</summary>
    private static string NormalizeBackdrop(string? want)
        => string.Equals(want, "mica", StringComparison.OrdinalIgnoreCase) ? "acrylic" : (want ?? "solid");
}
