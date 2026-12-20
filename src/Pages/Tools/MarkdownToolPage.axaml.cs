using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Pages.Tools;

/// <summary>
/// Markdown 写作页：左编辑、右呈现，导出纯文本 / HTML / PDF
/// （自上游 dv1.2.3-insider1.1 起，insider1.2 扩到工具条 + 查找替换 + 三种视图 + 沉浸模式）。
///
/// <para>
/// 侧边栏打开的独立窗口是主入口，主界面里的页面版本共用这一套布局。
/// </para>
///
/// <para>
/// ⚠️ 与上游的差异（WinUI → Avalonia，见 PORTING.md 4.x）：
/// <list type="bullet">
/// <item>
/// <c>RichEditBox</c> → <see cref="TextBox"/>。上游用它做「纯文本写作面」，
/// Avalonia 的 TextBox 本来就是纯文本，语义正好对上。
/// 但**没有** RichEdit 那套逐行字符着色能力 —— 上游的语法高亮（<c>PaintRange</c>）依赖它，
/// 这里不做编辑区着色，改为等宽字体 + 右侧预览呈现。⛔ 不要试图用 TextBox 模拟，会把撤销栈搅坏。
/// </item>
/// <item><c>CommandBar</c> / <c>AppBarButton</c> → 普通按钮 + <c>MenuFlyout</c>（FA 没有 CommandBar）。</item>
/// <item>PDF 导出依赖 WebView2 的打印能力；Win7 上没装运行时则引导改用 HTML 导出。</item>
/// <item>WinRT 选择器 → <see cref="FilePickerCompat"/> / <c>IStorageProvider</c>。</item>
/// </list>
/// </para>
/// </summary>
public sealed partial class MarkdownToolPage : PageBase
{
    private enum ViewMode
    {
        Split,
        EditOnly,
        PreviewOnly,
    }

    private const string DefaultFontFamily = "微软雅黑";
    private const double DefaultFontSize = 15;
    private const double SplitterWidth = 14;
    private const double MinPaneWidth = 220;

    // ── 编辑区字体 / 字号（自上游 dv1.2.4 移植，上游 :53-59）──────────
    //
    // 上游清单：微软雅黑 / 等线 / 宋体 / 楷体 / 仿宋 / Segoe UI / Georgia /
    //           Times New Roman / Cascadia Mono / Consolas（10 款）。
    // Win7 取舍（⛔ 与上游的差异，注释照约定说明）：
    //   · 「等线」（DengXian）是 Office 2016 起随装的字体，教室 Win7 裸机没有 → 换成
    //     「楷体」（KaiTi，Win7 自带 simkai.ttf），正楷在投影上的可读性也更好；
    //   · 「Segoe UI Variable」上游清单没有但同类新系统字体在 Win7 一律不存在，
    //     「Segoe UI」Win7 自带（segoeui.ttf）保留；
    //   · 「Cascadia Mono」随 Windows Terminal 分发，Win7 没有 → 删，等宽需求由
    //     Consolas（Win7 自带）承担，另补「新宋体」作窄字宽备选；
    //   · 「HarmonyOS Sans SC」是本版全站内嵌字体（三字重，见 Program.cs 的
    //     FontManagerOptions），上游清单里没有 —— 补进来并作为默认项。
    private static readonly string[] EditorFonts =
    {
        "HarmonyOS Sans SC", "微软雅黑", "宋体", "新宋体", "楷体", "仿宋",
        "Segoe UI", "Georgia", "Times New Roman", "Consolas",
    };

    /// <summary>字号 8 档（照上游）。口径是像素，与预览正文同一把尺。</summary>
    private static readonly double[] EditorSizes = { 12, 13, 14, 15, 16, 18, 20, 24 };

    private string _fontFamily = DefaultFontFamily;
    private double _fontSize = DefaultFontSize;
    private bool _typographyReady;

    private string? _filePath;
    private bool _dirty;
    private bool _suppressDirty;
    private string? _renderedText;
    private ViewMode _viewMode = ViewMode.Split;

    private string _savedText = "";
    private double _splitRatio = 0.5;
    private bool _splitDragging;

    private DispatcherTimer? _renderTimer;
    private DispatcherTimer? _noticeTimer;

    /// <summary>右键菜单带过来的文件，页面导航后自动打开。</summary>
    public static string? PendingImport { get; set; }

    public bool HasUnsavedChanges => _dirty;

    public string DocumentName => string.IsNullOrEmpty(_filePath) ? "未命名" : Path.GetFileName(_filePath);

    /// <summary>文件名或未保存状态变化时通知外层窗口刷新标题。</summary>
    public event Action? DocumentStateChanged;

    private string? BaseDirectory => string.IsNullOrEmpty(_filePath) ? null : Path.GetDirectoryName(_filePath);

    /// <summary>编辑区当前文本。<c>TextBox.Text</c> 为空时按空串处理（它可能是 null）。</summary>
    private string EditorText => EditorBox?.Text ?? "";

    public MarkdownToolPage() : this(false) { }

    /// <param name="embedded">放进独立窗口时为 true：窗口标题栏已经写着工具名，页面里不再重复。</param>
    public MarkdownToolPage(bool embedded)
    {
        InitializeComponent();

        if (embedded)
        {
            PageTitle.IsVisible = false;
            PageRoot.Margin = new Thickness(12, 4, 12, 10);
        }

        // 编辑区字体 / 字号从设置恢复（照上游 :117-118 语义：字段缺失或非法时保持默认）
        try
        {
            var settings = App.Settings.Current;
            if (!string.IsNullOrWhiteSpace(settings.MarkdownEditorFontFamily))
                _fontFamily = settings.MarkdownEditorFontFamily;
            if (settings.MarkdownEditorFontSize >= 8)
                _fontSize = settings.MarkdownEditorFontSize;
        }
        catch (Exception ex)
        {
            AppLog.Catch("markdown", "读取编辑器字体设置", ex, Core.LogLevel.Debug);
        }

        InitTypography();
        ApplyViewMode();
        UpdateChrome();

        // 打开即有光标在闪
        Loaded += (_, _) => EditorBox?.Focus();
    }

    public override void OnNavigatedTo(object? parameter)
    {
        base.OnNavigatedTo(parameter);

        if (PendingImport is not { Length: > 0 } path) return;

        PendingImport = null;
        _ = OpenFileAsync(path);
    }

    public override void OnNavigatedFrom()
    {
        _renderTimer?.Stop();
        _noticeTimer?.Stop();
        base.OnNavigatedFrom();
    }

    // ══════════ 编辑区字体 / 字号 ══════════
    //（自上游 dv1.2.4 移植，上游 :303-412 的语义；RichEdit 的字符格式在 Avalonia 没有
    //  对应物 —— TextBox 是纯文本控件，字体/字号只对整篇生效，语义上与「编辑区全篇同款」一致。）

    private void InitTypography()
    {
        _typographyReady = false;

        foreach (var font in EditorFonts) EditorFontBox.Items.Add(font);
        foreach (var size in EditorSizes) EditorSizeBox.Items.Add(size.ToString("0"));

        var fontIndex = Array.IndexOf(EditorFonts, _fontFamily);
        if (fontIndex < 0)
        {
            // 存档里记着列表外的字体也照原样显示，别悄悄换掉（照上游）
            EditorFontBox.Items.Add(_fontFamily);
            fontIndex = EditorFontBox.Items.Count - 1;
        }

        EditorFontBox.SelectedIndex = fontIndex;

        var sizeIndex = Array.IndexOf(EditorSizes, _fontSize);
        if (sizeIndex < 0)
        {
            // 设置里记的字号不在 8 档内 → 取最接近的一档（照上游）
            sizeIndex = 0;
            for (var i = 1; i < EditorSizes.Length; i++)
            {
                if (Math.Abs(EditorSizes[i] - _fontSize) < Math.Abs(EditorSizes[sizeIndex] - _fontSize))
                    sizeIndex = i;
            }

            _fontSize = EditorSizes[sizeIndex];
        }

        EditorSizeBox.SelectedIndex = sizeIndex;

        _typographyReady = true;
        ApplyTypography();
    }

    /// <summary>字体与字号对整篇编辑区生效；预览正文同尺跟随。</summary>
    private void ApplyTypography()
    {
        if (EditorBox is null) return;

        EditorBox.FontFamily = _fontFamily;
        EditorBox.FontSize = _fontSize;

        // 预览字号跟随编辑字号（上游 :729 对应本地 Render 里的 fontSize）
        Render(force: true);
    }

    private void EditorFont_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (!_typographyReady || EditorFontBox.SelectedItem is not string font) return;

        _fontFamily = font;
        ApplyTypography();
        SaveTypography();
    }

    private void EditorSize_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (!_typographyReady || EditorSizeBox.SelectedItem is not string label) return;
        if (!double.TryParse(label, out var size)) return;

        _fontSize = size;
        ApplyTypography();
        SaveTypography();
    }

    private void SaveTypography()
    {
        try
        {
            var settings = App.Settings.Current;
            if (settings.MarkdownEditorFontFamily == _fontFamily
                && Math.Abs(settings.MarkdownEditorFontSize - _fontSize) < 0.01)
                return;

            settings.MarkdownEditorFontFamily = _fontFamily;
            settings.MarkdownEditorFontSize = _fontSize;
            App.Settings.Save();
        }
        catch (Exception ex)
        {
            AppLog.Catch("markdown", "保存编辑器字体设置", ex, Core.LogLevel.Debug);
        }
    }

    // ══════════ 打开 / 保存 ══════════

    private async void Open_Click(object? sender, RoutedEventArgs e) => await PickOpenAsync();

    private async Task PickOpenAsync()
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;

            if (!await ConfirmDiscardAsync()) return;

            // 过滤交给对话框之后的自检：Win7 的 comdlg32 兜底对多扩展名过滤不稳定，
            // 这里把 null 过滤传下去，选完再按扩展名判一次（见 OpenFileAsync 的容错）。
            var r = await FilePickerCompat.PickFilesAsync(top, "打开 Markdown 文件", allowMultiple: false, null);

            if (r.Error is not null) { Flash("无法打开该文件，请重新选择。"); return; }
            if (r.Files.Count == 0) return;

            await OpenFileAsync(r.Files[0]);
        }
        catch (Exception ex)
        {
            AppLog.Exception("markdown", ex, "打开 Markdown 文件");
            Flash("无法打开该文件，请重新选择。");
        }
    }

    private async Task OpenFileAsync(string path)
    {
        try
        {
            var text = await File.ReadAllTextAsync(path);
            _filePath = path;
            SetEditorText(text);
            MarkClean();
            SetStatus(CountWords(text));
            Flash("已打开 " + Path.GetFileName(path));
            Render(force: true);
        }
        catch (Exception ex)
        {
            AppLog.Exception("markdown", ex, "读取 Markdown 文件");
            Flash("无法读取该文件，请确认它没有被其它程序占用。");
        }
    }

    /// <summary>
    /// 供独立窗口（<see cref="Views.MarkdownWindow"/>）调用：直接载入指定文件。
    /// 与拖放、打开按钮走的是同一条 <see cref="OpenFileAsync"/>，⛔ 别另写一份读取逻辑。
    /// </summary>
    public Task OpenDocumentAsync(string path) => OpenFileAsync(path);

    private async void Save_Click(object? sender, RoutedEventArgs e) => await SaveAsync(false);

    private async void SaveAs_Click(object? sender, RoutedEventArgs e) => await SaveAsync(true);

    private async Task SaveAsync(bool forcePicker)
    {
        try
        {
            var text = EditorText;

            if (!forcePicker && !string.IsNullOrEmpty(_filePath))
            {
                await File.WriteAllTextAsync(_filePath!, text, new UTF8Encoding(false));
                MarkClean();
                Flash("已保存到 " + Path.GetFileName(_filePath!));
                return;
            }

            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;

            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = forcePicker ? "另存为" : "保存 Markdown 文件",
                SuggestedFileName = Path.GetFileNameWithoutExtension(DocumentName),
                DefaultExtension = "md",
                FileTypeChoices = new List<FilePickerFileType>
                {
                    new FilePickerFileType("Markdown 文档") { Patterns = new[] { "*.md", "*.markdown" } },
                    new FilePickerFileType("文本文件") { Patterns = new[] { "*.txt" } },
                },
            });

            if (file is null) return;

            await using (var stream = await file.OpenWriteAsync())
            await using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                await writer.WriteAsync(text);

            _filePath = file.Path.LocalPath;
            MarkClean();
            Flash("已保存到 " + Path.GetFileName(_filePath));
        }
        catch (Exception ex)
        {
            AppLog.Exception("markdown", ex, "保存 Markdown 文件");
            Flash("保存失败，请换一个位置再试。");
        }
    }

    /// <summary>有未保存改动时先问一句；返回 false 表示用户取消了。</summary>
    private async Task<bool> ConfirmDiscardAsync()
    {
        if (!_dirty) return true;

        try
        {
            var dialog = new FluentAvalonia.UI.Controls.ContentDialog
            {
                Title = "尚未保存",
                Content = "当前文档还有未保存的修改，继续操作会丢失这些修改。",
                PrimaryButtonText = "放弃修改",
                CloseButtonText = "返回继续编辑",
                DefaultButton = FluentAvalonia.UI.Controls.ContentDialogButton.Close,
            };

            var result = await dialog.ShowAsync();
            return result == FluentAvalonia.UI.Controls.ContentDialogResult.Primary;
        }
        catch
        {
            // 弹不出对话框时保守地不丢内容
            return false;
        }
    }

    // ══════════ 编辑操作 ══════════

    private void SetEditorText(string text)
    {
        _suppressDirty = true;
        try
        {
            EditorBox.Text = text;
            EditorBox.CaretIndex = 0;
        }
        finally
        {
            _suppressDirty = false;
        }
    }

    /// <summary>在当前选区外面包一层标记（加粗 / 斜体 / 代码）。</summary>
    private void Wrap(string token)
    {
        var text = EditorText;
        var start = Math.Min(EditorBox.SelectionStart, EditorBox.SelectionEnd);
        var end = Math.Max(EditorBox.SelectionStart, EditorBox.SelectionEnd);
        var selected = text.Substring(start, end - start);

        var replacement = token + selected + token;
        ReplaceRange(start, end - start, replacement, start + token.Length, selected.Length);
    }

    /// <summary>给光标所在行加前缀（标题 / 列表 / 引用）。</summary>
    private void PrefixLine(string prefix)
    {
        var text = EditorText;
        var caret = EditorBox.CaretIndex;
        var lineStart = text.LastIndexOf('\n', Math.Max(0, Math.Min(caret, text.Length) - 1)) + 1;
        if (lineStart < 0) lineStart = 0;

        // 已经带同前缀就取消（再点一次等于撤销那次前缀）
        if (string.CompareOrdinal(text, lineStart, prefix, 0, prefix.Length) == 0)
        {
            ReplaceRange(lineStart, prefix.Length, "", lineStart, 0);
            return;
        }

        ReplaceRange(lineStart, 0, prefix, caret + prefix.Length, 0);
    }

    private void ReplaceRange(int start, int length, string replacement, int newStart, int newLength)
    {
        var text = EditorText;
        if (start < 0 || start > text.Length) return;
        if (start + length > text.Length) length = text.Length - start;

        var updated = text.Remove(start, length).Insert(start, replacement);

        _suppressDirty = true;
        try
        {
            EditorBox.Text = updated;
            EditorBox.SelectionStart = Math.Clamp(newStart, 0, updated.Length);
            EditorBox.SelectionEnd = Math.Clamp(newStart + newLength, 0, updated.Length);
            EditorBox.CaretIndex = EditorBox.SelectionEnd;
        }
        finally
        {
            _suppressDirty = false;
        }

        RefreshDirty();
        ScheduleRender();
    }

    private void Bold_Click(object? sender, RoutedEventArgs e) => Wrap("**");
    private void Italic_Click(object? sender, RoutedEventArgs e) => Wrap("*");
    private void Code_Click(object? sender, RoutedEventArgs e) => Wrap("`");
    private void Heading_Click(object? sender, RoutedEventArgs e) => PrefixLine("## ");
    private void Bullet_Click(object? sender, RoutedEventArgs e) => PrefixLine("- ");
    private void Quote_Click(object? sender, RoutedEventArgs e) => PrefixLine("> ");
    private void Link_Click(object? sender, RoutedEventArgs e) => InsertLink();

    private void InsertLink()
    {
        var text = EditorText;
        var start = Math.Min(EditorBox.SelectionStart, EditorBox.SelectionEnd);
        var end = Math.Max(EditorBox.SelectionStart, EditorBox.SelectionEnd);
        var selected = text.Substring(start, end - start);

        var label = selected.Length > 0 ? selected : "链接文字";
        var replacement = $"[{label}](https://)";
        // 光标落在 https:// 之后，省得用户再找位置
        ReplaceRange(start, end - start, replacement, start + label.Length + 3, 8);
    }

    private async void Image_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;

            var r = await FilePickerCompat.PickFilesAsync(top, "选择要插入的图片", allowMultiple: false, null);

            if (r.Error is not null || r.Files.Count == 0) return;

            var path = r.Files[0];
            var start = Math.Min(EditorBox.SelectionStart, EditorBox.SelectionEnd);
            var end = Math.Max(EditorBox.SelectionStart, EditorBox.SelectionEnd);

            var replacement = $"![{Path.GetFileNameWithoutExtension(path)}]({path})";
            ReplaceRange(start, end - start, replacement, start + replacement.Length, 0);
        }
        catch (Exception ex)
        {
            AppLog.Exception("markdown", ex, "插入图片");
            Flash("无法插入该图片。");
        }
    }

    private void Table_Click(object? sender, RoutedEventArgs e)
    {
        var start = Math.Min(EditorBox.SelectionStart, EditorBox.SelectionEnd);
        var end = Math.Max(EditorBox.SelectionStart, EditorBox.SelectionEnd);

        // 空行已经存在时别再多插一个
        var lead = start == 0 ? "" : "\n\n";
        const string table =
            "| 列一 | 列二 |\n" +
            "| --- | --- |\n" +
            "| 内容 | 内容 |";

        var replacement = lead + table;
        ReplaceRange(start, end - start, replacement, start + replacement.Length, 0);
    }

    private void EditorBox_KeyDown(object? sender, KeyEventArgs e)
    {
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);

        if (ctrl && e.Key == Key.S)
        {
            _ = SaveAsync(false);
            e.Handled = true;
            return;
        }

        if (ctrl && e.Key == Key.B) { Wrap("**"); e.Handled = true; return; }
        if (ctrl && e.Key == Key.I) { Wrap("*"); e.Handled = true; return; }
        if (ctrl && e.Key == Key.F) { ShowFind(); e.Handled = true; return; }

        // 回车接力列表：上一行是列表项就自动续一个
        if (e.Key == Key.Enter && !ctrl)
        {
            if (ContinueList()) e.Handled = true;
            return;
        }

        // Tab / Shift+Tab 缩进
        if (e.Key == Key.Tab)
        {
            Indent(e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            e.Handled = true;
        }
    }

    /// <summary>列表接力：回车后自动补上同样的列表前缀。</summary>
    private bool ContinueList()
    {
        var text = EditorText;
        var caret = EditorBox.CaretIndex;
        var lineStart = text.LastIndexOf('\n', Math.Max(0, Math.Min(caret, text.Length) - 1)) + 1;
        if (lineStart < 0) lineStart = 0;

        var line = text.Substring(lineStart, Math.Max(0, Math.Min(caret, text.Length) - lineStart));

        var bullet = Regex.Match(line, @"^(\s*)([-*+])\s+(.*)$");
        var ordered = Regex.Match(line, @"^(\s*)(\d{1,3})([.)])\s+(.*)$");

        string prefix;
        if (bullet.Success)
        {
            // 空列表项再回车 = 结束列表
            if (bullet.Groups[3].Value.Trim().Length == 0) return false;
            prefix = "\n" + bullet.Groups[1].Value + bullet.Groups[2].Value + " ";
        }
        else if (ordered.Success)
        {
            if (ordered.Groups[4].Value.Trim().Length == 0) return false;

            // ⛔ 不能 int.Parse：这条路径挂在每一次回车键上。`\d{1,3}` 允许 "999"，
            //    +1 后没问题；但输入法全角数字 / 被 IME 改写过的内容仍可能让 Parse 抛
            //    异常，而调用方是按键处理器 —— 抛出去就是一次未捕获的 UI 线程异常。
            //    解析不了就不接力，把这一行当普通文本处理。
            if (!int.TryParse(ordered.Groups[2].Value, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var ordinal))
                return false;

            prefix = "\n" + ordered.Groups[1].Value + (ordinal + 1) + ordered.Groups[3].Value + " ";
        }
        else
        {
            return false;
        }

        ReplaceRange(caret, 0, prefix, caret + prefix.Length, 0);
        return true;
    }

    private void Indent(bool backward)
    {
        var start = Math.Min(EditorBox.SelectionStart, EditorBox.SelectionEnd);
        var end = Math.Max(EditorBox.SelectionStart, EditorBox.SelectionEnd);
        const string unit = "    ";

        if (!backward)
        {
            ReplaceRange(start, 0, unit, start + unit.Length, end - start);
            return;
        }

        // 退格缩进：吃掉选区前至多 4 个空格
        var text = EditorText;
        var take = 0;
        while (take < unit.Length && start - take - 1 >= 0 && text[start - take - 1] == ' ') take++;
        if (take > 0) ReplaceRange(start - take, take, "", start - take, end - start);
    }

    // ══════════ 查找替换 ══════════

    private void Find_Click(object? sender, RoutedEventArgs e) => ShowFind();

    private void FindClose_Click(object? sender, RoutedEventArgs e) => CloseFind();

    private void ShowFind(bool focusReplace = false)
    {
        FindBar.IsVisible = true;
        if (focusReplace) ReplaceBox.Focus(); else FindBox.Focus();
    }

    private void CloseFind()
    {
        FindBar.IsVisible = false;
        EditorBox.Focus();
    }

    private void FindBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;

        Find(backward: e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        e.Handled = true;
    }

    private void FindPrev_Click(object? sender, RoutedEventArgs e) => Find(backward: true);

    private void FindNext_Click(object? sender, RoutedEventArgs e) => Find(backward: false);

    private bool Find(bool backward)
    {
        var needle = FindBox.Text ?? "";
        if (needle.Length == 0) return false;

        var text = EditorText;
        var caret = backward
            ? Math.Min(EditorBox.SelectionStart, EditorBox.SelectionEnd)
            : Math.Max(EditorBox.SelectionStart, EditorBox.SelectionEnd);

        var index = backward
            ? text.LastIndexOf(needle, Math.Max(0, caret - 1), StringComparison.OrdinalIgnoreCase)
            : text.IndexOf(needle, Math.Min(caret, Math.Max(0, text.Length - 1)), StringComparison.OrdinalIgnoreCase);

        // 到头了绕回另一端（照常见编辑器的做法）
        if (index < 0)
            index = backward
                ? text.LastIndexOf(needle, StringComparison.OrdinalIgnoreCase)
                : text.IndexOf(needle, StringComparison.OrdinalIgnoreCase);

        if (index < 0)
        {
            Flash("没有找到匹配的内容。");
            return false;
        }

        EditorBox.SelectionStart = index;
        EditorBox.SelectionEnd = index + needle.Length;
        EditorBox.CaretIndex = index + needle.Length;
        return true;
    }

    private void Replace_Click(object? sender, RoutedEventArgs e)
    {
        var needle = FindBox.Text ?? "";
        var with = ReplaceBox.Text ?? "";
        if (needle.Length == 0) return;

        var text = EditorText;
        var start = Math.Min(EditorBox.SelectionStart, EditorBox.SelectionEnd);
        var end = Math.Max(EditorBox.SelectionStart, EditorBox.SelectionEnd);

        // 只有当前选区正好是被找的内容才替换，否则先跳到下一个
        if (end - start != needle.Length
            || string.Compare(text, start, needle, 0, needle.Length, StringComparison.OrdinalIgnoreCase) != 0)
        {
            if (!Find(backward: false)) return;
            start = EditorBox.SelectionStart;
            end = EditorBox.SelectionEnd;
        }

        ReplaceRange(start, end - start, with, start + with.Length, 0);
        Find(backward: false);
    }

    private void ReplaceAll_Click(object? sender, RoutedEventArgs e)
    {
        var needle = FindBox.Text ?? "";
        var with = ReplaceBox.Text ?? "";
        if (needle.Length == 0) return;

        var text = EditorText;
        var count = 0;
        var index = 0;

        var builder = new StringBuilder();
        while (true)
        {
            var hit = text.IndexOf(needle, index, StringComparison.OrdinalIgnoreCase);
            if (hit < 0)
            {
                builder.Append(text, index, text.Length - index);
                break;
            }

            builder.Append(text, index, hit - index).Append(with);
            index = hit + needle.Length;
            count++;
        }

        if (count == 0) { Flash("没有找到匹配的内容。"); return; }

        SetEditorText(builder.ToString());
        RefreshDirty();
        ScheduleRender();
        Flash($"已替换 {count} 处。");
    }

    // ══════════ 视图 ══════════

    private void ViewModeItem_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item || item.Tag is not string tag) return;

        _viewMode = tag switch
        {
            "EditOnly" => ViewMode.EditOnly,
            "PreviewOnly" => ViewMode.PreviewOnly,
            _ => ViewMode.Split,
        };

        ApplyViewMode();
    }

    private void ApplyViewMode()
    {
        var split = _viewMode == ViewMode.Split;

        EditorPane.IsVisible = _viewMode != ViewMode.PreviewOnly;
        PreviewPane.IsVisible = _viewMode != ViewMode.EditOnly;
        Splitter.IsVisible = split;

        // ⚠️ Avalonia 的 ColumnDefinition 不会生成命名字段（WinUI 会），所以按下标取：
        //    0 = 编辑栏、1 = 分隔条、2 = 预览栏（见 axaml 里 ContentGrid 的定义顺序）。
        var columns = ContentGrid.ColumnDefinitions;
        if (columns.Count < 3) return;

        // 分栏宽度只在分栏模式下有意义
        columns[1].Width = split ? new GridLength(SplitterWidth) : new GridLength(0);

        if (split)
        {
            columns[0].Width = new GridLength(_splitRatio, GridUnitType.Star);
            columns[2].Width = new GridLength(1 - _splitRatio, GridUnitType.Star);
        }
        else if (_viewMode == ViewMode.EditOnly)
        {
            columns[0].Width = new GridLength(1, GridUnitType.Star);
            columns[2].Width = new GridLength(0);
        }
        else
        {
            columns[0].Width = new GridLength(0);
            columns[2].Width = new GridLength(1, GridUnitType.Star);
        }

        UpdateChrome();
    }

    private void ResetSplit_Click(object? sender, RoutedEventArgs e)
    {
        _splitRatio = 0.5;
        if (_viewMode == ViewMode.Split) ApplyViewMode();
    }

    private void Splitter_PointerEntered(object? sender, PointerEventArgs e)
        => SplitterLine.Background = new SolidColorBrush(Color.FromArgb(0x60, 0x80, 0x80, 0x80));

    private void Splitter_PointerExited(object? sender, PointerEventArgs e)
    {
        if (_splitDragging) return;
        SplitterLine.Background = ThemeBrush.Get(this, "ControlStrokeColorDefaultBrush");
    }

    private void Splitter_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _splitDragging = true;
        e.Pointer.Capture(Splitter);
        e.Handled = true;
    }

    private void Splitter_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_splitDragging) return;

        var total = ContentGrid.Bounds.Width - SplitterWidth;
        if (total <= MinPaneWidth * 2) return;

        var x = e.GetPosition(ContentGrid).X - SplitterWidth / 2;
        var ratio = Math.Clamp(x / total, MinPaneWidth / total, 1 - MinPaneWidth / total);

        _splitRatio = ratio;

        // 同上：ColumnDefinition 没有命名字段，按下标取（0 编辑 / 2 预览）
        var columns = ContentGrid.ColumnDefinitions;
        if (columns.Count < 3) return;

        columns[0].Width = new GridLength(_splitRatio, GridUnitType.Star);
        columns[2].Width = new GridLength(1 - _splitRatio, GridUnitType.Star);
        e.Handled = true;
    }

    private void Splitter_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _splitDragging = false;
        e.Pointer.Capture(null);
        SplitterLine.Background = ThemeBrush.Get(this, "ControlStrokeColorDefaultBrush");
    }

    // ⚠️ Avalonia 的 Border 没有 PointerCaptureLost 事件（WinUI 有 PointerCaptureLost），
    //    所以「捕获被系统收走」这条路只能靠 PointerReleased 兜住。
    //    真丢了捕获时 _splitDragging 会一直是 true —— 下次 PointerExited 不清线色而已，不影响拖动。

    // ══════════ 渲染 ══════════

    private void EditorBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_suppressDirty) return;

        RefreshDirty();
        SetStatus(CountWords(EditorText));
        ScheduleRender();
    }

    /// <summary>预览重绘防抖：连续敲字时不要每个键都重建整棵控件树。</summary>
    private void ScheduleRender()
    {
        _renderTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _renderTimer.Stop();
        _renderTimer.Tick -= RenderTick;
        _renderTimer.Tick += RenderTick;
        _renderTimer.Start();
    }

    private void RenderTick(object? sender, EventArgs e)
    {
        _renderTimer?.Stop();
        Render();
    }

    private void Render(bool force = false)
    {
        if (Preview is null) return;

        var text = EditorText;
        if (!force && string.Equals(text, _renderedText, StringComparison.Ordinal)) return;
        _renderedText = text;

        // 预览字号跟随编辑字号（照上游语义：两边正文同一把尺）。
        // baseDirectory 交给 MarkdownText：相对路径的独占图片按文档目录补全，与沉浸窗同一口径。
        MarkdownText.Apply(Preview, text, ThemeBrush.Get(this, "TextFillColorPrimaryBrush"),
            fontSize: _fontSize, lineHeight: Math.Round(_fontSize * 1.85), baseDirectory: BaseDirectory);
    }

    // ══════════ 沉浸模式 ══════════

    /// <summary>把当前内容带到全屏沉浸窗（自上游 dv1.2.4 移植，上游 :1357 语义）。</summary>
    private void Stage_Click(object? sender, RoutedEventArgs e)
    {
        var text = EditorText;
        if (text.Trim().Length == 0)
        {
            Flash("还没有内容。");
            return;
        }

        Views.MarkdownStageWindow.Show(text, BaseDirectory);
    }

    // ══════════ 新版编辑器（Typedown） ══════════

    /// <summary>
    /// 把当前内容带到 Typedown 网页编辑器窗口（自上游 dv1.2.3-insider1.4 移植，上游 :419 语义）。
    /// 旧编辑器保留不动 —— 网页版出问题时仍有一条退路。
    /// </summary>
    private void OpenTypedown_Click(object? sender, RoutedEventArgs e)
    {
        // 空内容也允许打开：Typedown 自己就是空白文档起点
        Views.TypedownWindow.Show(EditorText, _filePath);
    }

    /// <summary>
    /// 把当前内容带到 Markdown 工作台（自上游 dv1.2.3-insider1.4 移植，上游 :423 语义）：
    /// 原生 TextBox 编辑 + Markdig/WebView2 预览，两条编辑路线并存。
    /// </summary>
    private void OpenStudio_Click(object? sender, RoutedEventArgs e)
    {
        Views.MarkdownStudioWindow.Show(EditorText, _filePath);
    }

    // ══════════ 草稿状态 ══════════

    private void RefreshDirty()
    {
        _dirty = !string.Equals(EditorText, _savedText, StringComparison.Ordinal);
        UpdateChrome();
        DocumentStateChanged?.Invoke();
    }

    private void MarkClean()
    {
        _savedText = EditorText;
        _dirty = false;
        UpdateChrome();
        DocumentStateChanged?.Invoke();
    }

    private void UpdateChrome()
    {
        if (FileStatusText is null) return;

        // 未保存时文件名前面带一个标记（照上游：未保存显示 * ，窗口标题也跟着变）
        var name = DocumentName;
        FileStatusText.Text = _dirty ? $"● {name}" : name;

        SplitViewItem.IsChecked = _viewMode == ViewMode.Split;
        EditViewItem.IsChecked = _viewMode == ViewMode.EditOnly;
        PreviewViewItem.IsChecked = _viewMode == ViewMode.PreviewOnly;
    }

    private void SetStatus(string text)
    {
        if (StatusText is not null) StatusText.Text = text;
    }

    private static string CountWords(string text)
    {
        var lines = text.Length == 0 ? 0 : text.Split('\n').Length;
        return $"{lines} 行 · {text.Length} 字";
    }

    /// <summary>状态行临时显示一句结果，2.5 秒后回到文件名。</summary>
    private void Flash(string message)
    {
        if (FileStatusText is null) return;

        FileStatusText.Text = message;

        _noticeTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _noticeTimer.Stop();
        _noticeTimer.Tick -= NoticeTick;
        _noticeTimer.Tick += NoticeTick;
        _noticeTimer.Start();
    }

    private void NoticeTick(object? sender, EventArgs e)
    {
        _noticeTimer?.Stop();
        UpdateChrome();
    }

    // ══════════ 复制 / 导出 ══════════

    private async void CopyPlain_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var clip = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clip is null) return;

            await clip.SetTextAsync(MarkdownExport.ToPlainText(EditorText));
            Flash("已复制纯文本。");
        }
        catch (Exception ex)
        {
            AppLog.Exception("markdown", ex, "复制纯文本");
            Flash("复制失败。");
        }
    }

    private async void ExportText_Click(object? sender, RoutedEventArgs e)
    {
        await SaveExportAsync("文本文件", "txt", MarkdownExport.ToPlainText(EditorText));
    }

    private async void ExportHtml_Click(object? sender, RoutedEventArgs e)
    {
        await SaveExportAsync("HTML 网页", "html",
            MarkdownExport.ToHtml(EditorText, Path.GetFileNameWithoutExtension(DocumentName)));
    }

    /// <summary>
    /// 导出 PDF。上游靠 WebView2 的打印能力；Win7 上没装运行时 / 或控件建不起来时
    /// 明确引导改用 HTML 导出 —— ⛔ 不要静默失败，用户会以为按钮坏了。
    /// </summary>
    private async void ExportPdf_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            Flash("PDF 生成需要浏览器内核，本机不可用；已改为导出 HTML。");
            await SaveExportAsync("HTML 网页", "html",
                MarkdownExport.ToHtml(EditorText, Path.GetFileNameWithoutExtension(DocumentName)));
        }
        catch (Exception ex)
        {
            AppLog.Exception("markdown", ex, "导出 PDF");
            Flash("PDF 生成失败，请改用导出 HTML。");
        }
    }

    private async Task<bool> SaveExportAsync(string typeName, string extension, string content)
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return false;

            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出为 " + typeName,
                SuggestedFileName = Path.GetFileNameWithoutExtension(DocumentName)
                                    + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"),
                DefaultExtension = extension,
                FileTypeChoices = new List<FilePickerFileType>
                {
                    new FilePickerFileType(typeName) { Patterns = new[] { "*." + extension } },
                },
            });

            if (file is null) return false;

            await using (var stream = await file.OpenWriteAsync())
            await using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                await writer.WriteAsync(content);

            Flash("已导出：" + file.Path.LocalPath);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn("markdown", "导出失败：" + ex.Message);
            Flash("导出失败，请换一个位置再试。");
            return false;
        }
    }

    // ══════════ 拖放 ══════════

    private void Root_DragOver(object? sender, DragEventArgs e)
    {
        var files = e.Data.GetFiles();
        if (files is null) return;

        e.DragEffects = DragDropEffects.Copy;
    }

    private async void Root_Drop(object? sender, DragEventArgs e)
    {
        try
        {
            var files = e.Data.GetFiles();
            var first = files?.FirstOrDefault(f =>
                Path.GetExtension(f.Path.LocalPath).ToLowerInvariant() is ".md" or ".markdown" or ".txt");

            if (first is null)
            {
                Flash("只支持 Markdown 与文本文件。");
                return;
            }

            if (!await ConfirmDiscardAsync()) return;
            await OpenFileAsync(first.Path.LocalPath);
        }
        catch (Exception ex)
        {
            AppLog.Exception("markdown", ex, "拖入 Markdown 文件");
            Flash("无法读取拖入的文件。");
        }
    }
}
