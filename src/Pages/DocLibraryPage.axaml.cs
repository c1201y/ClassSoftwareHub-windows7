using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services.Docs;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// 文档库列表页（需求 15）。
///
/// <para>
/// 这一页只读**清单**（标题 / 作者 / 简介 / 标签），正文要等点开某篇时才下载 ——
/// 见 <see cref="DocLibrary"/> 的两层缓存说明。
/// </para>
/// <para>
/// 搜索框只在清单里查（标题、简介、标签、作者）；应用全局搜索同样只查这些，不碰正文。
/// </para>
/// <para>
/// 移植说明：原版是 <c>Page</c> + <c>OnNavigatedTo(NavigationEventArgs)</c>；
/// Avalonia 侧统一用 <see cref="PageBase"/> 的 <c>OnNavigatedTo(object?)</c>。
/// 原版 <c>ListView.IsItemClickEnabled/ItemClick</c> 没有对应物 ⇒ 改用
/// <c>ListBox.SelectionChanged</c>，跳转后立刻把选中复位（否则回到本页再点同一篇不触发）。
/// </para>
/// </summary>
public sealed partial class DocLibraryPage : PageBase
{
    private bool _syncing;

    /// <summary>
    /// 当前显示的来源：true = CNEL 电教委员指南，false = ClassSoftwareHub 官方文档。
    /// （自上游 dv1.2.3-insider1.2 移植）
    /// </summary>
    private bool _showCnel;

    /// <summary>正在程序性复位选中：此时的 SelectionChanged 不是用户点的。</summary>
    private bool _resettingSelection;

    public DocLibraryPage()
    {
        InitializeComponent();
    }

    public override void OnNavigatedTo(object? parameter)
    {
        base.OnNavigatedTo(parameter);

        ApplyFilter();
        _ = SyncAsync(force: false);
    }

    private async Task SyncAsync(bool force)
    {
        if (_syncing) return;
        _syncing = true;
        RefreshButton.IsEnabled = false;

        try
        {
            var progress = new Progress<string>(message => StatusText.Text = message);
            var result = await DocLibrary.SyncAsync(force, progress);

            StatusText.Text = result.Ok
                ? $"{result.Message}　·　共 {DocLibrary.Articles.Count} 篇"
                : result.Message;

            ApplyFilter();
        }
        catch (Exception ex)
        {
            AppLog.Exception("docs", ex, "同步文档库");
            StatusText.Text = "文档库同步失败，正在显示本机已缓存的清单。";
        }
        finally
        {
            RefreshButton.IsEnabled = true;
            _syncing = false;
        }
    }

    private void ApplyFilter()
    {
        var query = (SearchBox.Text ?? "").Trim();
        var all = DocLibrary.Articles;

        // 先按来源过滤（自上游 dv1.2.3-insider1.2 移植）
        IReadOnlyList<DocArticle> rows = all.Where(a => a.IsCnel == _showCnel).ToList();
        if (query.Length > 0)
        {
            var parts = query
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToArray();

            rows = rows.Where(article => parts.All(part =>
                SearchText(article).Contains(part, StringComparison.OrdinalIgnoreCase))).ToList();
        }

        ArticleList.ItemsSource = rows;

        if (rows.Count == 0)
        {
            EmptyText.Text = rows.Count == 0 && !_showCnel
                ? "电教指南库还没有文章。投稿通过后，教程会出现在这里。"
                : "没有找到匹配的文章。换个关键词试试。";
            EmptyPanel.IsVisible = true;
            ArticleList.IsVisible = false;
        }
        else
        {
            EmptyPanel.IsVisible = false;
            ArticleList.IsVisible = true;
        }
    }

    private static string SearchText(DocArticle article) =>
        article.Title + "\n" + article.Summary + "\n" + article.Author + "\n"
        + string.Join(" ", article.Tags);

    private void SearchBox_TextChanged(object? sender, TextChangedEventArgs e) => ApplyFilter();

    private void Refresh_Click(object? sender, RoutedEventArgs e)
    {
        // 刷新按钮跟随当前来源：CNEL 页只刷 CNEL，不动官方清单
        if (_showCnel) _ = SyncCnelAsync(force: true);
        else _ = SyncAsync(force: true);
    }

    // ── 来源切换（自上游 dv1.2.3-insider1.2 移植）──────────────────────

    /// <summary>切到官方文档：只过滤本地清单，不联网。</summary>
    private void SourceOfficial_Click(object? sender, RoutedEventArgs e) => SetSource(false);

    /// <summary>切到 CNEL：首次切过去时触发一次同步（三天内只拉一次）。</summary>
    private void SourceCnel_Click(object? sender, RoutedEventArgs e)
    {
        SetSource(true);
        _ = SyncCnelAsync(force: false);
    }

    private void SetSource(bool cnel)
    {
        _showCnel = cnel;
        SourceButtonText.Text = cnel ? "CNEL 指南" : "官方文档";

        // ⚠️ Avalonia 的 MenuFlyout 菜单项不在命名作用域里（x:Name 不生成字段）；
        //    勾选态交给 MenuFlyout 自己按 GroupName 管理，这里只改按钮文案与过滤结果。
        ApplyFilter();
    }

    /// <summary>同步 CNEL 源。失败不弹窗，只在状态行说明并继续显示本机缓存。</summary>
    private async Task SyncCnelAsync(bool force)
    {
        if (_syncing) return;
        _syncing = true;
        RefreshButton.IsEnabled = false;

        try
        {
            var progress = new Progress<string>(message => StatusText.Text = message);
            var result = await DocLibrary.SyncCnelAsync(force, progress);

            StatusText.Text = result.Ok
                ? $"{result.Message}　·　CNEL 共 {DocLibrary.Articles.Count(a => a.IsCnel)} 篇"
                : result.Message;

            ApplyFilter();
        }
        catch (Exception ex)
        {
            AppLog.Exception("docs", ex, "同步 CNEL 指南");
            StatusText.Text = "CNEL 指南同步失败，正在显示本机已缓存的文章。";
        }
        finally
        {
            RefreshButton.IsEnabled = true;
            _syncing = false;
        }
    }

    private void Submit_Click(object? sender, RoutedEventArgs e)
    {
        // CNEL 的文章不能投稿到本站仓库，直接打开来源站原文（照上游口径）
        if (_showCnel)
        {
            var first = DocLibrary.Articles.FirstOrDefault(a => a.IsCnel);
            if (first is not null)
            {
                App.MainWindow?.OpenExternal(first.SourceUrl);
                return;
            }
        }
        App.MainWindow?.OpenExternal(DocLibrary.SubmitUrl());
    }

    /// <summary>
    /// 点一行 → 打开正文。原版走 <c>App.MainWindow.Shell.NavigateToDocArticle(id)</c>；
    /// 导航高亮那一步属于 ShellPage 的接线（见交付说明的「待接线」），这里先用仓库里
    /// 通行的 "就近 Frame" 写法（与 SoftwarePage / MachineCheckPage 打开详情页同一条路）。
    /// </summary>
    private void ArticleList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_resettingSelection) return;
        if (ArticleList.SelectedItem is not DocArticle article) return;

        _resettingSelection = true;
        try
        {
            ArticleList.SelectedIndex = -1;
        }
        finally
        {
            _resettingSelection = false;
        }

        var frame = this.FindAncestorOfType<Frame>() ?? App.MainWindow?.Shell.ContentFrame;
        frame?.Navigate(typeof(DocArticlePage), article.Id);
    }
}
