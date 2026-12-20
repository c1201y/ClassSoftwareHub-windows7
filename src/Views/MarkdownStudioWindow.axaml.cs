using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using Microsoft.Web.WebView2.Core;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// Markdown 工作台（自上游 dv1.2.3-insider1.4 移植，2026-12-06）：
/// 纯文本 TextBox 编辑 + WebView2 预览。
///
/// <para>
/// 为什么重写（对应三个老问题，见上游 docs/markdown-studio.md）：
/// <list type="bullet">
///   <item><b>输入卡顿</b>：编辑面是 TextBox，没有字符格式、没有控件树重建，
///         预览只在 300ms 空闲后换一次 innerHTML。</item>
///   <item><b>插入符闪烁</b>：完全不写字符格式，caret 由 TextBox 自己管。</item>
///   <item><b>鼠标光标跳</b>：整栏不加任何光标控制，交给 TextBox 自己管；
///         留白用 Padding，滚动条常显。</item>
/// </list>
/// </para>
///
/// <para>
/// ⛔ 预览只换正文，不重新导航（见 <see cref="MarkdownPreview"/> 的注释）。
/// ⛔ 解析统一走 Markdig，本类不碰 Markdown 语法。
/// </para>
///
/// <para>
/// ⚠️ Win7 平台差异：预览的 WebView2 由 <see cref="WebSheetHost"/>（自建 WS_CHILD 子窗口）
/// 承载，父窗口是本窗口 HWND，位置随 <see cref="PreviewHost"/> 边框在 <see cref="Reposition"/> 里摆。
/// 视图只有「编辑 / 预览」两档（⛔ 不保留分栏，理由见上游文档）。
/// </para>
/// </summary>
public sealed partial class MarkdownStudioWindow : Window
{
    private static MarkdownStudioWindow? _instance;

    /// <summary>字体清单按 Win7 实际自带裁剪（上游的等线/Cascadia Mono 本机没有，见 TypedownWindow 同款取舍）。</summary>
    private static readonly string[] EditorFonts =
    {
        "HarmonyOS Sans SC", "微软雅黑", "宋体", "楷体", "仿宋",
        "Segoe UI", "Georgia", "Times New Roman", "Consolas",
    };

    private static readonly double[] EditorSizes = { 12, 13, 14, 15, 16, 18, 20, 24 };

    private WebSheetHost? _preview;
    private CoreWebView2? _core;
    private bool _previewReady;

    /// <summary>⚠️ 必须存成字段：局部 DispatcherTimer 会被 GC 收走就再也不 tick（上游踩过的坑）。</summary>
    private readonly Avalonia.Threading.DispatcherTimer _renderTimer;
    private readonly Avalonia.Threading.DispatcherTimer _statusTimer;

    private string? _filePath;
    private string _savedText = "";
    private bool _dirty;
    private bool _allowClose;
    private bool _confirming;
    private bool _webClosing;

    private string _lastChrome = "";
    private ViewMode _viewMode = ViewMode.Edit;

    /// <summary>缺 WebView2 的提示只弹一次（每次进预览都弹会烦人）。</summary>
    private bool _runtimePrompted;

    /// <summary>只保留两档：编辑与预览互斥。⛔ 别再引入「分栏」。</summary>
    private enum ViewMode { Edit, Preview }

    private MarkdownStudioWindow()
    {
        InitializeComponent();

        _renderTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _renderTimer.Tick += (_, _) => RenderPreview();
        _statusTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _statusTimer.Tick += (_, _) => UpdateStatus();

        Configure();
    }

    public static void Show() => ShowCore(null, null);

    public static void Show(string? text, string? path = null) => ShowCore(text, path);

    private static void ShowCore(string? text, string? path)
    {
        try
        {
            var win = _instance ??= new MarkdownStudioWindow();
            ((Window)win).Show();     // 实例 Show() 与静态 Show() 同名遮蔽（PORTING.md §5.2）
            win.Activate();

            // ⚠️ 对齐上游 dv1.2.5（上游 ShowCore 无条件 Adopt）：新建实例也要接住传进来的 text / path ——
            //    旧版写成「只有 !created 才 Adopt」，首次从工具页 / 右键菜单带内容打开时内容会被丢掉。
            win.Adopt(text, path);

            AppLog.Step("markdown", "Markdown 工作台已打开");
        }
        catch (Exception ex)
        {
            AppLog.Exception("markdown", ex, "打开 Markdown 工作台");
        }
    }

    public static void CloseForExit()
    {
        var window = _instance;
        _instance = null;
        try { window?.Close(); } catch { }
    }

    private void Configure()
    {
        try
        {
            Title = "Markdown 文档";
            ShowInTaskbar = true;
            CanResize = true;
            MinWidth = 720;
            MinHeight = 480;

            ThemeCompat.Apply(Root);

            // 深浅色切换时预览要跟着换主题
            Root.ActualThemeVariantChanged += (_, _) => ScheduleRender(immediate: true);

            InitFontBoxes();
            ApplyViewMode();
            SizeToDefault();
            CenterOnScreen();

            Closing += OnClosing;

            Closed += (_, _) =>
            {
                _renderTimer.Stop();
                _statusTimer.Stop();
                ClosePreview();
                _instance = null;
            };

            UpdateChrome();
        }
        catch (Exception ex)
        {
            AppLog.Exception("markdown", ex, "工作台初始化");
        }
    }

    private async Task StartPreviewAsync()
    {
        // 只在第一次切到预览时创建：编辑视图不需要 WebView2，早点建等于白占一百多兆。
        if (_preview is not null) return;

        try
        {
            if (!WebViewRuntimeService.IsRuntimeInstalled())
            {
                AppLog.Warn("markdown", "WebView2 运行时不可用，预览无法启动");
                // 2026-12 对齐上游 dv1.2.5（C4）：不再静默空白 —— 给明确提示与退路。
                await PromptRuntimeMissingAsync();
                return;
            }

            // 等窗口 HWND 就绪
            var hwnd = IntPtr.Zero;
            for (var i = 0; i < 40 && hwnd == IntPtr.Zero; i++)
            {
                hwnd = Backdrop.TryGetHwnd(this);
                if (hwnd == IntPtr.Zero) await Task.Delay(50);
            }
            if (hwnd == IntPtr.Zero)
            {
                AppLog.Warn("markdown", "窗口句柄未就绪，预览未启动");
                ShowPreviewPlaceholder("预览未能启动：窗口句柄未就绪。可切换回「编辑」，或改用旧写作页。");
                return;
            }

            // 拖放：预览区是独立子窗口，默认会把拖入的文件吞掉 ——
            // 关掉它的外部拖放，事件才会冒泡到根 Grid 的 Root_Drop（工作台整窗可拖入打开）。
            var host = await WebSheetHost.CreateAsync(hwnd, App.WebRuntime, allowExternalDrop: false);
            if (host is null)
            {
                // 运行时检测是通过的（上面那关过了），这里失败多半是宿主建不出来 ——
                // 仍给一句可读的说明而不是空白，但不重复弹「缺运行时」的对话框（那会误导）。
                AppLog.Warn("markdown", "预览宿主创建失败");
                ShowPreviewPlaceholder("预览未能启动：网页预览宿主创建失败。可切换回「编辑」，或改用旧写作页。");
                return;
            }
            _preview = host;
            // 有真的预览了，撤掉占位说明（否则它会被子窗口盖在下面，缩窗时露出来）。
            PreviewHost.Child = null;

            var core = host.Core;
            if (core is null)
            {
                ShowPreviewPlaceholder("预览未能启动：网页内核未就绪。可切换回「编辑」，或改用旧写作页。");
                return;
            }
            _core = core;

            RemapDocumentFolder(core);

            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;

            host.NavigationCompleted += ok =>
            {
                if (!ok)
                {
                    AppLog.Warn("markdown", "预览加载失败");
                    return;
                }

                _previewReady = true;
                RenderPreview();
            };

            // ⛔ 外壳只导航这一次（NavigateToString 走 Core；WebSheetHost.Navigate 只用于 URL）
            _core?.NavigateToString(MarkdownPreview.ShellHtml(IsDark()));
            Reposition();
        }
        catch (Exception ex)
        {
            AppLog.Exception("markdown", ex, "初始化预览");
        }
    }

    /// <summary>
    /// 缺 WebView2 运行时（或预览宿主起不来）时的明确提示（2026-12 对齐上游 dv1.2.5，报告 C4）：
    /// 不再静默空白 —— 「安装 WebView2」跳下载页，「打开旧写作页」走 MarkdownWindow（不依赖运行时）。
    /// 同一个窗口只弹一次，避免每次切预览都来一遍。
    /// </summary>
    private async Task PromptRuntimeMissingAsync()
    {
        // 预览区先放一句说明，弹窗被取消后也不会是一片空白。
        ShowPreviewPlaceholder("预览需要 WebView2 运行时（Microsoft Edge 内核组件，免费）。\n" +
                               "可安装后重试，或改用旧写作页；编辑与导出不受影响。");

        if (_runtimePrompted) return;
        _runtimePrompted = true;

        await WebSheetHost.ShowWebView2MissingAsync(this);
    }

    /// <summary>预览区占位说明：WebView 子窗口不可用时，把原因写在 PreviewHost 里，别留一片空白。</summary>
    private void ShowPreviewPlaceholder(string message)
    {
        try
        {
            PreviewHost.Child = new TextBlock
            {
                Text = message,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13.5,
                Opacity = 0.75,
                Margin = new Thickness(24, 24, 24, 24),
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
                Foreground = ThemeBrush.Get(Root, "TextFillColorSecondaryBrush"),
            };
        }
        catch
        {
            // 占位画不出来也不影响主流程
        }
    }

    /// <summary>把当前文档所在目录映射到虚拟主机，预览里的相对图片才取得到。</summary>
    private static void RemapDocumentFolder(CoreWebView2 core, string? folder = null)
    {
        try
        {
            var path = folder;
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
                path = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

            // ⛔ 用 DenyCors，不要改回 Allow。
            //    Allow  = 该主机的资源对**任何来源**都完全可读；
            //    DenyCors = 资源照常加载（相对图片仍然显示），但**跨源 fetch/XHR 被 CORS 挡掉**。
            //    区别正在这里：图片走 <img> 不受 CORS 约束，能正常出来；而
            //    `fetch('https://csh.markdown/…')` 属于跨源读，会被拒。
            //    MarkdownPreview 已经在解析层用 DisableHtml 堵掉了内联 HTML，
            //    这一层是纵深防御 —— 「解析器不出洞」不该是文件读取权限的唯一依据，
            //    而这里收紧的代价几乎为零。
            core.SetVirtualHostNameToFolderMapping(
                MarkdownPreview.HostName,
                path!,
                CoreWebView2HostResourceAccessKind.DenyCors);
        }
        catch (Exception ex)
        {
            AppLog.Warn("markdown", "映射文档目录失败（图片可能不显示）：" + ex.Message);
        }
    }

    // ── 文档状态 ────────────────────────────────────────────────

    /// <summary>TextBox 内部用 \r 分段；对外统一成 \n，渲染与导出都不必各猜一套。</summary>
    private string EditorText =>
        Editor?.Text.Replace("\r\n", "\n").Replace('\r', '\n') ?? "";

    private void Adopt(string? text, string? path)
    {
        if (!string.IsNullOrEmpty(text))
        {
            SetEditorText(text!);
            _filePath = path;
            if (!string.IsNullOrEmpty(path)) RemapIfReady(path!);
            UpdateChrome();
        }
        else if (!string.IsNullOrEmpty(path))
        {
            _ = OpenPathAsync(path!);
        }
    }

    private void RemapIfReady(string path)
    {
        if (_core is null) return;
        var folder = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(folder)) RemapDocumentFolder(_core, folder);
    }

    private void SetEditorText(string text)
    {
        Editor.Text = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r");
        Editor.CaretIndex = 0;
        _savedText = EditorText;
        _dirty = false;
        ScheduleRender(immediate: true);
    }

    private void Editor_TextChanged(object? sender, TextChangedEventArgs e)
    {
        var current = EditorText;
        if (!string.Equals(current, _savedText, StringComparison.Ordinal)) _dirty = true;

        ScheduleRender();
        ScheduleStatus();
        UpdateChrome();
    }

    private void ScheduleRender(bool immediate = false)
    {
        // 编辑视图下完全不解析、不碰 WebView2 —— 输入路径上没有渲染这回事。
        if (_viewMode != ViewMode.Preview) return;

        _renderTimer.Stop();
        if (immediate) RenderPreview();
        else _renderTimer.Start();
    }

    private async void RenderPreview()
    {
        if (_core is null || !_previewReady) return;
        if (_viewMode != ViewMode.Preview) return;

        var script = MarkdownPreview.UpdateScript(MarkdownPreview.BuildBody(EditorText), IsDark());

        try { await _core.ExecuteScriptAsync(script); }
        catch (Exception ex) { AppLog.Warn("markdown", "预览渲染失败：" + ex.Message); }
    }

    private void ScheduleStatus()
    {
        _statusTimer.Stop();
        _statusTimer.Start();
    }

    private void UpdateStatus()
    {
        var text = EditorText;
        var lines = text.Length == 0 ? 0 : text.Split('\n').Length;

        var chars = 0;
        foreach (var ch in text)
            if (!char.IsWhiteSpace(ch)) chars++;

        StatusText.Text = $"{lines} 行 · {chars} 字";
    }

    private bool IsDark() =>
        Root.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;

    private string DocumentName =>
        string.IsNullOrEmpty(_filePath) ? "未命名" : Path.GetFileName(_filePath);

    private void UpdateChrome()
    {
        var dirty = _dirty ? " •" : "";
        var title = $"{DocumentName}{dirty} — Markdown 文档";

        // 每键都设一次窗口标题会触发非客户区重算，输入路径上没必要。内容一样就跳过。
        if (title == _lastChrome) return;
        _lastChrome = title;

        TitleText.Text = title;
        Title = title;
        FileStatusText.Text = DocumentName + (_dirty ? " · 未保存" : "");
    }

    // ── 编辑命令 ────────────────────────────────────────────────

    private void WrapSelection(string prefix, string suffix)
    {
        var start = Editor.CaretIndex;
        var length = Editor.SelectionEnd - Editor.SelectionStart;
        var text = Editor.Text ?? "";

        var selected = length > 0 ? text.Substring(start, length) : "文本";
        var replacement = prefix + selected + suffix;

        Editor.Text = text.Remove(start, length).Insert(start, replacement);
        Editor.CaretIndex = start + replacement.Length;
        Editor.Focus();
    }

    private void PrefixLines(string prefix)
    {
        var text = Editor.Text ?? "";
        var start = Editor.CaretIndex;
        var length = Editor.SelectionEnd - Editor.SelectionStart;

        // 选区起点所在行的行首（Avalonia TextBox 内部用 \r？不 —— 统一按 \n 找）
        var lineStart = start == 0 ? 0 : text.LastIndexOf('\n', Math.Max(0, start - 1)) + 1;
        if (lineStart < 0) lineStart = 0;

        var block = length > 0 ? text.Substring(lineStart, start + length - lineStart) : "";
        var target = block.Length > 0 ? block : text.Substring(Math.Min(lineStart, text.Length));

        var lines = target.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Length == 0 && lines.Length > 1) continue;
            lines[i] = prefix + lines[i];
        }

        var replaced = string.Join("\n", lines);
        var span = block.Length > 0 ? block.Length : target.Length;

        Editor.Text = text.Remove(lineStart, span).Insert(lineStart, replaced);
        Editor.CaretIndex = lineStart + replaced.Length;
        Editor.Focus();
    }

    private void InsertBlock(string snippet)
    {
        var start = Editor.CaretIndex;
        var text = Editor.Text ?? "";

        Editor.Text = text.Insert(start, snippet);
        Editor.CaretIndex = start + snippet.Length;
        Editor.Focus();
    }

    private void Bold_Click(object? sender, RoutedEventArgs e) => WrapSelection("**", "**");
    private void Italic_Click(object? sender, RoutedEventArgs e) => WrapSelection("*", "*");
    private void Code_Click(object? sender, RoutedEventArgs e) => WrapSelection("`", "`");
    private void Heading_Click(object? sender, RoutedEventArgs e) => PrefixLines("## ");
    private void Bullet_Click(object? sender, RoutedEventArgs e) => PrefixLines("- ");
    private void Quote_Click(object? sender, RoutedEventArgs e) => PrefixLines("> ");
    private void Link_Click(object? sender, RoutedEventArgs e) => WrapSelection("[", "](https://)");

    private void Image_Click(object? sender, RoutedEventArgs e) => InsertBlock("![](图片路径)\n");

    private void Table_Click(object? sender, RoutedEventArgs e) =>
        InsertBlock("| 列一 | 列二 |\n| --- | --- |\n| 内容 | 内容 |\n");

    // ── 查找替换 ────────────────────────────────────────────────

    private void Find_Click(object? sender, RoutedEventArgs e)
    {
        FindBar.IsVisible = !FindBar.IsVisible;
        if (FindBar.IsVisible) FindBox.Focus();
    }

    private void FindClose_Click(object? sender, RoutedEventArgs e) => FindBar.IsVisible = false;

    private void FindBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) FindNext_Click(sender, e);
    }

    private void FindNext_Click(object? sender, RoutedEventArgs e)
    {
        var query = FindBox.Text;
        if (string.IsNullOrEmpty(query)) return;

        var text = Editor.Text ?? "";
        var from = Math.Min(Editor.CaretIndex + (Editor.SelectionEnd - Editor.SelectionStart), text.Length);
        var index = text.IndexOf(query, from, StringComparison.OrdinalIgnoreCase);

        if (index < 0) index = text.IndexOf(query, 0, StringComparison.OrdinalIgnoreCase);
        if (index < 0) return;

        Editor.Focus();
        Editor.CaretIndex = index;
        Editor.SelectionStart = index;
        Editor.SelectionEnd = index + query.Length;
    }

    private void Replace_Click(object? sender, RoutedEventArgs e)
    {
        var query = FindBox.Text;
        if (string.IsNullOrEmpty(query)) return;

        if (string.Equals(Editor.SelectedText, query, StringComparison.OrdinalIgnoreCase))
        {
            var start = Editor.SelectionStart;
            Editor.Text = (Editor.Text ?? "").Remove(start, Editor.SelectionEnd - Editor.SelectionStart).Insert(start, ReplaceBox.Text);
            Editor.CaretIndex = start + ReplaceBox.Text.Length;
        }

        FindNext_Click(sender, e);
    }

    private void ReplaceAll_Click(object? sender, RoutedEventArgs e)
    {
        var query = FindBox.Text;
        if (string.IsNullOrEmpty(query)) return;

        var text = Editor.Text ?? "";
        var builder = new StringBuilder();
        var position = 0;
        var count = 0;

        while (true)
        {
            var index = text.IndexOf(query, position, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                builder.Append(text, position, text.Length - position);
                break;
            }

            builder.Append(text, position, index - position);
            builder.Append(ReplaceBox.Text);
            position = index + query.Length;
            count++;
        }

        if (count > 0) Editor.Text = builder.ToString();
    }

    // ── 字体字号 ────────────────────────────────────────────────

    private void InitFontBoxes()
    {
        foreach (var font in EditorFonts) FontBox.Items.Add(font);
        foreach (var size in EditorSizes) SizeBox.Items.Add(size.ToString("0"));

        var settings = App.Settings.Current;
        var family = string.IsNullOrWhiteSpace(settings.MarkdownEditorFontFamily)
            ? "HarmonyOS Sans SC" : settings.MarkdownEditorFontFamily!;
        var sizeValue = settings.MarkdownEditorFontSize >= 8 ? settings.MarkdownEditorFontSize : 15;

        FontBox.SelectedItem = FontBox.Items.Contains(family) ? family : EditorFonts[0];
        SizeBox.SelectedItem = sizeValue.ToString("0");
    }

    private void Font_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (FontBox.SelectedItem is not string family || Editor is null) return;

        try { Editor.FontFamily = new FontFamily(family); } catch { }
        App.Settings.Current.MarkdownEditorFontFamily = family;
        App.Settings.Save();
    }

    private void Size_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (SizeBox.SelectedItem is not string raw || !double.TryParse(raw, out var size) || Editor is null) return;
        if (size < 8) return;

        Editor.FontSize = size;
        App.Settings.Current.MarkdownEditorFontSize = size;
        App.Settings.Save();
    }

    // ── 视图 ────────────────────────────────────────────────────

    private void ViewMode_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item || item.Tag is not string tag) return;

        _viewMode = tag == "Preview" ? ViewMode.Preview : ViewMode.Edit;

        ApplyViewMode();

        if (_viewMode != ViewMode.Preview) return;

        // 第一次进预览才建 WebView2；就绪前切走也没关系，导航完成后会再看一次视图状态。
        if (_preview is null) _ = StartPreviewAsync();
        else ScheduleRender(immediate: true);
    }

    private void ApplyViewMode()
    {
        var preview = _viewMode == ViewMode.Preview;

        var cols = ((Grid)Editor.Parent!).ColumnDefinitions;
        cols[0].Width = new GridLength(preview ? 0 : 1, GridUnitType.Star);
        cols[1].Width = new GridLength(preview ? 1 : 0, GridUnitType.Star);
        Editor.IsVisible = !preview;
        PreviewHost.IsVisible = preview;

        // 切回编辑时把焦点交还文本区，否则键盘输入还会落在已隐藏的控件上。
        if (!preview) Editor.Focus();
        else Reposition();
    }

    /// <summary>把当前内容带去 Typedown 版（块级所见即所得）。两条路线并存，互不覆盖对方文件。</summary>
    private void OpenTypedown_Click(object? sender, RoutedEventArgs e)
        => TypedownWindow.Show(EditorText, _filePath);

    private void Stage_Click(object? sender, RoutedEventArgs e)
        => MarkdownStageWindow.Show(EditorText, CurrentDirectory);

    private string? CurrentDirectory =>
        string.IsNullOrEmpty(_filePath) ? null : Path.GetDirectoryName(_filePath);

    // ── 文件 ────────────────────────────────────────────────────

    private async void Open_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;

            var files = await top.StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
            {
                Title = "打开 Markdown 文档",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new Avalonia.Platform.Storage.FilePickerFileType("Markdown 文档")
                        { Patterns = new[] { "*.md", "*.markdown", "*.txt" } },
                },
            });
            if (files.Count == 0) return;

            await OpenPathAsync(files[0].Path.LocalPath);
        }
        catch (Exception ex)
        {
            AppLog.Warn("markdown", "选择文件失败：" + ex.Message);
        }
    }

    private async Task OpenPathAsync(string path)
    {
        try
        {
            var text = await File.ReadAllTextAsync(path);
            _filePath = path;
            RemapIfReady(path);
            SetEditorText(text);
            UpdateChrome();
        }
        catch (Exception ex)
        {
            AppLog.Warn("markdown", "打开文件失败：" + ex.Message);
        }
    }

    // ── 拖放打开（自上游 dv1.2.5 移植，上游 MarkdownStudioWindow.xaml.cs:129-131,789-805）──

    /// <summary>拖入的文件是不是本工具认的文稿类型（与「打开」对话框同一口径）。</summary>
    private static bool IsMarkdownPath(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(".md", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".markdown", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".txt", StringComparison.OrdinalIgnoreCase);
    }

    private void Root_DragOver(object? sender, DragEventArgs e)
    {
        // Avalonia 11：e.Data.GetFiles() 直接给 IStorageItem 列表（上游是 DataView + StorageItems）。
        var files = e.Data.GetFiles();
        if (files is null) return;

        foreach (var item in files)
        {
            if (item.TryGetLocalPath() is { } path && IsMarkdownPath(path))
            {
                e.DragEffects = DragDropEffects.Copy;
                return;
            }
        }

        // 不认的类型：不给 Copy 光标，Drop 里也就不会真正去读。
        e.DragEffects = DragDropEffects.None;
    }

    private async void Root_Drop(object? sender, DragEventArgs e)
    {
        try
        {
            var files = e.Data.GetFiles();
            if (files is null) return;

            foreach (var item in files)
            {
                var path = item.TryGetLocalPath();
                if (string.IsNullOrEmpty(path) || !IsMarkdownPath(path!)) continue;

                await OpenPathAsync(path!);
                return;
            }

            AppLog.Warn("markdown", "拖放的第一个文件不是 Markdown 文稿，已忽略");
        }
        catch (Exception ex)
        {
            AppLog.Warn("markdown", "拖放打开失败：" + ex.Message);
        }
    }

    private async void Save_Click(object? sender, RoutedEventArgs e) => await SaveAsync(false);

    private async void SaveAs_Click(object? sender, RoutedEventArgs e) => await SaveAsync(true);

    private async Task<bool> SaveAsync(bool saveAs)
    {
        var text = EditorText;
        var target = _filePath;

        if (saveAs || string.IsNullOrEmpty(target))
        {
            try
            {
                var top = TopLevel.GetTopLevel(this);
                if (top is null) return false;

                var file = await top.StorageProvider.SaveFilePickerAsync(
                    new Avalonia.Platform.Storage.FilePickerSaveOptions
                    {
                        Title = "保存 Markdown 文档",
                        SuggestedFileName = string.IsNullOrEmpty(_filePath)
                            ? "未命名"
                            : Path.GetFileNameWithoutExtension(_filePath),
                        DefaultExtension = "md",
                        FileTypeChoices = new[]
                        {
                            new Avalonia.Platform.Storage.FilePickerFileType("Markdown 文档")
                                { Patterns = new[] { "*.md" } },
                        },
                    });
                if (file is null) return false;
                target = file.Path.LocalPath;
            }
            catch (Exception ex)
            {
                AppLog.Warn("markdown", "选择保存位置失败：" + ex.Message);
                return false;
            }
        }

        try
        {
            // 存盘统一 CRLF，别的编辑器打开才不会并成一行。
            var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n");
            await File.WriteAllTextAsync(target!, normalized);
        }
        catch (Exception ex)
        {
            AppLog.Warn("markdown", "保存失败：" + ex.Message);
            return false;
        }

        _filePath = target;
        _savedText = text;
        _dirty = false;
        UpdateChrome();
        return true;
    }

    private async void CopyPlain_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null) return;
            await clipboard.SetTextAsync(MarkdownExport.ToPlainText(EditorText));
        }
        catch (Exception ex)
        {
            AppLog.Warn("markdown", "复制失败：" + ex.Message);
        }
    }

    // ── 导出 ────────────────────────────────────────────────────

    private async void ExportText_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var target = await PickSaveAsync("导出文本", "纯文本", "txt");
            if (string.IsNullOrEmpty(target)) return;

            await File.WriteAllTextAsync(target, MarkdownExport.ToPlainText(EditorText));
        }
        catch (Exception ex) { AppLog.Warn("markdown", "导出文本失败：" + ex.Message); }
    }

    private async void ExportHtml_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var target = await PickSaveAsync("导出 HTML", "网页", "html");
            if (string.IsNullOrEmpty(target)) return;

            var title = string.IsNullOrEmpty(_filePath) ? "未命名" : Path.GetFileNameWithoutExtension(_filePath);
            await File.WriteAllTextAsync(target, MarkdownExport.ToHtml(EditorText, title));
        }
        catch (Exception ex) { AppLog.Warn("markdown", "导出 HTML 失败：" + ex.Message); }
    }

    private async void ExportPdf_Click(object? sender, RoutedEventArgs e)
    {
        // 与旧写作窗同款降级（Win7 的 WebView2 打印通路不可靠）：PDF 退化为 HTML。
        try
        {
            var target = await PickSaveAsync("导出 PDF", "PDF 文档", "html");
            if (string.IsNullOrEmpty(target)) return;

            var title = string.IsNullOrEmpty(_filePath) ? "未命名" : Path.GetFileNameWithoutExtension(_filePath);
            await File.WriteAllTextAsync(target, MarkdownExport.ToHtml(EditorText, title));
            FileStatusText.Text = "已导出 HTML（PDF 需要打印内核，本机不可用）";
        }
        catch (Exception ex) { AppLog.Warn("markdown", "导出 PDF 失败：" + ex.Message); }
    }

    private async Task<string?> PickSaveAsync(string title, string typeName, string ext)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return null;

        var file = await top.StorageProvider.SaveFilePickerAsync(
            new Avalonia.Platform.Storage.FilePickerSaveOptions
            {
                Title = title,
                SuggestedFileName = string.IsNullOrEmpty(_filePath) ? "未命名" : Path.GetFileNameWithoutExtension(_filePath),
                DefaultExtension = ext,
                FileTypeChoices = new[]
                {
                    new Avalonia.Platform.Storage.FilePickerFileType(typeName)
                        { Patterns = new[] { $"*.{ext}" } },
                },
            });
        return file?.Path.LocalPath;
    }

    private void Editor_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.S && e.KeyModifiers == KeyModifiers.Control)
        {
            e.Handled = true;
            _ = SaveAsync(false);
        }
    }

    // ── 窗口 ────────────────────────────────────────────────────

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_webClosing || _allowClose || !_dirty || _confirming) return;

        e.Cancel = true;
        _confirming = true;

        try
        {
            var dialog = new FluentAvalonia.UI.Controls.ContentDialog
            {
                Title = "尚未保存",
                Content = "文档有未保存的改动。",
                PrimaryButtonText = "保存",
                SecondaryButtonText = "不保存",
                CloseButtonText = "关闭",
                DefaultButton = FluentAvalonia.UI.Controls.ContentDialogButton.Primary,
            };

            var result = await dialog.ShowAsync();
            if (result == FluentAvalonia.UI.Controls.ContentDialogResult.None) return;
            if (result == FluentAvalonia.UI.Controls.ContentDialogResult.Primary && !await SaveAsync(false)) return;

            _allowClose = true;
            _webClosing = true;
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

    private void ClosePreview()
    {
        var web = _preview;
        _preview = null;
        _core = null;
        _previewReady = false;

        if (web is null) return;

        try { web.Dispose(); } catch { }
        AppLog.Step("markdown", "工作台预览已释放");
    }

    private void SizeToDefault()
    {
        try
        {
            var work = Screens.Primary?.WorkingArea;
            if (work is null) return;

            var scale = RenderScaling > 0 ? RenderScaling : 1.0;
            var maxW = work.Value.Width / scale - 40;
            var maxH = work.Value.Height / scale - 60;

            var w = Math.Clamp(1080, MinWidth, Math.Max(MinWidth, maxW));
            var h = Math.Clamp(800, MinHeight, Math.Max(MinHeight, maxH));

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

            var scale = RenderScaling > 0 ? RenderScaling : 1.0;
            var pw = (int)Math.Round(ClientSize.Width * scale);
            var ph = (int)Math.Round(ClientSize.Height * scale);

            Position = new PixelPoint(
                work.Value.X + Math.Max(0, (work.Value.Width - pw) / 2),
                work.Value.Y + Math.Max(0, (work.Value.Height - ph) / 2));
        }
        catch (Exception ex)
        {
            AppLog.Catch("markdown", "定位工作台窗口", ex, Core.LogLevel.Debug);
        }
    }

    private void CaptionClose_Click(object? sender, RoutedEventArgs e)
    {
        try { Close(); } catch { }
    }

    /// <summary>窗口布局变了，预览子窗口跟着 PreviewHost 边框重摆（物理像素）。</summary>
    protected override void OnResized(WindowResizedEventArgs e)
    {
        base.OnResized(e);
        Reposition();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        Reposition();
    }

    private void Reposition()
    {
        if (_preview is null || !_preview.IsReady) return;
        if (!PreviewHost.IsVisible) { _preview.Hide(); return; }

        try
        {
            var origin = PreviewHost.TranslatePoint(new Point(0, 0), this);
            if (origin is not { } p) return;

            var scale = RenderScaling > 0 ? RenderScaling : 1.0;
            var px = Position;
            var x = px.X + (int)Math.Round(p.X * scale);
            var y = px.Y + (int)Math.Round(p.Y * scale);
            var w = (int)Math.Round(PreviewHost.Bounds.Width * scale);
            var h = (int)Math.Round(PreviewHost.Bounds.Height * scale);

            _preview.ShowAt(x, y, w, h, scale);
        }
        catch { /* 摆不上去就当作没显示 */ }
    }
}
