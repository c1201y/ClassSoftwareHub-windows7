using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Controls;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Views;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services.Updating;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>原生设置页：关于（最上，突出版本号）/ 外观 / 窗口行为 / 内容。改动即时生效。</summary>
public sealed partial class SettingsPage : PageBase
{
    private bool _loading = true;
    private bool _contentBusy;

    /// <summary>
    /// 「本地缓存」「本地日志」「本地安装包」「版本记录」「从仓库装回旧版本」五个列表的分页：
    /// 每页最多这么多条。展开后一屏拉不到头 → 改成翻页；数量不超一页时整条分页栏收起来。
    /// </summary>
    private const int ListPageSize = 10;

    private int _cachePage = 1;
    private int _logPage = 1;
    private int _installerPage = 1;
    private int _localHistoryPage = 1;
    private int _historyPage = 1;

    /// <summary>
    /// 「从仓库装回旧版本」加载过的那一份（最多 20 条）。
    /// ⚠️ 翻页**只翻这份缓存**，⛔不重新打网络 —— GitHub 那一步又慢又容易被限流，
    ///    点一下「下一页」就重新拉一次，体验会很糟。要刷新得再点那颗「从仓库加载」按钮。
    /// </summary>
    private IReadOnlyList<UpdateRelease>? _historyReleases;

    /// <summary>「从仓库装回旧版本」列表末尾那句说明（稳定通道只列正式版）；没有就不显示。</summary>
    private string? _historyNote;

    /// <summary>
    /// 打开设置页后把滚动位置拉回顶部的定时器。
    /// 必须存字段 —— DispatcherTimer 被 GC 收走就不会触发。
    /// </summary>
    private DispatcherTimer? _settleTimer;

    public SettingsPage()
    {
        InitializeComponent();

        // 「版本记录」展开时才去读本机记录。
        // ⚠️ 原版监听 Toolkit SettingsExpander 的 Expanded 事件；FA 没有这个事件，
        //    这里改监听 IsExpandedProperty（见 SettingsPage.axaml 里那条移植说明）。
        HistoryExpander.PropertyChanged += (_, e) =>
        {
            if (e.Property == SettingsExpander.IsExpandedProperty && HistoryExpander.IsExpanded)
            {
                _localHistoryPage = 1;      // 重新展开＝从第一页看起
                LoadLocalHistory();
            }
        };

        // 「本地安装包」展开时才去读目录。
        // ⚠️ 原版监听 Toolkit SettingsExpander 的 Expanded 事件；FA 没有这个事件，
        //    这里改监听 IsExpandedProperty（同 HistoryExpander 的写法）。
        InstallerExpander.PropertyChanged += (_, e) =>
        {
            if (e.Property == SettingsExpander.IsExpandedProperty && InstallerExpander.IsExpanded)
            {
                _installerPage = 1;         // 重新展开＝从第一页看起
                RefreshInstallerList();
            }
        };

        // 「本地缓存」「本地日志」展开时才去读目录（同上面两个的写法）。
        CacheExpander.PropertyChanged += (_, e) =>
        {
            if (e.Property == SettingsExpander.IsExpandedProperty && CacheExpander.IsExpanded)
            {
                _cachePage = 1;             // 重新展开＝从第一页看起
                RefreshCacheList();
            }
        };
        LogExpander.PropertyChanged += (_, e) =>
        {
            if (e.Property == SettingsExpander.IsExpandedProperty && LogExpander.IsExpanded)
            {
                _logPage = 1;               // 重新展开＝从第一页看起
                RefreshLogList();
            }
        };

    }

    public override void OnNavigatedTo(object? parameter)
    {
        _loading = true;

        // 后台同步完成时这一屏要自己更新（安装包不自带清单，首次进来多半还空着）。
        // ⚠️ 页面实例会被框架缓存（长驻），先 -= 再 += 保证只挂一次。
        App.Content.Changed -= OnContentChanged;
        App.Content.Changed += OnContentChanged;

        var s = App.Settings.Current;
        BackdropCombo.SelectedIndex = s.Backdrop switch
        {
            "mica" => 1,
            "solid" => 2,
            "image" => 3,
            _ => 0
        };
        SyncBackdropImagePanel(s);

        // 课件续页总开关回填（2026-12-11）
        PptResumeSwitch.IsChecked = s.PptResumeEnabled;

        // ClassIsland 联动方式回填（2026-12-08）
        CiLinkModeCombo.SelectedIndex = s.ClassIslandLinkMode switch
        {
            "manual" => 1,
            "off" => 2,
            _ => 0
        };

        // Win7 / Win10 1803 以前都没有系统材质可上，实际效果是壁纸模糊（磨砂），说明写清楚免得误解。
        // 系统「透明效果」被关掉时同理：DWM 接受背板却一笔都不画，窗口只会透出清晰壁纸 ——
        // 这种环境会直接退纯色（不再拿磨砂顶替），这里必须点明去哪儿恢复。
        BackdropCard.Description = OsInfo.IsWindows7
            ? "Win7 不支持系统背景材质（云母/亚克力），主界面固定使用壁纸模糊的磨砂底色。"
            : OsInfo.IsWindows10OrLater && !OsInfo.SupportsAcrylicBlur
                ? "当前系统版本（Win10 1803 以前）没有云母/亚克力，主界面使用壁纸模糊的磨砂底色。"
                : !OsInfo.TransparencyEffectsEnabled
                    ? "系统「透明效果」已关闭，云母/亚克力不会显示，主界面退回纯色。"
                      + "到「系统功能 → 关闭透明效果」关掉那一项即可恢复，"
                      + "或去 设置 → 个性化 → 颜色 → 透明效果 打开。"
                    : "主界面、常用工具浮窗与截图编辑窗都随此项；截图框选层与钉图不参与。";
        AutoStartSwitch.IsChecked = s.AutoStart;
        MinimizeSwitch.IsChecked = s.MinimizeOnStart;
        RememberSwitch.IsChecked = s.RememberWindowBounds;
        TraySwitch.IsChecked = s.CloseToTray;
        ShellMenuSwitch.IsChecked = s.ShellMenuEnabled;
        // 快捷应用的位置（自上游 1.2.5 移植；未知值一律落回「工具左侧」）
        SidebarPinnedPositionCombo.SelectedIndex =
            string.Equals(s.SidebarPinnedPosition, "top", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        LoadHotkeySettings();
        RefreshLicenseCard();

        // 2026-10-07（对齐上游 dv1.1.0）：原「常用工具窗口 / 侧边栏」与「截图自动保存」两组设置项，
        // 上游 2026-10-01 搬去了「侧边布局」页 —— 这里的初始化与处理函数一并删干净（见 SidebarLayoutPage）。

        ThemeCombo.SelectedIndex = s.Theme switch
        {
            "light" => 1,
            "dark" => 2,
            _ => 0
        };

        // 外部组件（分体）外观
        SplitThemeSwitch.IsChecked = s.SplitTheme;
        ExtThemeCombo.SelectedIndex = s.ExternalTheme switch
        {
            "light" => 1,
            "dark" => 2,
            _ => 0
        };
        UpdateExtThemeAvailability();
        UpdateMinimizeAvailability();

        ChannelCombo.SelectedIndex = UpdateChannels.Parse(s.UpdateChannel) == UpdateChannel.Insider ? 1 : 0;
        AutoCheckSwitch.IsChecked = s.AutoCheckUpdate;
        // 自动下载 / 安装时机（自上游 1.2.4 移植）：下拉项索引与 UpdateInstallModes 三态一一对应
        AutoDownloadSwitch.IsChecked = s.AutoDownloadUpdate;
        InstallModeCombo.SelectedIndex = UpdateInstallModes.Parse(s.UpdateInstallMode) switch
        {
            UpdateInstallModes.AfterDownload => 1,
            UpdateInstallModes.OnNextLaunch => 2,
            _ => 0,
        };
        // 安装包保留数量：下拉项 1~10 与索引一一对应；存档里的怪值夹回 1~10 再定位
        KeepCombo.SelectedIndex = Math.Clamp(s.InstallerKeepCount, 1, 10) - 1;
        // 缓存保留数量：同款下拉（1~10 与索引一一对应）
        CacheKeepCombo.SelectedIndex = Math.Clamp(s.CacheKeepCount, 1, 10) - 1;
        // 日志保留天数：3/7/15/30/永不（Tag 存天数，0 = 永不删除）；存档里出现别的值一律落回「7 天」
        LogKeepCombo.SelectedIndex = LogKeepIndex(s.LogKeepDays);
        // 查阅单词：词典源优先级（1.8）。老存档、手改坏的值一律归到「离线优先」
        DictSourceCombo.SelectedIndex = Core.Dictionary.DictSourceModes.Normalize(s.DictionarySource) switch
        {
            Core.Dictionary.DictSourceModes.OnlineFirst => 1,
            Core.Dictionary.DictSourceModes.OfflineOnly => 2,
            Core.Dictionary.DictSourceModes.OnlineOnly => 3,
            _ => 0
        };
        // 助手模板（自上游 dv1.2.4 移植）：default→0 / course→1 / solver→2 / coder→3，未知值落回「通用助手」
        AiTemplateCombo.SelectedIndex = s.HubAiTemplate switch
        {
            "course" => 1,
            "solver" => 2,
            "coder" => 3,
            _ => 0,
        };
        UpdateCurrent.Text = $"当前版本：{ShellConfig.DisplayTag}· 更新源：{UpdateService.CreateDefault().Source.DisplayName}";

        // 显示器信息（自上游 dv1.2.3-insider1.3 移植）
        try
        {
            Services.DisplayCapabilities.Refresh(TopLevel.GetTopLevel(this) as Window);
            DisplayInfoText.Text = Services.DisplayCapabilities.Current.Summary;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("display", "刷新显示器信息", ex, Core.LogLevel.Debug);
            DisplayInfoText.Text = "暂时读不到显示器信息。";
        }

        // 教室喊话已独立成页（内置工具 → 教室喊话），设置页只剩跳转按钮（AnnouncePageJump_Click）。

        RefreshContentInfo();
            BuildAboutHeader();
            BuildQuickLinks();
            _loading = false;

        // GitHub 下载取用路径（软件内容 → GitHub 应用更新加速源）；与上游设置页一致，默认自动。
        GithubRouteCombo.SelectedIndex = Services.GithubRoute.Current switch
        {
            Services.GithubRoutes.SelfHosted => 1,
            Services.GithubRoutes.Official => 2,
            _ => 0
        };
        UpdateGithubRouteHint();
        RefreshDownloadFolder();

        // 「版本记录」固定折叠：里面是十几条运行记录，摊开会把设置页拉得极长。
        // ⚠️ 只在 XAML 里写 IsExpanded="False" 不够 —— 实测加载过程中仍会被撑开，这里再压一次。
        HistoryExpander.IsExpanded = false;
        InstallerExpander.IsExpanded = false;
        CacheExpander.IsExpanded = false;
        LogExpander.IsExpanded = false;

        // 打开设置页固定从顶部开始：卡片高度会被设置值二次刷新，ScrollViewer 的锚点跟着漂，
        // 实测会直接停到「常用工具」那一段（2026-09-28）。
        _settleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _settleTimer.Tick += (_, _) =>
        {
            _settleTimer.Stop();
            // ⚠️ 原版 ScrollViewer.ChangeView(null, 0, null, true)；Avalonia 没有 ChangeView，
            //    直接写 Offset（同样的"带动画滚回顶部"在这里不做 —— 原样本意就是瞬间归零）。
            RootScroll.Offset = new Vector(RootScroll.Offset.X, 0);

            // 折叠区在导航后 200ms（早已过布局）再压一次，防"首帧摊开"。
            HistoryExpander.IsExpanded = false;
            InstallerExpander.IsExpanded = false;
            LogExpander.IsExpanded = false;
        };
        _settleTimer.Start();

    }

    // ══════════════════════════ 诊断 ══════════════════════════

    /// <summary>设置 → 诊断 → 日志查看（正式入口，不放实验性分组）。
    /// 走 ShellPage 的导航（左侧「设置」保持高亮），返回键能回到设置页。</summary>
    private void OpenLogViewer_Click(object? sender, RoutedEventArgs e)
    {
        App.MainWindow?.Shell.NavigateTo("log-viewer");
    }

    /// <summary>设置迁移（自上游 dv1.2.3-insider1.1 移植）：开独立窗口，不占导航。</summary>
    private void OpenMigration_Click(object? sender, RoutedEventArgs e)
        => Views.MigrationWindow.Show();

    /// <summary>Hub AI 二级设置页（2026-10-18 上游新增；2026-10-22 移植）。和日志查看同一套走法：直跳，返回靠导航栏。</summary>
    private void OpenHubAiSettings_Click(object? sender, RoutedEventArgs e)
    {
        App.MainWindow?.Shell.NavigateToHubAiSettings();
    }

    /// <summary>跳到「关于」页（自上游 dv1.2.2 移植）。</summary>
    private void OpenAbout_Click(object? sender, RoutedEventArgs e)
    {
        try { App.MainWindow?.Shell.NavigateTo("about"); }
        catch (Exception ex) { AppLog.Catch("settings", "打开关于页", ex, LogLevel.Debug); }
    }


    public override void OnNavigatedFrom()
    {
        App.Content.Changed -= OnContentChanged;

        // 防抖计时器收尾：离开页面时把还没落盘的那次**立刻做掉**，别把用户刚拖出来的值丢掉。
        if (_backdropApplyTimer is { IsEnabled: true })
        {
            _backdropApplyTimer.Stop();
            BackdropApplyTimer_Tick(null, EventArgs.Empty);
        }
        _settleTimer?.Stop();

        base.OnNavigatedFrom();
    }

    /// <summary>
    /// 应用链接（<c>csh://settings/update</c> 这类，需求 1:18）落地：滚到对应分组。
    ///
    /// <para>
    /// ⚠️ 认不出的分组就停在页面顶部 —— 链接里写的分组可能来自更新的版本，
    ///    为此报错不值得；记一条日志便于对账。
    /// </para>
    /// </summary>
    public void ActivateSection(string? section)
    {
        var key = (section ?? "").Trim().ToLowerInvariant();

        Control? target = key switch
        {
            "appearance" or "theme" => ThemeCard,
            "startup" => StartupCard,
            "hubai" or "ai" => HubAiCard,
            "cache" => CacheExpander,
            "logs" or "log" => LogExpander,
            "content" => ContentCard,
            "update" or "updates" or "version" => UpdateSectionHeader,
            "about" => AboutVersion,
            _ => null,
        };

        if (target is null)
        {
            try { RootScroll.Offset = new Vector(0, 0); } catch { }
            AppLog.Info("ui", $"设置跳转｜结果=未识别分组｜分组={section}｜处置=停在页面顶部");
            return;
        }

        // ⚠️ 刚 Navigate 过来时目标可能还没布局完，此时 BringIntoView 会**静默无效**。
        //    排到 Background 优先级（布局之后）再滚，并隔一拍补一次，避开"第一次没量到"。
        void ScrollNow()
        {
            try { target.BringIntoView(); } catch { }
        }

        Dispatcher.UIThread.Post(ScrollNow, DispatcherPriority.Background);
        DispatcherTimer.RunOnce(ScrollNow, TimeSpan.FromMilliseconds(150));
    }

    /// <summary>内容变了 → 刷新这一组摘要（手动同步进行中就别抢它刚写上的状态行）。</summary>
    private void OnContentChanged()
    {
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            _ = Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(OnContentChanged);
            return;
        }
        if (_contentBusy) return;
        RefreshContentInfo();
    }

    private void RefreshContentInfo()
    {
        var c = App.Content;
        ContentSummary.Text = c.HasData
            ? $"{c.Apps.Count} 个软件 · {c.Categories.Count} 个分类" +
              (c.ContentVersion.Length > 0 ? $" · 内容版本 {c.ContentVersion}" : "")
            : (c.IsSyncing ? "正在获取软件清单…" : "还没有获取到内容 —— 需要联网。");

        ContentSource.Text = $"内容来源：{c.SourceLabel}\n{c.Source}";

        ContentIssues.Text = c.Issues.Count > 0
            ? $"有 {c.Issues.Count} 条解析提示：" + string.Join("；", c.Issues.Take(3).Select(i => i.File + " — " + i.Message))
            : "";
        ContentIssues.IsVisible = c.Issues.Count > 0;

        AboutApp.Text = ShellConfig.AppName;
        AboutVersion.Text = ShellConfig.DisplayTag;

        // ⚠️ 移植说明：原版本轮改为**以编译进程序的常量为准**，不再读内容包的 app.version
        //    （内容包的 text/ 不联网更新、装机即冻结，读它会一直显示装机那天那版）。
        //    原版用 ShellConfig.SiteVersionDisplay（带代号的长串）；本移植版暂无该常量，
        //    退回编译期常量 SiteVersionTarget —— 语义一致（同样不受内容包冻结影响）。
        AboutSiteVersion.Text = $"站点版本：{ShellConfig.SiteVersionTarget}";
    }

    private void UpdateMinimizeAvailability()
    {
        var on = AutoStartSwitch.IsChecked == true;
        MinimizeSwitch.IsEnabled = on;
        MinimizeHint.Opacity = on ? 0.55 : 0.4;
        MinimizeHint.Text = on
            ? "开机启动时直接收进托盘（任务栏上不留按钮），想用的时候点托盘图标。"
            : "只有打开「开机自动启动」时，这个选项才有用。";
    }

    // ── 查阅单词（2026-11-01 自上游 dv1.2.0-insider1.8 移植）──────

    /// <summary>词典源优先级。页面只存值；真正按它调度的是 <c>DictionaryService</c>。</summary>
    private void DictSource_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (DictSourceCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;

        App.Settings.Current.DictionarySource = Core.Dictionary.DictSourceModes.Normalize(tag);
        App.Settings.Save();
    }

    // ── 助手模板（自上游 dv1.2.4 移植）──────

    /// <summary>助手模板。页面只存值；真正按它重建 system 提示的是 <c>HubAi.AiChatService.EnsureSystemPrompt</c>。</summary>
    private void AiTemplate_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (AiTemplateCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string template) return;
        App.Settings.Current.HubAiTemplate = template;
        App.Settings.Save();
    }

    private void ThemeChoice_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (ThemeCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string theme) return;
        App.MainWindow?.SetTheme(theme);       // 里面会 Save + 重算背景 + 通知外部组件
        App.MainWindow?.Shell.UpdateThemeButton();
    }

    // ── 外部组件（分体）外观 ─────────────────────────────────

    private void SplitTheme_Toggled(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.Settings.Current.SplitTheme = SplitThemeSwitch.IsChecked == true;
        App.Settings.Save();
        UpdateExtThemeAvailability();
        ThemeCompat.Notify();                  // 外部组件（侧边栏/浮窗/截图窗）立刻换过来
    }

    private void ExtTheme_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (ExtThemeCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string theme) return;
        App.Settings.Current.ExternalTheme = theme;
        App.Settings.Save();
        ThemeCompat.Notify();
    }

    private void UpdateExtThemeAvailability()
    {
        ExtThemeCombo.IsEnabled = SplitThemeSwitch.IsChecked == true;
        // ⚠️ 文案要与 ThemeCompat 里的分类一致（2026-10-29，上游 1.8）：只有侧边栏与
        //    「常用工具」浮窗吃这一套，文档窗口等其余窗口永远跟应用主题。
        ExtThemeHint.Text = SplitThemeSwitch.IsChecked == true
            ? "只有侧边栏与「常用工具」浮窗跟着这个走；主界面与其它窗口仍跟「颜色模式」"
            : "现在是关的：常用工具浮窗跟主界面的颜色模式保持一致";
    }

    private void BackdropChoice_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (BackdropCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string kind) return;
        App.Settings.Current.Backdrop = kind;
        App.Settings.Save();
        SyncBackdropImagePanel(App.Settings.Current);

        // 离开图片模式时清掉位图缓存（图可能已被用户替换）
        if (!string.Equals(kind, "image", StringComparison.OrdinalIgnoreCase))
            Platform.BackdropImage.Invalidate();

        App.MainWindow?.SetBackdrop(kind);
    }

    /// <summary>
    /// ClassIsland 联动方式（2026-12-08 随「ClassIsland 移到全局设置」新增）。
    ///
    /// <para>
    /// auto = 启动时发现 ClassIsland 就自动装精简版插件并共用记录；
    /// manual = 只在课件续页里手动点按钮时才动；
    /// off = 完全不碰 ClassIsland 的文件。
    /// </para>
    /// <para>改完不需要重启：只有启动期的自动装那一处读它，手动操作不受影响。</para>
    /// </summary>
    private void CiLinkMode_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (CiLinkModeCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string mode) return;
        App.Settings.Current.ClassIslandLinkMode = mode;
        App.Settings.Save();
        Core.AppLog.Info("classisland", "联动方式已改｜方式=" + mode);
    }

    /// <summary>
    /// 课件续页总开关（2026-12-11）。老师报「课件续页没法关闭」——
    /// 以前 App 启动时无条件拉起整个服务，用户没有任何开关。
    /// <para>打开 → 立即 EnsureStarted；关闭 → 立即 Shutdown（停 worker/钩子/轮询/API，释放卡片与面板）。</para>
    /// </summary>
    private void PptResume_Changed(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool on = PptResumeSwitch.IsChecked == true;
        App.Settings.Current.PptResumeEnabled = on;
        App.Settings.Save();
        try
        {
            if (on) Services.PptResumeService.Current.EnsureStarted();
            else Services.PptResumeService.Current.Shutdown();
            Core.AppLog.Info("ppt-resume", "总开关｜启用=" + on);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("ppt-resume", "切换课件续页开关", ex);
        }
    }

    /// <summary>「打开课件续页设置」：跳到课件续页页（详细的位置/插件/课表都在那里）。</summary>
    private void CiOpenPage_Click(object? sender, RoutedEventArgs e)
    {
        try { App.MainWindow?.Shell.NavigateTo("ppt-resume"); }
        catch (Exception ex) { Core.AppLog.Catch("classisland", "打开课件续页设置", ex, Core.LogLevel.Debug); }
    }

    private void AutoStartSwitch_Toggled(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.Settings.Current.AutoStart = AutoStartSwitch.IsChecked == true;
        App.Settings.Save();
        UpdateMinimizeAvailability();
        App.MainWindow?.SetAutoStart(AutoStartSwitch.IsChecked == true);
    }

    private void MinimizeSwitch_Toggled(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.Settings.Current.MinimizeOnStart = MinimizeSwitch.IsChecked == true;
        App.Settings.Save();
        App.MainWindow?.SetMinimizeOnStart(MinimizeSwitch.IsChecked == true);
    }

    private void TraySwitch_Toggled(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.MainWindow?.SetCloseToTray(TraySwitch.IsChecked == true);
    }

    /// <summary>
    /// 资源管理器右键菜单开关（自上游 dv1.2.3-insider1.1 移植）。
    /// 注册项全在 HKCU 下，不需要管理员；关掉即整项删除，不留残渣。
    /// </summary>
    private void ShellMenuSwitch_Toggled(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        var enabled = ShellMenuSwitch.IsChecked == true;
        App.Settings.Current.ShellMenuEnabled = enabled;
        App.Settings.Save();

        // 写注册表成功与否要反馈给用户：失败时把开关拨回去，别让人以为已经生效
        if (Services.ShellMenu.Apply(enabled)) return;

        _loading = true;
        try { ShellMenuSwitch.IsChecked = !enabled; }
        finally { _loading = false; }

        App.Settings.Current.ShellMenuEnabled = !enabled;
        App.Settings.Save();
    }

    // ── 全局快捷键（自上游 dv1.2.3-insider1.2 移植）────────────────────────

    /// <summary>
    /// 快捷键总开关。关着的时候组合键一律不注册 —— 系统级组合键属于用户的资源，
    /// 不该在没得到同意时就占掉。
    /// </summary>
    private void HotkeysSwitch_Toggled(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        App.Settings.Current.HotkeysEnabled = HotkeysSwitch.IsChecked == true;
        App.Settings.Save();
        ApplyHotkeySettings();
    }

    /// <summary>组合键文本框改动：校验 + 落盘 + 重新注册。</summary>
    private void HotkeyBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_loading) return;

        var settings = App.Settings.Current;
        settings.HotkeyShow = HotkeyShowBox.Text ?? "";
        settings.HotkeyAnnounce = HotkeyAnnounceBox.Text ?? "";
        settings.HotkeyTimer = HotkeyTimerBox.Text ?? "";
        settings.HotkeyPptTouch = HotkeyPptTouchBox.Text ?? "";
        settings.HotkeyFileSearch = HotkeyFileSearchBox.Text ?? "";

        settings.HotkeysEnabled = HotkeysSwitch.IsChecked == true;
        App.Settings.Save();
        ApplyHotkeySettings();
    }

    /// <summary>一键回到出厂组合（Ctrl+Alt+0 … Ctrl+Alt+4）。</summary>
    private void HotkeyReset_Click(object? sender, RoutedEventArgs e)
    {
        _loading = true;
        try
        {
            HotkeyShowBox.Text = "Ctrl+Alt+1";
            HotkeyAnnounceBox.Text = "Ctrl+Alt+2";
            HotkeyTimerBox.Text = "Ctrl+Alt+3";
            HotkeyPptTouchBox.Text = "Ctrl+Alt+0";
            HotkeyFileSearchBox.Text = "Ctrl+Alt+4";
        }
        finally
        {
            _loading = false;
        }

        var settings = App.Settings.Current;
        settings.HotkeyShow = "Ctrl+Alt+1";
        settings.HotkeyAnnounce = "Ctrl+Alt+2";
        settings.HotkeyTimer = "Ctrl+Alt+3";
        settings.HotkeyPptTouch = "Ctrl+Alt+0";
        settings.HotkeyFileSearch = "Ctrl+Alt+4";
        App.Settings.Save();
        ApplyHotkeySettings();
    }

    /// <summary>
    /// 让主窗口按当前设置重新注册全部组合键，并把「哪一项没生效、为什么」写回界面 ——
    /// 用户设了 Ctrl+Alt+4 却按不出反应时，这一行是唯一的线索。
    /// </summary>
    private void ApplyHotkeySettings()
    {
        try
        {
            App.MainWindow?.ApplyHotkeys();

            if (HotkeysSwitch.IsChecked != true)
            {
                HotkeyStatusText.Text = "已关闭，所有组合键均未注册。";
                return;
            }

            var conflicts = App.MainWindow?.HotkeyConflicts ?? Array.Empty<string>();
            if (conflicts.Count == 0)
            {
                HotkeyStatusText.Text = "全部组合键已生效。";
                return;
            }

            HotkeyStatusText.Text = "以下组合键没有生效：" + string.Join("；", conflicts);
        }
        catch (Exception ex)
        {
            HotkeyStatusText.Text = "注册组合键失败：" + ex.Message;
        }
    }

    /// <summary>把存档里的组合键与开关刷到界面控件上（进设置页时调一次）。</summary>
    private void LoadHotkeySettings()
    {
        var s = App.Settings.Current;

        _loading = true;
        try
        {
            HotkeysSwitch.IsChecked = s.HotkeysEnabled;
            HotkeyShowBox.Text = s.HotkeyShow;
            HotkeyAnnounceBox.Text = s.HotkeyAnnounce;
            HotkeyTimerBox.Text = s.HotkeyTimer;
            HotkeyPptTouchBox.Text = s.HotkeyPptTouch;
            HotkeyFileSearchBox.Text = s.HotkeyFileSearch;
        }
        finally
        {
            _loading = false;
        }

        ApplyHotkeySettings();
    }

    // ── 常用工具 / 侧边栏 / 截图：2026-10-07 整组搬去「侧边布局」页 ──────────
    // 上游 2026-10-01 把「浮窗置顶 / 屏幕边缘侧边栏 / 放置模式 / 贴哪条边」四项与「截图」两项
    // 都移到了 SidebarLayoutPage（那页本就是侧边栏与常用工具的布置中心）。
    // 这里对应的 13 个处理函数（PaletteTopSwitch_Toggled / SidebarSwitch_Toggled /
    // RebuildEdgeCombo / AddEdgeItem / SelectEdge / UpdateSidebarHints / SidebarMode_SelectionChanged /
    // SidebarEdge_SelectionChanged / ShotAutoSave_Toggled / RefreshShotDir / ShotDir_Change_Click /
    // ShotDir_Open_Click / ShotDir_Reset_Click）一并删除，逻辑原样搬到了那边。

    private void ReloadContent_Click(object? sender, RoutedEventArgs e)
    {
        App.Content.Load();
        RefreshContentInfo();
    }

    /// <summary>手动同步内容包（远端发布了才有东西下；失败也不影响本机数据）。</summary>
    private async void SyncContent_Click(object? sender, RoutedEventArgs e)
    {
        if (_contentBusy) return;
        _contentBusy = true;

        ContentSource.Text = "正在从网络获取…";
        try
        {
            var result = await Services.ContentUpdater.SyncAsync(
                new Progress<string>(text => ContentSource.Text = text));

            if (result.Updated) App.Content.Load();

            ContentIssues.Text = result.Message ?? result.Error ?? "";
            ContentIssues.IsVisible = ContentIssues.Text.Length > 0;
            RefreshContentInfo();
        }
        catch (Exception ex)
        {
            ContentIssues.Text = "同步失败：" + ex.Message;
            ContentIssues.IsVisible = true;
        }
        finally
        {
            _contentBusy = false;
        }
    }

    private void OpenContentDir_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var dir = App.Content.Source;
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) dir = AppPaths.DataDir;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch { /* 打不开就算了 */ }
    }

    // ══════════════════════════ 更新 ══════════════════════════

    private readonly UpdateService _updater = UpdateService.CreateDefault();
    private bool _updateBusy;

    private void ChannelChoice_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (ChannelCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string channel) return;
        App.Settings.Current.UpdateChannel = channel;
        App.Settings.Current.UpdateChannelSetByUser = true;
        App.Settings.Save();

        UpdateStatus.Text = channel == UpdateChannels.Insider
            ? "Insider 通道：优先收 Pre-release；正式版发出来比当前还新时，也会自动跟上。"
            : "稳定通道：只收 Latest（正式发布）的版本。";
    }

    private void AutoCheckSwitch_Toggled(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.Settings.Current.AutoCheckUpdate = AutoCheckSwitch.IsChecked == true;
        App.Settings.Save();
    }

    /// <summary>「自动下载更新」开关（自上游 1.2.4 移植）：发现更新后是否跳过询问、直接后台下载。</summary>
    private void AutoDownloadSwitch_Toggled(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.Settings.Current.AutoDownloadUpdate = AutoDownloadSwitch.IsChecked == true;
        App.Settings.Save();
    }

    /// <summary>「安装时机」下拉（自上游 1.2.4 移植）：下载完成后的安装包按它决定怎么装。</summary>
    private void InstallModeCombo_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (InstallModeCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;

        App.Settings.Current.UpdateInstallMode = UpdateInstallModes.Parse(tag);
        App.Settings.Save();
    }

    /// <summary>检查更新：查到新版先弹窗问用户要不要装（不强制）。</summary>
    private async void CheckUpdate_Click(object? sender, RoutedEventArgs e)
    {
        if (_updateBusy) return;
        _updateBusy = true;
        CheckButton.IsEnabled = false;
        UpdateStatus.Text = "正在检查更新…";

        try
        {
            var channel = UpdateChannels.Parse(App.Settings.Current.UpdateChannel);
            var result = await _updater.CheckAsync(channel, ShellConfig.ShellVersion);

            App.Settings.Current.LastUpdateCheck = DateTimeOffset.Now.ToUnixTimeSeconds();
            App.Settings.Save();

            UpdateStatus.Text = result.Message;

            if (result is { HasUpdate: true, Release: { } release })
            {
                // 记下"有新版本"：首页那颗「立即更新」靠它（2026-10-18 自上游 1.2.0 移植）
                Services.Updating.UpdateNotice.Set(release);

                // ⛔ 这里原来会把发版正文渲染进设置卡（UpdateNotes）。上游 2026-10-26 去掉：
                //    一屏 Markdown 撑满整页、还把配图链接显示成源码，用户直接说"排版该改一改"。
                //    正文改由下面的更新对话框展示（它只挑「前言」要点，已洗干净）。
                UpdateStatus.Text = $"发现新版本 {release.Tag}，可自行选择是否安装。";

                // 先问；选「稍后」就什么都不做
                // ⚠️ 原版首参 XamlRoot 是 WinUI 的弹窗宿主；移植版 UpdateFlow 改收 owner（TopLevel）。
                var choice = await UpdateFlow.AskAsync(release, TopLevel.GetTopLevel(this));
                if (choice == UpdateFlow.UpdateChoice.Later) return;

                // 「后台下载」：不弹进度窗，下完发系统通知，装不装等用户点。
                if (choice == UpdateFlow.UpdateChoice.Background)
                {
                    if (UpdateFlow.StartBackgroundDownload(_updater, release))
                        UpdateStatus.Text = $"已转入「任务进行」页下载 {release.Tag}，可在该页查看进度并安装。";
                    else
                        UpdateStatus.Text = "已有一个更新正在后台下载，可在「任务进行」页查看。";
                    return;
                }

                if (!await UpdateFlow.RunAsync(_updater, release, owner: TopLevel.GetTopLevel(this)))
                    UpdateStatus.Text = "更新失败：可稍后重试，或前往发布页手动下载新版本。";
            }
        }
        catch (Exception ex)
        {
            UpdateStatus.Text = "检查失败：" + ex.Message;
        }
        finally
        {
            _updateBusy = false;
            CheckButton.IsEnabled = true;
        }
    }

    /// <summary>关于区的一行快捷入口（同首页；2026-10-18 对齐上游 1.2.0：图标改走染色 SVG）。</summary>
    private void BuildQuickLinks()
    {
        var links = Core.QuickLinks.Build(App.Content.Ui);
        SettingsQuickGrid.ItemsSource = links;
        ApplyQuickLinkIcons(links);

        ActualThemeVariantChanged -= SettingsPage_ThemeChanged;
        ActualThemeVariantChanged += SettingsPage_ThemeChanged;
    }

    private void SettingsPage_ThemeChanged(object? sender, EventArgs e)
    {
        if (SettingsQuickGrid.ItemsSource is IEnumerable<Core.QuickLink> links) ApplyQuickLinkIcons(links);
    }

    /// <summary>按"本页所在的树"的主题前景色把 SVG 染色（别从应用级资源取，见首页同名方法）。</summary>
    private void ApplyQuickLinkIcons(IEnumerable<Core.QuickLink> links)
    {
        var color = (Services.ThemeBrush.Get(this, "TextFillColorPrimaryBrush") as Avalonia.Media.ISolidColorBrush)?.Color
                    ?? Avalonia.Media.Colors.Black;
        foreach (var link in links)
        {
            if (string.IsNullOrWhiteSpace(link.IconSvg)) continue;
            try { link.IconSource = Services.QuickLinkIconLoader.GetIcon(link.IconSvg!, color); }
            catch { /* 取不到就退回 FontIcon，不影响点击 */ }
        }
    }

    /// <summary>关于区的软件图标（内嵌资源，单文件发布下也能取到）。</summary>
    private void BuildAboutHeader()
    {
        try
        {
            var path = Services.EmbeddedAssets.ExtractToCache("AppIcon-512.png", "AppIcon-512.png");
            if (!string.IsNullOrEmpty(path) && System.IO.File.Exists(path))
                // ⚠️ WinUI BitmapImage(new Uri(path)) → Avalonia Bitmap(文件名)。
                AboutIcon.Source = new Bitmap(path);
        }
        catch { /* 图标取不到就不显示 */ }
    }

    /// <summary>
    /// 跟首页那一行同一个口径：带 Tag 的走应用内导航（「更新日志」），其余才丢给系统浏览器。
    /// ⚠️ 原版 GridView 的 ItemClick（e.ClickedItem）→ Avalonia 用 Tapped 冒泡 + 从
    ///    DataContext 取 QuickLink（与 WelcomePage.QuickGrid_Tapped 同一套写法）。
    /// </summary>
    private void Quick_ItemClick(object? sender, TappedEventArgs e)
    {
        if ((e.Source as StyledElement)?.DataContext is not Core.QuickLink link) return;

        if (link.Tag.Length > 0)
        {
            App.MainWindow?.Shell.NavigateTo(link.Tag);
            return;
        }

        if (link.Url.Length > 0)
            App.MainWindow?.OpenExternal(link.Url);
    }

    // ── 版本记录（本机运行过的版本） ────────────────────────────

    /// <summary>本机记录：这台电脑运行过哪些版本（启动时自动记的），不是仓库的 Release 列表。</summary>
    private void LoadLocalHistory()
    {
        var records = Services.VersionHistory.Load();
        if (records.Count == 0)
        {
            LocalHistoryList.Children.Clear();
            LocalHistoryPager.IsVisible = false;
            LocalHistoryList.Children.Add(new TextBlock
            {
                Text = "本机还没有版本记录（这次启动就会记下第一条）。",
                FontSize = 12,
                Opacity = 0.7,
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        _localHistoryPage = RenderPagedList(LocalHistoryList, records, _localHistoryPage, LocalHistoryRow,
                                            LocalHistoryPager, LocalHistoryPageText,
                                            LocalHistoryPrevButton, LocalHistoryNextButton);
    }

    /// <summary>本机记录单行：版本号 + [通道] + 「当前版本」，下面一行首次／最近运行时间。</summary>
    private static StackPanel LocalHistoryRow(Services.VersionRecord record)
    {
        var current = Core.ShellConfig.ShellVersion;
        var isCurrent = string.Equals(record.Version, current, StringComparison.OrdinalIgnoreCase);
        var channel = record.Channel.Length > 0 ? $"  [{record.Channel}]" : "";

        var row = new StackPanel { Spacing = 2, Margin = new Thickness(0, 4, 0, 4) };
        row.Children.Add(new TextBlock
        {
            Text = Services.VersionHistory.Display(record) + channel + (isCurrent ? "  ·  当前版本" : ""),
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });
        row.Children.Add(new TextBlock
        {
            Text = $"首次运行 {record.FirstSeen:yyyy-MM-dd HH:mm} · 最近一次 {record.LastSeen:yyyy-MM-dd HH:mm}",
            FontSize = 12,
            Opacity = 0.65,
            TextWrapping = TextWrapping.Wrap,
        });
        return row;
    }

    // ── 历史版本（回滚） ──────────────────────────────────────

    private void LocalHistoryPrev_Click(object? sender, RoutedEventArgs e)
    {
        _localHistoryPage--;
        LoadLocalHistory();
    }

    private void LocalHistoryNext_Click(object? sender, RoutedEventArgs e)
    {
        _localHistoryPage++;
        LoadLocalHistory();
    }

    private void HistoryPrev_Click(object? sender, RoutedEventArgs e)
    {
        _historyPage--;
        RenderHistoryPage();
    }

    private void HistoryNext_Click(object? sender, RoutedEventArgs e)
    {
        _historyPage++;
        RenderHistoryPage();
    }

    /// <summary>
    /// 画「从仓库装回旧版本」的**当前页**。翻页也走这里，用的是 <see cref="_historyReleases"/> 那份缓存，
    /// ⛔不会再打一次网络（GitHub 那步慢且易限流，点一下「下一页」就重拉一次体验很糟）。
    /// </summary>
    private void RenderHistoryPage()
    {
        var releases = _historyReleases;

        HistoryList.Children.Clear();

        if (releases is null || releases.Count == 0)
        {
            HistoryPager.IsVisible = false;
            HistoryList.Children.Add(new TextBlock
            {
                Text = _updater.Source.IsConfigured ? "没查到版本（仓库里还没发过 Release）。" : "还没配置更新仓库地址。",
                FontSize = 12,
                Opacity = 0.7,
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        _historyPage = RenderPagedList(HistoryList, releases, _historyPage, HistoryRow,
                                       HistoryPager, HistoryPageText, HistoryPrevButton, HistoryNextButton);

        // 尾注不属于数据行：正式版用户看不到预览版，说清楚免得以为列表缺斤少两。
        // ⚠️ 必须排在 RenderPagedList 之后 —— 它开头会 Clear 一次。
        if (_historyNote is { Length: > 0 })
        {
            HistoryList.Children.Add(new TextBlock
            {
                Text = _historyNote,
                FontSize = 12,
                Opacity = 0.6,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0),
            });
        }
    }

    private async void LoadHistory_Click(object? sender, RoutedEventArgs e)
    {
        if (_updateBusy) return;
        _updateBusy = true;
        LoadHistoryButton.IsEnabled = false;
        HistoryRing.IsVisible = true;
        HistoryRing.IsActive = true;
        HistoryList.Children.Clear();
        HistoryPager.IsVisible = false;

        try
        {
            var rollbackChannel = UpdateChannels.Parse(App.Settings.Current.UpdateChannel);

            _historyNote = rollbackChannel == UpdateChannel.Stable
                ? "当前是稳定通道，只列正式版；想看 Insider 版（Beta）就先在上面把更新通道切成 Insider 再加载。"
                : null;

            _historyReleases = await _updater.GetHistoryAsync(rollbackChannel, 20);
            _historyPage = 1;                     // 重新加载＝回第一页
            RenderHistoryPage();
        }
        catch (Exception ex)
        {
            _historyReleases = null;
            _historyNote = null;
            HistoryPager.IsVisible = false;
            HistoryList.Children.Clear();
            HistoryList.Children.Add(new TextBlock
            {
                Text = "加载失败：" + ex.Message,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
            });
        }
        finally
        {
            _updateBusy = false;
            LoadHistoryButton.IsEnabled = true;
            HistoryRing.IsActive = false;
            HistoryRing.IsVisible = false;
        }
    }

    private Control HistoryRow(UpdateRelease release)
    {
        // ⚠️ 原版 Grid 的 ColumnSpacing=12 / Padding → Avalonia 用 Margin 模拟（右列左缩进 12）。
        var row = new Grid { Margin = new Thickness(0, 6, 0, 6) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var date = release.PublishedAt?.ToLocalTime().ToString("yyyy-MM-dd") ?? "";
        var size = release.Primary?.SizeText ?? "";
        var badge = release.Prerelease ? "Insider" : "正式版";

        var info = new StackPanel { Spacing = 2 };
        info.Children.Add(new TextBlock
        {
            Text = $"{release.Tag}   [{badge}]",
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });
        info.Children.Add(new TextBlock
        {
            Text = string.Join(" · ", new[] { date, size }.Where(s => s.Length > 0)),
            FontSize = 12,
            Opacity = 0.65,
        });

        // ⚠️ 对象初始化器里 `VerticalAlignment = VerticalAlignment.Center` 会把右侧解析成
        //    Button 自己的实例属性（CS0176），这里写全限定名。
        var install = new Button { Content = "装这个", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        install.Click += async (_, _) => await RollbackAsync(release);
        ToolTip.SetTip(install, "安装这个版本（覆盖当前程序，设置和内容不会丢）");

        Grid.SetColumn(info, 0);
        Grid.SetColumn(install, 1);
        row.Children.Add(info);
        row.Children.Add(install);
        return row;
    }

    private async Task RollbackAsync(UpdateRelease release)
    {
        // ⚠️ 原版 ContentDialog.XamlRoot 是 WinUI 的弹窗宿主；FA 的 ContentDialog.ShowAsync
        //    直接收 TopLevel（与 Services.Updating.UpdateFlow 内部同一套写法）。
        var confirm = new ContentDialog
        {
            Title = "回滚到这个版本？",
            Content = $"将要安装 {release.Tag}（{(release.Prerelease ? "Insider" : "正式版")}）。\n" +
                      "会覆盖当前程序文件；你的设置和软件内容不会丢。",
            PrimaryButtonText = "安装",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        var top = TopLevel.GetTopLevel(this);
        var result = top is null ? await confirm.ShowAsync() : await confirm.ShowAsync(top);
        if (result != ContentDialogResult.Primary) return;

        await UpdateFlow.RunAsync(_updater, release, "正在安装指定版本", TopLevel.GetTopLevel(this));
    }

    // ── 安装包自动清理（updates 目录） ─────────────────────────

    /// <summary>保留数量改动：存档 + 后台立刻清一轮（不用等下次启动），列表若摊开着就跟着刷新。</summary>
    private void KeepCombo_SelectionChanged(object? sender, SelectionChangedEventArgs e)    {
        if (_loading) return;
        if (KeepCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;
        if (!int.TryParse(tag, out var keep)) return;

        App.Settings.Current.InstallerKeepCount = Math.Clamp(keep, 1, 10);
        App.Settings.Save();

        var target = App.Settings.Current.InstallerKeepCount;
        // 待安装的包不参与「保留 N 个」的淘汰（它在 UI 线程上读好再传，清理线程不再碰设置）
        var pending = App.Settings.Current.UpdatePendingPath ?? "";
        _ = Task.Run(() =>
        {
            try { InstallerCleanup.Clean(target, pending); }
            catch { /* 清理失败不打扰界面，下次启动会再试 */ }
        }).ContinueWith(_ =>
        {
            // ⚠️ 移植：原版 DispatcherQueue.TryEnqueue → Avalonia Dispatcher.UIThread.Post。
            Dispatcher.UIThread.Post(() =>
            {
                if (InstallerExpander.IsExpanded) RefreshInstallerList();
            });
        });
    }

    // ── 下载后动作（2026-10-18 自上游 1.2.0 移植） ───────────────────

    /// <summary>「安装或解压完成后自动删除安装包或压缩包」。</summary>
    private void AutoDeletePackage_IsCheckedChanged(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_loading) return;
        App.Settings.Current.AutoDeletePackage = AutoDeletePackageSwitch.IsChecked == true;
        App.Settings.Save();
    }

    /// <summary>「解压完成后自动打开所在文件夹」。</summary>
    private void AutoOpenExtractFolder_IsCheckedChanged(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_loading) return;
        App.Settings.Current.AutoOpenExtractFolder = AutoOpenExtractFolderSwitch.IsChecked == true;
        App.Settings.Save();
    }

    /// <summary>「本地安装包」展开时现读目录（平时折叠，不占加载时间）。</summary>
    private void RefreshInstallerList()
    {
        InstallerDirText.Text = $"存放位置：{InstallerCleanup.InstallerDirectory}";

        var files = InstallerCleanup.Scan();
        if (files.Count == 0)
        {
            InstallerList.Children.Clear();
            InstallerPager.IsVisible = false;
            InstallerList.Children.Add(new TextBlock
            {
                Text = "本地暂无安装包。更新完成后会自动存放于此。",
                FontSize = 12,
                Opacity = 0.7,
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        _installerPage = RenderPagedList(InstallerList, files, _installerPage, BuildInstallerRow,
                                         InstallerPager, InstallerPageText,
                                         InstallerPrevButton, InstallerNextButton);
    }

    private void InstallerPrev_Click(object? sender, RoutedEventArgs e)
    {
        _installerPage--;
        RefreshInstallerList();
    }

    private void InstallerNext_Click(object? sender, RoutedEventArgs e)
    {
        _installerPage++;
        RefreshInstallerList();
    }

    /// <summary>单行：左边名称 + 大小/时间，右边「覆盖安装」「删除」。</summary>
    private StackPanel BuildInstallerRow(InstallerFileInfo f)
    {
        var meta = $"{FormatSize(f.Length)}　·　{f.ModifiedUtc.LocalDateTime:yyyy-MM-dd HH:mm}"
                   + (f.HasMd5File ? "　·　含校验文件" : "");

        var name = new TextBlock
        {
            Text = f.Name,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        };
        var sub = new TextBlock
        {
            Text = meta,
            FontSize = 12,
            Opacity = 0.65,
            TextWrapping = TextWrapping.Wrap,
        };

        // 「覆盖安装」：留着这个包的直接用途 —— 原地覆盖装一遍当前（或更旧）版本，不用重新下载。
        // ⚠️ 对象初始化器里 VerticalAlignment 会被解析成控件自身属性（CS0176），写全限定名（同 HistoryRow）。
        var install = new Button { Content = "覆盖安装", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        ToolTip.SetTip(install, "用这个安装包原地覆盖安装，安装目录与各项设置保持不变。");
        install.Click += async (_, _) => await InstallFromLocalAsync(f);

        var del = new Button { Content = "删除", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        del.Click += async (_, _) => await DeleteInstallerAsync(f);

        var actions = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        actions.Children.Add(install);
        actions.Children.Add(del);

        var left = new StackPanel { Spacing = 2 };
        left.Children.Add(name);
        left.Children.Add(sub);

        // ⚠️ 原版 Grid ColumnSpacing=12；本仓库不用 Grid 的 ColumnSpacing，右列靠按钮自身左边距让位。
        install.Margin = new Thickness(12, 0, 0, 0);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        left.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
        Grid.SetColumn(left, 0);
        Grid.SetColumn(actions, 1);
        grid.Children.Add(left);
        grid.Children.Add(actions);

        var wrap = new StackPanel { Spacing = 0 };
        wrap.Children.Add(grid);
        return wrap;
    }

    /// <summary>
    /// 用本地已有的安装包覆盖安装（不必重新下载）。
    /// ⚠️ 真正的"先退应用、安装程序后起"由 UpdateFlow.InstallLocalAsync 保证 ——
    ///    顺序反了安装会被 Inno 静默取消（见 UpdateService.RunInstaller 的注释）。
    /// </summary>
    private async Task InstallFromLocalAsync(InstallerFileInfo f)
    {
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(new TextBlock
        {
            Text = f.Name,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });
        body.Children.Add(new TextBlock
        {
            Text = "安装程序会按同一个应用标识原地覆盖安装，安装目录与各项设置都保持不变，无需重新下载。"
                 + "安装过程中应用会自动关闭，装好后自动重新打开（约十几秒），此过程并非程序异常。",
            FontSize = 12,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap,
        });

        // ⚠️ 原版 ContentDialog.XamlRoot → FA 的 ShowAsync(TopLevel)（同 RollbackAsync 的写法）。
        var confirm = new ContentDialog
        {
            Title = "用这个安装包覆盖安装",
            Content = body,
            PrimaryButtonText = "覆盖安装",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        var top = TopLevel.GetTopLevel(this);
        var result = top is null ? await confirm.ShowAsync() : await confirm.ShowAsync(top);
        if (result != ContentDialogResult.Primary) return;

        await UpdateFlow.InstallLocalAsync(f.FullPath);
    }

    private async Task DeleteInstallerAsync(InstallerFileInfo f)
    {
        var confirm = new ContentDialog
        {
            Title = "删除安装包",
            Content = $"删除 {f.Name}？删除后装回该版本需重新下载。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        var top = TopLevel.GetTopLevel(this);
        var result = top is null ? await confirm.ShowAsync() : await confirm.ShowAsync(top);
        if (result != ContentDialogResult.Primary) return;

        InstallerCleanup.TryDeleteWithMd5(f.FullPath);
        RefreshInstallerList();
    }

    private static string FormatSize(long bytes)
    {
        // ⚠️ 常量必须带 L：`1024 * 1024 * 1024` 三个操作数都是 int，整个乘积按 int 求值。
        //    1 GiB 刚好没溢出，但改成 2048 就变成负数，所有体积都会退化成 "B"。
        //    仓库里 AppLog.Size / UpdateModels 用的都是 1024L 写法，这里对齐。
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / 1024.0 / 1024 / 1024:0.0#} GB";
        if (bytes >= 1024L * 1024) return $"{bytes / 1024.0 / 1024:0.0#} MB";
        if (bytes >= 1024L) return $"{bytes / 1024.0:0} KB";
        return $"{bytes} B";
    }

    /// <summary>
    /// 把 <paramref name="items"/> 的第 <paramref name="page"/> 页填进 <paramref name="host"/>，并同步分页栏。
    /// 「本地缓存」「本地日志」「本地安装包」「本机版本记录」「从仓库装回旧版本」结构一模一样，
    /// 就这一份逻辑共用。
    ///
    /// ⚠️ 返回值是**夹紧后**的页码，调用方必须写回自己的字段：删掉最后一页最后一条时页码会超界，
    ///    不写回的话下一轮刷新会从空页算起。
    /// ⚠️ 条数不超一页时整条分页栏收起 —— 只有两三条也顶一排翻页按钮太闹。
    /// </summary>
    private static int RenderPagedList<T>(
        StackPanel host,
        IReadOnlyList<T> items,
        int page,
        Func<T, Control> buildRow,
        StackPanel pager,
        TextBlock pageText,
        Button prev,
        Button next)
    {
        var pageCount = Math.Max(1, (items.Count + ListPageSize - 1) / ListPageSize);
        page = Math.Clamp(page, 1, pageCount);

        host.Children.Clear();
        var from = (page - 1) * ListPageSize;
        var to = Math.Min(items.Count, from + ListPageSize);
        for (var i = from; i < to; i++) host.Children.Add(buildRow(items[i]));

        pager.IsVisible = items.Count > ListPageSize;
        pageText.Text = $"第 {page} / {pageCount} 页　·　共 {items.Count} 条";
        prev.IsEnabled = page > 1;
        next.IsEnabled = page < pageCount;
        return page;
    }

    // ── 会话日志（logs 目录，按启动时间分目录，见 LogHome） ─────────────────────────

    /// <summary>「日志保留天数」下拉的索引：3/7/15/30 天 + 永不删除（0）。</summary>
    private static int LogKeepIndex(int days) => days switch
    {
        3 => 0,
        15 => 2,
        30 => 3,
        0 => 4,     // 永不删除
        _ => 1,     // 7 天（默认；存档里的怪值也落这里）
    };

    /// <summary>保留天数改动：存档 + 后台立刻清一轮（不用等下次启动），列表摊开着就跟着刷新。</summary>
    private void LogKeepCombo_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (LogKeepCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;
        if (!int.TryParse(tag, out var days)) return;

        App.Settings.Current.LogKeepDays = days <= 0 ? 0 : days;
        App.Settings.Save();

        var target = App.Settings.Current.LogKeepDays;
        _ = Task.Run(() =>
        {
            try { Services.LogHome.Clean(target); }
            catch { /* 清理失败不打扰界面，下次启动会再试 */ }
        }).ContinueWith(_ =>
        {
            // ⚠️ 移植：原版 DispatcherQueue.TryEnqueue → Avalonia Dispatcher.UIThread.Post。
            Dispatcher.UIThread.Post(() =>
            {
                if (LogExpander.IsExpanded) RefreshLogList();
            });
        });
    }

    private void LogPrev_Click(object? sender, RoutedEventArgs e)
    {
        _logPage--;
        RefreshLogList();
    }

    private void LogNext_Click(object? sender, RoutedEventArgs e)
    {
        _logPage++;
        RefreshLogList();
    }

    private void OpenLogDir_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Services.LogHome.Root);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Services.LogHome.Root}\"") { UseShellExecute = true });
        }
        catch { /* 打不开就算了，本来只是给个方便 */ }
    }

    private void RefreshLogList()
    {
        var items = Services.LogHome.Scan();
        var (bytes, files) = Services.LogHome.Measure();

        LogDirText.Text = $"存放位置：{Services.LogHome.Root}";
        LogSummaryText.Text = items.Count == 0
            ? "还没有日志目录（应用启动时会自动建立）。"
            : $"共 {items.Count} 次运行 · {FormatSize(bytes)} · {files} 个文件";

        _logPage = RenderPagedList(LogList, items, _logPage, BuildLogRow,
                                   LogPager, LogPageText, LogPrevButton, LogNextButton);
    }

    /// <summary>单行：左边会话名 + 占用/时间，右边「打开」「删除」（当前正在运行的那次不给删）。</summary>
    private StackPanel BuildLogRow(Services.LogSessionInfo s)
    {
        var title = s.IsLegacy
            ? "升级前的历史日志"
            : $"{s.StartedLocal:yyyy-MM-dd HH:mm:ss} 那次运行";

        var meta = $"{FormatSize(s.Bytes)}　·　{s.FileCount} 个文件"
                   + (s.IsLegacy ? "　·　旧版按模块分的日志，已归档" : "")
                   + (s.IsCurrent ? "　·　当前正在运行" : "");

        return BuildStorageRow(title, meta, s.FullPath, s.IsCurrent,
                               "在文件资源管理器中打开这次运行的日志目录。",
                               "当前正在运行的那份日志，不能删除。",
                               "删掉这次运行留下的全部日志。",
                               () => DeleteLogSessionAsync(s));
    }

    private async Task DeleteLogSessionAsync(Services.LogSessionInfo s)
    {
        var confirm = new ContentDialog
        {
            Title = "删除日志",
            Content = $"删除「{s.StartedLocal:yyyy-MM-dd HH:mm:ss}」这次运行的日志？\n\n"
                      + $"{FormatSize(s.Bytes)}、{s.FileCount} 个文件，删掉就找不回来了。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        // ⚠️ 原版带 XamlRoot；FA 的 ContentDialog 收 TopLevel（与本页其它确认框同一写法）。
        var top = TopLevel.GetTopLevel(this);
        var result = top is null ? await confirm.ShowAsync() : await confirm.ShowAsync(top);
        if (result != ContentDialogResult.Primary) return;

        Services.LogHome.TryDelete(s.Name);
        RefreshLogList();
    }

    // ── 素材缓存（cache 目录，按版本分目录，见 CacheHome） ─────────────────────────

    /// <summary>保留数量改动：存档 + 后台立刻清一轮（不用等下次启动），列表摊开着就跟着刷新。</summary>
    private void CacheKeepCombo_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (CacheKeepCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;
        if (!int.TryParse(tag, out var keep)) return;

        App.Settings.Current.CacheKeepCount = Math.Clamp(keep, 1, 10);
        App.Settings.Save();

        var target = App.Settings.Current.CacheKeepCount;
        _ = Task.Run(() =>
        {
            try { Services.CacheHome.Clean(target); }
            catch { /* 清理失败不打扰界面，下次启动会再试 */ }
        }).ContinueWith(_ =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (CacheExpander.IsExpanded) RefreshCacheList();
            });
        });
    }

    private void CachePrev_Click(object? sender, RoutedEventArgs e)
    {
        _cachePage--;
        RefreshCacheList();
    }

    private void CacheNext_Click(object? sender, RoutedEventArgs e)
    {
        _cachePage++;
        RefreshCacheList();
    }

    private void OpenCacheDir_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Services.CacheHome.Root);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Services.CacheHome.Root}\"") { UseShellExecute = true });
        }
        catch { /* 打不开就算了，本来只是给个方便 */ }
    }

    // ── 清除缓存（自上游 dv1.2.4 移植）────────────────────────

    /// <summary>一键清除：删掉全部旧版本缓存目录（当前正在用的保留），先确认再后台执行。</summary>
    private async void ClearCache_Click(object? sender, RoutedEventArgs e)
    {
        // ⛔ async void 漏出去的异常没人接：Release 下被全局兜底吞掉（用户看到对话框
        //    一直不关、什么也没发生），DEBUG 下直接带走进程。
        //    这个方法里 CacheHome.Scan() 要遍历磁盘目录 —— 教室机上有受管权限、
        //    有杀软占用，UnauthorizedAccessException / IOException 都不是罕见情况，
        //    而且它们发生在第一行，连后面的 try 都碰不到。整段兜住。
        try
        {
            await ClearCacheCoreAsync();
        }
        catch (Exception ex)
        {
            AppLog.Exception("cache", ex, "清除旧版本缓存");
            try { await ShowCacheMessageAsync("清除缓存失败", ex.Message, "关闭"); }
            catch { /* 连提示都弹不出来就只能记日志了 */ }
        }
    }

    private async Task ClearCacheCoreAsync()
    {
        var stale = Services.CacheHome.Scan().Where(x => !x.IsCurrent).ToList();

        if (stale.Count == 0)
        {
            await ShowCacheMessageAsync("清除缓存",
                "没有可以清除的旧版本缓存。\n\n当前正在使用的那个缓存目录会被保留。", "关闭");
            return;
        }

        var bytes = stale.Sum(x => x.Bytes);
        var confirm = new ContentDialog
        {
            Title = "清除缓存",
            Content = $"将删除 {stale.Count} 个旧版本缓存目录，释放约 {FormatSize(bytes)}。\n\n"
                    + "当前正在使用的缓存目录会保留（里面的素材正被界面读取）；"
                    + "素材在下次用到时会自动重新解包，不影响设置与任何数据。",
            PrimaryButtonText = "清除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        // ⚠️ 原版带 XamlRoot；FA 的 ContentDialog 收 TopLevel（与本页其它确认框同一写法）。
        var top = TopLevel.GetTopLevel(this);
        var result = top is null ? await confirm.ShowAsync() : await confirm.ShowAsync(top);
        if (result != ContentDialogResult.Primary) return;

        var cleared = await Task.Run(() => Services.CacheHome.ClearAll());
        RefreshCacheList();

        var message = cleared.Removed == 0
            ? $"没有删除任何目录：{cleared.Failed} 个缓存目录正被占用，下次启动时会自动清理。"
            : $"已删除 {cleared.Removed} 个缓存目录，释放 {FormatSize(cleared.FreedBytes)}。";
        if (cleared.Removed > 0 && cleared.Failed > 0)
            message += $"\n另有 {cleared.Failed} 个目录正被占用，下次启动时会自动清理。";

        await ShowCacheMessageAsync("清除缓存", message, "关闭");
    }

    /// <summary>清除缓存的结果提示（上游 InfoBar/ContentDialog 的本地等价物：与页内其它弹窗同一套 ContentDialog）。</summary>
    private async Task ShowCacheMessageAsync(string title, string message, string closeText)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = message,
            CloseButtonText = closeText,
        };
        var top = TopLevel.GetTopLevel(this);
        if (top is null) await dialog.ShowAsync();
        else await dialog.ShowAsync(top);
    }

    private void RefreshCacheList()
    {
        var items = Services.CacheHome.Scan();
        var (bytes, files) = Services.CacheHome.Measure();

        CacheDirText.Text = $"存放位置：{Services.CacheHome.Root}";
        CacheSummaryText.Text = items.Count == 0
            ? "还没有版本缓存目录（用到素材时会自动建立）。"
            : $"共 {items.Count} 个版本目录 · {FormatSize(bytes)} · {files} 个文件";

        _cachePage = RenderPagedList(CacheList, items, _cachePage, BuildCacheRow,
                                     CachePager, CachePageText, CachePrevButton, CacheNextButton);
    }

    /// <summary>单行：左边目录名 + 占用/时间，右边「打开」「删除」（当前正在用的那个不给删）。</summary>
    private StackPanel BuildCacheRow(Services.CacheInstanceInfo inst)
    {
        var meta = $"{FormatSize(inst.Bytes)}　·　{inst.FileCount} 个文件　·　建立于 {inst.CreatedLocal:yyyy-MM-dd HH:mm}"
                   + (inst.IsCurrent ? "　·　当前正在使用" : "");

        return BuildStorageRow(inst.Name, meta, inst.FullPath, inst.IsCurrent,
                               "在文件资源管理器中打开这个缓存目录。",
                               "当前正在使用的版本目录，不能删除。",
                               "删掉这个版本的素材缓存；素材在下次用到时会自动重新解包。",
                               () => DeleteCacheInstanceAsync(inst));
    }

    private async Task DeleteCacheInstanceAsync(Services.CacheInstanceInfo inst)
    {
        var confirm = new ContentDialog
        {
            Title = "删除缓存目录",
            Content = $"删除 {inst.Name}？\n\n里面的素材在下次用到时会自动重新解包，不影响设置与任何数据。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        var top = TopLevel.GetTopLevel(this);
        var result = top is null ? await confirm.ShowAsync() : await confirm.ShowAsync(top);
        if (result != ContentDialogResult.Primary) return;

        Services.CacheHome.TryDelete(inst.Name);
        RefreshCacheList();
    }

    /// <summary>
    /// 「本地缓存」与「本地日志」的行长得一模一样（左边两行字，右边打开/删除），差别只有文案与
    /// 删除回调 ⇒ 抽成一份，别写两遍。
    /// ⚠️ 用 Grid 排「左伸缩 + 右动作」：Avalonia 的 Grid **没有 ColumnSpacing**，
    ///    右列的 12 用左列的右 Margin 模拟（与 HistoryRow / BuildInstallerRow 同一手法）。
    /// </summary>
    private static StackPanel BuildStorageRow(
        string title, string meta, string fullPath, bool isCurrent,
        string openTip, string currentDeleteTip, string deleteTip,
        Func<Task> delete)
    {
        var name = new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
        var sub = new TextBlock { Text = meta, FontSize = 12, Opacity = 0.65, TextWrapping = TextWrapping.Wrap };

        var open = new Button { Content = "打开" };
        ToolTip.SetTip(open, openTip);
        open.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{fullPath}\"") { UseShellExecute = true }); }
            catch { /* 打不开就算了 */ }
        };

        var del = new Button { Content = "删除" };
        if (isCurrent)
        {
            del.IsEnabled = false;
            ToolTip.SetTip(del, currentDeleteTip);
        }
        else
        {
            ToolTip.SetTip(del, deleteTip);
            del.Click += async (_, _) => await delete();
        }

        var actions = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        actions.Children.Add(open);
        actions.Children.Add(del);

        var left = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 12, 0) };
        left.Children.Add(name);
        left.Children.Add(sub);

        var grid = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(left, 0);
        Grid.SetColumn(actions, 1);
        grid.Children.Add(left);
        grid.Children.Add(actions);

        var host = new StackPanel { Spacing = 0 };
        host.Children.Add(grid);
        return host;
    }

    // ── GitHub 应用更新加速源（软件内容） ─────────────────────────
    // 与网页端设置页一致：自动 / 自建加速服务 / GitHub 源。
    // 实际改写下载链接的逻辑在 Services.GithubRoute（自建优先 → 公益镜像测速择优 → GitHub 官方保底）。

    private void GithubRoute_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (GithubRouteCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string route) return;
        App.Settings.Current.GithubDownloadRoute = Services.GithubRoutes.Normalize(route);
        App.Settings.Save();
        Services.GithubRoute.InvalidateCache();
        UpdateGithubRouteHint();
    }

    private void UpdateGithubRouteHint()
    {
        var current = Services.GithubRoute.Current;
        GithubRouteHint.Text = current switch
        {
            Services.GithubRoutes.SelfHosted => "更新包等自动下载优先走社区自建加速节点（本站 Worker 代签、限时直链）；节点不可用时自动测速挑选最快的公益镜像，全部不可用再回 GitHub 源。",
            Services.GithubRoutes.Official => "更新包等自动下载直接连接 github.com，不做任何改写。",
            _ => "更新包等自动下载优先走社区自建加速节点；节点不可用时自动测速挑选最快的公益镜像，全部不可用再回 GitHub 源。",
        };
        // 只要不是「GitHub 源」就给一条说明：自建节点已就绪（Worker 代签、限时直链），
        // 不可用时自动按测速挑最快公益镜像，全不可用再回 GitHub 官方直链。
        GithubRouteWarning.IsOpen = current != Services.GithubRoutes.Official;
    }

    // ══════════ 下载文件夹（2026-11-01 自上游 insider1.8 移植，GitHub Issue #322）══════════

    /// <summary>
    /// 把落点写清楚：改过的照实写路径；没改过的写明「系统下载文件夹」并给出实际路径 ——
    /// 光写"默认"等于没说，用户看不出东西最后躺在哪儿。
    /// </summary>
    private void RefreshDownloadFolder()
    {
        var custom = App.Settings.Current.DownloadFolder;
        var resolved = Services.DownloadService.SaveDir;

        if (string.IsNullOrWhiteSpace(custom))
            DownloadDirText.Text = "系统下载文件夹：" + resolved;
        else if (string.Equals(custom, resolved, StringComparison.OrdinalIgnoreCase))
            DownloadDirText.Text = resolved;
        else
            // 自定义目录读不到（U 盘拔了、网络盘掉线）时 DownloadService 已经退回系统下载，
            // 这里必须跟着说，否则卡片上写着 D:\下载、东西其实在 C:\Users\…\Downloads。
            DownloadDirText.Text = "原设定的文件夹当前不可用，已改用：" + resolved;

        DownloadDirResetBtn.IsEnabled = !string.IsNullOrWhiteSpace(custom);
    }

    private async void DownloadDir_Change_Click(object? sender, RoutedEventArgs e)
    {
        try { await DownloadDir_Change_ClickAsync(sender, e); }
        catch (Exception ex) { AppLog.Catch("download", "更改下载目录", ex); }
    }

    private async Task DownloadDir_Change_ClickAsync(object? sender, RoutedEventArgs e)
    {
        var picked = await PickFolderAsync(this);
        if (string.IsNullOrEmpty(picked)) return;

        App.Settings.Current.DownloadFolder = picked;
        App.Settings.Save();
        RefreshDownloadFolder();
    }

    private void DownloadDir_Open_Click(object? sender, RoutedEventArgs e)
        => Services.DownloadService.OpenDownloadsFolder();

    private void DownloadDir_Reset_Click(object? sender, RoutedEventArgs e)
    {
        App.Settings.Current.DownloadFolder = "";
        App.Settings.Save();
        RefreshDownloadFolder();
    }

    /// <summary>选文件夹；取消或对话框打不开都返回 null。</summary>
    private static async Task<string?> PickFolderAsync(Control owner)
    {
        try
        {
            // ⚠️ Win7 走 FilePickerCompat 兜底（Avalonia 选择器在「库」里选位置会静默失败）。
            var top = TopLevel.GetTopLevel(owner);
            if (top is null) return null;

            var r = await FilePickerCompat.PickFolderAsync(top, "选择下载文件夹");
            if (r.Error is not null)
            {
                Core.AppLog.Warn("download", "选择下载目录｜结果=被拒绝｜原因=" + r.Error);
                return null;
            }
            return r.Files.Count > 0 ? r.Files[0] : null;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("download", "选择下载目录", ex);
            return null;
        }
    }

    // ── 教室喊话（2026-10-13 已独立成「内置工具 → 教室喊话」页，这里只留跳转）──────

    private void AnnouncePageJump_Click(object? sender, RoutedEventArgs e)
    {
        App.MainWindow?.Shell.NavigateTo("announce");
    }

    // ── 法律条款（关于 → 用户协议 / 隐私政策 / 免责声明） ──────────

    private void OpenLegal_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not SettingsCard card || card.Tag is not string key) return;
        App.MainWindow?.Shell.NavigateToLegal(key);
    }

    /// <summary>「正版授权」卡片的状态文案：官方构建、已激活、未激活三态。</summary>
    private void RefreshLicenseCard()
    {
        // ⛔ 官方发布版**不显示**「输入激活码」按钮（上游 dv1.2.0-insider1.11）：
        //    签名在编译期写进程序集，本来就不需要用户做任何事；摆一个永远点不出东西的
        //    按钮只会让人以为"这版还要激活"。
        // 自上游 1.2.5：已激活的自行编译版改为给出「更换激活码」入口（不再把按钮藏掉）——
        // 用户换设备 / 换码时找不到入口。官方发布版不需要激活，仍不摆按钮。
        try
        {
            LicenseActionButton.Content = Services.License.LicenseStore.IsActivated
                ? "更换激活码" : "输入激活码";
            LicenseActionButton.IsVisible = !Core.BuildIdentity.IsOfficial;
        }
        catch { }

        if (Core.BuildIdentity.IsOfficial)
        {
            LicenseCard.Description = "已通过官方激活，永久可用。";
            return;
        }

        if (Services.License.LicenseStore.IsActivated)
        {
            // ⛔ 激活后只报**激活时间**，不再报有效期（上游 insider1.11）：
            //    有效期是服务端签发的令牌属性，对老师没有任何可操作含义，
            //    反而容易被误读成"这个软件快过期了、到期就不能用了"。
            var activatedAt = Services.License.LicenseStore.ActivatedAtText;
            LicenseCard.Description = activatedAt is null
                ? $"已激活；设备码 {Services.License.LicenseStore.DeviceCode}"
                : $"已于 {activatedAt} 激活；设备码 {Services.License.LicenseStore.DeviceCode}";
            return;
        }

        LicenseCard.Description =
            "当前不是官方发布版：在线服务（投稿、反馈、回声洞、教室喊话、下载加速）需激活后使用。" +
            "点此输入激活码，或到官网下载官方版（无需激活）。";
    }

    private async void License_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            // 自上游 1.2.5：官方发布版无需激活（仅展示状态）；已激活的自行编译版改为
            // 直接打开激活对话框（= 更换激活码），不再只弹一个「已激活」状态弹窗。
            if (Core.BuildIdentity.IsOfficial)
            {
                await new ContentDialog
                {
                    Title = "已激活",
                    Content = new TextBlock
                    {
                        Text = RefreshLicenseCardText(),
                        TextWrapping = TextWrapping.Wrap,
                    },
                    CloseButtonText = "确定",
                }.ShowAsync();
                return;
            }

            // 用户主动点进来 → 解除「本次运行不再提示」的标记
            Services.License.LicenseGate.ClearDismissed();

            if (await Services.License.ActivationDialog.ShowAsync())
                RefreshLicenseCard();
        }
        catch (Exception ex)
        {
            Core.AppLog.Fail("license", ex, "打开激活对话框");
        }
    }

    private string RefreshLicenseCardText()
    {
        // 官方发布版：签名在编译期写入，无到期时间，也不做设备绑定
        if (Core.BuildIdentity.IsOfficial)
            return "已通过官方激活，永久可用。\n\n在线服务（投稿、反馈、回声洞、教室喊话、下载加速）全部启用。";

        // ⛔ 只报激活时间，不报有效期（上游 insider1.11，理由同 RefreshLicenseCard）
        var activatedAt = Services.License.LicenseStore.ActivatedAtText;
        var text = activatedAt is null
            ? "本机已激活正版授权，在线服务可用。"
            : $"本机已于 {activatedAt} 激活，在线服务可用。";
        return text + "\n\n设备码 " + Services.License.LicenseStore.DeviceCode + "（更换硬件后需要重新激活）";
    }

    // ── 侧边栏导航自定义（2026-11-04，自上游 dv1.2.0-insider1.10 移植）───────────

    /// <summary>
    /// 勾选哪些页面单独放在导航栏上。
    ///
    /// <para>
    /// 勾/取消**立即生效**（不是点「完成」才生效）：对话框是模态的，导航栏就在它后面，
    /// 改一项当场能看见结果，比"改完点完成再回头找变化"直观。
    /// </para>
    ///
    /// <para>
    /// ⛔ 这里是唯一的写入点 —— 状态与判定都在 <see cref="NavLayout"/>，别在这儿另算一套。
    /// </para>
    ///
    /// <para>⚠️ 移植说明：原版 `Grid.ColumnSpacing` / `FontWeights.SemiBold` / 右侧 16 的滚动条留白，
    /// 在 Avalonia 里分别是「用 Grid 的列宽 + 子元素 Margin」「FontWeight.SemiBold」「Margin 右侧 16」。</para>
    /// </summary>
    private async void CustomizeNav_Click(object? sender, RoutedEventArgs e)
    {
        try { await CustomizeNav_ClickAsync(sender, e); }
        catch (Exception ex) { AppLog.Catch("settings", "调整导航栏项目", ex); }
    }

    private async Task CustomizeNav_ClickAsync(object? sender, RoutedEventArgs e)
    {
        var switches = new List<(NavPlaceable Item, ToggleSwitch Switch)>();

        // 右侧那 16 是留给滚动条的：不预留时「开 / 关」会被滚动条压住
        var body = new StackPanel { Spacing = 12, Margin = new Thickness(0, 0, 16, 0) };

        body.Children.Add(new TextBlock
        {
            Text = "勾选的页面单独放在导航栏上，取消勾选的收进所属分组。首页、软件下载、Hub AI、"
                 + "侧边布局、函数图像固定显示；实验性功能的页面始终留在分组内。",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.7,
        });

        // 自上游 1.2.5：多出「实用工具」组，这里一并列出（Classroom → Utility → System）。
        foreach (var group in new[] { ToolGroup.Classroom, ToolGroup.Utility, ToolGroup.System })
        {
            body.Children.Add(new TextBlock
            {
                Text = group == ToolGroup.System ? "系统工具"
                     : group == ToolGroup.Utility ? "实用工具"
                     : "课堂工具",
                FontSize = 13,
                FontWeight = FontWeight.SemiBold,
                Margin = new Thickness(0, 6, 0, 0),
            });

            var list = new StackPanel { Spacing = 2 };

            foreach (var item in NavLayout.All.Where(x => x.Group == group))
            {
                // ⚠️ 先设好初值再挂事件 —— 否则构造期那一次赋值会当成用户操作写进设置
                var toggle = new ToggleSwitch
                {
                    IsChecked = NavLayout.IsTopLevel(item.Tag),
                    Tag = item.Tag,
                    MinWidth = 0,
                    OnContent = "开",
                    OffContent = "关",
                };
                toggle.IsCheckedChanged += NavSwitch_Toggled;

                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var label = new TextBlock
                {
                    Text = item.Name,
                    FontSize = 13.5,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(0, 0, 12, 0),
                };
                row.Children.Add(label);

                Grid.SetColumn(toggle, 1);
                row.Children.Add(toggle);

                list.Children.Add(row);
                switches.Add((item, toggle));
            }

            body.Children.Add(list);
        }

        // 组内没有任何可搬动项时给一句说明，免得用户以为对话框坏了
        if (switches.Count == 0)
        {
            body.Children.Add(new TextBlock
            {
                Text = "当前没有可以调整的项目。",
                FontSize = 12,
                Opacity = 0.7,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        var dialog = new ContentDialog
        {
            Title = "导航栏项目",
            Content = new ScrollViewer
            {
                Content = body,
                MaxHeight = 420,
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            },
            PrimaryButtonText = "完成",
            DefaultButton = ContentDialogButton.Primary,
        };

        var top = TopLevel.GetTopLevel(this);
        if (top is null) await dialog.ShowAsync();
        else await dialog.ShowAsync(top);
    }

    private void NavSwitch_Toggled(object? sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch { Tag: string tag } sw) return;

        try
        {
            NavLayout.SetTopLevel(tag, sw.IsChecked == true);
            App.Settings.Save();

            // 立即重建导航（不重启、不重开窗口）
            App.MainWindow?.Shell.ReloadNavLayout();
        }
        catch (Exception ex)
        {
            Core.AppLog.Fail("settings", ex, "调整导航栏项目");
        }
    }

    private void SidebarPinnedPosition_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (SidebarPinnedPositionCombo.SelectedItem is not ComboBoxItem item
            || item.Tag is not string value) return;
        if (value is not ("left" or "top")) value = "left";

        var s = App.Settings.Current;
        if (string.Equals(s.SidebarPinnedPosition, value, StringComparison.Ordinal)) return;

        s.SidebarPinnedPosition = value;
        App.Settings.Save();
        // 与 SidebarLookPage 同口径：立刻让侧边栏重建，不等重开。
        try { ToolSidebarWindow.ApplyModules(); }
        catch (Exception ex) { Core.AppLog.Catch("sidebar", "按快捷应用位置重建侧边栏", ex, Core.LogLevel.Debug); }
    }

    // ── 自定义背景图（Backdrop = image）────────────────────────────────

    /// <summary>把设置刷进"自定义图片"那一组控件；顺带按当前模式显隐整组。</summary>
    private void SyncBackdropImagePanel(ClassSoftwareHub.Desktop.Services.AppSettings s)
    {
        if (BackdropImagePanel is null) return;

        var imageMode = string.Equals(s.Backdrop, "image", StringComparison.OrdinalIgnoreCase);
        BackdropImagePanel.IsVisible = imageMode;
        if (!imageMode) return;

        _loading = true;
        try
        {
            BackdropBlurSlider.Value = Math.Clamp(s.BackdropImageBlur, BackdropBlurSlider.Minimum, BackdropBlurSlider.Maximum);
            BackdropDimSlider.Value = Math.Clamp(s.BackdropImageDim, BackdropDimSlider.Minimum, BackdropDimSlider.Maximum);
            BackdropImagePairSwitch.IsChecked = s.BackdropImageThemePair;
            BackdropImageFloatingSwitch.IsChecked = s.BackdropImageOnFloating;
            PickBackdropImageDarkButton.IsEnabled = s.BackdropImageThemePair;

            BackdropStretchCombo.SelectedIndex = (s.BackdropImageStretch ?? "cover").ToLowerInvariant() switch
            {
                "contain" => 1,
                "fill" => 2,
                "tile" => 3,
                _ => 0,
            };

            BackdropImagePathText.Text = string.IsNullOrWhiteSpace(s.BackdropImage)
                ? "还没有选图片"
                : s.BackdropImage + (File.Exists(s.BackdropImage) ? "" : "（文件不存在）");
            BackdropImageDarkText.Text = string.IsNullOrWhiteSpace(s.BackdropImageDark)
                ? "深色图片未选"
                : s.BackdropImageDark + (File.Exists(s.BackdropImageDark) ? "" : "（文件不存在）");
        }
        finally { _loading = false; }

        // 推荐值直接标在按钮上：点一下回到推荐值（用户要的"推荐值留个标记"）
        BackdropBlurRecommend.Content = $"推荐 {Platform.BackdropImage.RecommendedBlur:0}";
        BackdropDimRecommend.Content = $"推荐 {Math.Round(Platform.BackdropImage.RecommendedDim * 100)}%";
        RefreshBackdropImageLabels();
    }

    private void RefreshBackdropImageLabels()
    {
        BackdropBlurText.Text = $"{BackdropBlurSlider.Value:0}";
        BackdropDimText.Text = $"{Math.Round(BackdropDimSlider.Value * 100)}%";
    }

    /// <summary>改完图/参数：清缓存 + 让主界面重画一次。</summary>
    private void ReapplyBackdropImage()
    {
        Platform.BackdropImage.Invalidate();
        if (string.Equals(App.Settings.Current.Backdrop, "image", StringComparison.OrdinalIgnoreCase))
            App.MainWindow?.SetBackdrop("image");
    }

    private async void PickBackdropImage_Click(object? sender, RoutedEventArgs e) => await PickBackdropImageAsync(dark: false);
    private async void PickBackdropImageDark_Click(object? sender, RoutedEventArgs e) => await PickBackdropImageAsync(dark: true);

    private async Task PickBackdropImageAsync(bool dark)
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;

            var filters = new List<FilePickerFileType>
            {
                new("图片") { Patterns = new[] { "*.jpg", "*.jpeg", "*.png", "*.webp", "*.bmp" } },
                new("所有文件") { Patterns = new[] { "*" } },
            };

            var result = await Platform.FilePickerCompat.PickFilesAsync(top, dark ? "选择深色主题背景图" : "选择背景图", false, filters);
            if (result.Files.Count == 0)
            {
                if (!string.IsNullOrEmpty(result.Error)) Core.AppLog.Warn("appearance", "选背景图失败：" + result.Error);
                return;
            }

            if (dark) App.Settings.Current.BackdropImageDark = result.Files[0];
            else App.Settings.Current.BackdropImage = result.Files[0];

            App.Settings.Save();
            SyncBackdropImagePanel(App.Settings.Current);
            ReapplyBackdropImage();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("appearance", "选择背景图", ex);
        }
    }

    private void ClearBackdropImage_Click(object? sender, RoutedEventArgs e)
    {
        App.Settings.Current.BackdropImage = "";
        App.Settings.Current.BackdropImageDark = "";
        App.Settings.Save();
        SyncBackdropImagePanel(App.Settings.Current);
        ReapplyBackdropImage();
    }

    private void BackdropBlur_Changed(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_loading) return;
        App.Settings.Current.BackdropImageBlur = Math.Clamp(e.NewValue, 0, Platform.BackdropImage.MaxBlur);
        RefreshBackdropImageLabels();
        ScheduleBackdropReapply();
    }

    private void BackdropDim_Changed(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_loading) return;
        App.Settings.Current.BackdropImageDim = Math.Clamp(e.NewValue, 0, Platform.BackdropImage.MaxDim);
        RefreshBackdropImageLabels();
        ScheduleBackdropReapply();
    }

    /// <summary>
    /// 背景图模糊 / 暗化的落盘 + 重绘防抖。
    ///
    /// <para>
    /// ⛔ 2026-12-09（性能）：原来这两个滑杆的 <c>ValueChanged</c> 里直接调
    /// <c>App.Settings.Save()</c> + <c>ReapplyBackdropImage()</c>。拖动一次会发 50~100 个事件，
    /// 每一个都是：
    ///   ① 整份 AppSettings 序列化成 JSON → 写临时文件 → <c>File.Replace</c>（机械盘 + 杀软下每次几十毫秒，**同步**在 UI 线程）；
    ///   ② <c>BackdropImage.Invalidate()</c> 清空缓存 → <c>SetBackdrop("image")</c> → **重新解码一张 4K JPEG** 并重建
    ///      <c>RenderTargetBitmap</c>。
    /// 合计是"拖一下滑杆，UI 卡好几百毫秒"。而这期间中间值**没有任何人需要**——
    /// 老师要的只是松手之后的那个值。
    /// </para>
    /// <para>
    /// 所以改成：标签文字照旧即时刷新（拖的时候能看到数字在动），落盘和重绘等停手 350ms 再做一次。
    /// 用的是本页已有的 <see cref="_settleTimer"/> 模式，不额外引依赖。
    /// </para>
    /// </summary>
    private void ScheduleBackdropReapply()
    {
        _backdropApplyTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _backdropApplyTimer.Stop();
        _backdropApplyTimer.Tick -= BackdropApplyTimer_Tick;
        _backdropApplyTimer.Tick += BackdropApplyTimer_Tick;
        _backdropApplyTimer.Start();
    }

    private void BackdropApplyTimer_Tick(object? sender, EventArgs e)
    {
        _backdropApplyTimer?.Stop();
        try
        {
            App.Settings.Save();
            ReapplyBackdropImage();
        }
        catch (Exception ex)
        {
            AppLog.Catch("ui", "应用背景图参数", ex, LogLevel.Debug);
        }
    }

    private DispatcherTimer? _backdropApplyTimer;

    private void BackdropBlurRecommend_Click(object? sender, RoutedEventArgs e)
        => BackdropBlurSlider.Value = Platform.BackdropImage.RecommendedBlur;

    private void BackdropDimRecommend_Click(object? sender, RoutedEventArgs e)
        => BackdropDimSlider.Value = Platform.BackdropImage.RecommendedDim;

    private void BackdropStretch_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (BackdropStretchCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string mode) return;
        App.Settings.Current.BackdropImageStretch = mode;
        App.Settings.Save();
        ReapplyBackdropImage();
    }

    private void BackdropImagePair_Toggled(object? sender, RoutedEventArgs e)
    {
        var on = BackdropImagePairSwitch.IsChecked == true;
        PickBackdropImageDarkButton.IsEnabled = on;
        if (_loading) return;
        App.Settings.Current.BackdropImageThemePair = on;
        App.Settings.Save();
        ReapplyBackdropImage();
    }

    private void BackdropImageFloating_Toggled(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.Settings.Current.BackdropImageOnFloating = BackdropImageSwitchValue();
        App.Settings.Save();
    }

    private bool BackdropImageSwitchValue() => BackdropImageFloatingSwitch.IsChecked == true;

    private void RememberSwitch_Toggled(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.Settings.Current.RememberWindowBounds = RememberSwitch.IsChecked == true;
        App.Settings.Save();
    }

}
