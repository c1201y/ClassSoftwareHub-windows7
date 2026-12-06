using System;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// Markdown 沉浸模式（自上游 dv1.2.4 移植，上游 Views/Markdown/MarkdownStageWindow）：
/// 全屏只显示排版结果，适合投影与教室大屏。
/// Esc 退出，PageUp / PageDown 或空格翻页，方向键小步滚，滚轮照常滚动。
///
/// <para>
/// 同一时刻只允许存在一个（照上游单例口径，也照本地全屏窗口的铁律）：
/// 已经开着就就地换内容并拉到前台，不再叠新窗口。
/// </para>
///
/// <para>
/// ⚠️ 与上游的差异（WinUI → Avalonia）：
/// <list type="bullet">
/// <item>
/// 渲染不走上游的 <c>MarkdownView.Render</c>（它依赖 WinUI 的 RichTextBlock / TextParagraph
/// 体系，本地没有对应物），改用本地 <see cref="MarkdownText.Apply"/> —— 与写作页预览区同一套，
/// 图片支持一致（独占一行的 <c>![](地址)</c> / &lt;img&gt;；相对路径按 baseDirectory 解析）。
/// </item>
/// <item>
/// 上游全屏走 <c>AppWindow.SetPresenter(FullScreen)</c>；这里照本地全屏窗口惯例
/// （ClockFullscreenWindow 等）置 <see cref="Window.WindowState"/> = FullScreen，语义一致。
/// </item>
/// <item>
/// 上游 KeyboardAccelerator → 本地统一在 <see cref="Root_KeyDown"/> 里按键判定（本地无此设施）。
/// </item>
/// </list>
/// </para>
/// </summary>
public sealed partial class MarkdownStageWindow : Window
{
    /// <summary>当前开着的这一个（没有则为 null）。整个进程唯一的沉浸窗。</summary>
    private static MarkdownStageWindow? _instance;

    private DispatcherTimer? _hintTimer;

    private MarkdownStageWindow()
    {
        InitializeComponent();

        Title = "Markdown 展示";
        ThemeCompat.Apply(Root);

        Closed += (_, _) =>
        {
            _hintTimer?.Stop();
            _hintTimer = null;
            if (ReferenceEquals(_instance, this)) _instance = null;
        };
    }

    /// <summary>
    /// 唯一入口：开沉浸窗显示 <paramref name="markdown"/>。已经开着就复用（换内容拉到最前）。
    /// <paramref name="baseDirectory"/> 是文档所在目录，相对路径的图片按它解析（照上游语义）。
    /// </summary>
    public static void Show(string markdown, string? baseDirectory = null)
    {
        if (_instance is not null)
        {
            try
            {
                _instance.SetContent(markdown, baseDirectory);
                _instance.Activate();
                return;
            }
            catch
            {
                // 窗口已销毁但字段没清 —— 丢掉引用重新开
                _instance = null;
            }
        }

        try
        {
            _instance = new MarkdownStageWindow();
            _instance.SetContent(markdown, baseDirectory);
            _instance.Start();
            AppLog.Info("markdown", "沉浸模式已打开");
        }
        catch (Exception ex)
        {
            AppLog.Exception("markdown", ex, "沉浸模式窗口创建失败");
            _instance = null;
        }
    }

    /// <summary>显示并铺满整个物理屏幕（照 ClockFullscreenWindow.Start 的惯例）。</summary>
    private void Start()
    {
        Show();

        try
        {
            // 差几个像素就会看起来"没盖住"；Avalonia 的 FullScreen 走无边框全屏，任务栏也被盖住。
            WindowState = WindowState.FullScreen;

            // Win11 上全屏窗口默认带圆角与细边框，会在屏幕四角露出底下桌面；
            // 关闭圆角并将边框设为无色（Win10 / Win7 不识别这些属性，调用失败可忽略）。
            var hwnd = Backdrop.TryGetHwnd(this);
            if (hwnd != IntPtr.Zero) WindowChrome.RemoveBorder(hwnd, rounded: false,
                dark: Root.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark);
        }
        catch (Exception ex)
        {
            AppLog.Catch("markdown", "沉浸模式全屏化", ex, Core.LogLevel.Debug);
        }

        Dispatcher.UIThread.Post(() => Root.Focus());
    }

    private void SetContent(string markdown, string? baseDirectory)
    {
        // 相对路径的图片先按文档目录补全（MarkdownText 自己只认绝对路径 / 远程地址）。
        var text = ResolveRelativeImages(markdown ?? "", baseDirectory);

        // 渲染照写作页预览区同一套（MarkdownText.Apply），正文字号跟设置里编辑字号对齐。
        double fontSize;
        try { fontSize = Math.Max(12, App.Settings.Current.MarkdownEditorFontSize); }
        catch { fontSize = 15; }

        MarkdownText.Apply(Stage, text, ThemeBrush.Get(Root, "TextFillColorPrimaryBrush"),
            fontSize: fontSize, lineHeight: Math.Round(fontSize * 1.85));

        Scroller.Offset = new Vector(Scroller.Offset.X, 0);
        ShowHint();
    }

    /// <summary>
    /// 独占一行的图片地址若是相对路径，先按文档目录补成绝对路径再交给 MarkdownText
    /// （照上游 MarkdownView 的 baseDirectory 语义；判定口径与 MarkdownText.TryImage 一致，
    /// ⛔ MarkdownText.cs 不在本次允许修改的清单里，所以在这里预处理而不是改它）。
    /// </summary>
    private static string ResolveRelativeImages(string markdown, string? baseDirectory)
    {
        if (string.IsNullOrEmpty(baseDirectory)) return markdown;

        // 先归一换行（⛔ 顺序不能反：CRLF 的 \r 会卡在行尾，Multiline 的 $ 就锚不上了）
        var normalized = markdown.Replace("\r\n", "\n");

        return Regex.Replace(normalized, @"^(!\[[^\]]*\])\(([^)\s]+)\)$",
            m => m.Groups[1].Value + "(" + ResolveImageSource(m.Groups[2].Value, baseDirectory) + ")",
            RegexOptions.Multiline);
    }

    /// <summary>图片地址解析：http(s) / file:// 原样，其余按文档目录补全。</summary>
    private static string ResolveImageSource(string source, string baseDirectory)
    {
        if (string.IsNullOrEmpty(source)
            || source.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            || source.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
            || System.IO.Path.IsPathRooted(source))
            return source;

        return System.IO.Path.GetFullPath(source, baseDirectory);
    }

    private void ScrollPage(double pages)
    {
        // Avalonia 11 没有 ChangeView / VerticalOffset（上游 WinUI API）：
        // 偏移量走 Offset 向量，视口高度取 Viewport.Height。
        var viewport = Scroller.Viewport.Height;
        if (double.IsNaN(viewport) || viewport <= 0) viewport = 600;

        var step = Math.Max(160, viewport * 0.85) * pages;
        var target = Math.Max(0, Scroller.Offset.Y + step);
        Scroller.Offset = new Vector(Scroller.Offset.X, target);
    }

    private void Root_KeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                Exit_Click(sender, e);
                e.Handled = true;
                break;
            case Key.PageDown:
            case Key.Space:
                ScrollPage(1);
                e.Handled = true;
                break;
            case Key.PageUp:
                ScrollPage(-1);
                e.Handled = true;
                break;
            case Key.Down:
                ScrollPage(0.35);
                e.Handled = true;
                break;
            case Key.Up:
                ScrollPage(-0.35);
                e.Handled = true;
                break;
        }
    }

    private void Exit_Click(object? sender, RoutedEventArgs e)
    {
        try { Close(); } catch { }
    }

    /// <summary>进来亮 3 秒提示操作方式，之后自动收起。</summary>
    private void ShowHint()
    {
        HintText.Text = "Esc 退出 · PageUp / PageDown 翻页";
        Hint.IsVisible = true;

        _hintTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _hintTimer.Tick -= HintTick;
        _hintTimer.Tick += HintTick;
        _hintTimer.Stop();
        _hintTimer.Start();
    }

    private void HintTick(object? sender, EventArgs e)
    {
        _hintTimer?.Stop();
        Hint.IsVisible = false;
    }
}
