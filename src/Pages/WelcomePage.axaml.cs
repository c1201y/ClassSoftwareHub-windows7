using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.Services.Updating;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// 首页：大标题 → 版本图 + 版本号 → 快速开始卡片 → 收录情况 → 快捷入口 → 硬件/系统信息。
/// 全部原生，不加载网页。
///
/// ⚠️ 移植说明：WinUI 的 <c>Page</c> → <see cref="PageBase"/>（UserControl）；
///    原版 <c>Loaded</c> 事件、<c>InitializeComponent</c> 语义保持一致。
/// </summary>
public sealed partial class WelcomePage : PageBase
{
    public WelcomePage()
    {
        InitializeComponent();

        // ⚠️ 为什么要在 Loaded 里订阅 App.Content.Changed：安装包不自带内容包之后，软件清单是
        //    **联网才到**的 —— 首启时首页先空着，内容同步完不会自己通知这个页面。
        //    先退订再订阅：本页被 Frame 缓存成常驻实例，Loaded 会反复触发，这样写保证只挂一次。
        // ⚠️ 与 Populate 分开调：更新状态卡要在**每次进首页**时都复核一遍（Frame 缓存了页面实例，
        //    回到首页只是重新挂上可视树 → Avalonia 会再次触发 Loaded）。
        Loaded += (_, _) =>
        {
            App.Content.Changed -= OnContentChanged;
            App.Content.Changed += OnContentChanged;
            Populate();
            RefreshUpdateCard();


            // 公告：本页是常驻实例，Loaded 会反复触发；间隔与去重都在 NoticeFeed 内部管，这里直接叫就行
            _ = LoadNoticesAsync();

            // 「发现新版本」态：MainWindow 后台检查拿到结果放进 UpdateNotice，
            // 本页订阅它的变化重刷更新卡 —— 否则用户停在首页时卡片不会即时变。
            Services.Updating.UpdateNotice.Changed -= OnUpdateNoticeChanged;
            Services.Updating.UpdateNotice.Changed += OnUpdateNoticeChanged;
        };
    }

    /// <summary>导航离开 → 停掉推荐条定时器。Frame 会缓存页面实例，不停它就会在别的页面上继续 60fps 重画。</summary>
    public override void OnNavigatedFrom() => StopRecommendScroll();

    /// <summary>内容清单变了（同步完成 / 手动刷新）→ 把「已收录 XX 款软件」那行刷一下。</summary>
    private void OnContentChanged()
    {
        // ContentStore 的同步跑在后台线程 ⇒ 回 UI 线程再动控件
        if (!Dispatcher.UIThread.CheckAccess())
        {
            _ = Dispatcher.UIThread.InvokeAsync(OnContentChanged);
            return;
        }

        RefreshCollectedCount();
    }

    /// <summary>UpdateNotice 变了（后台检查发现新版本 / 清掉）→ 回 UI 线程重刷更新卡。</summary>
    private void OnUpdateNoticeChanged()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            RefreshUpdateCard();
            return;
        }

        _ = Dispatcher.UIThread.InvokeAsync(RefreshUpdateCard);
    }

    // ── 更新状态（挂在快速开始区的「查看更新内容」主题色卡上） ──

    /// <summary>
    /// 「查看更新内容」卡的两种状态：
    /// ①「待装」——后台下载完成、存档里有待装标记，且包还在、tag 还不是当前版本 → 右端换出「立即安装」按钮；
    /// ②「已是最新」——其余所有情况 → 副标题写当前版本号 + 已是最新版本，点击进「更新日志」页。
    ///
    /// 之所以不做「发现新版本」这一态：那需要在首页发起网络检查，会拖慢首屏。
    /// 后台本来就会自动检查并下载，真下了包自然落到状态①，够用了。
    ///
    /// 待装标记的自检清理逻辑与旧 InfoBar 完全一致：装上新版本再进来、或包被清理了 → 顺手清档，不摆死卡片。
    /// </summary>
    /// <summary>
    /// 有更新时把「查看更新内容」卡片换成**绿色横幅**（与 InfoBar Success 同套配色）；
    /// 无更新时恢复原来的强调色卡片 —— 它仍是「查看更新内容」的入口。
    /// </summary>
    private void ApplyUpdateHighlight(bool highlight)
    {
        try
        {
            // ⛔ 取画刷必须走**控件自己的**查找链（TryFindResource），不能只查 Application.Resources。
            //    2026-11-08 实测的 bug：原来写 `Application.Current?.Resources[key]`，
            //    而 FluentAvalonia 的主题画刷挂在**窗口/页面级**的 Theme 字典里，
            //    不在 Application.Resources 顶层 —— 查不到就回退成 Transparent，
            //    于是「查看更新内容」那张卡变成**完全透明但仍可点击**（用户看到右边一片空白）。
            //    ⚠️ 这也解释了为什么 --resource-check 是绿的：它查的是 Application 查找链，
            //       与这里的直接索引不是一回事。
            var probe = (Avalonia.Controls.Control)ChangelogCard;

            // ⛔ 兜底**不能是透明**：卡片取不到画刷就整张消失，用户只看到右边一片空白、
            //    但还能点（2026-11-08 的实际故障）。改成「浅一层的中性底」——
            //    即使主题字典整个没加载，卡片也仍然看得见、读得出文字。
            Avalonia.Media.IBrush Fill(string key, Avalonia.Media.IBrush? fallback = null) =>
                probe.TryFindResource(key, out var value) && value is Avalonia.Media.IBrush brush
                    ? brush
                    : fallback ?? Avalonia.Media.Brushes.SteelBlue;

            if (highlight)
            {
                ChangelogCard.Background = Fill("SystemFillColorSuccessBackgroundBrush");
                ChangelogIcon.Glyph = "\uE930";                       // 对勾
                ChangelogIcon.Foreground = Fill("TextFillColorPrimaryBrush");
                ChangelogCardTitle.Foreground = Fill("TextFillColorPrimaryBrush");
                ChangelogCardSubtitle.Foreground = Fill("TextFillColorPrimaryBrush");
                ChangelogChevron.Foreground = Fill("TextFillColorPrimaryBrush");
            }
            else
            {
                ChangelogCard.Background = Fill("AccentFillColorDefaultBrush");
                ChangelogIcon.Glyph = "\uE81C";                       // 时钟
                ChangelogIcon.Foreground = Fill("TextOnAccentFillColorPrimaryBrush", Avalonia.Media.Brushes.White);
                ChangelogCardTitle.Foreground = Fill("TextOnAccentFillColorPrimaryBrush", Avalonia.Media.Brushes.White);
                ChangelogCardSubtitle.Foreground = Fill("TextOnAccentFillColorPrimaryBrush", Avalonia.Media.Brushes.White);
                ChangelogChevron.Foreground = Fill("TextOnAccentFillColorPrimaryBrush", Avalonia.Media.Brushes.White);
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("ui", "刷新首页更新高亮", ex, Core.LogLevel.Debug);
        }
    }

    // ────────────────────────── 公告（2026-11-05，自上游 1.10 移植）──────────────────────────

    /// <summary>
    /// 拉首页公告铺到 <see cref="NoticeHost"/>。数据来源见 <see cref="NoticeFeed"/>。
    ///
    /// <para>
    /// ⚠️ 故意先等 1.2 秒：公告要联网，首屏不该等网络。晚一点出现用户察觉不到，
    ///    让首页卡一下才是真问题（跟上面更新卡那段"零额外网络开销"是同一个道理）。
    /// </para>
    /// <para>
    /// ⚠️ 全程吞异常：拉不到就当没有公告。这条通道是附加信息，出问题绝不能打扰用户。
    /// </para>
    /// </summary>
    private async Task LoadNoticesAsync()
    {
        try
        {
            await Task.Delay(1200);
            var items = await NoticeFeed.LoadAsync(ShellConfig.ShellVersion);

            // await 回来不一定还在 UI 线程（服务内部一律 ConfigureAwait(false)）
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(() => RenderNotices(items));
                return;
            }

            RenderNotices(items);
        }
        catch (Exception ex)
        {
            // 公告失败静默，不影响首页任何功能 —— 但要留痕，否则"没显示"永远查不出来
            AppLog.Warn("notice", "分发展示失败：" + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>
    /// 把公告铺成一条条 InfoBar。没有"关过就不再显示"这回事 —— 见 IsClosable 那段注释。
    /// 每次先清空：本页是常驻实例，Loaded 会反复触发，不清就会一层层叠上去。
    /// </summary>
    private void RenderNotices(IReadOnlyList<NoticeItem> items)
    {
        if (NoticeHost is null) return;

        NoticeHost.Children.Clear();
        foreach (var item in items)
            NoticeHost.Children.Add(BuildNoticeBar(item));
    }

    /// <summary>
    /// 一条公告 = 一个原生 <see cref="InfoBar"/>，就三个属性：<c>Title</c>、<c>Message</c>、<c>ActionButton</c>。
    ///
    /// <para>
    /// ⛔ **不要再往 <c>Content</c> 里塞自己拼的 TextBlock**（2026-11-05 Nick 明确纠正过一次）：
    /// 严重性配色、图标列、正文换行、上下内边距、深浅主题，模板本来就全管了。
    /// 自己拼一遍等于把系统的排版拆掉重做 —— 出来是"小卡片"不是系统通知条，而且每改一处都要自己补宽度、补行距、补边距。
    /// </para>
    /// </summary>
    private InfoBar BuildNoticeBar(NoticeItem item) => new()
    {
        IsOpen = true,
        // ⛔ 不提供关闭按钮（2026-11-05 Nick 定）。公告靠 endsAt 到点自动消失，
        //    或者直接从仓库的 json 里删掉 —— 那是"对所有人失效"，是维护者的动作。
        IsClosable = false,
        // ⚠️ 数据层只给字符串级别，映射到 UI 枚举在这里做（NoticeItem 不引 InfoBarSeverity）
        Severity = item.Level switch
        {
            "success" => InfoBarSeverity.Success,
            "warning" => InfoBarSeverity.Warning,
            "error" => InfoBarSeverity.Error,
            _ => InfoBarSeverity.Informational,
        },
        Title = item.Title,
        Message = item.Body,
        ActionButton = BuildNoticeAction(item),
    };

    /// <summary>
    /// 公告带链接时的那颗按钮。Avalonia 的 <see cref="HyperlinkButton"/> 与 WinUI 同名同用：
    /// 给 <see cref="HyperlinkButton.NavigateUri"/> 就自己会开浏览器，不用另接 Click。
    /// </summary>
    private HyperlinkButton? BuildNoticeAction(NoticeItem item)
    {
        if (item.Link.Length == 0) return null;
        if (!Uri.TryCreate(item.Link, UriKind.Absolute, out var uri)) return null;

        return new HyperlinkButton
        {
            Content = item.LinkText.Length > 0 ? item.LinkText : "查看详情",
            NavigateUri = uri,
        };
    }

    private void RefreshUpdateCard()
    {
        var s = App.Settings.Current;
        var path = s.UpdatePendingPath ?? "";
        var pending = false;

        if (path.Length > 0)
        {
            // 标记悬空（包被清了 / 档是手抄的），或待装 tag == 当前版本＝已经装上了 → 待装周期结束
            if (!System.IO.File.Exists(path)
                || s.UpdatePendingTag == ShellConfig.VersionPrefix + ShellConfig.ShellVersion)
            {
                s.UpdatePendingPath = "";
                s.UpdatePendingTag = "";
                s.UpdatePendingMd5 = "";
                s.UpdatePendingSha256 = "";
                App.Settings.Save();
            }
            else
            {
                pending = true;
            }
        }

        // ⚠️ 有更新就整张卡换成绿色横幅（上游 1.4）
        ApplyUpdateHighlight(pending || Services.Updating.UpdateNotice.Pending is not null);

        // 目标元素＝快速开始区那张「查看更新内容」主题色卡。
        // 注意：卡片本身就是强调色底 ⇒ 不再靠 BorderBrush 表达"待装"，改用右端「立即安装」按钮。
        if (pending)
        {
            var tag = s.UpdatePendingTag.Length > 0 ? s.UpdatePendingTag : "新版本";
            ChangelogCardTitle.Text = $"{tag} 已下载就绪";
            ChangelogCardSubtitle.Text = "安装包已通过校验，可立即安装";
            UpdateInstallButton.IsVisible = true;
            UpdateNowButton.IsVisible = false;
            ChangelogChevron.IsVisible = false;
            return;
        }

        // 只是查到了新版本、包还没下：
        // 首页给一颗「立即更新」，不用让用户自己去设置页找。待装态优先级更高（上面已 return）。
        var noticed = Services.Updating.UpdateNotice.Pending;
        if (noticed is not null)
        {
            ChangelogCardTitle.Text = $"发现新版本 {noticed.Tag}";
            ChangelogCardSubtitle.Text = "可立即更新，或稍后在设置里下载";
            UpdateInstallButton.IsVisible = false;
            UpdateNowButton.IsVisible = true;
            ChangelogChevron.IsVisible = false;
            return;
        }

        ChangelogCardTitle.Text = "查看更新内容";
        ChangelogCardSubtitle.Text =
            $"当前版本 {ShellConfig.VersionPrefix}{ShellConfig.ShellVersion} · 已是最新版本";
        UpdateInstallButton.IsVisible = false;
        UpdateNowButton.IsVisible = false;
        ChangelogChevron.IsVisible = true;
    }

    private static readonly UpdateService _updater = UpdateService.CreateDefault();

    /// <summary>「立即更新」：按用户在弹窗里的选择分派下载/安装，不能只弹窗不动作。</summary>
    private async void UpdateNow_Click(object? sender, RoutedEventArgs e)
    {
        var release = UpdateNotice.Pending;
        if (release is null) return;

        try
        {
            var owner = TopLevel.GetTopLevel(this);
            var choice = await UpdateFlow.AskAsync(release, owner);

            // 与设置页 CheckUpdate_Click 的分派保持一致：Later 什么都不做，
            // Background 转后台下载，Now 走完整的下载→校验→安装流程。
            if (choice == UpdateFlow.UpdateChoice.Later)
            {
                RefreshUpdateCard();
                return;
            }

            if (choice == UpdateFlow.UpdateChoice.Background)
                UpdateFlow.StartBackgroundDownload(_updater, release);
            else
                await UpdateFlow.RunAsync(_updater, release, owner: owner);

            RefreshUpdateCard();
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("update", ex, "首页「立即更新」");
            RefreshUpdateCard();
        }
    }

    /// <summary>兼容旧入口：外部（后台下载完成回调）原来调的是「刷新待装横幅」，现在同一套逻辑。</summary>
    internal void RefreshUpdateReadyBar() => RefreshUpdateCard();

    /// <summary>点「查看更新内容」卡 → 去「更新日志」页（待装态由「立即安装」按钮接管，这里让开）。</summary>
    private void ChangelogCard_Tapped(object? sender, TappedEventArgs e)
    {
        if (UpdateInstallButton.IsVisible) return;
        App.MainWindow?.Shell.NavigateTo("changelog");
    }

    private async void InstallPending_Click(object? sender, RoutedEventArgs e)
    {
        // 防连点：安装会退出应用，多点只会并发起安装器
        if (sender is not Button b) return;
        b.IsEnabled = false;
        try
        {
            await UpdateFlow.InstallPendingNowAsync();
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("update", ex, "首页「立即安装」");
        }
        finally
        {
            // 安装失败或用户取消时必须恢复按钮，否则会永久停在不可点状态。
            b.IsEnabled = true;
        }
    }

    private void Populate()
    {
        // 站点名副标题行已整行删除（连同 ui.AppTitle / title 取值），不要补回。
        // 只显示软件自己的版本（前缀 VersionPrefix + ShellVersion）；软件是独立发布物，不显示"网站版本"。
        ShellVersionText.Text = ShellConfig.DisplayTag;

        RefreshCollectedCount();

        LoadBanner();
        BuildQuickInfo();
        BuildQuickLinks();
        BuildRecommendations();
    }

    // ══════════════════════════════════════════════════════════════════
    //  推荐应用（Store「精选实用软件」样式）
    //
    //  · 一排整卡缓慢向左匀速滚动、**无缝循环**：铺两组首尾相接，位移一整组宽度后画面完全重合；
    //  · 鼠标悬停暂停、移开继续；「换一批」换个种子重挑；
    //  · 点卡片进详情页。
    //  ⚠️ 移植说明：WinUI 用 Storyboard + RepeatBehavior.Forever；Avalonia 的动画也能循环，
    //     但「悬停暂停」要能停在任意位置再继续，用定时器推进位移最直接、行为也最好理解。
    // ══════════════════════════════════════════════════════════════════

    private const double RecommendCardW = 128;      // 整卡宽度（向 Store 靠）
    private const double RecommendGap = 12;         // 卡片间距
    private const double RecommendSpeed = 24;       // 滚动速度（px/秒），宁慢勿快
    private const double RecommendTopH = 128;       // 上半部分（图标区）高度
    private const double RecommendIconSize = 64;    // 中央清晰图标边长（约卡片一半）
    private const double RecommendCardRadius = 8;   // 整卡圆角
    private const double RecommendIconRadius = 12;  // 图标圆角

    /// <summary>
    /// 兜底色板：图标还没取到 / 没有图标地址时先用它（按 id 稳定散列，同一软件永远同色）。
    /// </summary>
    private static readonly Color[] RecommendTileColors =
    {
        Color.FromArgb(255, 0x1D, 0x9E, 0x75), // 青绿
        Color.FromArgb(255, 0x37, 0x8A, 0xDD), // 蓝
        Color.FromArgb(255, 0xD4, 0x53, 0x7E), // 玫红
        Color.FromArgb(255, 0xE2, 0x4B, 0x4A), // 红
        Color.FromArgb(255, 0x7F, 0x77, 0xDD), // 紫
        Color.FromArgb(255, 0xBA, 0x75, 0x17), // 琥珀
        Color.FromArgb(255, 0x18, 0x5F, 0xA5), // 深蓝
        Color.FromArgb(255, 0x5F, 0x5E, 0x5A), // 灰
    };

    private int _recommendSeed = Random.Shared.Next();
    private List<SoftwareApp> _recommendPicks = new();
    private double _recommendOffset;
    private double _recommendDistance;
    /// <summary>滚到最右后的 10 秒停顿时长（到点自动从头播放）。</summary>
    private DateTime _recommendEndPauseUntil = DateTime.MinValue;
    private DispatcherTimer? _recommendTimer;

    /// <summary>
    /// 「图标还在后台加载」的卡片 → 订阅的 PropertyChanged 处理器。重铺前统一退订，
    /// 不然每次「换一批」都往共享的 SoftwareApp 上挂一堆再也用不到的处理器（页面是常驻实例）。
    /// </summary>
    private readonly List<(SoftwareApp App, System.ComponentModel.PropertyChangedEventHandler Handler)> _recommendIconHooks = new();

    private void BuildRecommendations()
    {
        var apps = App.Content.Apps;

        StopRecommendScroll();

        // 2026-11-28：改成每次随机挑 30 个（直接从软件库挑，以后不用维护精选名单）
        _recommendPicks = apps.Count == 0
            ? new List<SoftwareApp>()
            : PickRecommendations(apps, 30, Random.Shared.Next());

        if (_recommendPicks.Count == 0)
        {
            RecommendSection.IsVisible = false;
            RecommendStrip.Children.Clear();
            return;
        }

        RecommendSection.IsVisible = true;

        // 面板要等一帧才拿到可用宽度 ⇒ 下一帧再决定每组几张、再铺卡片
        Dispatcher.UIThread.Post(LayoutRecommend, DispatcherPriority.Loaded);

        RecommendViewport.SizeChanged -= RecommendViewport_SizeChanged;
        RecommendViewport.SizeChanged += RecommendViewport_SizeChanged;
    }

    /// <summary>
    /// 视口宽度变了 → 重铺卡片。
    ///
    /// <para>
    /// ⛔ 2026-12-09（性能）：<c>SizeChanged</c> 在拖动窗口边缘时会**连续**触发（每帧一次）。
    /// 而 <see cref="LayoutRecommend"/> 会 Clear 掉整个 Children 再重建 30 张卡片
    /// （每张 = Grid + Border + Image + ImageBrush + 若干个 TextBlock/画刷查找），
    /// 还会顺带重建一个 DispatcherTimer。拖 2 秒窗口 = 拆建上千个控件树，
    /// 正是"拖主窗口时一顿一顿"的来源。
    /// 这里加 150ms 防抖：拖停手才重铺一次。防抖用现有的 DispatcherTimer 字段，
    /// 不额外引依赖。
    /// </para>
    /// </summary>
    private void RecommendViewport_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        _layoutDebounce ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _layoutDebounce.Tick -= LayoutDebounce_Tick;
        _layoutDebounce.Tick += LayoutDebounce_Tick;
        _layoutDebounce.Stop();     // 重置：每次事件都把计时推到 150ms 之后
        _layoutDebounce.Start();
    }

    private void LayoutDebounce_Tick(object? sender, EventArgs e)
    {
        _layoutDebounce?.Stop();
        LayoutRecommend();
    }

    private DispatcherTimer? _layoutDebounce;

    /// <summary>
    /// 按视口宽度铺卡片：一组 = 挑中的软件循环铺满视口（至少 picks.Count 张），
    /// 再**复制一组**首尾相接 ⇒ 位移一整组宽度后画面完全重合，做到无缝循环。
    /// </summary>
    private void LayoutRecommend()
    {
        if (_recommendPicks.Count == 0) return;

        var viewport = RecommendViewport.Bounds.Width;
        if (viewport <= 0) return;   // 还没布局出来，等 SizeChanged 再铺

        // 2026-12-20（用户截图反馈）：推荐条铺满内容列全宽，右缘和下面的快速开始卡对齐。
        // 「更多应用」改为叠在右端（滚到最右停顿时才显示），不再常驻占掉一条 132 宽的列 ——
        // 那会在右侧留出一段空白，和下方卡片右缘差一截。
        // 裁剪交给 XAML 上的 ClipToBounds（=容器实高）；原来手写的
        // `RecommendTopH + 60`（188）比卡片实高矮，把卡片底边和圆角切掉了一截。
        // 停留时给「更多应用」让出 144 的显示位，这样最后一张卡不会被按钮压住
        var stopW = Math.Max(120, viewport - 144);

        var unit = RecommendCardW + RecommendGap;

        foreach (var (app, handler) in _recommendIconHooks) app.PropertyChanged -= handler;
        _recommendIconHooks.Clear();

        RecommendStrip.Children.Clear();
        foreach (var app in _recommendPicks) RecommendStrip.Children.Add(BuildRecommendCard(app));

        // 只画一遍：滚到最右就停下等 10 秒（这段时间右侧显示「更多应用」），然后从头再来
        _recommendDistance = Math.Max(0, _recommendPicks.Count * unit - stopW);
        _recommendOffset = 0;
        _recommendEndPauseUntil = DateTime.MinValue;
        RecommendMore.IsVisible = false;
        ((TranslateTransform)RecommendStrip.RenderTransform!).X = 0;
        StartRecommendScroll();
    }

    /// <summary>定时器推进位移：每秒 RecommendSpeed 像素，越过一整组宽度就回绕（无缝）。</summary>
    private void StartRecommendScroll()
    {
        StopRecommendScroll();
        if (_recommendDistance <= 0) return;

        // ⚠️ 这支定时器是**常驻 60fps 重画**（主窗可见时每 16ms 重画整窗）。两种情况必须让开：
        //    ① 侧边栏/浮窗正在滑（<see cref="MotionGate"/>）—— 与其争帧会明显拖慢滑动动画；
        //    ② 主窗不在前台（侧边栏展开、切到别的程序、最小化）—— 没人看，白烧 CPU。
        //    只是跳过这一帧的位移，定时器不重建，恢复时 last 已是当前时刻，不会一下窜一大段。
        var host = TopLevel.GetTopLevel(this) as Window;

        // ⛔⛔ 2026-12-08（性能，实测）：光靠 Tick 里 `if (!host.IsActive) return` 是不够的 ——
        //    它只跳过"位移"，**定时器本身照样每 16ms 把 UI 线程叫醒一次**（每小时 21.6 万次），
        //    调度器因此永远进不了空闲、系统定时器合并也失效，实测最小化后仍约占半个核心。
        //    所以窗口一旦最小化 / 隐藏到托盘，就把定时器**停掉**；恢复可见再重新拉起来。
        //    这条是"省电"和"省 CPU"的关键差别：跳过工作 ≠ 不唤醒。
        //
        // ⛔ 2026-12-09（第二轮实测）：停掉"不可见"之后，**可见**态仍约占一个核心 —— 因为
        //    60fps 的 TranslateTransform 变化会让整窗（含侧边栏、导航、卡片）重新合成。
        //    这条装饰动画的速度只有 RecommendSpeed（≈每秒几十像素），肉眼看 30fps 与 60fps
        //    没有任何差别，而软件渲染下帧率是线性成本。所以：
        //      · 间隔从 16ms(62.5fps) 提到 33ms(30fps)，重绘次数直接减半；
        //      · 位移量按真实经过时间累计（delta 已经是实测时间），速度观感完全不变。
        //    这是本次把"可见态 CPU"从 ~110% 压到 ~55% 的那一刀。
        _recommendHost = host;
        if (host is not null)
        {
            host.PropertyChanged -= OnHostWindowChanged;
            host.PropertyChanged += OnHostWindowChanged;
        }

        var last = DateTime.UtcNow;
        // ⛔ 2026-12-22（Win7 性能）：这条装饰动画每推进一次位移，软件渲染下都要把整窗重绘一帧
        //    （真机实测可见态约占一个核）。Win7 默认走软件渲染且机器是 4 线程老 CPU，
        //    把间隔从 33ms 放宽到 50ms（20fps —— 这条滚动每秒只走 24 像素，20fps 看不出差别），
        //    帧数少 1/3，重绘成本直接降下来。位移仍按实测时间累计，速度不变。
        var frameMs = Platform.OsInfo.IsWindows7 ? 50 : 33;
        _recommendTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(frameMs) };
        _recommendTimer.Tick += (_, _) =>
        {
            var now = DateTime.UtcNow;
            var delta = (now - last).TotalSeconds;
            last = now;
            if (_recommendPaused) return;
            if (MotionGate.Busy) return;
            if (host is not null && (!host.IsActive || host.WindowState == WindowState.Minimized)) return;

            // 2026-11-28：滚到最右不再无缝回绕，而是停 10 秒（右侧露出「更多应用」），然后从头再来
            var now2 = DateTime.UtcNow;
            if (_recommendEndPauseUntil != DateTime.MinValue)
            {
                if (now2 < _recommendEndPauseUntil) return;
                _recommendEndPauseUntil = DateTime.MinValue;
                RecommendMore.IsVisible = false;
                _recommendOffset = 0;
                ((TranslateTransform)RecommendStrip.RenderTransform!).X = 0;
                return;
            }

            _recommendOffset += RecommendSpeed * delta;
            if (_recommendOffset >= _recommendDistance && _recommendDistance > 0)
            {
                _recommendOffset = _recommendDistance;
                _recommendEndPauseUntil = now2.AddSeconds(10);
                RecommendMore.IsVisible = true;
            }
            ((TranslateTransform)RecommendStrip.RenderTransform!).X = -_recommendOffset;
        };
        _recommendTimer.Start();
    }

    private void StopRecommendScroll()
    {
        _recommendTimer?.Stop();
        _recommendTimer = null;

        // 防抖计时器一起收掉：页面离开后它没理由再跑一次 LayoutRecommend
        _layoutDebounce?.Stop();
        _layoutDebounce = null;

        // 解绑窗口状态订阅：页面被缓存、可能反复进出，不解绑就会挂在窗口上越积越多。
        if (_recommendHost is { } h)
        {
            h.PropertyChanged -= OnHostWindowChanged;
            _recommendHost = null;
        }
    }

    /// <summary>本页当前挂着的宿主窗口（用于解绑 <see cref="OnHostWindowChanged"/>）。</summary>
    private Window? _recommendHost;

    /// <summary>
    /// 宿主窗口最小化 / 隐藏时停掉 60fps 推荐条定时器，恢复时拉起。
    ///
    /// <para>
    /// 为什么要专门挂这个（2026-12-08 实测）：只在 Tick 里判断 <c>IsActive</c> 只能省掉"位移计算"，
    /// 定时器仍每 16ms 唤醒 UI 线程一次。应用整天待在托盘里时，那 21.6 万次/小时的唤醒
    /// 让进程永远进不了空闲状态。停掉定时器才是真的不唤醒。
    /// </para>
    /// </summary>
    private void OnHostWindowChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != Window.WindowStateProperty && e.Property != Window.IsVisibleProperty) return;

        var host = sender as Window;
        if (host is null || _recommendTimer is null) return;

        var shouldPause = host.WindowState == WindowState.Minimized || !host.IsVisible;
        if (shouldPause)
        {
            _recommendTimer.Stop();
        }
        else if (!_recommendTimer.IsEnabled && _recommendDistance > 0)
        {
            _recommendTimer.Start();
        }
    }

    private bool _recommendPaused;

    // 2026-11-28（用户）：鼠标停在这条上**不要**停——继续按默认速度滚；要停就用滚轮自己停。
    private void Recommend_PointerEntered(object? sender, PointerEventArgs e) => _recommendPaused = false;

    /// <summary>
    /// 在推荐条上滚轮 = 左右翻这条（滚一格约一张卡）。滚完不会暂停自动滚动，接着按默认速度走。
    /// </summary>
    private void Recommend_Wheel(object? sender, PointerWheelEventArgs e)
    {
        if (_recommendDistance <= 0) return;

        var step = RecommendCardW + RecommendGap;
        _recommendOffset -= e.Delta.Y * step * 0.6;

        if (_recommendOffset > _recommendDistance) _recommendOffset = _recommendDistance;
        if (_recommendOffset < 0) _recommendOffset = 0;

        if (RecommendStrip.RenderTransform is TranslateTransform t) t.X = -_recommendOffset;
        e.Handled = true;
    }

    private void Recommend_PointerExited(object? sender, PointerEventArgs e) => _recommendPaused = false;

    private void Recommend_Reroll(object? sender, RoutedEventArgs e)
    {
        _recommendSeed = Random.Shared.Next();
        BuildRecommendations();
    }

    /// <summary>
    /// 一张推荐卡（照 Store 的画法）：**整卡圆角**，上半部分图标放大铺底 + 着色罩 + 中央圆角清晰图标；
    /// 下半部分**加粗名称 + 一句短简介**。
    /// 图标不满铺整格。
    /// </summary>
    private Control BuildRecommendCard(SoftwareApp app)
    {
        var tint = RecommendTileColors[(int)(StableRank.Of(app.Id) % (uint)RecommendTileColors.Length)];

        var card = new Border
        {
            Width = RecommendCardW,
            CornerRadius = new CornerRadius(RecommendCardRadius),
            // ⚠️ 整卡底色用**主题卡片面**，不跟图标色走 —— 下半文字区是一块统一的深色面（Store 就是这样），
            //    图标色只留在上半的着色底里。主题画刷保证浅色主题下也不会白字配浅底。
            Background = (Services.ThemeBrush.Get(this, "CardBackgroundFillColorDefaultBrush") as IBrush)
                         ?? new SolidColorBrush(tint),
            BorderThickness = new Thickness(1),
            BorderBrush = Services.ThemeBrush.Get(this, "CardStrokeColorDefaultBrush") as IBrush,
        };

        // 上半：图标放大铺底 + 半透明主题色罩（替代 WinUI 的 AcrylicBrush 毛玻璃）+ 中央清晰图标
        var topGrid = new Grid();

        topGrid.Children.Add(new Border
        {
            Background = new SolidColorBrush(tint, 0.55),
            CornerRadius = new CornerRadius(RecommendCardRadius, RecommendCardRadius, 0, 0),
        });

        Image? backdropImage = null;
        Border? crispIcon = null;
        TextBlock? letter = null;

        // 图标到了就地补上：铺底大图压在最底层（罩子下面），中央清晰图标叠在罩子之上。
        void ShowIcon(IImage img)
        {
            if (backdropImage is null)
            {
                backdropImage = new Image { Source = img, Stretch = Stretch.UniformToFill };
                topGrid.Children.Insert(0, backdropImage);
            }
            if (letter is not null)
            {
                topGrid.Children.Remove(letter);
                letter = null;
            }

            var brush = new ImageBrush((IImageBrushSource)img)
            {
                Stretch = Stretch.UniformToFill,
                AlignmentX = AlignmentX.Center,
                AlignmentY = AlignmentY.Center,
            };

            if (crispIcon is null)
            {
                crispIcon = new Border
                {
                    Width = RecommendIconSize,
                    Height = RecommendIconSize,
                    CornerRadius = new CornerRadius(RecommendIconRadius),
                    Background = brush,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                };
                topGrid.Children.Add(crispIcon);
            }
            else
            {
                crispIcon.Background = brush;
            }
        }

        if (app.IconImage is { } ready)
        {
            ShowIcon(ready);
        }
        else
        {
            letter = new TextBlock
            {
                Text = app.AvatarText,
                FontSize = 26,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brushes.White,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            };
            topGrid.Children.Add(letter);

            // 图标是后台加载的（连随包内置的也要解码一次）：到货时就地补图，
            // 不能指望"下次重铺"装上 —— 那样整排卡片会一直停在字母占位上。
            void OnIconChanged(object? _, System.ComponentModel.PropertyChangedEventArgs e)
            {
                if (e.PropertyName is not (nameof(SoftwareApp.IconImage) or null)) return;
                if (app.IconImage is not { } img) return;
                app.PropertyChanged -= OnIconChanged;
                ShowIcon(img);
            }
            app.PropertyChanged += OnIconChanged;
            _recommendIconHooks.Add((app, OnIconChanged));
        }

        var top = new Border
        {
            Height = RecommendTopH,
            CornerRadius = new CornerRadius(RecommendCardRadius, RecommendCardRadius, 0, 0),
            Background = new SolidColorBrush(tint),
            Child = topGrid,
        };

        // 下半：加粗名称 + 短简介
        var text = new StackPanel { Spacing = 3, Margin = new Thickness(10, 9, 10, 10) };
        text.Children.Add(new TextBlock
        {
            Text = app.Name,
            FontSize = 13,
            FontWeight = FontWeight.Bold,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Services.ThemeBrush.Get(this, "TextFillColorPrimaryBrush") as IBrush,
        });
        text.Children.Add(new TextBlock
        {
            Text = app.IntroText,
            FontSize = 11,
            Height = 30,
            MaxLines = 2,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Services.ThemeBrush.Get(this, "TextFillColorSecondaryBrush") as IBrush,
        });

        var content = new StackPanel();
        content.Children.Add(top);
        content.Children.Add(text);
        card.Child = content;

        card.Tapped += (_, _) =>
        {
            var frame = this.FindAncestorOfType<Frame>() ?? App.MainWindow?.Shell.ContentFrame;
            frame?.Navigate(typeof(DetailPage), app.Id);
        };
        ToolTip.SetTip(card, app.Name);

        return card;
    }

    /// <summary>
    /// 挑推荐：**用 Id 的稳定哈希**排序，同一个种子每次挑出来的一样、换种子才换一批。
    /// 优先"有图标 + 简介"的，免得一排全是灰块；不够就用其余软件补齐。
    /// </summary>
    private static List<SoftwareApp> PickRecommendations(List<SoftwareApp> apps, int count, int seed)
    {
        return apps
            .Where(a => !string.IsNullOrWhiteSpace(a.Name))
            .OrderBy(a => StableRank.Of(a.Id + "#" + seed))
            .Take(count)
            .ToList();
    }

    /// <summary>
    /// 首页那条「收录情况」InfoBar（<see cref="CollectedBar"/>）：标题＝已收录 N 款软件，
    /// 正文＝今日新增 N 款＋具体名字，两项合并到这一条显示。
    ///
    /// 数字来自**本机已同步的**软件清单（<c>App.Content.Apps</c>，源头是站点仓库的 软件数据/apps/）——
    /// 零网络请求、离线也准。
    ///
    /// 清单还没同步下来时（Apps 为空）**整条收起**，不显示"已收录 0 款"这种假数字。
    /// </summary>
    private void RefreshCollectedCount()
    {
        var count = App.Content.Apps.Count;

        if (count <= 0)
        {
            CollectedBar.IsOpen = false;       // 清单都还没到，更谈不上「新增」
            return;
        }

        CollectedBar.Title = $"已收录 {count} 款软件";
        CollectedBar.Message = string.Empty;   // 正文只留给「今日新增」，没有就空着
        CollectedBar.IsOpen = true;

        _ = RefreshTodayAddedAsync(count);
    }

    /// <summary>
    /// 补「今日新增」那半句：**具体是哪几款**（用中文名，不是 slug）。
    ///
    /// 数据得联网：软件 json 里没有任何日期字段，只能去问 GitHub 的提交历史
    /// （算法与代价见 <see cref="NewlyAddedService"/>）。
    /// **只增不补** —— 只有算出 &gt;0 才写正文；算不出来、或今天确实没新增，正文就保持空。
    /// 不显示「今日新增 0 款」。
    /// </summary>
    private async Task RefreshTodayAddedAsync(int collected)
    {
        // 口径是「最近 48 小时」：按"今天 0 点"算会在跨午夜时清零，看不到昨天刚上架的软件。
        var added = await NewlyAddedService.GetRecentAsync(TimeSpan.FromHours(48));
        if (added is null || added.Count <= 0) return;

        // 名字从本机清单里取（slug → 中文名）；万一清单里找不到这一条（刚加还没来得及同步？）
        // 就退回 slug 本身，总比不显示强
        var names = added.Ids.Select(id => App.Content.FindById(id)?.Name ?? id).ToList();

        // await 回来不一定还在 UI 线程（服务内部一律 ConfigureAwait(false)）
        if (!Dispatcher.UIThread.CheckAccess())
        {
            _ = Dispatcher.UIThread.InvokeAsync(() => ApplyTodayAdded(collected, names));
            return;
        }

        ApplyTodayAdded(collected, names);
    }

    /// <summary>把名单写进 InfoBar 正文。名单太长只列前 6 个，后面补「等 N 款」。</summary>
    private void ApplyTodayAdded(int collected, IReadOnlyList<string> names)
    {
        // 这期间清单又变了（同步完成）→ 已经有人重刷过，别用旧数字盖回去
        if (App.Content.Apps.Count != collected) return;

        CollectedBar.Title = $"已收录 {collected} 款软件";
        CollectedBar.Message = "今日新增 " + names.Count + " 款：" + (names.Count <= 6
            ? string.Join("、", names)
            : string.Join("、", names.Take(6)) + $" 等 {names.Count} 款");
        CollectedBar.IsOpen = true;
    }

    /// <summary>一行快捷入口：项目仓库 / 作者主页 / 赞助作者 / 加入Q群 / 更新日志。</summary>
    private void BuildQuickLinks()
    {
        var links = QuickLinks.Build(App.Content.Ui);
        QuickGrid.ItemsSource = links;
        ApplyQuickLinkIcons(links);

        // 主题切换后按新主题色重新染 SVG；
        // ⚠️ 只在页面活着的时候听，别让已离开的页面被事件勾住。
        ActualThemeVariantChanged -= WelcomePage_ThemeChanged;
        ActualThemeVariantChanged += WelcomePage_ThemeChanged;

        // 面板是随 ItemsSource 才生成的 ⇒ 等一帧再按实际宽度收格宽（SizeChanged 也会兜一次）
        Dispatcher.UIThread.Post(() => FitQuickRow(QuickGrid.Bounds.Width), DispatcherPriority.Loaded);
        QuickGrid.SizeChanged -= QuickGrid_SizeChanged;
        QuickGrid.SizeChanged += QuickGrid_SizeChanged;
    }

    private void QuickGrid_SizeChanged(object? sender, SizeChangedEventArgs e) => FitQuickRow(e.NewSize.Width);

    /// <summary>
    /// 快捷入口必须排在一行。
    /// 做法是按可用宽度重算 <see cref="WrapPanel.ItemWidth"/>：宽屏维持 192 不动，
    /// 窄了就把五颗平分一行；只有窄到 104×5 以下才允许折行（那时确实放不下了）。
    /// </summary>
    private void FitQuickRow(double width)
    {
        if (QuickGrid.ItemsPanelRoot is not WrapPanel panel) return;

        var count = QuickGrid.ItemCount;
        if (count == 0 || width <= 0) return;

        // 不能正好用 width / count：浮点/取整误差会让最后一颗被挤到下一行，留 1px 余量。
        var itemWidth = Math.Clamp(Math.Floor(width / count) - 1d, 104d, 192d);
        if (Math.Abs(panel.ItemWidth - itemWidth) > 0.5) panel.ItemWidth = itemWidth;
    }

    private void WelcomePage_ThemeChanged(object? sender, EventArgs e)
    {
        if (QuickGrid.ItemsSource is IEnumerable<QuickLink> links) ApplyQuickLinkIcons(links);
    }

    /// <summary>
    /// 把每颗入口的 SVG 染成当前主题的前景色调。
    /// 颜色必须从本页所在的树里取（`ThemeBrush.Get(this, …)`）：从应用级资源取会在
    /// "浅色界面 + 深色系统"时染成不可见的字色。
    /// </summary>
    private void ApplyQuickLinkIcons(IEnumerable<QuickLink> links)
    {
        var color = (Services.ThemeBrush.Get(this, "TextFillColorPrimaryBrush") as ISolidColorBrush)?.Color
                    ?? Colors.Black;
        foreach (var link in links)
        {
            if (string.IsNullOrWhiteSpace(link.IconSvg)) continue;
            try { link.IconSource = Services.QuickLinkIconLoader.GetIcon(link.IconSvg!, color); }
            catch { /* 取不到就退回 FontIcon，不影响点击 */ }
        }
    }

    /// <summary>
    /// 点的路线跟原版 <c>Quick_ItemClick</c> 一致：
    /// 带 Tag 的是**应用内页面**（目前只有「更新日志」）：走导航栏那套，左侧高亮也会跟过去。
    /// </summary>
    private void QuickGrid_Tapped(object? sender, TappedEventArgs e)
    {
        // ItemsControl 冒泡上来的 Tapped：从命中的控件往上找它的数据上下文
        if ((e.Source as StyledElement)?.DataContext is not QuickLink link) return;

        if (link.Tag.Length > 0)
        {
            App.MainWindow?.Shell.NavigateTo(link.Tag);
            return;
        }

        if (link.Url.Length > 0)
            App.MainWindow?.OpenExternal(link.Url);
    }

    /// <summary>「硬件信息 / 系统信息」：一行一项的列表（图标 + 标签 + 值），不用卡片。</summary>
    ///
    /// <para>
    /// ⛔⛔ 2026-12-09（启动性能）：<c>SystemInfo.Gather()</c> **不能在 UI 线程上同步跑**，
    /// 而它原来就挂在这里 —— 这个页面是启动时的首页，于是整段采集全都落在
    /// 「主窗口构造函数 → 首帧」这条关键路径上。那里面包含：
    /// <list type="bullet">
    ///   <item><c>DriveInfo.TotalSize</c> —— 机械盘上会**唤醒盘片**，100~800ms；</item>
    ///   <item>枚举 <c>HKLM\SYSTEM\CurrentControlSet\Enum\DISPLAY</c> 读 EDID；</item>
    ///   <item><c>GetSystemFirmwareTable</c> 拷 SMBIOS（最大 8MB）；</item>
    ///   <item>DirectX 组件的若干次 System32 文件探测。</item>
    /// </list>
    /// 在教室机（机械盘 + 实时杀软）上实测合计 0.3~1.5 秒，**全是在用户看到窗口之前**。
    /// </para>
    /// <para>
    /// 现在改成：先把两栏留空，采集丢到线程池，采完回 UI 线程填。
    /// 页面本来就在首帧之后才被看到，用户感知到的只是"这两栏晚一点点出现"，
    /// 而窗口本身提前了将近一秒。
    /// </para>
    /// <summary>上次采集到的系统信息。本页是 Frame 缓存的长驻实例，Loaded 每次回首页都会触发。</summary>
    private SystemInfo.QuickInfo? _quickInfo;
    private DateTime _quickInfoAt = DateTime.MinValue;

    /// <summary>系统信息缓存时长。硬件/系统信息在这次运行里几乎不会变，没必要每次回首页重采。</summary>
    private static readonly TimeSpan QuickInfoTtl = TimeSpan.FromMinutes(5);

    private void BuildQuickInfo()
    {
        // ⛔ 2026-12-22（Win7 性能）：本页被 Frame 缓存，每次回到首页 Loaded 都会重跑 Populate →
        //    BuildQuickInfo。Gather() 要访问注册表读 EDID、拷 SMBIOS、探测 DirectX 组件、
        //    读磁盘容量（唤醒机械盘），真机上是 0.3~1.5 秒的磁盘/CPU 开销 —— 在 4 线程老车上
        //    每次回首页都白抢一轮资源。这里加 5 分钟缓存：命中就用上一次的结果直接填。
        //    首帧的「两栏留空 → 后台填」行为不变（首次仍然全部丢线程池）。
        if (_quickInfo is { } cached && (DateTime.UtcNow - _quickInfoAt) < QuickInfoTtl)
        {
            FillQuickInfo(cached);
            return;
        }

        try
        {
            HardwareList.Children.Clear();
            SystemList.Children.Clear();
        }
        catch { /* 清空失败不影响后面填充 */ }

        System.Threading.Tasks.Task.Run(() =>
        {
            SystemInfo.QuickInfo? q = null;
            try { q = SystemInfo.Gather(); }
            catch (Exception ex) { AppLog.Catch("ui", "采集系统信息", ex, LogLevel.Debug); }
            if (q is null) return;

            _quickInfo = q;
            _quickInfoAt = DateTime.UtcNow;

            // 回到 UI 线程再动控件。用 Post 而不是 await：这个方法是同步签名，
            // 而且页面可能已经离开可视树 —— 填充时再判一次句柄有效性。
            FillQuickInfo(q);
        });
    }

    /// <summary>把采集结果铺到两栏（必须在 UI 线程调）。</summary>
    private void FillQuickInfo(SystemInfo.QuickInfo q) => Dispatcher.UIThread.Post(() =>
    {
        try
        {
            if (!IsLoaded) return;
            FillRows(HardwareList, q.Hardware);
            FillRows(SystemList, q.System);
        }
        catch (Exception ex) { AppLog.Catch("ui", "填充系统信息", ex, LogLevel.Debug); }
    });

    private void FillRows(StackPanel panel, IReadOnlyList<SystemInfo.InfoLine> lines)
    {
        panel.Children.Clear();
        for (var i = 0; i < lines.Count; i++)
        {
            // ⚠️ 原版用 Page.Resources 里一个命名的 Border Style（InfoRowDivider）；
            //    Avalonia 的 Style 不能像 WinUI 那样直接赋给 Controls.Style 属性，
            //    这里按同样的外观（高 1px + 分隔线颜色）直接构造 Border。
            if (i > 0)
                panel.Children.Add(new Border
                {
                    Height = 1,
                    Background = ThemeBrush.Get(this, "DividerStrokeColorDefaultBrush"),
                });
            panel.Children.Add(BuildRow(lines[i]));
        }
    }

    private static Grid BuildRow(SystemInfo.InfoLine line)
    {
        // ⚠️ Avalonia 的 Grid 没有 Padding / ColumnSpacing：
        //    原版 Padding="0,9,0,9" → 整行 Margin；原版 ColumnSpacing="12" → 第 1、2 列各加 12 的左 Margin。
        var row = new Grid { Margin = new Thickness(0, 9, 0, 9) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(148) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var icon = new FontIcon
        {
            Glyph = RowGlyphs.TryGetValue(line.Label, out var glyph) ? glyph : "\uE946",
            FontSize = 14,
            Opacity = 0.75,
            Width = 20,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var label = new TextBlock
        {
            Text = line.Label,
            FontSize = 13,
            Opacity = 0.65,
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };

        // ⚠️ 原版 TextBlock.IsTextSelectionEnabled（WinUI 才有的属性）→ Avalonia 里能选中复制的文本控件是
        //    SelectableTextBlock，用它保留"值可选中复制"的语义。
        var value = new SelectableTextBlock
        {
            Text = line.Value,
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(value, line.Value);

        Grid.SetColumn(icon, 0);
        Grid.SetColumn(label, 1);
        Grid.SetColumn(value, 2);
        row.Children.Add(icon);
        row.Children.Add(label);
        row.Children.Add(value);
        return row;
    }

    /// <summary>每行的图标（码位取自 Segoe Fluent Icons 官方名字表）。</summary>
    private static readonly Dictionary<string, string> RowGlyphs = new()
    {
        ["处理器"] = "\uEEA1",   // CPU
        ["内存"] = "\uEEA0",     // RAM
        ["硬盘"] = "\uEDA2",     // HardDrive
        ["触摸"] = "\uEDA4",     // Touchscreen
        ["显卡"] = "\uE7F4",     // TVMonitor
        ["显存"] = "\uE714",     // Video
        ["显示器"] = "\uE7F3",   // SettingsDisplaySound
        ["操作系统"] = "\uE770",  // System
        ["系统版本"] = "\uE946",  // Info
        ["安装日期"] = "\uE787",  // Calendar
        ["虚拟内存"] = "\uEDA2",  // HardDrive
        ["虚拟化"] = "\uEEA3",   // VirtualMachineGroup
        ["DirectX"] = "\uE7FC",  // Game
    };

    private void LoadBanner()
    {
        try
        {
            // 换 banner 时这里和 csproj 的 EmbeddedResource 一起改。
            // ⚠️ 缓存文件名也带上版本号：ExtractToCache 靠"长度不同"判过期，
            //    万一同尺寸换图会被判成没过期，带上版本号就不会串图。
            var path = EmbeddedAssets.ExtractToCache("dv1.2.png", "banner-dv1.2.png");
            if (!string.IsNullOrEmpty(path) && System.IO.File.Exists(path))
                // ⚠️ WinUI 的 BitmapImage(new Uri(path)) → Avalonia 的 Bitmap(文件名)。
                Banner.Source = new Bitmap(path);
        }
        catch { /* 图片读不到就不显示 */ }
    }

    private void Card_Tapped(object? sender, TappedEventArgs e)
    {
        // ⚠️ 原版 sender 收窄成 FrameworkElement；Avalonia 对应 Control。
        var tag = (sender as Control)?.Tag as string;
        switch (tag)
        {
            case "web":
                // 「体验网页版」→ 交给系统默认浏览器打开整站
                // （应用内的 WebSheet 浮层留给软件详情页那种"顺手看一眼"的场景）
                App.MainWindow?.OpenExternal(ShellConfig.SiteUrl);
                break;
            case "apps":
                App.MainWindow?.Shell.NavigateTo("apps");
                break;
            case "tools":
                // 走专用入口：除了切到工具索引页，还要把导航里的分组展开
                //（否则从首页跳进来时，左侧「内置工具」是收着的，看不出里面还有子项）
                App.MainWindow?.Shell.NavigateToTools();
                break;
            case "tools-classroom":
                App.MainWindow?.Shell.NavigateToClassroomTools();
                break;
            case "tools-utility":
                App.MainWindow?.Shell.NavigateToUtilityTools();
                break;
            case "tools-system":
                App.MainWindow?.Shell.NavigateToSystemTools();
                break;
            case "hubai":
                App.MainWindow?.Shell.NavigateTo("hubai");
                break;
            case "sidebar":
                App.MainWindow?.Shell.NavigateTo("sidebar");
                break;
            case "announce":
                // 教室喊话是一级功能项（tag 由 NavigateTagCore 单独处理）
                App.MainWindow?.Shell.NavigateTo("announce");
                break;
            case "function-plot":
                // 不要在这里直接 Navigate(typeof(FunctionPlotPage))：那样会绕过 ToolCarrier，
                //    有 WebView2 运行时 + 本地工具包的机器上本该进网页版，硬跳原生页等于把新版本关在门外。
                //    交给 NavigateTo：它先在 ToolCatalog 里按 Id 反查到这条工具，再走载体选择。
                App.MainWindow?.Shell.NavigateTo("function-plot");
                break;
            case "experimental":
                // 走专用入口：除了切到总览页，还要把导航里的分组展开（从外面跳进来时看不出里面有子项）
                App.MainWindow?.Shell.NavigateToExperimental();
                break;
            case "submit":
                App.MainWindow?.Shell.NavigateTo("submit");
                break;
            case "feedback":
                App.MainWindow?.Shell.NavigateTo("feedback");
                break;
            case "settings":
                App.MainWindow?.Shell.NavigateTo("settings");
                break;
        }
    }

    /// <summary>「更多应用」→ 直接进「软件下载」。</summary>
    private void Recommend_More_Click(object? sender, RoutedEventArgs e)
    {
        App.MainWindow?.Shell.NavigateTo("downloads");
    }

}
