using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.Services.Docs;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// 电教指南库列表页（需求 15）。
///
/// <para>
/// 这一页只读**清单**（标题 / 作者 / 简介 / 标签），正文要等点开某篇时才用到 ——
/// 见 <see cref="DocLibrary"/> 的两层缓存说明。
/// </para>
/// <para>
/// 两个来源（2026-11-28）：ClassSoftwareHub 官方文档（桌面端仓库）与 CNEL 电教委员指南
/// （<see cref="CnelDocs"/>）。来源在搜索框右侧的下拉弹窗里切换，列表与搜索都只查当前来源。
/// </para>
/// <para>
/// CNEL 的正文按 0.12.2.1 这种编号书写，但接口给的 <c>chapter</c> 层级不齐（大章与小节混在同一个字段），
/// 所以左侧章节树在这里**按编号重建**：先归到顶层章（第零章…【EXTRA】第四章 / 附录 / 【Community】），
/// 再按 chapter 分小节，最后按标题里的编号做自然排序。详见 <see cref="BuildGroups"/>。
/// </para>
/// <para>
/// ⚠️ 移植说明（WinUI → Avalonia）：
/// <list type="bullet">
///   <item>原版 <c>TreeView + TreeViewNode</c> → 本页用「ScrollViewer + StackPanel + 代码生成的缩进行」
///         等价实现（Avalonia 的 TreeView 只对已展开、已生成的节点生效，而这里需要展开状态与选中范围
///         分别维护）；行内容照上游模板：图标 + 标题 + 右侧计数。</item>
///   <item>原版 <c>DispatcherQueue.TryEnqueue</c> → <c>Avalonia.Threading.Dispatcher.UIThread.Post</c>。</item>
///   <item>原版 <c>GridView + ItemsWrapGrid</c> → <c>ItemsControl + WrapPanel</c>，卡片宽度写进 Tag
///         （同 SoftwarePage.FitCards）；点击改 <c>Tapped</c> 冒泡。</item>
///   <item>原版 <c>Frame.Navigate</c> → 从可视图树向上找宿主 <see cref="Frame"/>。</item>
/// </list>
/// </para>
/// </summary>
public sealed partial class DocLibraryPage : PageBase
{
    private bool _syncing;

    /// <summary>正在程序性重建章节树：此时的点击回调不是用户点的。</summary>
    private bool _buildingTree;

    /// <summary>当前来源（<see cref="DocArticle.SourceOfficial"/> / <see cref="DocArticle.SourceCnel"/>）。</summary>
    private string _source = DocArticle.SourceOfficial;

    /// <summary>当前浏览范围（"all"、某个章 / 小节节点）；从文章页回来时靠它恢复选中。</summary>
    private string _scopeKey = "all";
    private IReadOnlyList<DocArticle> _scope = Array.Empty<DocArticle>();

    /// <summary>上次建树时的清单指纹：清单没变就不再重建（保住展开状态与滚动位置）。</summary>
    private string _treeSignature = "";

    /// <summary>已展开节点的 Key（重建树时照原样恢复）。</summary>
    private readonly HashSet<string> _expanded = new(StringComparer.Ordinal);

    public DocLibraryPage()
    {
        InitializeComponent();

        // ⚠️ 宽度一变就重算卡片宽度（宽屏两列 / 窄屏一列）；Tag 初值在 XAML 里是字符串，
        //    这里先钉成 double，免得模板绑定 Width 时类型不对。
        //    挂 CardScroll（可视区）而不是 CardGrid：内层 ItemsControl 的宽度由外层 ScrollViewer 定，
        //    ScrollViewer 一量出来就能拿到真实可用宽度（首帧 CardGrid 可能还没布局）。
        CardGrid.Tag = 440d;
        CardScroll.SizeChanged += CardGrid_SizeChanged;
    }

    public override void OnNavigatedTo(object? parameter)
    {
        base.OnNavigatedTo(parameter);

        // 左侧目录是现算的（DocLibrary.Articles），后台同步回新清单时得跟着重建
        DocLibrary.Changed -= OnDocsChanged;
        DocLibrary.Changed += OnDocsChanged;

        UpdateSourceChrome();
        Rebuild();
        _ = SyncAsync(force: false);

        // 首次进入电教指南库时顺带把 CNEL 缓存好（之后由 DocLibrary 的 3 天节流兜住）
        if (DocLibrary.Articles.All(a => !a.IsCnel))
            _ = DocLibrary.SyncCnelAsync();
    }

    public override void OnNavigatedFrom()
    {
        base.OnNavigatedFrom();
        DocLibrary.Changed -= OnDocsChanged;
    }

    /// <summary>后台（CNEL 预取）把清单补进本机时刷新树与卡片。</summary>
    private void OnDocsChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
    {
        if (_syncing) return;
        Rebuild();
    });

    // ── 来源切换 ────────────────────────────────────────────────

    /// <summary>切到官方文档：只过滤本地清单，不联网。</summary>
    private void SourceOfficial_Click(object? sender, RoutedEventArgs e) =>
        SetSource(DocArticle.SourceOfficial);

    /// <summary>切到 CNEL：首次切过去时触发一次同步（三天内只拉一次）。</summary>
    private void SourceCnel_Click(object? sender, RoutedEventArgs e) =>
        SetSource(DocArticle.SourceCnel);

    private void SetSource(string source)
    {
        if (_source == source) return;

        _source = source;
        _scopeKey = "all";
        SetStatus("");
        UpdateSourceChrome();
        Rebuild();
        _ = SyncAsync(force: false);
    }

    private void SetStatus(string text)
    {
        StatusText.Text = text;
        StatusText.IsVisible = text.Length > 0;
    }

    private void UpdateSourceChrome()
    {
        var cnel = IsCurrentSourceCnel;

        SubtitleText.Text = cnel
            ? "CNEL 电教委员指南：大屏与电脑维护的经验教程"
            : "电脑优化与使用技巧的图文教程";
        SourceButtonText.Text = cnel ? "CNEL 电教委员指南" : "官方文档";
        // CNEL 的文章不能投稿到本站仓库：条目本身在来源站，投稿按钮收起（照上游）
        SubmitButton.IsVisible = !cnel;

        // 官方文档没有章节，树整栏收起，把宽度全给卡片
        BodyGrid.ColumnDefinitions[0].Width = cnel ? new GridLength(300) : new GridLength(0);
        TreePane.IsVisible = cnel;

        // ⚠️ Avalonia 的 MenuFlyout 菜单项不在命名作用域里（x:Name 不生成字段）；
        //    勾选态交给 MenuFlyout 自己按 GroupName 管理，这里只改按钮文案与过滤结果。
    }

    private bool IsCurrentSourceCnel =>
        string.Equals(_source, DocArticle.SourceCnel, StringComparison.OrdinalIgnoreCase);

    // ── 同步 ────────────────────────────────────────────────────

    private async Task SyncAsync(bool force)
    {
        if (_syncing) return;
        _syncing = true;
        RefreshButton.IsEnabled = false;

        // 同步途中用户切了来源：结果不再往状态栏里写，免得张冠李戴
        var source = _source;

        try
        {
            var progress = new Progress<string>(message =>
            {
                if (_source == source) SetStatus(message);
            });

            var isCnel = string.Equals(source, DocArticle.SourceCnel, StringComparison.OrdinalIgnoreCase);
            var result = isCnel
                ? await DocLibrary.SyncCnelAsync(force, progress)
                : await DocLibrary.SyncAsync(force, progress);

            if (_source == source)
            {
                SetStatus(result.Ok
                    ? $"{result.Message}　·　共 {CountOf(source)} 篇"
                    : result.Message);
                Rebuild();
            }
        }
        catch (Exception ex)
        {
            AppLog.Exception("docs", ex, "同步电教指南库");
            if (_source == source) SetStatus("电教指南库同步失败，正在显示本机已缓存的清单。");
        }
        finally
        {
            RefreshButton.IsEnabled = true;
            _syncing = false;
        }
    }

    private int CountOf(string source) =>
        DocLibrary.Articles.Count(a => string.Equals(a.Source, source, StringComparison.OrdinalIgnoreCase));

    private IReadOnlyList<DocArticle> ArticlesOf(string source) =>
        DocLibrary.Articles
            .Where(a => string.Equals(a.Source, source, StringComparison.OrdinalIgnoreCase))
            .ToList();

    // ── 章节树 ──────────────────────────────────────────────────

    private void Rebuild()
    {
        // 清单没变就不重建：从文章页回来、或同步结果与预取重复时，保住展开状态与滚动位置
        var signature = _source + "|" + string.Join("|", ArticlesOf(_source)
            .Select(a => a.Id + ":" + a.Title + ":" + a.Chapter + ":" + a.Date));
        if (string.Equals(signature, _treeSignature, StringComparison.Ordinal))
        {
            RenderTree();
            ApplyFilter();
            return;
        }
        _treeSignature = signature;

        RenderTree();
        ApplyFilter();
    }

    /// <summary>
    /// 按当前清单重画左侧章节树（仅 CNEL）：全部文章 / 章 / 小节 / 文章。
    /// 展开状态存在 <see cref="_expanded"/>；选中范围由 <see cref="_scopeKey"/> 决定底色。
    /// </summary>
    private void RenderTree()
    {
        _buildingTree = true;
        try
        {
            ChapterTree.Children.Clear();

            if (!IsCurrentSourceCnel)
            {
                _scopeKey = "all";
                _scope = ArticlesOf(_source);
                return;
            }

            var articles = ArticlesOf(DocArticle.SourceCnel);
            if (articles.Count == 0)
            {
                _scopeKey = "all";
                _scope = Array.Empty<DocArticle>();
                return;
            }

            var groups = BuildGroups(articles);
            var ordered = groups.SelectMany(g => g.Articles).ToList();

            var all = new DocNavItem
            {
                Key = "all",
                Label = "全部文章",
                Glyph = "\uE8FD",
                Count = ordered.Count.ToString(),
                Articles = ordered,
            };

            // 恢复选中范围：Key 找不到就回落到「全部文章」。选中节点不在当前展开的分支里时，
            // 把它的祖先链一起展开（照上游：选中之后一路向上 IsExpanded = true）。
            var scope = FindNode(all, groups, _scopeKey);
            _scopeKey = scope?.Key ?? "all";
            _scope = scope?.Articles ?? ordered;
            ExpandAncestors(_scopeKey);

            ChapterTree.Children.Add(NodeRow(all, indent: 0, hasChildren: false));

            foreach (var group in groups)
                AddTreeNode(group, 0);
        }
        finally
        {
            _buildingTree = false;
        }
    }

    /// <summary>
    /// 小节被选中时把它的顶层章补进 <see cref="_expanded"/>（"g:1/c:x" → 还要展开 "g:1"），
    /// 否则从文章页回来 / 搜索切范围后，选中的小节藏在收起的章里看不见。
    /// ⛔ 章节点自己不做强行展开：用户刚点它收起时不能被这里又拉回来。
    /// </summary>
    private void ExpandAncestors(string key)
    {
        if (key.Length == 0 || key == "all") return;

        var slash = key.IndexOf("/c:", StringComparison.Ordinal);
        if (slash > 0) _expanded.Add(key[..slash]);
    }

    private static DocNavItem? FindNode(DocNavItem all, IReadOnlyList<DocNavItem> groups, string key)
    {
        if (string.Equals(all.Key, key, StringComparison.Ordinal)) return all;

        static DocNavItem? Walk(DocNavItem node, string key)
        {
            if (string.Equals(node.Key, key, StringComparison.Ordinal)) return node;
            foreach (var child in node.Children)
            {
                var hit = Walk(child, key);
                if (hit is not null) return hit;
            }
            return null;
        }

        foreach (var group in groups)
        {
            var hit = Walk(group, key);
            if (hit is not null) return hit;
        }
        return null;
    }

    private void AddTreeNode(DocNavItem item, int indent)
    {
        var hasChildren = item.Children.Count > 0;
        var expanded = _expanded.Contains(item.Key) || string.Equals(item.Key, "all", StringComparison.Ordinal);

        ChapterTree.Children.Add(NodeRow(item, indent, hasChildren));

        if (hasChildren && expanded)
            foreach (var child in item.Children)
                AddTreeNode(child, indent + 1);
    }

    /// <summary>树里的一行：图标 + 标题 + 右侧计数（照上游模板）；章 / 小节行左侧带展开箭头。</summary>
    private Control NodeRow(DocNavItem item, int indent, bool hasChildren)
    {
        var row = new Grid
        {
            Margin = new Thickness(0, 1, 14, 1),
            // 列：0 展开箭头 / 占位、1 图标、2 标题（占满，单行省略）、3 计数
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"),
        };
        ToolTip.SetTip(row, item.Label);

        // 展开箭头（仅可展开节点）；叶子占位保持缩进对齐
        if (hasChildren)
        {
            var chevron = new FluentAvalonia.UI.Controls.FontIcon
            {
                Glyph = _expanded.Contains(item.Key) ? "\uE70D" : "\uE76C",     // 下 / 右
                FontSize = 10,
                Opacity = 0.6,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2 + indent * 12, 0, 0, 0),
            };
            Grid.SetColumn(chevron, 0);
            row.Children.Add(chevron);
        }
        else
        {
            var spacer = new Border
            {
                Width = 12,
                Margin = new Thickness(indent * 12 + 2, 0, 0, 0),
            };
            Grid.SetColumn(spacer, 0);
            row.Children.Add(spacer);
        }

        var icon = new FluentAvalonia.UI.Controls.FontIcon
        {
            Glyph = item.Glyph,
            FontSize = 12.5,
            Opacity = 0.7,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
        };
        Grid.SetColumn(icon, 1);
        row.Children.Add(icon);

        // icon 列与文字之间 8 的间隔（原版 ColumnSpacing=8）
        var label = new TextBlock
        {
            Text = item.Label,
            FontSize = 12.5,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
        };
        Grid.SetColumn(label, 2);
        row.Children.Add(label);

        if (item.Count.Length > 0)
        {
            var count = new TextBlock
            {
                Text = item.Count,
                FontSize = 11,
                Opacity = 0.45,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
            };
            Grid.SetColumn(count, 3);
            row.Children.Add(count);
        }

        var selected = string.Equals(item.Key, _scopeKey, StringComparison.Ordinal);
        var button = new Button
        {
            Content = row,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(4, 4, 4, 4),
            MinHeight = 0,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Background = selected
                ? ThemeBrush.Get(this, "SubtleFillColorSecondaryBrush")
                : Brushes.Transparent,
            Tag = item,
        };

        button.Click += (_, _) => OnNodeClick(item, hasChildren);
        return button;
    }

    private void OnNodeClick(DocNavItem item, bool hasChildren)
    {
        if (_buildingTree) return;

        if (item.Article is DocArticle article)
        {
            NavigateToArticle(article.Id);
            return;
        }

        // 章 / 小节：第一次点开时展开并切范围（照上游「选中就展开」）；
        // 再点同一个节点才收起，否则用户没法把展开的树折叠回去。
        if (hasChildren)
        {
            if (!string.Equals(_scopeKey, item.Key, StringComparison.Ordinal))
                _expanded.Add(item.Key);
            else if (!_expanded.Remove(item.Key))
                _expanded.Add(item.Key);
        }

        _scopeKey = item.Key;
        _scope = item.Articles;

        RenderTree();
        ApplyFilter();
    }

    // ── 章节分组与排序（CNEL） ──────────────────────────────────

    private static readonly Regex ChapterNumber = new("^第([零一二三四五六七八九十]+)章", RegexOptions.Compiled);
    private static readonly Regex LeadingNumber = new(@"^\s*(\d+(?:\.\d+)*)", RegexOptions.Compiled);

    /// <summary>
    /// 接口的 chapter 字段层级不齐：有时是「第三章：…」，有时是「0.12.2 Office办公套件」。
    /// 这里先归到顶层章，再按原 chapter 分小节；同一层内按标题开头的编号自然排序，
    /// 让 0.9 排在 0.12 前面（字符串比较会把 0.12 排前面）。
    /// </summary>
    /// <summary>章 → 小节 → 文章的分组。文章页左侧列表也用它，保证两处顺序一致。</summary>
    internal static List<DocNavItem> BuildGroups(IReadOnlyList<DocArticle> articles)
    {
        // 顶层章名以数据里出现过的为准（「第一章：开始接手一台设备」这类带副标题的写法比默认名好看）
        var explicitNames = new Dictionary<int, string>();
        foreach (var article in articles)
        {
            var chapter = article.Chapter.Trim();
            if (chapter.Length == 0 || !IsTopLevelChapter(chapter)) continue;

            var rank = ChapterRank(chapter);
            if (rank >= 0 && !explicitNames.ContainsKey(rank)) explicitNames[rank] = chapter;
        }

        var groups = new List<(int Rank, string Title, List<DocArticle> Items)>();
        var index = new Dictionary<int, int>();
        foreach (var article in articles)
        {
            var (rank, title) = GroupOf(article, explicitNames);
            if (!index.TryGetValue(rank, out var at))
            {
                at = groups.Count;
                index[rank] = at;
                groups.Add((rank, title, new List<DocArticle>()));
            }
            groups[at].Items.Add(article);
        }

        var result = new List<DocNavItem>();
        foreach (var group in groups.OrderBy(g => g.Rank))
        {
            group.Items.Sort(CompareArticles);

            var node = new DocNavItem
            {
                Key = "g:" + group.Rank,
                Label = group.Title,
                Glyph = "\uE8B7",
                Count = group.Items.Count.ToString(),
                Articles = group.Items,
            };

            // 每一行要么是直挂的文章、要么是一个小节，按首篇的编号交错排
            var subgroups = new Dictionary<string, List<DocArticle>>(StringComparer.Ordinal);
            var rows = new List<(int[]? Sort, string Title, DocArticle? Leaf, List<DocArticle>? Items)>();

            foreach (var article in group.Items)
            {
                var chapter = article.Chapter.Trim();
                if (chapter.Length == 0 || string.Equals(chapter, group.Title, StringComparison.Ordinal))
                {
                    rows.Add((NumberKey(article.Title), article.Title, article, null));
                }
                else
                {
                    if (!subgroups.TryGetValue(chapter, out var list))
                    {
                        list = new List<DocArticle>();
                        subgroups[chapter] = list;
                    }
                    list.Add(article);
                }
            }

            foreach (var pair in subgroups)
            {
                var items = pair.Value;
                items.Sort(CompareArticles);
                rows.Add((NumberKey(items[0].Title), pair.Key, null, items));
            }

            rows.Sort((a, b) =>
            {
                var byNumber = CompareKeys(a.Sort, b.Sort);
                return byNumber != 0 ? byNumber : string.CompareOrdinal(a.Title, b.Title);
            });

            foreach (var row in rows)
            {
                if (row.Leaf is DocArticle leaf)
                {
                    node.Children.Add(LeafOf(leaf));
                    continue;
                }

                var section = new DocNavItem
                {
                    Key = "g:" + group.Rank + "/c:" + row.Title,
                    Label = row.Title,
                    Glyph = "\uE8B7",
                    Count = row.Items!.Count.ToString(),
                    Articles = row.Items,
                };
                foreach (var article in row.Items)
                    section.Children.Add(LeafOf(article));

                node.Children.Add(section);
            }

            result.Add(node);
        }

        return result;
    }

    private static DocNavItem LeafOf(DocArticle article) => new()
    {
        Key = "a:" + article.Id,
        Label = article.Title,
        Glyph = "\uE8A5",
        Article = article,
        Articles = new[] { article },
    };

    private static (int Rank, string Title) GroupOf(
        DocArticle article, IReadOnlyDictionary<int, string> explicitNames)
    {
        var chapter = article.Chapter.Trim();
        if (chapter.StartsWith("【Community】", StringComparison.Ordinal))
            return (200, "【Community】");

        var rank = ChapterRank(chapter);
        if (rank < 0) rank = ChapterRank(article.Title);
        if (rank < 0) return (100, "附录");

        return (rank, explicitNames.TryGetValue(rank, out var title) ? title : DefaultChapterName(rank));
    }

    private static bool IsTopLevelChapter(string chapter) =>
        ChapterNumber.IsMatch(chapter) || chapter.StartsWith("【EXTRA】", StringComparison.Ordinal);

    /// <summary>「第零章 / 【EXTRA】第四章 / 0.12.2 …」都折成一个章号；认不出来返回 -1。</summary>
    private static int ChapterRank(string text)
    {
        var value = (text ?? "").Trim();
        if (value.Length == 0) return -1;

        var match = ChapterNumber.Match(value);
        if (match.Success) return Numeral(match.Groups[1].Value);

        if (value.StartsWith("【EXTRA】", StringComparison.Ordinal)) return 4;

        match = LeadingNumber.Match(value);
        if (match.Success && int.TryParse(match.Groups[1].Value.Split('.')[0], out var number))
            return number;

        return -1;
    }

    private static int Numeral(string text)
    {
        var value = 0;
        foreach (var ch in text)
        {
            var digit = ch switch
            {
                '零' => 0, '一' => 1, '二' => 2, '三' => 3, '四' => 4,
                '五' => 5, '六' => 6, '七' => 7, '八' => 8, '九' => 9,
                '十' => 10,
                _ => -1,
            };
            if (digit < 0) continue;
            if (digit == 10) value = (value == 0 ? 1 : value) * 10;
            else value += digit;
        }
        return value;
    }

    private static string DefaultChapterName(int rank) => rank switch
    {
        0 => "第零章",
        1 => "第一章",
        2 => "第二章",
        3 => "第三章",
        4 => "第四章",
        5 => "第五章",
        6 => "第六章",
        7 => "第七章",
        8 => "第八章",
        9 => "第九章",
        10 => "第十章",
        _ => "第" + rank + "章",
    };

    private static int CompareArticles(DocArticle left, DocArticle right)
    {
        var byNumber = CompareKeys(NumberKey(left.Title), NumberKey(right.Title));
        return byNumber != 0 ? byNumber : string.CompareOrdinal(left.Title, right.Title);
    }

    private static int[]? NumberKey(string text)
    {
        var match = LeadingNumber.Match(text ?? "");
        if (!match.Success) return null;

        var parts = match.Groups[1].Value.Split('.');
        var values = new int[parts.Length];
        for (var i = 0; i < parts.Length; i++)
            values[i] = int.TryParse(parts[i], out var number) ? number : 0;
        return values;
    }

    private static int CompareKeys(int[]? left, int[]? right)
    {
        if (left is null || right is null)
            return left is null ? (right is null ? 0 : 1) : -1;

        var length = Math.Min(left.Length, right.Length);
        for (var i = 0; i < length; i++)
            if (left[i] != right[i]) return left[i].CompareTo(right[i]);

        return left.Length.CompareTo(right.Length);
    }

    // ── 卡片列表 ────────────────────────────────────────────────

    private void ApplyFilter()
    {
        var query = (SearchBox.Text ?? "").Trim();
        var scope = query.Length > 0 ? ArticlesOf(_source) : _scope;

        IReadOnlyList<DocArticle> rows = scope;
        if (query.Length > 0)
        {
            var parts = query
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToArray();

            rows = scope.Where(article => parts.All(part =>
                SearchText(article).Contains(part, StringComparison.OrdinalIgnoreCase))).ToList();
        }

        CardGrid.ItemsSource = rows;
        UpdateCardWidth(CardScroll.Bounds.Width);

        if (rows.Count == 0)
        {
            EmptyText.Text = query.Length > 0
                ? "没有找到匹配的文章。换个关键词试试。"
                : IsCurrentSourceCnel
                    ? "CNEL 文档还没有同步到本机。检查网络后点刷新重试。"
                    : "电教指南库还没有文章。投稿通过后，教程会出现在这里。";
            EmptyPanel.IsVisible = true;
            CardGrid.IsVisible = false;
        }
        else
        {
            EmptyPanel.IsVisible = false;
            CardGrid.IsVisible = true;
        }
    }

    private static string SearchText(DocArticle article) =>
        article.Title + "\n" + article.Summary + "\n" + article.Author + "\n"
        + article.Chapter + "\n" + string.Join(" ", article.Tags);

    /// <summary>
    /// 宽屏两列、窄屏一列；卡宽按当前宽度分摊（扣右侧 12 的卡片间距）。
    /// ⚠️ 原版按 GridView 全宽算；这里传的是 CardScroll 的可视宽度，已经扣掉滚动条。
    /// </summary>
    private void UpdateCardWidth(double width)
    {
        if (width <= 0) return;

        var columns = width >= 700 ? 2 : 1;
        var itemWidth = Math.Floor(width / columns) - 12;
        if (itemWidth < 120) return;

        // 拖窗口时 SizeChanged 会连发，差值不到 1px 就别动 —— 每设一次宽度所有卡片都要重新测量
        if (Math.Abs((CardGrid.Tag as double? ?? 440) - itemWidth) < 1) return;
        CardGrid.Tag = itemWidth;
    }

    private void CardGrid_SizeChanged(object? sender, SizeChangedEventArgs e) => UpdateCardWidth(e.NewSize.Width);

    private void SearchBox_TextChanged(object? sender, TextChangedEventArgs e) => ApplyFilter();

    private void Refresh_Click(object? sender, RoutedEventArgs e) => _ = SyncAsync(force: true);

    private void Submit_Click(object? sender, RoutedEventArgs e)
        => App.MainWindow?.OpenExternal(DocLibrary.SubmitUrl());

    private void CardGrid_Tapped(object? sender, TappedEventArgs e)
    {
        if ((e.Source as StyledElement)?.DataContext is DocArticle article)
            NavigateToArticle(article.Id);
    }

    /// <summary>
    /// 打开一篇正文。原版走 <c>App.MainWindow.Shell.NavigateToDocArticle(id)</c>（导航高亮）；这一步属于
    /// ShellPage 的接线 —— 本地沿用仓库通行的「就近 Frame」写法（与 SoftwarePage / MachineCheckPage 一致）。
    /// </summary>
    private void NavigateToArticle(string id)
    {
        var frame = this.FindAncestorOfType<Frame>() ?? App.MainWindow?.Shell.ContentFrame;
        frame?.Navigate(typeof(DocArticlePage), id);
    }
}

/// <summary>章节树上的一个节点（章 / 小节 / 文章）。</summary>
public sealed class DocNavItem
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public string Glyph { get; set; } = "";
    public string Count { get; set; } = "";

    /// <summary>该节点覆盖的文章（点章 / 小节时卡片显示这些）。</summary>
    public IReadOnlyList<DocArticle> Articles { get; set; } = Array.Empty<DocArticle>();

    /// <summary>叶子节点对应的文章；章节点为 null。</summary>
    public DocArticle? Article { get; set; }

    public List<DocNavItem> Children { get; } = new();

    // 树节点的 UIA 名称取自内容，缺省会是类型全名
    public override string ToString() => Label;
}
