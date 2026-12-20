using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Controls;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services.Docs;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// 文档正文页（需求 15）。
///
/// <para>
/// 进来先确保这篇的正文已缓存（<see cref="DocLibrary.EnsureContentAsync"/>：内容没变就不联网），
/// 再交给 <see cref="DocView"/> 渲染。正文缓存是无扩展名的随机文件，只有本程序知道怎么读。
/// </para>
/// <para>
/// ⚠️ 链接可能指向一篇还没同步过的文章（比如刚投稿、或本机从没进过文档库）：
/// 找不到就先同步一次清单再找，别直接报"不存在"。
/// </para>
/// <para>
/// 移植说明：原版 <c>Page.OnNavigatedTo/OnNavigatedFrom(NavigationEventArgs)</c> →
/// <see cref="PageBase"/> 的 <c>OnNavigatedTo(object?)</c> / 无参 <c>OnNavigatedFrom()</c>；
/// <c>Visibility</c> → <c>IsVisible</c>。CNEL 的左侧文档导航与「来源 / 章节 / 作者」元信息
/// 自上游 dv1.2.5-insider1.1 移植（<c>DocArticlePage.xaml.cs:46-240</c>）。
/// </para>
/// </summary>
public sealed partial class DocArticlePage : PageBase
{
    private readonly DocView _view = new();

    private DocArticle? _article;
    private string _id = "";
    private CancellationTokenSource? _cts;

    /// <summary>
    /// 加载代次：每次进入页面 / 点重试 / 离开页面都 +1。
    /// ⚠️ 原版 Frame.Navigate 每次都是新页实例，_loading 布尔就够了；Avalonia 的 Frame 会复用缓存的
    ///    页面实例（CacheSize=2），同一实例里再进一篇时旧加载可能还没收尾 —— 用代次判断，
    ///    旧任务回来发现代次已变就直接丢掉，不覆盖新文章。
    /// </summary>
    private int _generation;

    public DocArticlePage()
    {
        InitializeComponent();
        DocHost.Content = _view;
    }

    public override void OnNavigatedTo(object? parameter)
    {
        base.OnNavigatedTo(parameter);
        _id = parameter as string ?? "";

        // 左侧目录是现算的（DocLibrary.Articles），后台同步回新清单时得跟着重建，
        // 否则停在文章页里看到的还是进来那一刻的旧目录。
        DocLibrary.Changed -= OnLibraryChanged;
        DocLibrary.Changed += OnLibraryChanged;

        StartLoad();
    }

    public override void OnNavigatedFrom()
    {
        base.OnNavigatedFrom();
        DocLibrary.Changed -= OnLibraryChanged;
        _generation++;
        _cts?.Cancel();
    }

    private void OnLibraryChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
    {
        if (_article is { IsCnel: true }) BuildDocList();
    });

    /// <summary>开始（或重新开始）加载当前 <see cref="_id"/>，并让在途的旧加载失效。</summary>
    private void StartLoad()
    {
        var generation = ++_generation;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        _ = LoadAsync(generation, _cts.Token);
    }

    private async Task LoadAsync(int generation, CancellationToken ct)
    {
        // ⚠️ 先把 id 抓在局部：页面实例会被复用，await 期间 _id 可能被下一次 OnNavigatedTo 改掉，
        //    后续每次 Find / Ensure 都必须用本次的 id，否则旧任务会按新 id 找文章。
        var id = _id;
        ShowLoading("正在读取文档正文。");

        bool Stale() => generation != _generation;

        try
        {
            var article = DocLibrary.Find(id);
            if (article is null)
            {
                // 本机清单可能是空的（从没进过文档库页面）：先同步一次再找
                ShowLoading("正在检查电教指南库。");
                await DocLibrary.SyncAsync(force: false, progress: null, ct: ct);
                if (Stale()) return;
                article = DocLibrary.Find(id);
            }

            // CNEL 的文章不在 GitHub 仓库里：按 id 单独补一次（1 个请求）
            if (article is null)
            {
                ShowLoading("正在检查 CNEL 文档。");
                article = await DocLibrary.EnsureCnelArticleAsync(id, ct);
                if (Stale()) return;
            }

            if (article is null)
            {
                ShowError("这篇文档不在当前的电教指南库里。它可能已经下架，或者链接写错了。");
                return;
            }

            _article = article;
            ApplyHeader(article);
            ApplySidebar(article);

            var progress = new Progress<string>(message => LoadingText.Text = message);
            var content = await DocLibrary.EnsureContentAsync(article.Id, progress, ct);
            ct.ThrowIfCancellationRequested();
            if (Stale()) return;

            ShowLoading("正在排版。");
            _view.Clear();
            await _view.RenderAsync(content, ct);
            if (Stale()) return;

            HideOverlays();
        }
        catch (OperationCanceledException)
        {
            // 用户已经离开这一页 / 换了另一篇
        }
        catch (Exception ex)
        {
            // 旧代次的失败不往新文章的错误面板上写，也不让异常逃出无主任务（_ = LoadAsync）
            if (Stale()) return;
            AppLog.Exception("docs", ex, $"打开文档 {id}");
            ShowError("正文读取失败，可能是网络不通或仓库暂时无法访问。检查网络后可以点「重试」。");
        }
    }

    private void ApplyHeader(DocArticle article)
    {
        TitleText.Text = article.Title;

        var parts = new List<string>();

        // 署名（CNEL 的要求）：来源与作者都要露出来，原文另有按钮
        if (article.IsCnel) parts.Add("来源：" + article.SourceLabel);
        parts.Add("作者：" + (article.Author.Length > 0 ? article.Author : "未署名"));
        if (article.Chapter.Length > 0) parts.Add(article.Chapter);
        if (article.DisplayDate.Length > 0) parts.Add(article.DisplayDate);
        parts.Add(article.TypeLabel);
        if (article.Tags.Count > 0) parts.Add(string.Join(" / ", article.Tags));

        MetaText.Text = string.Join("　·　", parts);

        SourceButtonText.Text = article.IsCnel ? "查看原文" : "查看源文件";
        SubmitButton.IsVisible = !article.IsCnel;
        SourceButton.IsEnabled = true;
    }

    /// <summary>
    /// CNEL 来源才给左侧文档列表（2026-12-05）：原来进文章页就只能靠左上角返回，
    /// 查相邻几篇要来回跳。官方文档保持原样 —— 它本来就是按章分页的。
    /// </summary>
    private void ApplySidebar(DocArticle article)
    {
        if (!article.IsCnel)
        {
            SideColumnWidth(0);
            SidePane.IsVisible = false;
            return;
        }

        SideColumnWidth(300);
        SidePane.IsVisible = true;
        BuildDocList();
    }

    /// <summary>页面根 Grid 的第 0 列（文档导航）宽度。</summary>
    private void SideColumnWidth(double width)
        => RootGrid.ColumnDefinitions[0].Width = new GridLength(width);

    private void BuildDocList()
    {
        DocList.Children.Clear();

        // 与总览页同一份分组规则（章 → 小节 → 文章），不另造一套顺序。
        var articles = DocLibrary.Articles.Where(a => a.IsCnel).ToList();
        if (articles.Count == 0) return;

        foreach (var group in DocLibraryPage.BuildGroups(articles))
            AddNavNode(group, 0);
    }

    private void AddNavNode(DocNavItem item, double indent)
    {
        if (item.Article is { } leaf)
        {
            DocList.Children.Add(DocButton(leaf, item.Label, indent));
            return;
        }

        DocList.Children.Add(new TextBlock
        {
            Text = item.Label,
            FontSize = indent <= 0 ? 12 : 11.5,
            FontWeight = indent <= 0 ? FontWeight.SemiBold : FontWeight.Normal,
            Opacity = indent <= 0 ? 0.75 : 0.55,
            Margin = new Thickness(6 + indent, indent <= 0 ? 16 : 10, 0, 4),
            TextWrapping = TextWrapping.Wrap,
        });

        foreach (var child in item.Children)
            AddNavNode(child, indent + 12);
    }

    private Button DocButton(DocArticle article, string label, double indent)
    {
        var current = string.Equals(article.Id, _id, StringComparison.Ordinal);

        var button = new Button
        {
            Content = label,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(10 + indent, 6, 8, 6),
            FontSize = 12.5,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Background = current
                ? Services.ThemeBrush.Get(this, "SubtleFillColorSecondaryBrush")
                : Brushes.Transparent,
        };

        ToolTip.SetTip(button, label);
        button.Click += (_, _) =>
        {
            if (!string.Equals(article.Id, _id, StringComparison.Ordinal))
                NavigateToArticle(article.Id);
        };

        return button;
    }

    /// <summary>
    /// 同页换一篇（原版 <c>Frame.Navigate(typeof(DocArticlePage), id, NavTransitions.Enter(...))</c>）。
    /// ⚠️ Avalonia 侧没有 NavTransitions 这套；直接 Navigate 即可（与 SoftwarePage 详情页之间跳转同一写法）。
    /// </summary>
    private void NavigateToArticle(string id)
    {
        var frame = this.FindAncestorOfType<Frame>() ?? App.MainWindow?.Shell.ContentFrame;
        frame?.Navigate(typeof(DocArticlePage), id);
    }

    private void ShowLoading(string message)
    {
        LoadingText.Text = message;
        LoadingPanel.IsVisible = true;
        ErrorPanel.IsVisible = false;
        BodyScroll.IsVisible = false;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorPanel.IsVisible = true;
        LoadingPanel.IsVisible = false;
        BodyScroll.IsVisible = false;
    }

    private void HideOverlays()
    {
        LoadingPanel.IsVisible = false;
        ErrorPanel.IsVisible = false;
        BodyScroll.IsVisible = true;
    }

    private void Retry_Click(object? sender, RoutedEventArgs e) => StartLoad();

    private void Source_Click(object? sender, RoutedEventArgs e)
    {
        if (_article is not null) App.MainWindow?.OpenExternal(DocLibrary.SourceUrl(_article));
    }

    private void Submit_Click(object? sender, RoutedEventArgs e)
        => App.MainWindow?.OpenExternal(DocLibrary.SubmitUrl(TitleText.Text));
}
