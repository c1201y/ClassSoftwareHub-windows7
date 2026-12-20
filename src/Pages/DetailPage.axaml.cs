using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Platform;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// 软件详情页（原生）。版式照站点 DownloadDetailPage.vue：
/// 头部（图标 / 名称 / 标语 / 分类徽标）→ 应用介绍 → 屏幕截图 → 分享 → 详细信息（版本·体积·系统·官网·GitHub）
/// → 小提示 → 下载（应用商店卡 + 下载项：平台·备注·体积·校验值 + 下载 + GitHub 加速）。
/// 所有链接都交给系统（浏览器 / 下载工具）。
/// </summary>
public sealed partial class DetailPage : PageBase
{
    private string _storeUrl = "";
    private string _shareLink = "";
    private Button? _lastCopyButton;
    private DispatcherTimer? _copyTimer;
    private SoftwareApp? _app;

    /// <summary>
    /// 屏幕截图（2026-12-19 自上游 T32 移植）：已经过校验的预览图地址，和放大层当前停在第几张。
    /// ⚠️ 图是异步下载+解码的（Avalonia 的 Bitmap 不能像 WinUI 的 BitmapImage 那样直接给个 Uri 自己加载），
    ///     所以用 _previewEpoch 认「这一轮是不是还是当前这个软件的」—— 切页/重进后迟到的解码结果必须丢弃。
    /// </summary>
    private readonly List<string> _previewUrls = new();
    private readonly List<Border> _previewZoomBadges = new();
    private int _previewIndex = -1;
    private int _previewEpoch;

    /// <summary>翻页按钮一次挪多远：一张卡 380 + 间隔 12。</summary>
    private const double PreviewStep = 392;

    public DetailPage()
    {
        InitializeComponent();

        // 截图条的箭头可用性跟着滚动位置/视口走（2026-12-19 自上游 T32 移植；
        // WinUI ViewChanged + SizeChanged → Avalonia ScrollChanged，视口变化也走它）。
        PreviewScroller.ScrollChanged += (_, _) => UpdatePreviewArrows();

        // 放大角标跟着指针走：进到图片条就显形，离开就收起（与上游一致）。
        PreviewScroller.PointerEntered += (_, _) => SetPreviewZoomBadges(true);
        PreviewScroller.PointerMoved += (_, _) => SetPreviewZoomBadges(true);
        PreviewScroller.PointerExited += (_, _) => SetPreviewZoomBadges(false);

        Unloaded += (_, _) =>
        {
            // 离开页面把「已复制」提示定时器停掉
            _copyTimer?.Stop();
            DetachApp();
        };
    }

    /// <summary>
    /// 退订图标状态通知。
    ///
    /// ⚠️ 必须在**离开页面时**退订。`_app` 来自 App.Content.Apps —— 那是进程级静态单例，
    /// 委托是"单例持有页面"，页面不持有单例；而宿主 Frame 的 CacheSize = 0、页面根本不缓存。
    /// 所以只靠 OnNavigatedTo 里"退订上一个"救不了：**每进一次详情页就永久泄漏一个 Page**，
    /// 翻得越多漏得越多（教学机内存小，必须堵）。
    ///
    /// OnNavigatedFrom 与 Unloaded 都挂一道：前者是导航时必定触发，后者兜住非导航的移除，
    /// 重复调用无害（`_app` 已置空就直接返回）。
    /// </summary>
    private void DetachApp()
    {
        if (_app is null) return;
        _app.PropertyChanged -= App_PropertyChanged;
        _app = null;
        _previewEpoch++;   // 迟到的截图解码不许再动已经离开的页面
        ClosePreviewLightbox();
        PreviewStrip.Children.Clear();   // 先把控件对 Bitmap 的引用断开，再 Dispose
        foreach (var old in _previewBitmaps.Values)
        {
            try { old.Dispose(); } catch { }
        }
        _previewBitmaps.Clear();
    }

    public override void OnNavigatedFrom()
    {
        DetachApp();
    }

    public override void OnNavigatedTo(object? parameter)
    {
        // 换软件时先把上一个的图标通知退订，避免占位字形被旧软件的状态带歪
        if (_app is not null) _app.PropertyChanged -= App_PropertyChanged;

        var ui = App.Content.Ui;
        IntroTitle.Text = ui.T("detail.intro", "应用介绍");
        InfoTitle.Text = ui.T("detail.info", "详细信息");
        DownloadsTitle.Text = ui.T("detail.downloads", "下载");
        StoreTitle.Text = ui.T("detail.store-title", "在 Microsoft Store 中获取");
        StoreDesc.Text = ui.T("detail.store-desc", "由微软商店托管，安装后自动更新，无需手动下载安装包。");
        StoreButton.Content = ui.T("detail.store-button", "获取");
        StoreOnlyHint.Text = ui.T("detail.store-only", "该软件通过 Microsoft Store 分发，单击上方按钮打开商店页面即可获取");

        // 商店图标：内嵌资源解到缓存再绑，避免 unpackaged 下取不到
        if (StoreLogo.Source is null) StoreLogo.Source = LoadStoreLogo();
        StoreLogo.IsVisible = StoreLogo.Source is not null;

        var app = App.Content.FindById(parameter as string ?? "");
        if (app is null)
        {
            AppName.Text = ui.T("detail.not-found", "未找到该软件。");
            // ⚠️ Avalonia 没有 Visibility 枚举 → bool IsVisible。
            AppTagline.IsVisible = false;
            CategoryBadge.IsVisible = false;
            HeroMeta.IsVisible = false;
            IntroTitle.IsVisible = false;
            AppDescription.IsVisible = false;
            PreviewSection.IsVisible = false;
            ShareCard.IsVisible = false;
            // 截图可能还在后台解码：提高纪元让迟到的结果直接丢弃，同时收掉灯箱并释放上一轮的图
            _previewEpoch++;
            ClosePreviewLightbox();
            PreviewStrip.Children.Clear();
            foreach (var old in _previewBitmaps.Values)
            {
                try { old.Dispose(); } catch { }
            }
            _previewBitmaps.Clear();
            _previewUrls.Clear();
            OssBar.IsOpen = false;
            OssBar.IsVisible = false;
            InfoTitle.IsVisible = false;
            DownloadsTitle.IsVisible = false;
            Rail.IsVisible = false;
            BodyGrid.ColumnDefinitions[1].Width = new GridLength(0);
            Hero.Opacity = 0;
            return;
        }

        // 找到软件了：把上一页可能留下的"未找到"隐藏态恢复回来
        Rail.IsVisible = true;
        BodyGrid.ColumnDefinitions[1].Width = new GridLength(300);

        // ── 头部 ──
        AppName.Text = app.Name;
        AppTagline.Text = app.Tagline;
        AppTagline.IsVisible = app.Tagline.Length > 0;

        var category = app.CategoryDisplay.Length > 0 ? app.CategoryDisplay : App.Content.CategoryName(app.Category);
        CategoryText.Text = category;
        CategoryBadge.IsVisible = category.Length > 0;

        // 占位字形先兜底（没图/加载中/失败都显示），图片加载成功后由 IconPlaceholder 通知收掉
        _app = app;
        app.PropertyChanged += App_PropertyChanged;
        ApplyIcon();

        // ── 应用介绍 ──
        AppDescription.Text = app.Description;
        AppDescription.IsVisible = app.Description.Length > 0;
        IntroTitle.IsVisible = AppDescription.IsVisible;

        // ── 屏幕截图（2026-12-19 自上游 T32 移植）──
        BuildPreviewStrip(app, ui);

        // ── 分享（2026-12-19 自上游 T33 移植）──
        ShareTitle.Text = ui.T("detail.share-title", "分享这个软件");
        ShareButtonText.Text = ui.T("detail.share", "分享");
        _shareLink = ShareLinkFor(app.Id);
        ShareUrlText.Text = _shareLink;
        ShareCard.IsVisible = _shareLink.Length > 0;

        // ── 来源说明（文件存在本站对象存储时）──
        // 只有 `oss://` 那种「文件真的在咱们机器上」的才需要：其余都是官方直链或网盘跳转，
        // 用户点下去看到的是官方域名，本来就清楚文件从哪来（2026-11-01）。
        if (app.HasOssDownload)
        {
            OssBar.Title = ui.T("detail.oss-title", "来源说明");
            OssBar.Message = ui.T("detail.oss-notice",
                "文件由投稿者上传，本站未作修改，请自行核对来源与安全性。");
            OssBar.IsOpen = true;
            OssBar.IsVisible = true;
        }
        else
        {
            // ⛔ 关着的 InfoBar 仍会占掉一排高度，必须显式收起
            OssBar.IsOpen = false;
            OssBar.IsVisible = false;
        }

        // ── 小提示 ──
        if (app.Notice.Length > 0)
        {
            NoticeBar.Title = ui.T("detail.notice-title", "小提示");
            NoticeBar.Message = app.Notice;
            NoticeBar.IsOpen = true;
            NoticeBar.IsVisible = true;
        }
        else
        {
            // ⛔ 关着的 InfoBar 仍会占掉一排高度，必须显式收起
            NoticeBar.IsOpen = false;
            NoticeBar.IsVisible = false;
        }

        // ── 详细信息 ──
        InfoList.Children.Clear();
        AddInfoRow(ui.T("detail.version", "软件版本"), app.Version);
        AddInfoRow(ui.T("detail.size", "软件体积"), app.Size);
        AddInfoRow(ui.T("detail.system", "系统限制"), app.System);
        AddLinkRow(ui.T("detail.website", "官方网站"), app.Website);
        AddLinkRow(ui.T("detail.github", "GitHub"), app.Github);
        // 开发者 / 开源协议：选填字段，⛔ 不能用 AddInfoRow（它会给空值补一句「待补充」，
        // 而这两个字段没有就是没有，补占位反而像漏填）。
        AddOptionalRow(ui.T("detail.author", "开发者"), app.Author);
        AddOptionalRow(ui.T("detail.license", "开源协议"), app.License);
        FinishInfoRows();   // 行与行之间补细分割线（末行不画）

        // ── 下载 ──
        // 商店项不进下载列表，交给上方那张商店卡（2026-10-18 对齐上游：判据是 DownloadLinkKind）
        _storeUrl = app.Store.Length > 0
            ? app.Store
            : app.Downloads.FirstOrDefault(d => d.Kind == DownloadKind.Store)?.Url ?? "";
        var others = app.Downloads.Where(d => d.Kind != DownloadKind.Store).ToList();

        StoreCard.IsVisible = _storeUrl.Length > 0;
        StoreOnlyHint.IsVisible = _storeUrl.Length > 0 && others.Count == 0;
        DownloadList.ItemsSource = others;

        // 微软商店本体是个特例：这台电脑要是没装商店，商店链接点开是没反应的 —— 提示一下怎么装回来
        var isStoreItself = Services.StoreRepair.IsStoreItself(app.Id, _storeUrl);
        if (isStoreItself && _storeUrl.Length > 0)
        {
            StoreOnlyHint.Text = "本机未安装 Microsoft Store 时，「打开」将无响应，此时可选择「一键恢复商店」。";
            StoreOnlyHint.IsVisible = true;
        }

        // ── 数据问题 ──
        var issues = App.Content.Issues
            .Where(i => i.File.Contains(app.Id, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (issues.Count > 0)
        {
            IssueBar.Title = "该软件的数据存在提示";
            IssueBar.Message = string.Join("\n", issues.Select(i => i.File + "：" + i.Message));
            IssueBar.IsOpen = true;
        }

        // ── 顶栏副标题、推荐应用、主题色（2026-10-18 自上游 1.2.0 移植）──
        var meta = string.Join("　·　", new[] { app.VersionText, app.Size, app.System }
            .Where(s => !string.IsNullOrWhiteSpace(s)));
        HeroMeta.Text = meta;
        HeroMeta.IsVisible = meta.Length > 0;

        BuildRecommendations(app);
        _ = ApplyHeroColorAsync(app);
    }

    /// <summary>
    /// 右栏「推荐应用」：先取同分类的，不够就用其他软件补齐。
    /// 标题不能叫「相似应用」—— 补齐的那部分只是别的软件，名不副实。
    /// 用 Id 的稳定哈希排序而不是 Random —— 同一台机器每次进来顺序一致。
    /// </summary>
    private void BuildRecommendations(SoftwareApp app)
    {
        var pool = App.Content.Apps
            .Where(a => !string.Equals(a.Id, app.Id, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var same = pool
            .Where(a => string.Equals(a.Category, app.Category, StringComparison.OrdinalIgnoreCase))
            .OrderBy(a => StableRank.Of(a.Id))
            .ToList();

        var picks = same.Take(6).ToList();

        if (picks.Count < 6)
        {
            picks.AddRange(pool
                .Except(picks)
                .OrderBy(a => StableRank.Of(a.Id + "|rest"))
                .Take(6 - picks.Count));
        }

        RecommendList.ItemsSource = picks;
        RecommendList.IsVisible = picks.Count > 0;
        RailEmpty.IsVisible = picks.Count == 0;
    }

    private void Recommend_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not SoftwareApp target) return;

        // 详情页 → 详情页：走可视图树上的 ContentFrame（与搜索命中跳详情同一条路）
        var frame = this.FindAncestorOfType<Frame>() ?? App.MainWindow?.Shell.ContentFrame;
        frame?.Navigate(typeof(DetailPage), target.Id);
    }

    /// <summary>
    /// 把当前软件的图标刷到头部（图标是异步下载的，所以要能被重复调用）。
    /// ⚠️ 原版用 ImageBrush 一次性设上、由 BitmapImage 自己驱动 Image 刷新；
    ///    Avalonia 的 Bitmap 是纯数据对象，图标到位后必须重新赋值一次 Source。
    /// </summary>
    private void ApplyIcon()
    {
        IconImage.Source = _app?.IconImage;
        IconFallback.IsVisible = _app?.IconPlaceholder ?? true;
        ApplyAvatar();
        if (_app is { } app) _ = ApplyHeroColorAsync(app);
    }

    /// <summary>
    /// 顶部色带：一律等图标主色，颜色没就绪之前色带是透明的（等于页面底色）。
    ///
    /// 只有两种情况会立刻上色：① 列表页已预热（缓存命中，进页面就是最终色）；
    /// ② 取不到色（黑白图标 / SVG / 网络失败）⇒ 退回强调色兜底。
    /// 其余情况取到后再淡入，避免出现"先一个色、再换一个色"的割裂观感。
    /// </summary>
    private async Task ApplyHeroColorAsync(SoftwareApp app)
    {
        if (Services.IconPalette.TryGetCached(app.Icon, out var ready))
        {
            PaintHero(app, ready, fade: false);
            return;
        }

        var picked = await Services.IconPalette.PickAsync(app.Icon);

        if (picked is { } color)
        {
            PaintHero(app, color, fade: true);
            return;
        }

        // 兜底：没有主色可用，直接上强调色（不做淡入，免得看着像还在加载）
        var fallback = (Services.ThemeBrush.Get(this, "AccentFillColorDefaultBrush") as SolidColorBrush)?.Color
                       ?? Color.FromArgb(255, 0, 95, 184);
        PaintHero(app, fallback, fade: false);
    }

    private void PaintHero(SoftwareApp app, Color color, bool fade)
    {
        // 期间可能已经导航到别的软件 —— 比 Id，别把 A 的颜色刷到 B 页面上
        if (_app is null || !string.Equals(_app.Id, app.Id, StringComparison.OrdinalIgnoreCase)) return;

        Hero.Background = Services.IconPalette.Gradient(color);

        if (!fade)
        {
            Hero.Opacity = 1;
            return;
        }

        // ⚠️ WinUI 的 Storyboard + DoubleAnimation → Avalonia 的 Animation（FillMode=Forward）。
        var anim = new Avalonia.Animation.Animation
        {
            Duration = TimeSpan.FromMilliseconds(260),
            Easing = new Avalonia.Animation.Easings.CubicEaseOut(),
            FillMode = Avalonia.Animation.FillMode.Forward,
            Children =
            {
                new Avalonia.Animation.KeyFrame
                {
                    Cue = new Avalonia.Animation.Cue(0d),
                    Setters = { new Avalonia.Styling.Setter(Visual.OpacityProperty, 0d) },
                },
                new Avalonia.Animation.KeyFrame
                {
                    Cue = new Avalonia.Animation.Cue(1d),
                    Setters = { new Avalonia.Styling.Setter(Visual.OpacityProperty, 1d) },
                },
            },
        };

        _ = anim.RunAsync(Hero);
    }

    /// <summary>
    /// 兜底头像的底色 + 首字。图标地址是第三方 CDN，可能整片不可达，
    /// 此时页头用彩色方块配应用首字代替图标。
    /// </summary>
    private void ApplyAvatar()
    {
        if (_app is null) return;
        try
        {
            IconFallback.Background = _app.AvatarBrush;
            IconFallbackText.Text = _app.AvatarText;
        }
        catch
        {
        }
    }

    /// <summary>详细信息里的一行（左侧标签固定宽度，右侧值可选中复制）。</summary>
    private void AddInfoRow(string label, string value)
    {
        var row = NewInfoRow(label);
        // ⚠️ 原版 TextBlock.IsTextSelectionEnabled → Avalonia 用 SelectableTextBlock。
        var text = new SelectableTextBlock
        {
            Text = value.Length > 0 ? value : App.Content.Ui.T("detail.pending", "待补充"),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),   // 原版 Grid.ColumnSpacing=12
            Opacity = value.Length > 0 ? 1.0 : 0.6,
        };
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        InfoList.Children.Add(row);
    }

    /// <summary>
    /// 选填的一行（开发者 / 开源协议）。没值就整行不出现。
    ///
    /// ⚠️ 跟 <see cref="AddInfoRow"/> 的唯一区别就在这里：版本 / 体积 / 系统是必有信息，
    /// 空着要补一句「待补充」才不显得像坏了；而作者和协议本来就是选填，补占位反而像漏填。
    /// </summary>
    private void AddOptionalRow(string label, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;

        var row = NewInfoRow(label);
        // 与原版 TextBlock.IsTextSelectionEnabled 对齐 → Avalonia 用 SelectableTextBlock（同 AddInfoRow）
        var text = new SelectableTextBlock
        {
            Text = value.Trim(),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
        };
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        InfoList.Children.Add(row);
    }

    private void AddLinkRow(string label, string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        var row = NewInfoRow(label);
        // ⚠️ 原版 HyperlinkButton 是 WinUI 控件；Avalonia 也有同名控件（Avalonia.Controls.HyperlinkButton）。
        var link = new HyperlinkButton { Content = url, Padding = new Thickness(0), Tag = url, Margin = new Thickness(12, 0, 0, 0) };
        link.Click += (s, _) => { if (((HyperlinkButton)s!).Tag is string u) Open(u); };
        Grid.SetColumn(link, 1);
        row.Children.Add(link);
        InfoList.Children.Add(row);
    }

    /// <summary>
    /// 一行详细信息。
    /// 不放进灰色卡片：靠行间细分割线 + 上下留白分组，与商店详情区的做法一致。
    /// 分割线只画在行与行之间，末行不画（见下面 FinishInfoRows）。
    /// </summary>
    private static Grid NewInfoRow(string label)
    {
        var row = new Grid { Margin = new Thickness(0, 11, 0, 11) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(104) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 13,
            Opacity = 0.58,
            VerticalAlignment = VerticalAlignment.Center,
        });
        return row;
    }

    /// <summary>给信息行之间补分割线：行与行之间画一条，末行不画。</summary>
    private void FinishInfoRows()
    {
        var rows = InfoList.Children.OfType<Grid>().ToList();
        for (var i = 0; i < rows.Count - 1; i++)
        {
            // 把「行 + 分割线」包进一个纵向 StackPanel 里
            var index = InfoList.Children.IndexOf(rows[i]);
            var wrapper = new StackPanel();
            InfoList.Children.RemoveAt(index);
            wrapper.Children.Add(rows[i]);
            wrapper.Children.Add(new Border
            {
                Height = 1,
                Background = Services.ThemeBrush.Get(this, "DividerStrokeColorDefaultBrush") as IBrush
                             ?? new SolidColorBrush(Color.FromArgb(0x18, 0, 0, 0)),
            });
            InfoList.Children.Insert(index, wrapper);
        }
    }

    /// <summary>
    /// 微软商店图标（`Assets/StoreLogo.png`，内嵌资源 ⇒ 跟着 exe 走、离线可用）。
    /// ⚠️ WinUI 原版走 <c>Services.EmbeddedAssets.ExtractToCache</c> 解到缓存再用文件路径；
    ///    本移植版的 csproj 只把 <c>Assets\**\*.png</c> 收成 AvaloniaResource（不是 EmbeddedResource），
    ///    所以改成直接读 <c>avares://ClassSoftwareHub/Assets/StoreLogo.png</c>，效果一样、还少一次落盘。
    ///    （StoreLogo.png 已在仓库 Assets 里；资源缺失时返回 null、卡片自动收起图标，⛔ 别让整页崩掉。）
    /// </summary>
    private static Avalonia.Media.Imaging.Bitmap? LoadStoreLogo()
    {
        try
        {
            var uri = new Uri("avares://ClassSoftwareHub/Assets/StoreLogo.png");
            using var stream = Avalonia.Platform.AssetLoader.Open(uri);
            return stream is null ? null : new Avalonia.Media.Imaging.Bitmap(stream);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("ui", "加载商店图标", ex, Core.LogLevel.Debug);
            return null;
        }
    }

    private async void Store_Click(object? sender, RoutedEventArgs e)
    {
        // async void 中逃逸的异常会直接终止进程，统一在入口处兜住。
        try { await Store_ClickAsync(); }
        catch (Exception ex) { Core.AppLog.Catch("ui", "打开微软商店", ex); }
    }

    private async Task Store_ClickAsync()
    {
        if (_storeUrl.Length == 0) return;

        // 微软商店本体 → 特例（能顺带把商店装回来）
        if (Services.StoreRepair.IsStoreItself(_app?.Id, _storeUrl))
        {
            await ShowStoreSelfDialogAsync();
            return;
        }

        // 其余软件：转成商店协议 → 直接拉起「微软商店」应用（别再开浏览器了）
        App.MainWindow?.OpenStore(_storeUrl);
    }

    private void Download_Click(object? sender, RoutedEventArgs e)
    {
        // 「下载」= 原样直连 GitHub 官方，不做任何加速改写（与网页端两个按钮的分工一致）。
        // 想加速就点旁边那条「加速下载」—— 它才走自建节点 / 公益镜像。
        if (sender is Button b && b.Tag is string url && url.Length > 0)
            OpenDownload(url, b, Services.DownloadRoute.Official);
    }

    /// <summary>
    /// 拆分按钮的**主键**（左半边「下载」）。
    /// ⚠️ Avalonia 11.2.8 的 SplitButton.Click 是普通 RoutedEventArgs（WinUI 那边是 SplitButtonClickEventArgs）。
    /// </summary>
    private void DownloadSplit_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is SplitButton b && b.Tag is string url && url.Length > 0)
            OpenDownload(url, b, Services.DownloadRoute.Official);
    }

    /// <summary>「下载到其他文件夹…」：这一次换地方存，不改默认位置。</summary>
    private async void DownloadTo_Click(object? sender, RoutedEventArgs e)
    {
        try { await DownloadTo_ClickAsync(sender, e); }
        catch (Exception ex) { AppLog.Catch("download", "下载到其他文件夹", ex); }
    }

    private async Task DownloadTo_ClickAsync(object? sender, RoutedEventArgs e)
    {
        var url = (sender as Control)?.Tag as string ?? "";
        if (url.Length == 0) return;

        var folder = await PickFolderAsync();
        if (string.IsNullOrEmpty(folder)) return;

        var item = _app?.Downloads.FirstOrDefault(d => string.Equals(d.Url, url, StringComparison.OrdinalIgnoreCase));
        // ⚠️ 必须把清单里的校验值一并传下去（2026-12-19 对齐上游 V26/DowloadService expectedHash）：
        //    MainWindow.DownloadFile 要加 expectedHash 可选参数（MainWindow 不归本 agent 改，见回复的接线说明）。
        App.MainWindow?.DownloadFile(url, DownloadNameFor(item), Services.DownloadRoute.Official, folder, item?.Hash);
    }

    private void OpenDownloadFolder_Click(object? sender, RoutedEventArgs e)
        => Services.DownloadService.OpenDownloadsFolder();

    /// <summary>选一个文件夹；用户点取消或对话框打不开都返回 null（打不开只记日志，不打扰用户）。</summary>
    private async Task<string?> PickFolderAsync()
    {
        try
        {
            // ⚠️ Win7 走 FilePickerCompat 兜底（Avalonia 选择器在「库」里选位置会静默失败）。
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return null;

            var r = await FilePickerCompat.PickFolderAsync(top, "选择下载文件夹");
            if (r.Error is not null)
            {
                AppLog.Warn("download", "选择下载目录｜结果=被拒绝｜原因=" + r.Error);
                return null;
            }
            return r.Files.Count > 0 ? r.Files[0] : null;
        }
        catch (Exception ex)
        {
            AppLog.Catch("download", "选择下载目录", ex);
            return null;
        }
    }

    /// <summary>
    /// 下载按钮分流（判据统一到 <see cref="DownloadKind"/> 四分类，
    /// 不保留「只看后缀」的第二套实现）：
    ///   · 微软商店本体 → 特例（商店没装的话商店链接是死的，得能把商店装回来）
    ///   · 商店页 → 拉起「微软商店」应用
    ///   · 文件直链 → 原生下载
    ///   · 网盘 / 官网页面 → 开在浮层里，让人自己点
    /// </summary>
    private async void OpenDownload(string url, Control? source = null,
        Services.DownloadRoute route = Services.DownloadRoute.Setting)
    {
        try
        {
        if (Services.StoreRepair.IsStoreItself(_app?.Id, url))
        {
            await ShowStoreSelfDialogAsync();
            return;
        }

        var item = _app?.Downloads.FirstOrDefault(d => string.Equals(d.Url, url, StringComparison.OrdinalIgnoreCase));
        var kind = item?.Kind ?? DownloadLinkKind.Of(url);

        switch (kind)
        {
            case DownloadKind.Store:
                App.MainWindow?.OpenStore(url);
                return;

            case DownloadKind.File:
                // 校验值一并传下去（2026-12-19 对齐上游 V26；MainWindow.DownloadFile 的 expectedHash 参数由 lead 接线）。
                App.MainWindow?.DownloadFile(url, DownloadNameFor(item), route, expectedHash: item?.Hash);
                return;

            case DownloadKind.Netdisk:
                App.MainWindow?.ShowWebSheet(url, "网盘下载");
                return;
        }

        // Page：链接是官网下载页 —— 交给网页浮层，让人自己在页面上点
        App.MainWindow?.ShowWebSheet(url, "官网下载");
        }
        catch (Exception ex)
        {
            AppLog.Fail("ui", ex, "打开下载链接");
        }
    }

    /// <summary>
    /// 微软商店本体专用：一是打开商店；二是「没装 / 被精简掉了」时用 wsreset -i 装回来。
    /// ⚠️ 原版对话框带 XamlRoot；FluentAvalonia 的 ContentDialog 没有 XamlRoot，直接 ShowAsync() 即可。
    /// </summary>
    private async Task ShowStoreSelfDialogAsync()
    {
        var dialog = new ContentDialog
        {
            Title = "Microsoft Store（微软商店）",
            Content = new TextBlock
            {
                Text = "若本机未安装 Microsoft Store，商店链接将无法打开：安装过程依赖商店自身。\n\n" +
                       "· 打开微软商店：跳转到「Microsoft Store」应用\n" +
                       "· 未安装或已损坏：调用系统自带方式重新安装（约 1 至 2 分钟，期间可能出现命令行窗口，请勿关闭）",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "打开微软商店",
            SecondaryButtonText = "一键恢复商店",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };

        switch (await dialog.ShowAsync())
        {
            case ContentDialogResult.Primary:
                App.MainWindow?.OpenStore(_storeUrl);
                break;

            case ContentDialogResult.Secondary:
                if (Services.StoreRepair.Reinstall())
                {
                    await new ContentDialog
                    {
                        Title = "已开始安装微软商店",
                        Content = new TextBlock
                        {
                            Text = "如出现命令行窗口，请等待其自动关闭（约 1 至 2 分钟）。\n" +
                                   "安装完成后，Microsoft Store 会出现在开始菜单中，返回此处再次单击「打开微软商店」即可。",
                            TextWrapping = TextWrapping.Wrap,
                        },
                        CloseButtonText = "确定",
                    }.ShowAsync();
                }
                else
                {
                    await new ContentDialog
                    {
                        Title = "无法启动安装",
                        Content = new TextBlock
                        {
                            Text = "可在开始菜单中搜索 Microsoft Store，或用浏览器访问 " +
                                   "https://apps.microsoft.com/detail/9wzdncrfjbmp 手动安装。",
                            TextWrapping = TextWrapping.Wrap,
                        },
                        CloseButtonText = "确定",
                    }.ShowAsync();
                }
                break;
        }
    }

    // ═══════════════════════════════════════════════════════════════════════
    //  屏幕截图预览 / 灯箱（2026-12-19 自上游 dv1.2.5-insider1.1 T32 移植）
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>已解码的预览图（按 URL 缓存，最多 5 张；离开页面时随实例一起丢掉）。</summary>
    private readonly Dictionary<string, Bitmap> _previewBitmaps = new();

    /// <summary>截图条里每个缩略图的放大角标（进到图片条才显形，离开就收起，照上游）。</summary>
    private void SetPreviewZoomBadges(bool visible)
    {
        foreach (var badge in _previewZoomBadges) badge.IsVisible = visible;
    }

    /// <summary>左右翻页按钮的显隐与可用性：只有多张才显形；到头/到尾分别禁用（照上游 UpdatePreviewArrows）。</summary>
    private void UpdatePreviewArrows()
    {
        var multiple = PreviewStrip.Children.Count > 1;
        PreviewPrevButton.IsVisible = multiple;
        PreviewNextButton.IsVisible = multiple;
        // ⚠️ WinUI HorizontalOffset / ScrollableWidth → Avalonia Offset.X / ScrollBarMaximum.X
        //    （Avalonia 的 ScrollBarMaximum 是「可滚动的最大偏移」，不是滑块的视觉宽度）。
        PreviewPrevButton.IsEnabled = multiple && PreviewScroller.Offset.X > 0.5;
        PreviewNextButton.IsEnabled = multiple && PreviewScroller.Offset.X < PreviewScroller.ScrollBarMaximum.X - 0.5;
    }

    private void PreviewPrev_Click(object? sender, RoutedEventArgs e)
    {
        PreviewScroller.Offset = new Vector(
            Math.Max(0, PreviewScroller.Offset.X - PreviewStep), PreviewScroller.Offset.Y);
    }

    private void PreviewNext_Click(object? sender, RoutedEventArgs e)
    {
        PreviewScroller.Offset = new Vector(
            Math.Min(PreviewScroller.ScrollBarMaximum.X, PreviewScroller.Offset.X + PreviewStep), PreviewScroller.Offset.Y);
    }

    /// <summary>
    /// 建截图条。没有预览图 / 全是非法地址 ⇒ <c>PreviewSection</c> 整块隐藏（不留空标题）。
    /// ⚠️ 原版 <c>PreviewStrip</c> 直接给 <c>BitmapImage(uri)</c> 会自动异步加载；
    ///    Avalonia 的 <see cref="Bitmap"/> 得自己下载并解码，所以这里是「先放图的位置，
    ///    后台下载解码完再回 UI 线程赋值」，并且用 <see cref="_previewEpoch"/> 丢掉过期的结果。
    /// </summary>
    private void BuildPreviewStrip(SoftwareApp app, UiText ui)
    {
        PreviewTitle.Text = ui.T("detail.previews", "屏幕截图");

        _previewEpoch++;
        var epoch = _previewEpoch;

        PreviewStrip.Children.Clear();
        _previewUrls.Clear();
        _previewZoomBadges.Clear();
        ClosePreviewLightbox();
        // ⚠️ 离开/换软件时把上一轮解出来的图释放掉（教学机内存小）；先 ClosePreviewLightbox 断开引用再 Dispose。
        foreach (var old in _previewBitmaps.Values)
        {
            try { old.Dispose(); } catch { }
        }
        _previewBitmaps.Clear();

        // 最多 5 张；只收绝对 http(s) 地址（服务端 /api/preview 给的是带 token 的本站地址）。
        foreach (var raw in app.Previews)
        {
            if (_previewUrls.Count >= 5) break;
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)) continue;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) continue;
            var url = raw.Trim();
            if (url.Length == 0 || _previewUrls.Contains(url)) continue;

            var index = _previewUrls.Count;
            var image = new Image
            {
                Width = 380,
                Height = 214,
                Stretch = Stretch.UniformToFill,
            };

            var zoomBadge = new Border
            {
                Width = 34,
                Height = 34,
                CornerRadius = new CornerRadius(17),
                Background = new SolidColorBrush(Color.FromArgb(0xCC, 0, 0, 0)),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(8),
                IsVisible = false,
                IsHitTestVisible = false,
                Child = new FluentAvalonia.UI.Controls.FontIcon
                {
                    Glyph = "\uE8A3",
                    FontSize = 14,
                    Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)),
                },
            };

            // 命中层：几乎全透明的底，用 PointerEntered/Exited 管角标、Tapped 打开灯箱。
            var hit = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)),
                Child = zoomBadge,
            };
            var capturedBadge = zoomBadge;
            hit.PointerEntered += (_, _) => capturedBadge.IsVisible = true;
            hit.PointerExited += (_, _) => capturedBadge.IsVisible = false;
            hit.Tapped += (_, _) => ShowPreviewLightbox(index);

            var card = new Grid { Width = 380, Height = 214 };
            card.Children.Add(image);
            card.Children.Add(hit);

            PreviewStrip.Children.Add(new Border
            {
                Width = 380,
                Height = 214,
                CornerRadius = new CornerRadius(8),
                ClipToBounds = true,
                Child = card,
            });

            _previewUrls.Add(url);
            _previewZoomBadges.Add(zoomBadge);
            _ = LoadPreviewAsync(url, image, epoch);
        }

        var count = PreviewStrip.Children.Count;
        PreviewSection.IsVisible = count > 0;
        PreviewCount.Text = count > 0 ? $"共 {count} 张" : "";
        UpdatePreviewArrows();
    }

    /// <summary>
    /// 后台把一张预览图落到本地缓存再解码，成功后回 UI 线程赋给 <paramref name="image"/>。
    /// ⚠️ 复用 <see cref="Services.AppIconCache.EnsureCachedFileAsync"/> 下载并落盘（同一 URL 只下一次、
    ///    8 秒超时、失败不抛），解码用 <see cref="Bitmap.DecodeToWidth"/> 限宽 900（灯箱大图也用同一张）。
    ///    过期（换了软件 / 离开页面）的结果直接丢弃。
    /// </summary>
    private async Task LoadPreviewAsync(string url, Image image, int epoch)
    {
        try
        {
            Bitmap? bitmap = null;
            var file = await Task.Run(async () =>
            {
                var path = await Services.AppIconCache.EnsureCachedFileAsync(url).ConfigureAwait(false);
                if (string.IsNullOrEmpty(path)) return null;

                try
                {
                    using var fs = File.OpenRead(path);
                    bitmap = Bitmap.DecodeToWidth(fs, 900);   // 后台线程解码；Bitmap 是纯数据对象，可跨线程交给 UI
                }
                catch
                {
                    bitmap = null;
                }
                return path;
            }).ConfigureAwait(false);

            if (file is null || bitmap is null) return;

            var bmp = bitmap!;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (epoch != _previewEpoch) { bmp.Dispose(); return; }   // 已经换了软件 / 离开页面
                _previewBitmaps[url] = bmp;
                image.Source = bmp;
                // 灯箱正停在这一张（用户点得快、图还没解码完）：解码一到位就补上大图
                if (_previewIndex >= 0 && _previewIndex < _previewUrls.Count
                    && string.Equals(_previewUrls[_previewIndex], url, StringComparison.Ordinal))
                    PreviewLightboxImage.Source = bmp;
            });
        }
        catch (Exception ex)
        {
            // 取不到就留空白卡位；不打断页面其他部分，也 ⛔ 不因此把整块截图条隐藏。
            AppLog.Catch("detail", "加载预览图", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>打开灯箱：显示第 index 张，并在还没解码完时先拉一次（照上游 ShowPreviewLightbox）。</summary>
    private void ShowPreviewLightbox(int index)
    {
        if (index < 0 || index >= _previewUrls.Count) return;

        _previewIndex = index;
        PreviewLightboxCount.Text = $"{index + 1} / {_previewUrls.Count}";
        PreviewLightboxPrev.IsEnabled = index > 0;
        PreviewLightboxNext.IsEnabled = index < _previewUrls.Count - 1;
        PreviewLightboxImage.Source = _previewBitmaps.TryGetValue(_previewUrls[index], out var bmp) ? bmp : null;
        PreviewLightbox.IsVisible = true;
    }

    private void ClosePreviewLightbox()
    {
        _previewIndex = -1;
        PreviewLightbox.IsVisible = false;
        PreviewLightboxImage.Source = null;
    }

    private void PreviewLightboxClose_Click(object? sender, RoutedEventArgs e) => ClosePreviewLightbox();

    private void PreviewLightboxPrev_Click(object? sender, RoutedEventArgs e) => ShowPreviewLightbox(_previewIndex - 1);

    private void PreviewLightboxNext_Click(object? sender, RoutedEventArgs e) => ShowPreviewLightbox(_previewIndex + 1);

    // ═══════════════════════════════════════════════════════════════════════
    //  分享（2026-12-19 自上游 dv1.2.5-insider1.1 T33 移植）
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>分享链接固定指向主域网页，镜像域名不参与分享。</summary>
    private static string ShareLinkFor(string id)
        => "https://classsoftwarehub.cn/#/download/" + Uri.EscapeDataString(id);

    private async void Share_Click(object? sender, RoutedEventArgs e)
    {
        if (_app is null || _shareLink.Length == 0) return;

        try
        {
            var qr = Services.QrCodeImage.Render(_shareLink);

            // 二维码必须白底才扫得出，不跟主题走。
            var paper = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14),
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = new Image
                {
                    Source = qr.Bitmap,
                    Width = 232,
                    Height = 232,
                    Stretch = Stretch.Uniform,
                },
            };

            var body = new StackPanel { Spacing = 12, Width = 300 };
            body.Children.Add(paper);
            body.Children.Add(new TextBlock
            {
                Text = _shareLink,
                FontSize = 12,
                Opacity = 0.65,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
            });
            body.Children.Add(new TextBlock
            {
                Text = "用手机扫码打开这个页面",
                FontSize = 12,
                Opacity = 0.55,
                TextAlignment = TextAlignment.Center,
            });

            var dialog = new ContentDialog
            {
                Title = _app.Name,
                Content = body,
                PrimaryButtonText = "复制链接",
                SecondaryButtonText = "保存二维码",
                CloseButtonText = "关闭",
                DefaultButton = ContentDialogButton.Primary,
            };

            // 复制后留在弹窗里，方便接着保存；按钮文字临时反馈一下。
            // ⚠️ WinUI ContentDialog 的 PrimaryButtonClick → FluentAvalonia 同名事件；
            //    args.Cancel = true 让弹窗保持打开（与上游一致）。
            dialog.PrimaryButtonClick += async (_, args) =>
            {
                args.Cancel = true;
                if (await CopyShareLinkAsync()) dialog.PrimaryButtonText = "已复制";
            };
            dialog.SecondaryButtonClick += async (_, args) =>
            {
                args.Cancel = true;
                await SaveQrAsync(qr);
            };

            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            AppLog.Catch("detail", "打开分享弹窗", ex);
        }
    }

    private async Task<bool> CopyShareLinkAsync()
    {
        try
        {
            // ⚠️ WinRT 的 Clipboard.SetContent(DataPackage) → Avalonia 的 TopLevel.Clipboard.SetTextAsync。
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null) return false;
            await clipboard.SetTextAsync(_shareLink);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn("detail", "复制分享链接失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>保存分享二维码 PNG（2026-12-19 自上游 T33：WinRT FileSavePicker → Avalonia StorageProvider）。</summary>
    private async Task SaveQrAsync(Services.QrRenderResult qr)
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;

            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "保存二维码",
                SuggestedFileName = "csh-" + (_app?.Id ?? "software"),
                DefaultExtension = "png",
                FileTypeChoices = new List<FilePickerFileType>
                {
                    new("PNG 图片") { Patterns = new[] { "*.png" } },
                },
            });
            if (file is null) return;

            var png = await Services.QrCodeImage.EncodePngAsync(qr.Bitmap);
            await using var stream = await file.OpenWriteAsync();
            await stream.WriteAsync(png, 0, png.Length);
        }
        catch (Exception ex)
        {
            AppLog.Warn("detail", "保存分享二维码失败：" + ex.Message);
        }
    }

    /// <summary>下载文件名：优先「软件名 + 版本」，实在没有就让 DownloadService 从 URL 猜。</summary>
    private string? DownloadNameFor(DownloadItem? item)
    {
        if (_app is null) return null;

        var platform = item?.Platform ?? "";

        // 用软件名当文件名，扩展名从 URL 里取 —— 这样下载下来是「微信 4.0.exe」而不是一串 hash
        var name = _app.Name;
        if (!string.IsNullOrWhiteSpace(platform)) name += " " + platform;
        if (!string.IsNullOrWhiteSpace(_app.Version)) name += " " + _app.Version;
        return name.Trim();
    }

    /// <summary>校验值：点一下把完整哈希复制走，2 秒后文案还原。</summary>
    private async void CopyHash_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string hash || hash.Length == 0) return;

        try
        {
            // ⚠️ WinRT 的 Clipboard.SetContent(DataPackage) → Avalonia 的
            //    TopLevel.Clipboard.SetTextAsync（IClipboard）。
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null) return;
            await clipboard.SetTextAsync(hash);
        }
        catch
        {
            return; // 剪贴板拿不到就什么都不做，完整值在 tooltip 里还能手选
        }

        b.Content = App.Content.Ui.T("detail.hash-copied", "已复制");
        _lastCopyButton = b;

        // ⚠️ WinUI DispatcherQueueTimer → Avalonia DispatcherTimer（Tick 里自己 Stop，
        //    等价原版 IsRepeating = false）。
        _copyTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _copyTimer.Tick -= CopyTimer_Tick;
        _copyTimer.Tick += CopyTimer_Tick;
        _copyTimer.Start();
    }

    /// <summary>
    /// 「校验」：带着这个校验值跳到「编码 / 哈希工具」的**文件模式**，用户把刚下好的安装包
    /// 拖进去就自动比对 —— 省掉"自己打开工具 → 找到哈希 → 复制 → 粘贴 → 再选文件"那一串。
    /// 走 <c>viaList: false</c>：不铺工具列表，看完返回一次就回到这张详情页。
    /// </summary>
    private void HashCheck_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string hash || hash.Length == 0) return;

        try
        {
            App.MainWindow?.Shell.NavigateToTool(
                typeof(Tools.EncodingToolPage),
                new Tools.HashCheckRequest(hash, _app?.Name ?? ""),
                viaList: false);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("ui", "跳转到哈希校验页", ex);
        }
    }

    private void CopyTimer_Tick(object? sender, EventArgs e)
    {
        _copyTimer?.Stop();
        if (_lastCopyButton?.DataContext is DownloadItem item)
            _lastCopyButton.Content = item.HashChipText;
        _lastCopyButton = null;
    }

    /// <summary>
    /// 「加速下载」：**不再让用户自己挑镜像**，点了直接开下 —— 走哪条路由程序定：
    ///   ① 自建加速（本站 Worker 代签 → 自建节点限时直链，最快最稳）；
    ///   ② 自建不可用 → 并行测速 4 条公益镜像，最快的先用、其余按速度兜底；
    ///   ③ 全都不行 → GitHub 官方直链收尾（绝不把下载堵死）。
    ///
    /// 具体的挑选在 <see cref="Services.GithubRoute.ResolveAsync"/> 与
    /// <see cref="Services.DownloadService"/> 里做（逐条候选依次重试），界面这边只负责
    /// 把「要加速」这个意图传下去 —— 所以这里没有浮层、没有清单。
    /// </summary>
    private void Mirror_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string url || url.Length == 0) return;
        OpenDownload(url, b, Services.DownloadRoute.Accelerated);
    }

    /// <summary>
    /// 打开链接：http(s) 一律走应用内网页浮层（不再甩到浏览器），
    /// 其它协议（ms-windows-store: 等）才交给系统。
    /// </summary>
    private void Open(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;

        if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            App.MainWindow?.ShowWebSheet(url);
            return;
        }

        // ⚠️ WinRT Launcher.LaunchUriAsync → Avalonia TopLevel.Launcher.LaunchUriAsync。
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is not null) _ = top.Launcher.LaunchUriAsync(new Uri(url));
        }
        catch { /* 打不开就算了 */ }
    }

    // 图标加载状态变了（成功 → 收掉兜底头像；失败 → 继续顶着）
    private void App_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SoftwareApp.IconPlaceholder) && _app is not null)
        {
            IconFallback.IsVisible = _app.IconPlaceholder;
            ApplyAvatar();
        }
        // ⚠️ Avalonia 的 Bitmap 不会自己刷新 Image，图标到位后要重新赋一次 Source。
        else if (e.PropertyName == nameof(SoftwareApp.IconImage) && _app is not null)
            IconImage.Source = _app.IconImage;
    }
}
