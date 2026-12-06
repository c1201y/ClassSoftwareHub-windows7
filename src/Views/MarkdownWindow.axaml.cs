using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Pages.Tools;
using ClassSoftwareHub.Desktop.Platform;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// Markdown 写作窗（自上游 dv1.2.3-insider1.1 / insider1.2 移植）。
///
/// <para>
/// 侧边栏「Markdown 工具」打开的就是这扇窗，是写作功能的**主入口**；
/// 主界面「课堂工具 → Markdown 工具」是同一个页面（<see cref="MarkdownToolPage"/>）。
/// ⛔ 不要在这扇窗里另写写作逻辑，否则两条入口的行为会分叉。
/// </para>
///
/// <para>
/// 窗口标题跟随文档名与未保存状态（页面的 <c>DocumentStateChanged</c> 事件驱动）。
/// 关闭时有未保存改动要先问一句。
/// </para>
/// </summary>
public sealed partial class MarkdownWindow : Window
{
    private const int DefaultWidthDip = 1180;
    private const int DefaultHeightDip = 760;
    private const int MinWidthDip = 720;
    private const int MinHeightDip = 480;
    private const int TitleBarHeightDip = 32;

    private static MarkdownWindow? _instance;

    private SelfDrawnFrame? _frame;
    private RoundedCorners? _corners;

    private MarkdownToolPage? _page;
    private readonly string _backdropPrefer;

    /// <summary>已经问过「要不要放弃修改」，正在等用户的回答：挡住重复弹窗。</summary>
    private bool _confirming;

    private MarkdownWindow()
    {
        InitializeComponent();

        _backdropPrefer = NormalizeBackdrop(App.Settings.Current.Backdrop);
        Configure();
    }

    // ── 对外 ─────────────────────────────────────────────────────────────
    // ⚠️ 下面两个 Show 与 Window.Show()（实例显示方法）同名，必须显式 new ——
    //    它们是对外入口，不负责实例显示。

    /// <summary>侧边栏调用：打开空白写作窗。</summary>
    public static new void Show() => ShowCore(null);

    /// <summary>右键菜单调用：打开并载入指定文件。</summary>
    public static void Show(string path) => ShowCore(path);

    private static void ShowCore(string? path)
    {
        try
        {
            _instance ??= new MarkdownWindow();
            _instance.BringUp();

            if (!string.IsNullOrEmpty(path)) _instance.OpenFile(path!);
        }
        catch (Exception ex)
        {
            AppLog.Exception("markdown", ex, "打开 Markdown 写作窗口");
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
        AppLog.Info("window", "窗口关闭请求｜窗口=Markdown 写作｜触发=程序化 Close");
    }

    // ── 窗口配置 ─────────────────────────────────────────────────────────

    private void Configure()
    {
        try
        {
            Title = "Markdown 写作";
            ShowInTaskbar = true;
            CanResize = true;
            MinWidth = MinWidthDip;
            MinHeight = MinHeightDip;

            ExtendClientAreaToDecorationsHint = false;
            AttachSelfDrawnFrame();

            try { _corners = RoundedCorners.Attach(this); } catch { }

            ThemeCompat.Apply(Root);

            // embedded: true —— 标题栏已经写着「Markdown 写作」，页面里不再重复大标题
            _page = new MarkdownToolPage(embedded: true);
            _page.DocumentStateChanged += UpdateTitle;
            HostRoot.Content = _page;

            ApplySize();
            CenterOnScreen();
            UpdateTitle();

            Closed += (_, _) =>
            {
                if (_page is not null) _page.DocumentStateChanged -= UpdateTitle;
                _page = null;
                _instance = null;
            };

            // 有未保存改动时拦一下关闭，先问用户
            Closing += OnClosing;

            AppLog.Step("markdown", "Markdown 写作窗口已打开");
        }
        catch (Exception ex)
        {
            AppLog.Exception("markdown", ex, "Markdown 写作窗口初始化");
        }
    }

    private void AttachSelfDrawnFrame()
    {
        try
        {
            _frame = SelfDrawnFrame.Attach(this);
            _frame.ResizeEnabled = true;
            _frame.TitleBarHeight = TitleBarHeightDip;
            _frame.InteractiveRegions = TitleBarInteractiveRegions;
            _frame.EraseColorProvider = SelfDrawnFrame.EraseColorFrom(Root);
        }
        catch (Exception ex)
        {
            AppLog.Catch("markdown", "自绘标题栏接管", ex, Core.LogLevel.Debug);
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

        // Esc 先收查找条；没有查找条才关窗
        try { Close(); } catch { }
        e.Handled = true;
    }

    /// <summary>关闭前拦一道：有未保存改动时弹对话框，用户不放弃就取消本次关闭。</summary>
    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_page is null || !_page.HasUnsavedChanges || _confirming) return;

        // 先拦下来，问完再决定要不要真的关
        e.Cancel = true;
        _confirming = true;

        try
        {
            var dialog = new FluentAvalonia.UI.Controls.ContentDialog
            {
                Title = "尚未保存",
                Content = $"「{_page.DocumentName}」还有未保存的修改，关闭窗口会丢失这些修改。",
                PrimaryButtonText = "放弃修改并关闭",
                CloseButtonText = "返回继续编辑",
                DefaultButton = FluentAvalonia.UI.Controls.ContentDialogButton.Close,
            };

            var result = await dialog.ShowAsync();
            if (result != FluentAvalonia.UI.Controls.ContentDialogResult.Primary) return;

            _confirming = false;       // 已经问过，下次进来直接放行
            Close();
        }
        catch (Exception ex)
        {
            AppLog.Exception("markdown", ex, "关闭窗口前确认未保存修改");
        }
        finally
        {
            _confirming = false;
        }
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

            var w = Math.Clamp(DefaultWidthDip, MinWidthDip, Math.Max(MinWidthDip, maxW));
            var h = Math.Clamp(DefaultHeightDip, MinHeightDip, Math.Max(MinHeightDip, maxH));

            ClientSize = new Size(w, h);
        }
        catch (Exception ex)
        {
            AppLog.Catch("markdown", "设置窗口尺寸", ex);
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
            AppLog.Catch("markdown", "定位 Markdown 写作窗口", ex, Core.LogLevel.Debug);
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
            AppLog.Exception("markdown", ex, "激活 Markdown 写作窗口");
        }
    }

    private void OpenFile(string path)
    {
        try
        {
            MarkdownToolPage.PendingImport = path;

            // 页面已经在窗口里：直接走它自己的打开流程（与从主界面进来的路径一致）
            _ = _page?.OpenDocumentAsync(path);
        }
        catch (Exception ex)
        {
            AppLog.Exception("markdown", ex, "写入待打开文件");
        }
    }

    /// <summary>标题栏显示「文件名 — Markdown 写作」，未保存带 ● 标记。</summary>
    private void UpdateTitle()
    {
        try
        {
            if (_page is null) return;

            var name = _page.DocumentName;
            var mark = _page.HasUnsavedChanges ? "● " : "";
            var text = name == "未命名" ? "Markdown 写作" : $"{mark}{name} — Markdown 写作";

            TitleText.Text = text;
            Title = text;
        }
        catch (Exception ex)
        {
            AppLog.Catch("markdown", "刷新窗口标题", ex, Core.LogLevel.Debug);
        }
    }

    private double Scale() => RenderScaling > 0 ? RenderScaling : 1.0;

    /// <summary>主窗口开了 Mica 才在浮窗上退回亚克力（Win7/10 没有 Mica，见 BackdropTheme 的说明）。</summary>
    private static string NormalizeBackdrop(string? want)
        => string.Equals(want, "mica", StringComparison.OrdinalIgnoreCase) ? "acrylic" : (want ?? "solid");
}
