using System;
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
/// 体系，本地没有对应物），改用本地 <see cref="MarkdownText.Apply"/> —— 与写作页预览区同一套：
/// 标题 / 列表 / 任务列表 / 表格 / 图片（独占一行的 <c>![](地址)</c> / &lt;img&gt;，相对路径按 baseDirectory 解析）
/// + 围栏代码块 / 引用块 / 链接（2026-12 对齐上游 dv1.2.5，报告 C11）。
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
        // 渲染照写作页预览区同一套（MarkdownText.Apply），正文字号跟设置里编辑字号对齐。
        // 相对路径图片的补全在 MarkdownText 里按 baseDirectory 做（2026-12 对齐上游 dv1.2.5，
        // 写作页与沉浸窗同一口径 + 代码块 / 引用 / 链接一起生效）。
        // ⚠️ 原先这里有一层 ResolveRelativeImages 预处理，已删：两处各做一次会重复补全，
        //    且代码块里的 ![](…) 会被误改。
        double fontSize;
        try { fontSize = Math.Max(12, App.Settings.Current.MarkdownEditorFontSize); }
        catch { fontSize = 15; }

        MarkdownText.Apply(Stage, markdown ?? "", ThemeBrush.Get(Root, "TextFillColorPrimaryBrush"),
            fontSize: fontSize, lineHeight: Math.Round(fontSize * 1.85), baseDirectory: baseDirectory);

        Scroller.Offset = new Vector(Scroller.Offset.X, 0);
        ShowHint();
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
