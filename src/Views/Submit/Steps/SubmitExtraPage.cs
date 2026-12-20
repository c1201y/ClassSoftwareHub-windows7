using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Views.Submit.Steps;

/// <summary>
/// 第 4 步：补充信息（自上游 dv1.2.2 移植，2026-11-14）。
/// 整页选填，不实现 <see cref="ISubmitStep"/> —— 没有可拦住前进的条件。
///
/// <para>
/// ⚠️ 移植说明：上游是 XAML + <c>x:Bind Draft.Website</c> 双向绑定；
/// Avalonia 这边改成**代码建控件 + 绑定到 <see cref="SubmitDraft"/>**（实现 INotifyPropertyChanged），
/// 双向绑定语义与上游一致：在页面上改，草稿立刻跟着变，翻页再回来时值还在。
/// </para>
///
/// <para>
/// 应用预览图区块（自上游 dv1.2.4 移植）：「上传预览图」走 <see cref="OssUpload"/> 的
/// Preview purpose，先用 <see cref="PreviewImageProbe"/> 本地预检，成功地址写进
/// <see cref="SubmitDraft.Previews"/>，提交时作为 previews[] 发送。列表按上游 AGENTS.md §1 的
/// 特批视觉规则用 StackPanel + 逐项 Border 手拼，不用 ListView。
/// </para>
/// </summary>
public sealed partial class SubmitExtraPage : UserControl
{
    private readonly SubmitDraft _draft;

    /// <summary>输入框的延迟绑定收集器（见 <see cref="DeferredBindings"/>）。</summary>
    private readonly DeferredBindings _bindings = new();

    private Button? _previewUploadButton;
    private ProgressBar? _previewBar;
    private TextBlock? _previewHint;
    private StackPanel? _previewList;

    /// <summary>预览图上传中（按钮是「取消上传」）。自上游 dv1.2.5 对齐，V14。</summary>
    private bool _previewBusy;
    private CancellationTokenSource? _previewCts;

    public SubmitExtraPage()
    {
        _draft = SubmitSession.Current?.Draft ?? SubmitDraft.CreateEmpty();

        AttachedToVisualTree += (_, _) => _bindings.Flush();
        BuildUi();
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _bindings.Clear();
    }

    private void BuildUi()
    {
        var panel = new StackPanel { Width = 600, Spacing = 14, HorizontalAlignment = HorizontalAlignment.Center };

        panel.Children.Add(Header("补充信息", "以下内容全部选填，可直接进入下一步。"));

        // 官网 / GitHub
        panel.Children.Add(TwoColumns(
            Field("官网地址（选填）", "https://…", _draft, nameof(SubmitDraft.Website), 0, bindings: _bindings),
            Field("GitHub 仓库（选填）", "https://github.com/…", _draft, nameof(SubmitDraft.Github), 1, bindings: _bindings)));

        // 开发者 / 开源协议（自上游 dv1.2.1 移植的两项）
        panel.Children.Add(TwoColumns(
            Field("开发者（选填）", "个人或团队名称", _draft, nameof(SubmitDraft.Author), 0, bindings: _bindings),
            Field("开源协议（选填）", "如 MIT、GPL-3.0", _draft, nameof(SubmitDraft.License), 1, bindings: _bindings)));

        panel.Children.Add(Field("提示条（选填）",
            "显示在下载区上方的提示，适合更新频繁、直链易失效的软件",
            _draft, nameof(SubmitDraft.Notice), -1, multiline: true, bindings: _bindings));

        panel.Children.Add(Field("应用商店地址（选填）",
            "填写后会额外显示一张「商店下载」卡片",
            _draft, nameof(SubmitDraft.Store), -1, bindings: _bindings));

        var sort = Field("排序值（选填）", "数字越小越靠前，留空排最后",
            _draft, nameof(SubmitDraft.Sort), -1, bindings: _bindings);
        sort.Width = 200;
        sort.HorizontalAlignment = HorizontalAlignment.Left;
        panel.Children.Add(sort);

        panel.Children.Add(BuildPreviewSection());

        Content = new ScrollViewer
        {
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Content = new Grid
            {
                Margin = new Thickness(24, 28, 24, 24),
                Children = { panel },
            },
        };
    }

    // ── 应用预览图（自上游 dv1.2.4 移植） ────────────────────────────────

    /// <summary>预览图区块：标题、说明、上传按钮 + 进度条、状态行、已传列表。</summary>
    private Control BuildPreviewSection()
    {
        var section = new StackPanel { Spacing = 8 };

        section.Children.Add(new TextBlock
        {
            Text = "应用预览图（选填，最多 5 张）",
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
        });
        section.Children.Add(new TextBlock
        {
            Text = "仅支持 PNG、JPEG、WebP、GIF、BMP；单张不超过 5 MB、最长边 8192px、总像素不超过 4000 万。上传后请在 15 分钟内提交。",
            FontSize = 12,
            Opacity = 0.65,
            TextWrapping = TextWrapping.Wrap,
        });

        var uploadButton = new Button { Content = "上传预览图" };
        uploadButton.Click += async (_, _) => await PreviewUpload_ClickAsync();
        _previewUploadButton = uploadButton;

        var bar = new ProgressBar
        {
            Height = 4,
            Minimum = 0,
            Maximum = 1,
            IsVisible = false,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _previewBar = bar;

        var topRow = new Grid();
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topRow.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(bar, 1);
        bar.Margin = new Thickness(10, 0, 0, 0);
        topRow.Children.Add(uploadButton);
        topRow.Children.Add(bar);
        section.Children.Add(topRow);

        var hint = new TextBlock
        {
            FontSize = 12,
            Opacity = 0.65,
            IsVisible = false,
            TextWrapping = TextWrapping.Wrap,
        };
        _previewHint = hint;
        section.Children.Add(hint);

        var list = new StackPanel { Spacing = 6 };
        _previewList = list;
        section.Children.Add(list);

        RefreshPreviewList();
        return section;
    }

    /// <summary>选文件 → 逐张预检 → 逐张上传，成功地址写进草稿（照上游 SubmitExtraPage.xaml.cs:44-135）。</summary>
    private async Task PreviewUpload_ClickAsync()
    {
        // 上传中这颗按钮是「取消」：当前这张立即断，剩下几张不再继续（自上游 dv1.2.5 对齐，V14）
        if (_previewBusy)
        {
            try { _previewCts?.Cancel(); } catch { /* 已结束 / 已释放就当无事发生 */ }
            return;
        }

        var top = TopLevel.GetTopLevel(this);
        if (top is null) return;

        var picked = await FilePickerCompat.PickFilesAsync(
            top, "选择预览图", allowMultiple: true,
            new List<FilePickerFileType> { SubmitUpload.Filters.Images });
        if (picked.Files.Count == 0) return;
        if (picked.Error is not null)
        {
            ShowPreviewHint(picked.Error, error: true);
            return;
        }

        if (_draft.Previews.Count + picked.Files.Count > SubmitDraft.MaxPreviews)
        {
            ShowPreviewHint($"最多 5 张预览图，当前已有 {_draft.Previews.Count} 张。", error: true);
            return;
        }

        var paths = new List<string>();
        foreach (var path in picked.Files)
        {
            var problem = PreviewImageProbe.Validate(path);
            if (problem is not null)
            {
                ShowPreviewHint($"{Path.GetFileName(path)}：{problem}", error: true);
                return;
            }
            paths.Add(path);
        }
        if (paths.Count == 0) return;

        _previewBusy = true;
        _previewCts = new CancellationTokenSource();
        var previewCts = _previewCts;   // 闭包捕获局部变量，避免 finally 里置 null 后解引用告警
        if (_previewUploadButton is { } btn)
        {
            btn.IsEnabled = true;
            btn.Content = "取消上传";
        }
        if (_previewBar is { } bar)
        {
            bar.IsVisible = true;
            bar.Value = 0;
            bar.IsIndeterminate = true;
        }
        if (_previewHint is { } hintBox)
        {
            hintBox.IsVisible = true;
            hintBox.Text = "正在准备上传…";
        }

        try
        {
            foreach (var path in paths)
            {
                if (previewCts.IsCancellationRequested) break;

                var meter = new UploadFeedback.Meter();
                var progress = new Progress<UploadProgress>(p =>
                {
                    if (_previewBar is { } bar2)
                    {
                        bar2.IsIndeterminate = false;
                        bar2.Value = p.Fraction;
                    }
                    if (_previewHint is { } hintBox2)
                        hintBox2.Text = $"{Path.GetFileName(path)}：{meter.Format(p)}";
                });

                // 阶段回调从线程池线程回来，先回 UI 线程再改控件
                var token = previewCts.Token;
                var result = await OssUpload.UploadAsync(path, OssPurpose.Preview, progress,
                    token,
                    (text, indeterminate) => SubmitUpload.RunStage((t, i) =>
                    {
                        if (_previewHint is { } hintBox3) hintBox3.Text = $"{Path.GetFileName(path)}：{t}";
                        if (_previewBar is { } bar3) bar3.IsIndeterminate = i;
                    }, text, indeterminate));
                if (!_draft.Previews.Contains(result.Url)) _draft.Previews.Add(result.Url);

                if (_previewHint is { } hintBox4)
                    hintBox4.Text = result.OrphanMinutes > 0
                        ? $"已上传 {_draft.Previews.Count} 张，请在 {result.OrphanMinutes} 分钟内完成提交，否则会被自动清理。"
                        : $"已上传 {_draft.Previews.Count} 张。";
                RefreshPreviewList();
            }

            if (previewCts.IsCancellationRequested)
                ShowPreviewHint("已取消上传，未传完的预览图可以重新选择再传。", error: false);
        }
        catch (OssUploadException ex)
        {
            // 用户点了「取消上传」时 OssUpload 抛的是 Aborted：这条按「可重新选择」提示，
            // 与上面循环后的检查同一句口径（V14）。
            ShowPreviewHint(
                ex.Code == OssUploadErrorCode.Aborted
                    ? "已取消上传，未传完的预览图可以重新选择再传。"
                    : PreviewErrorText(ex),
                error: ex.Code != OssUploadErrorCode.Aborted);
            AppLog.Warning("submit", $"上传失败｜用途={OssPurpose.Preview}｜{ex.Code}｜{ex.Message}");
        }
        catch (Exception ex)
        {
            ShowPreviewHint("上传失败：" + ex.Message, error: true);
            AppLog.Exception("submit", ex, "预览图上传失败");
        }
        finally
        {
            _previewBusy = false;
            try { _previewCts?.Dispose(); } catch { /* 已释放 */ }
            _previewCts = null;
            if (_previewBar is { } bar3)
            {
                bar3.IsVisible = false;
                bar3.IsIndeterminate = false;
            }
            if (_previewUploadButton is { } button)
            {
                button.IsEnabled = true;
                button.Content = _draft.Previews.Count >= SubmitDraft.MaxPreviews ? "已满 5 张" : "上传预览图";
            }
        }
    }

    /// <summary>预览图上传失败的文案（比通用文案多一条「图片超过上限，请压缩后重试」）。</summary>
    private static string PreviewErrorText(OssUploadException ex)
        => ex.Code == OssUploadErrorCode.TooLarge
            ? "图片超过上限，请压缩后重试。"
            : SubmitUpload.DescribeError(ex);

    /// <summary>移除一张已传的预览图。</summary>
    private void PreviewRemove_Click(string url)
    {
        _draft.Previews.Remove(url);
        RefreshPreviewList();
        ShowPreviewHint("已移除这张预览图。", error: false);
    }

    /// <summary>重建已传列表；按上游 AGENTS.md §1 特批：StackPanel + 逐项 Border 短行，不用 ListView。</summary>
    private void RefreshPreviewList()
    {
        if (_previewList is null || _previewUploadButton is null) return;

        _previewList.Children.Clear();
        // 上传期间按钮是「取消上传」，别被列表刷新改回「上传预览图」
        if (!_previewBusy)
            _previewUploadButton.Content = _draft.Previews.Count >= SubmitDraft.MaxPreviews ? "已满 5 张" : "上传预览图";

        foreach (var url in _draft.Previews)
        {
            var image = new Image
            {
                Width = 120,
                Height = 68,
                Stretch = Stretch.UniformToFill,
            };
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                try { image.Source = new Bitmap(uri.AbsoluteUri); }
                catch { /* 加载失败就留空，不影响列表 */ }
            }

            var text = new TextBlock
            {
                Text = url,
                FontSize = 11,
                Opacity = 0.65,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 340,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var remove = new Button { Content = "删除", VerticalAlignment = VerticalAlignment.Center };
            remove.Click += (_, _) => PreviewRemove_Click(url);

            var body = new Grid();
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            text.Margin = new Thickness(10, 0, 0, 0);   // Avalonia Grid 没有 ColumnSpacing，用左列外边距代替
            Grid.SetColumn(text, 1);
            Grid.SetColumn(remove, 2);
            body.Children.Add(image);
            body.Children.Add(text);
            body.Children.Add(remove);

            _previewList.Children.Add(new Border
            {
                Padding = new Thickness(8),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                BorderBrush = ThemeBrush.Get(this, "CardStrokeColorDefaultBrush"),
                Child = body,
            });
        }
    }

    /// <summary>状态行提示（上游的 ShowHint；Avalonia 侧直接改 TextBlock）。</summary>
    private void ShowPreviewHint(string message, bool error)
    {
        if (_previewHint is null) return;
        _previewHint.Text = message;
        _previewHint.Opacity = error ? 0.85 : 0.65;
        _previewHint.IsVisible = true;
    }

    // ── 小工具（本向导内几个页面共用） ──────────────────────────────────

    /// <summary>标题 + 一行说明。</summary>
    internal static Control Header(string title, string? subtitle)
    {
        var stack = new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 0, 2) };
        stack.Children.Add(new TextBlock { Text = title, FontSize = 24, FontWeight = Avalonia.Media.FontWeight.SemiBold });

        if (!string.IsNullOrEmpty(subtitle))
            stack.Children.Add(new TextBlock
            {
                Text = subtitle,
                FontSize = 13,
                Opacity = 0.65,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            });

        return stack;
    }

    /// <summary>
    /// 一个「标签 + 输入框」字段，双向绑定到草稿的同名属性。
    /// <paramref name="column"/> 为 -1 时表示占满一行。
    /// </summary>
    internal static StackPanel Field(
        string label, string? placeholder, SubmitDraft draft, string property, int column,
        bool multiline = false, DeferredBindings? bindings = null)
    {
        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(new TextBlock { Text = label, FontSize = 12.5, Opacity = 0.75 });

        var box = new TextBox
        {
            Watermark = placeholder,
            AcceptsReturn = multiline,
            TextWrapping = multiline ? Avalonia.Media.TextWrapping.Wrap : Avalonia.Media.TextWrapping.NoWrap,
            MinHeight = multiline ? 72 : 0,
        };

        // 双向：草稿 → 控件（首次铺值），控件 → 草稿。
        // ⚠️ 订阅要等进树之后才生效，见 DeferredBindings 的说明。
        box.Text = draft.GetType().GetProperty(property)?.GetValue(draft) as string ?? "";

        void Apply(string? text)
        {
            try { draft.GetType().GetProperty(property)?.SetValue(draft, text ?? ""); }
            catch { /* 字段名写错不该带走界面 */ }
        }

        if (bindings is not null) TextBoxBinding.Bind(bindings, box, Apply);
        else box.TextChanged += (_, _) => Apply(box.Text);

        stack.Children.Add(box);

        if (column >= 0)
        {
            Grid.SetColumn(stack, column);
            stack.Margin = new Thickness(column == 0 ? 0 : 0, 0, 0, 0);
        }

        return stack;
    }

    /// <summary>两列布局（Avalonia 的 Grid 没有 ColumnSpacing，用右列外边距代替）。</summary>
    internal static Grid TwoColumns(Control left, Control right)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition());

        Grid.SetColumn(left, 0);
        Grid.SetColumn(right, 1);
        right.Margin = new Thickness(12, 0, 0, 0);

        grid.Children.Add(left);
        grid.Children.Add(right);
        return grid;
    }
}
