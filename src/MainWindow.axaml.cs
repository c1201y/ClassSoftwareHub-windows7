using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using FluentAvalonia.UI.Controls;
using Microsoft.Win32;
using AvaloniaDialog = FluentAvalonia.UI.Controls.ContentDialog;
// ⚠️ TrayIcon 撞名：Avalonia.Controls.TrayIcon 与 Services.TrayIcon 同时在 using 区（CS0104）。
//    本工程托盘用的是自研 Services.TrayIcon（Shell_TrayAddMessage 那套），用别名消歧义。
using Win32TrayIcon = ClassSoftwareHub.Desktop.Services.TrayIcon;

namespace ClassSoftwareHub.Desktop;

/// <summary>
/// 主窗口。对应 WinUI 原版 <c>MainWindow.xaml(.cs)</c>（1867 行）。
///
/// ⚠️ 移植要点（逐条，详见交付总结）：
///   · 无边框 / 自定义标题栏：原版 <c>ExtendsContentIntoTitleBar = true</c> + <c>SetTitleBar</c>；
///     Avalonia 用 <c>ExtendClientAreaToDecorationsHint</c> + <c>ExtendClientAreaChromeHints</c> +
///     <c>ExtendClientAreaTitleBarHeightHint</c>（见 <see cref="ConfigureTitleBar"/> 的选择理由）。
///   · 窗口材质：一律 <c>Platform.Backdrop.Apply</c>（自动分级降级到 Win7 的 Aero 毛玻璃 / 纯色）。
///   · 主题：一律 <c>Platform.ThemeCompat.Apply/Notify</c>。
///   · 网页浮层（WebSheet）：Avalonia 没有 WebView2 控件 → 见 <c>Views/WebSheetHost</c>。
/// </summary>
public sealed partial class MainWindow : Window
{
    /// <summary>
    /// 网页浮层的进场/退场位移（对应原版 XAML 里的 &lt;TranslateTransform x:Name="WebSheetShift"&gt;）。
    /// Avalonia 的 x:Name 字段生成器不给属性元素里的 Transform 生成字段，
    /// 这里改成从 RenderTransform 手动取，语义与原版一致。
    /// </summary>
    private TranslateTransform WebSheetShift =>
        (TranslateTransform)((Avalonia.Controls.Border)WebSheetCard).RenderTransform!;

    private readonly SettingsStore _settings = App.Settings;
    private readonly BridgeService _bridge;
    private readonly WebViewRuntimeService _runtime = App.WebRuntime;

    private bool _themeFromWeb;
    private bool _firstActivated;

    /// <summary>Shell 初始化被推迟到初次配置结束（见构造函数里的说明）。</summary>
    private bool _shellPending;

    /// <summary>可见性看门狗是不是已经装过（初次配置那条路会在向导结束后才装）。</summary>
    private bool _visibleWatchdogStarted;

    private readonly bool _startMinimized;
    private readonly bool _startPalette;

    private Win32TrayIcon? _tray;
    private Win32TrayIcon? _trayTools;      // 第二个托盘图标：常用工具（左键直接开工具窗口）

    /// <summary>全局快捷键（自上游 dv1.2.3-insider1.2 移植）。主窗口关闭时随窗口一起释放。</summary>
    private Services.HotkeyService? _hotkeys;
    private bool _exitRequested;
    private bool _finishing;                 // FinishExit 防重入（ExitApp / OnWindowClosed 两条路都会走到）

    /// <summary>
    /// 「托盘不可用」时用户点了几次关闭。第一次拦成最小化并说明原因，第二次放行退出 ——
    /// 托盘挂了还死拦着，用户就只能去任务管理器了。
    /// </summary>
    private int _trayUnavailableCloses;

    /// <summary>
    /// 主窗口是不是**我们自己**收进托盘的（点 × / 托盘菜单 / 启动参数 --minimized、--palette）。
    ///
    /// 存在的意义是给「可见性看门狗」一个"别多管闲事"的开关：
    /// 用户故意收起来的窗口，看门狗绝不能自作主张再弹出来。
    /// </summary>
    private bool _hiddenToTray;

    /// <summary>可见性看门狗的命中次数 —— 只用来限制日志刷屏。</summary>
    private int _visibleWatchdogHits;

    /// <summary>托盘气泡被点的时候要干什么（不同的通知点进去该去不同的地方）。</summary>
    private Action? _balloonAction;

    /// <summary>当前正开着的下载进度弹窗（同时只有一个）。</summary>
    private ContentDialog? _downloadDialog;

    /// <summary>
    /// 由下载弹窗负责报结果的任务 id 集合。
    /// ⚠️ 不能只存一个字段：两次下载前后脚触发时，后一条会把前一条的 id 覆盖掉，
    ///    前一条跑完就既没有弹窗报结果、又被这条记录挡掉系统通知（审计 P2 #28）。
    /// 下载线程会读它（Finished 事件），所以用并发容器。
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _dialogDownloadTaskIds = new(StringComparer.Ordinal);

    /// <summary>网页上报的「可拖动矩形」（物理像素），仅在开启原生 caption 区域时使用。</summary>
    private readonly List<Rect> _webCaptionRects = new();

    // ── 网页浮层宿主（CoreWebView2 子窗口） ──
    private Views.WebSheetHost? _sheetHost;

    /// <summary>
    /// 窗口几何变化（含拖拽期间的合并帧）做完重活之后触发：
    /// 工具宿主页（Pages/ToolHostPage）用它重摆自己的网页子窗口。
    /// </summary>
    internal event Action? ToolHostGeometryChanged;
    private bool _sheetReady;
    private string _sheetUrl = "";

    /// <summary>
    /// 启动计时是否打点：只有带 <c>--perf-probe</c> 启动才开（2026-12-06）。
    ///
    /// <para>
    /// ⚠️ 为什么不常开：<see cref="Core.AppLog"/> 每写一行都 <c>Flush()</c> 落盘（为了强杀 / 崩溃后
    /// 还能读到那一行）。启动链上原本已有十几条打点，再加十来条计时探针实测会把首屏拖慢 ~400ms ——
    /// 探针本身成了瓶颈，测出来的数字就没意义了。所以探针只在测量时开。
    /// </para>
    /// </summary>
    private static readonly bool PerfProbe =
        Environment.GetCommandLineArgs().Any(a => a.Equals("--perf-probe", StringComparison.OrdinalIgnoreCase));

    /// <summary>只在 perf 探针模式下打一条启动计时（默认零开销、零日志）。</summary>
    private static void ProbeStep(string stage, long ms)
    {
        if (PerfProbe) Platform.PortLog.Step($"启动计时: {stage} = {ms} ms");
    }

    public MainWindow()
    {
        var swCtor = System.Diagnostics.Stopwatch.StartNew();
        Platform.PortLog.Step("MainWindow: 构造函数开始");
        InitializeComponent();
        ProbeStep("InitializeComponent", swCtor.ElapsedMilliseconds);

        Title = ShellConfig.WindowTitle;

        _bridge = new BridgeService(this, _settings);
        ProbeStep("new BridgeService", swCtor.ElapsedMilliseconds);

        swCtor.Restart();
        ConfigureWindow();
        ConfigureTitleBar();
        ProbeStep("ConfigureWindow+TitleBar", swCtor.ElapsedMilliseconds);
        swCtor.Restart();
        ApplyTheme(_settings.Current.Theme);
        ApplyBackdrop(_settings.Current.Backdrop);
        ProbeStep("ApplyTheme+Backdrop", swCtor.ElapsedMilliseconds);
        Platform.PortLog.Step("MainWindow: 窗口/标题栏/主题/材质 配置完成");

        Closed += OnWindowClosed;

        // ⛔ 主窗口壳层里的 ScrollViewer 同样要摘手势识别器（崩溃根因见 ScrollGestureFix）
        swCtor.Restart();
        Platform.ScrollGestureFix.Install(this);
        ProbeStep("ScrollGestureFix.Install", swCtor.ElapsedMilliseconds);

        // 托盘图标：关窗口收托盘、开机最小化收托盘、托盘菜单（工具浮窗 / 退出）都靠它
        InitTray();
        // ⚠️ 侧边栏就是在这一步（InitTray → ToolSidebarWindow.ApplySetting）挂上去的 ——
        //    所以「侧边栏有、主界面没有」说明死在这行之后。日志停在哪一条，就是死在哪一步。
        Platform.PortLog.Step("MainWindow: 托盘 + 侧边栏就绪（侧边栏此时已可见）");

        // 全局快捷键（自上游 dv1.2.3-insider1.2 移植）：主窗口句柄在这时候已经建好了，
        // 挂上去之后由设置里的开关决定要注册哪几组。
        InitHotkeys();

        // 下载跑完（成功 / 失败）→ 弹系统通知。谁在盯着弹窗的那条不弹，交给弹窗自己收尾。
        swCtor.Restart();
        DownloadManager.Current.Finished += OnDownloadFinished;
        ProbeStep("DownloadManager.Current", swCtor.ElapsedMilliseconds);

        // ===== 原生界面 =====
        // 软件内容来自内容包（开发时读站点工程 dist/content，正式版走远端 manifest）
        //
        // ⚠️ 2026-12-06 启动提速：Content.Load() 从构造函数里挪到**首屏之后**（见下方 DeferContentLoad）。
        //    实测它要 ~100ms（读 147 个 apps 的 json + 分类/平台/镜像/文案），
        //    而首屏（WelcomePage）只在 Loaded 里读 App.Content.Apps，不阻塞窗口露脸。
        //    Load 结束会触发 Content.Changed，WelcomePage 已订阅，数字会自己刷新上屏。
        Platform.PortLog.Step("MainWindow: 内容包改为首屏后加载");

        // ⛔ 初次配置期间不建 Shell 首页：主窗口这会儿是隐形的，首页那一帧照样要占掉
        //    一整个渲染周期 —— 实测会把刚弹出来的向导窗口压成 1 秒多的空白窗。
        //    等向导收尾（App.EndOobeAndShowMainWindow）再补 StartShell()。
        if (App.ShellDeferredForOobe)
        {
            _shellPending = true;
            Platform.PortLog.Step("MainWindow: 初次配置未完成 → Shell 初始化推迟");
        }
        else
        {
            swCtor.Restart();
            NativeShell.Init();
            ProbeStep("NativeShell.Init", swCtor.ElapsedMilliseconds);
            Platform.PortLog.Step("MainWindow: 原生外壳 ShellPage.Init 完成");
        }
        swCtor.Restart();
        NativeShell.SetIcon(LoadAppIconImage());
        ProbeStep("LoadAppIconImage", swCtor.ElapsedMilliseconds);
        Platform.PortLog.Step("MainWindow: 标题栏图标已设置");

        // 后台同步内容包（远端发布过 content/manifest.json 才会真的下载；没有就继续用本机数据）
        _ = SyncContentAsync();
        // 开机自启 + 「开机最小化」：注册表里会带 --minimized，启动时收进任务栏
        _startMinimized = Environment.GetCommandLineArgs()
            .Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        // 直接开工具浮窗（可以拿它建个桌面快捷方式：ClassSoftwareHub.exe --palette）
        _startPalette = Environment.GetCommandLineArgs()
            .Any(a => a.Equals("--palette", StringComparison.OrdinalIgnoreCase));
        // 「下载完成后自动安装」装完重启回来的这一趟：同样只进托盘，不抢前台
        // （App 在启动早期吃掉 relaunch-to-tray.flag，只认一次，见 App.RelaunchToTray）。
        if (App.RelaunchToTray)
        {
            _startMinimized = true;
            Core.AppLog.Info("update", "本次由自动更新重启，主窗口只进托盘（不抢前台）");
        }
        Activated += OnFirstActivated;

        // 系统主题（跟随系统）/ 设置切换后，ActualThemeVariant 可能晚一拍才传播到位 ——
        // 深色标题栏和材质着色都要按最终结果再对一次（Win10 上尤其明显）。
        RootGrid.ActualThemeVariantChanged += (_, _) => ApplyDarkTitleBar();

        StartWindowVisibilityWatchdog();

        // 首屏之后再把内容包读进来（启动提速，见上方注释）。
        // 用 Loaded 优先级排队：等窗口这一帧画完再干活，不占首屏时间。
        DeferContentLoad();

        _ = BootAsync();
        Platform.PortLog.Step("MainWindow: 构造函数全部完成（窗口对象可用）");
    }

    /// <summary>
    /// 把 <see cref="App.Content"/> 的加载推迟到首屏之后（2026-12-06 启动提速）。
    ///
    /// <para>
    /// 原来这一步在构造函数里同步跑，实测 ~100ms（147 个 apps 的 json + 分类 / 平台 / 镜像 / 文案）。
    /// 首屏 WelcomePage 只在 <c>Loaded</c> 里读 <c>App.Content.Apps</c>，并不需要它在构造期就绪。
    /// </para>
    /// <para>
    /// ⚠️ 必须在 UI 线程上跑：<c>Content.Changed</c> 的订阅方（WelcomePage 等）会直接改控件。
    /// 所以不丢给 <c>Task.Run</c>，而是用 <see cref="DispatcherPriority.Loaded"/> 排到首帧之后 ——
    /// 窗口先露脸，紧接着这一帧空闲再读文件。
    /// </para>
    /// </summary>
    private void DeferContentLoad()
    {
        Dispatcher.UIThread.Post(() =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                App.Content.Load();
                ProbeStep("App.Content.Load（首屏后）", sw.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                Core.AppLog.Catch("content", "首屏后加载内容包", ex, Core.LogLevel.Debug);
            }
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 补做构造时被推迟的那一步 Shell 初始化（只有初次配置那条路会推迟）。
    /// 由 <see cref="App.EndOobeAndShowMainWindow"/> 在 <c>Show()</c> 之前调 —— 窗口露脸时首页已经就位。
    /// </summary>
    public void StartShell()
    {
        if (!_shellPending) return;
        _shellPending = false;
        NativeShell.Init();
    }

    /// <summary>
    /// 补装启动可见性看门狗 —— 等初次配置的那一轮在构造时**故意没装**（主窗口本就该没显示），
    /// 向导收尾、主窗口露脸之后再把同一道兜底补上。
    /// </summary>
    public void ArmStartupVisibleWatchdog() => StartWindowVisibilityWatchdog();

    private void OnFirstActivated(object? sender, EventArgs args)
    {
        if (_firstActivated) return;
        _firstActivated = true;
        Activated -= OnFirstActivated;

        // ⚠️ 这一条是排障的**分水岭**：
        //    port.log 里如果停在「构造函数全部完成」而没有下面这条，说明窗口对象建好了、
        //    却从来没被显示过 —— 那问题就在 Avalonia 的显示环节，而不是我们的构造代码。
        Platform.PortLog.Step("MainWindow: 首次 Activated —— 窗口真的露脸了");
        App.NoteMainShown();

#if CSH_CONSOLE
        // 这一句是「主窗口到底露过脸没有」的唯一权威依据（退出那一刻窗口已被关掉，IsVisible 不作数）。
        Platform.DiagConsole.MarkMainWindowShown();
#endif

        // 窗口真正显示之后再兜一次圆角：框架在首帧还会碰一次标题栏，
        // 早于显示设的值有可能被它按回去（图标那边也发生过同样的重置）。
        ApplyWindowRounding();

        // 首帧会按系统主题重刷一次非客户区，深色标题栏也得在这之后补一次。
        ApplyDarkTitleBar();

        // 显示之后确认一下窗口真的落在屏幕里 —— 存档尺寸/位置换了机器之后可能跑到屏幕外
        EnsureWindowOnScreen();

        if (_startPalette)
        {
            // --palette：主窗口不露脸，托盘 + 工具浮窗直接摆出来
            HideToTray();
            Views.ToolPaletteWindow.ShowTool();
        }
        else if (_startMinimized)
        {
            // 「开机最小化启动」= 直接收进托盘（不占任务栏），想用的时候从托盘图标点出来
            HideToTray();
        }

        // 启动时查一次更新：**不强制**，有新版就问用户（主窗口没露脸时发系统通知）
        _ = CheckUpdateOnStartupAsync();

        // 条款正文拉一次（2026-11-01，同步自上游 1.10）：站点改完条款提交即生效，不必等下一次发版。
        // 后台跑、不挡任何界面；所有线路全失败就继续用内置那份，条款窗顶部会说明一句。
        // ⚠️ 放在首帧之后：它自己的读写都是文件与网络，但拉完要换内存里那份，
        //    在窗口还没成型时换，用户第一眼看到的是哪一版就说不清了。
        _ = Services.LegalTextSource.RefreshAsync();

        // 本次启动带着链接（csh://…，需求 1:18）：等到这里才处理 —— 首帧之前 Shell 的 Frame
        // 还没就绪，跳转会落到首页。放在更新检查之后：更新提示是"顺带问一句"，跳转是用户刚点的。
        var startupLink = App.TakeStartupLink();
        if (startupLink is { Length: > 0 }) _ = HandleAppUriAsync(startupLink);

        // 启动自检：首帧之后先记一条，5 秒后再记一条（托盘/侧边栏是异步挂上的，第二条才准）
        WriteStartupTrace("首帧显示后");
        DispatcherTimer.RunOnce(() => WriteStartupTrace("启动 5 秒后"), TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// 把窗口拉回屏幕可见区域。
    ///
    /// 为什么需要：存档尺寸 / 系统给的初始位置碰上"换了台机器、改了分辨率、多屏拔掉一个"之后，
    /// 窗口可能整个落在屏幕外面 —— 用户看到的现象就是"程序在跑，主界面不显示，只有边上的
    /// 侧边栏还露着"。这里按 Win32 实际矩形判断重叠，重叠太少就居中拉到主屏工作区。
    /// </summary>
    private void EnsureWindowOnScreen()
    {
        try
        {
            var hwnd = TryGetHwnd();
            if (hwnd == IntPtr.Zero) return;
            if (!NativeMethods.GetWindowRect(hwnd, out var r)) return;

            var screens = Screens.All;
            if (screens.Count == 0) return;

            var rect = new PixelRect(r.Left, r.Top, r.Width, r.Height);
            var needW = Math.Min(220, Math.Max(80, r.Width / 3));      // 至少露出这么宽
            var needH = Math.Min(120, Math.Max(60, r.Height / 3));     // 至少露出这么高（标题栏得够得着）

            var onScreen = false;
            // 顺便记下"窗口主要落在哪块屏上" —— 后面把位置夹回工作区时要按这块屏算，
            // 不能一律按主屏，否则副屏摆在左边/上边时会把窗口硬拽到主屏去。
            var wa = (Screens.Primary ?? screens[0]).WorkingArea;
            long bestArea = 0;
            foreach (var s in screens)
            {
                var inter = s.WorkingArea.Intersect(rect);
                if (inter.Width >= needW && inter.Height >= needH) onScreen = true;

                var area = (long)Math.Max(0, inter.Width) * Math.Max(0, inter.Height);
                if (area > 0 && area >= bestArea) { bestArea = area; wa = s.WorkingArea; }
            }

            if (!onScreen)
            {
                var w = Math.Min(r.Width, wa.Width);
                var h = Math.Min(r.Height, wa.Height);
                var x = wa.X + (wa.Width - w) / 2;
                var y = wa.Y + (wa.Height - h) / 2;

                NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h,
                    NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);

                Core.AppLog.Info("startup", $"主窗口越界修正｜原位置={r.Left},{r.Top},{r.Right},{r.Bottom}｜结果=居中｜新位置={x},{y} {w}×{h}");
                return;
            }

            // ⚠️ 窗口"露得够多"≠"整扇都够得着"。
            //    Windows 给「没自己指定位置」的窗口用的是**级联默认位置** —— 每开一次就往下、往右挪一点；
            //    窗口高度又和屏幕差不多时，右下角（往往正是"开始抽号"这类主操作按钮）会压到任务栏底下，
            //    用户看到的现象和"按钮点了没反应"一模一样。
            //    实测：窗口 (98,98)-(2064,1233)，按钮矩形 y=1198~1286，而任务栏从 y=1184 起 —— 点击全被任务栏吃掉。
            //    这里**只挪位置、不动尺寸**：右/下越界就整体左移/上移回工作区；
            //    窗口本身比工作区还大时不硬缩（尺寸有专门的夹取逻辑），顶到左上角为止。
            var nx = Math.Max(Math.Min(r.Left, wa.Right - r.Width), wa.X);
            var ny = Math.Max(Math.Min(r.Top, wa.Bottom - r.Height), wa.Y);
            if (nx == r.Left && ny == r.Top) return;

            NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, nx, ny, 0, 0,
                NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);

            Core.AppLog.Info("startup", $"主窗口越界修正｜原位置={r.Left},{r.Top},{r.Right},{r.Bottom}｜结果=回拉到工作区｜新位置={nx},{ny}");
        }
        catch { }
    }

    private async Task CheckUpdateOnStartupAsync()
    {
        try
        {
            // 上次「静默安装」的退出码（由 UpdateService.RunInstaller 让 cmd 写下来的）。
            // 以前退出码从不被读取：安装失败时应用已经退了，用户下次启动仍是旧版本、
            // 且完全不知情 —— 这里补一句，别让更新静默失败。
            // ⚠️ 放在 AutoCheckUpdate 之前：用户关掉"自动检查更新"不代表他不关心"上次装失败了"。
            // ⚠️ 只在拿到**非 0** 退出码时才提示；读不到记录一律当没有（宁可漏报也不误报）。
            var installOutcome = Services.Updating.UpdateService.ConsumeInstallOutcome();
            if (installOutcome.HasValue && installOutcome.Value != 0)
            {
                // 自上游 main（2026-12-15）移植：失败版本已由 ConsumeInstallOutcome 记进回滚标记
                // （更新检查会跳过它）；残留的待装包路径也一并清掉，别再拿同一个包装第二次。
                if (!string.IsNullOrEmpty(_settings.Current.UpdatePendingPath)
                    || !string.IsNullOrEmpty(_settings.Current.UpdatePendingTag))
                {
                    _settings.Current.UpdatePendingPath = "";
                    _settings.Current.UpdatePendingTag = "";
                    _settings.Save();
                }

                ShowBalloon("上次更新可能没有成功",
                    $"安装程序返回了退出码 {installOutcome.Value}，本机仍是 dv{ShellConfig.ShellVersion}。\n" +
                    "该版本已自动跳过，后续版本仍会正常提示。", null);
            }

            if (!_settings.Current.AutoCheckUpdate) return;

            var service = Services.Updating.UpdateService.CreateDefault();
            if (!service.Source.IsConfigured) return;

            var channel = Services.Updating.UpdateChannels.Parse(_settings.Current.UpdateChannel);
            var result = await service.CheckAsync(channel, ShellConfig.ShellVersion);
            if (result is not { HasUpdate: true, Release: { } release }) return;

            // 记下"有新版本"：首页那颗「立即更新」靠它（自上游 1.2.0 移植）。
            // ⛔ 只存结果，不发起检查 —— 首页绝不能自己联网。
            Services.Updating.UpdateNotice.Set(release);

            // 设置里选了「发现更新后台静默下载」：不弹询问窗、不切页面，直接下。
            // 窗口在托盘里也照下 —— 这正是这个选项的用处（自上游 1.2.4 移植）。
            // ⚠️ 弹窗三态询问照旧保留：自动下载只覆盖"怎么下"，装不装仍按「安装时机」走。
            if (_settings.Current.AutoDownloadUpdate && release.Primary is not null)
            {
                Core.AppLog.Info("update", $"启动检查发现 {release.Tag}，按设置直接后台下载（不询问）");
                Services.Updating.UpdateFlow.StartBackgroundDownload(service, release);
                return;
            }

            // 这种启动方式主窗口是藏着的（--minimized / --palette / 直接收进托盘）
            // → 弹对话框没人看，改发一条系统通知，点通知再把界面叫出来
            if (!IsWindowVisible())
            {
                NotifyUpdateAvailable(release);
                return;
            }

            // 让用户自己决定；选「稍后」就安静放过，下次启动还会再问一次
            // ⚠️ 签名已变：首参 XamlRoot 去掉 → AskAsync(release, owner)；返回值由 bool 改为三态枚举
            var choice = await Services.Updating.UpdateFlow.AskAsync(release, this);
            if (choice == Services.Updating.UpdateFlow.UpdateChoice.Now)
                await Services.Updating.UpdateFlow.RunAsync(service, release, owner: this);
            else if (choice == Services.Updating.UpdateFlow.UpdateChoice.Background)
                Services.Updating.UpdateFlow.StartBackgroundDownload(service, release);
        }
        catch
        {
            // 启动时查更新失败就安静放过，别影响正常使用
        }
    }

    /// <summary>主窗口没露脸时，用系统通知提醒"有新版本"（点通知 = 打开主界面并重新走一次检查）。</summary>
    private void NotifyUpdateAvailable(Services.Updating.UpdateRelease release)
    {
        ShowBalloon($"发现新版本 {release.Tag}", "当前版本不是最新版，单击查看更新详情。",
            () => { ShowFromTray(); _ = CheckUpdateManualAsync(); });
    }

    /// <summary>
    /// 更新包下载完成：报一声，点通知打开首页看横幅（横幅上有「立即安装」）。
    ///
    /// ⚠️ 移植说明（WinUI → Avalonia）：原版这里优先走
    ///    <c>Microsoft.Windows.AppNotifications</c>（唯一能带「现在安装 / 稍后安装」按钮的通知形态），
    ///    注册失败才退回托盘气泡。Avalonia 侧没有对应设施，而本仓库系统通知本来就是**托盘气泡**
    ///    （见 <see cref="ShowBalloon"/> 注释：免安装形态下 AppNotification 要额外注册 AUMID/COM），
    ///    所以这里直接走气泡 —— 按钮语义由首页横幅承担（待装标记已在存档里，横幅会一直提醒到装上）。
    ///    ⚠️ 正因如此，**首页横幅是待装更新唯一的可见入口**（见 WelcomePage.RefreshUpdateReadyBar 注释），
    ///    下面必须先把它点亮：用户可能本来就停在首页，那种情况不会有任何导航、横幅不会自己出现。
    /// </summary>
    public void NotifyUpdateReady(string tag)
    {
        Shell.RefreshHomeUpdateBanner();

        ShowBalloon($"ClassSoftwareHub {tag} 下载完成", "安装包已通过校验，打开首页即可安装。",
            () => { ShowFromTray(); Shell.NavigateTo("home"); });
    }

    /// <summary>后台更新下载失败：报一声，别让人干等（直接走气泡，见 <see cref="NotifyUpdateReady"/>）。</summary>
    public void NotifyBackgroundDownloadFailed(string tag, string reason)
    {
        ShowBalloon($"ClassSoftwareHub {tag} 下载失败", $"{reason}\n可稍后在应用内重试。", null);
    }

    /// <summary>下载跑完的提示：完成报一声「好了」，失败也报一声（别让人以为还在下）。</summary>
    private void OnDownloadFinished(DownloadTask task)
    {
        // 进度弹窗正开着它 → 弹窗自己会弹「下载完成 / 下载失败」，不再叠加系统通知
        if (_dialogDownloadTaskIds.ContainsKey(task.Id)) return;

        // 更新包不走"下载完成"这条通知（自上游 1.2.0 移植）：
        // 它已经有一条「更新 x.y.z」任务卡片在那儿，点卡片的「安装」才是用户要做的事 ——
        // 再叠一条"下载完成，已保存到下载文件夹"只会把用户带偏。
        if (task.Kind == DownloadTaskKind.Update) return;

        if (task.State == DownloadState.Completed)
        {
            // 落点以**实际写入的路径**为准：用户可能这一条点了「下载到其他文件夹…」，
            // 也可能默认目录换了地方，写成固定值会指错位置（自上游 insider1.8 移植）。
            var folder = Path.GetDirectoryName(task.Path ?? "");
            if (string.IsNullOrEmpty(folder)) folder = DownloadService.SaveDir;
            ShowBalloon("下载完成", $"{task.FileName}\n已保存到：{folder}",
                () => { ShowFromTray(); Shell.NavigateTo("downloads"); });
        }
        else if (task.State == DownloadState.Failed)
        {
            ShowBalloon("下载失败", $"{task.Title} 下载未完成：{task.Error}",
                () => { ShowFromTray(); Shell.NavigateTo("downloads"); });
        }
    }

    /// <summary>
    /// 弹一条系统通知（托盘气泡），并记住"点它该干什么"。
    /// 不用 Windows 的 AppNotification 是因为免安装（unpackaged）下它要额外注册一套 AUMID/COM
    /// 激活器，而托盘气泡本来就在用（发现新版本那条），零依赖、装了就能用。
    /// </summary>
    private void ShowBalloon(string title, string text, Action? onClick)
    {
        _balloonAction = onClick;
        try { _tray?.ShowBalloon(title, text); }
        catch { }
    }

    /// <summary>
    /// 启动后台同步内容：从站点仓库把软件数据拖到本地缓存
    /// （%LOCALAPPDATA%\ClassSoftwareHub\content）。
    ///
    /// ⚠️ 安装包不再自带内容包之后，这条路是**新装机器拿到清单的唯一途径**，所以：
    ///   · 全程置 <see cref="Core.ContentStore.IsSyncing"/>，界面据此显示"正在获取软件清单…"，
    ///     而不是让用户对着"清单为空"发懵；
    ///   · 同步完 <c>Load()</c> 会触发 <c>Changed</c>，停在本页的用户也会立刻看到列表。
    /// </summary>
    private async Task SyncContentAsync()
    {
        App.Content.SetSyncing(true);
        try
        {
            var before = App.Content.SourceKind;
            var result = await Services.ContentUpdater.SyncAsync();

            if (!result.Updated && before == "cache") return;

            // 有更新（或本来还没拿到内容）→ 重新读一遍，内容源切到本地缓存
            var oldSource = App.Content.Source;
            var oldCount = App.Content.Apps.Count;
            App.Content.Load();

            var changed = App.Content.Source != oldSource || App.Content.Apps.Count != oldCount;
            if (changed)
                Core.AppLog.Info("content", $"内容源切换｜结果={result.Message}｜{oldSource} → {App.Content.Source}");
        }
        catch
        {
            // 内容同步失败不打扰用户：界面上有"重新获取"入口
        }
        finally
        {
            App.Content.SetSyncing(false);
        }
    }

    /// <summary>原生外壳（首页卡片等要从这里跳导航）。</summary>
    public Pages.ShellPage Shell => NativeShell;

    // ============================================================
    // 窗口 & 标题栏
    // ============================================================

    private bool _iconApplied;

    /// <summary>图标文件：优先用内嵌的 AppIcon.ico（多尺寸），取不到就退回 exe 自己。</summary>
    private static string IconPath()
    {
        var ico = EmbeddedAssets.ExtractToCache("AppIcon.ico", "AppIcon.ico");
        if (!string.IsNullOrEmpty(ico) && File.Exists(ico)) return ico;
        return Environment.ProcessPath ?? "";
    }

    /// <summary>「常用工具」托盘图标用的图标：扳手那个（跟主界面图标区分开）。</summary>
    private static string ToolIconPath()
    {
        var ico = EmbeddedAssets.ExtractToCache("ToolIcon.ico", "ToolIcon.ico");
        if (!string.IsNullOrEmpty(ico) && File.Exists(ico)) return ico;
        return IconPath();
    }

    /// <summary>把内嵌的 512 图标读成 Avalonia 位图（标题栏小图标 / 加载图用）。</summary>
    private static Bitmap? LoadBitmapFromCache(string embeddedName, string outName)
    {
        try
        {
            var path = EmbeddedAssets.ExtractToCache(embeddedName, outName);
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            return new Bitmap(path);
        }
        catch { return null; }
    }

    private static Bitmap? LoadAppIconImage() => LoadBitmapFromCache("AppIcon-512.png", "AppIcon-512.png");

    /// <summary>
    /// 打窗口图标。除了 Avalonia 的 <c>Icon</c> 之外再补一发老式的 WM_SETICON ——
    /// 有的环境下只设 Avalonia 图标不生效，任务栏 / Alt-Tab 就一直是系统默认图标。
    /// </summary>
    /// <summary>WM_SETICON 挂上的原生图标句柄；窗口不接管所有权，替换与关窗时须 DestroyIcon。</summary>
    private IntPtr _hIconBig;
    private IntPtr _hIconSmall;

    private void ApplyWindowIcon(IntPtr hwnd)
    {
        var icon = IconPath();
        if (icon.Length == 0) return;

        try
        {
            if (File.Exists(icon)) Icon = new WindowIcon(icon);
        }
        catch { }

        try
        {
            var big = NativeMethods.LoadImage(IntPtr.Zero, icon, NativeMethods.IMAGE_ICON, 32, 32, NativeMethods.LR_LOADFROMFILE);
            var small = NativeMethods.LoadImage(IntPtr.Zero, icon, NativeMethods.IMAGE_ICON, 16, 16, NativeMethods.LR_LOADFROMFILE);
            if (big != IntPtr.Zero) NativeMethods.SendMessage(hwnd, NativeMethods.WM_SETICON, NativeMethods.ICON_BIG, big);
            if (small != IntPtr.Zero) NativeMethods.SendMessage(hwnd, NativeMethods.WM_SETICON, NativeMethods.ICON_SMALL, small);
            NativeMethods.DestroyIcon(_hIconBig);
            NativeMethods.DestroyIcon(_hIconSmall);
            _hIconBig = big;
            _hIconSmall = small;
        }
        catch { }
    }

    private void ConfigureWindow()
    {
        // 给进程一个显式的任务栏身份：任务栏按这个 id 取图标，
        // 避免 Windows 拿旧缓存（上次那个"只有 256 一张图、缩不来"的 ico）继续显示通用图标。
        try { NativeMethods.SetCurrentProcessExplicitAppUserModelID("c1201y.ClassSoftwareHub.Desktop"); }
        catch { /* 设不上不影响使用 */ }

        // 自启项自愈：Run 值不会自己跟着 exe 走。换安装位置、升级、跑过构建产物之后，
        // 它就指向一条已经不存在的路径 —— 开机时「什么都没启动」，但界面上开关还是开着的。
        // ⚠️ 只在开着自启时校正；关着就一个字都别动。
        if (_settings.Current.AutoStart) ApplyAutoStart();

        var hwnd = TryGetHwnd();
        if (hwnd != IntPtr.Zero)
        {
            try { ApplyWindowIcon(hwnd); } catch { }

            // 窗口显示之后再补一次：有的环境下窗口一显示图标会被系统重置回默认
            Activated += (_, _) =>
            {
                if (_iconApplied) return;
                _iconApplied = true;
                try { ApplyWindowIcon(hwnd); } catch { }
            };
        }

        try
        {
            CanResize = true;

            // ⛔ 主窗口**固定不置顶**（2026-12-05 用户要求）：教室场景里置顶的是常用工具浮窗与侧边栏，
            //    主窗口一置顶就把课件挡了；而且这个开关被误开后，用户只看到"主界面压在所有窗口上"，
            //    很难联想到是设置里那一项。设置页的「窗口始终置于最前」已随之删除。
            //    ⇒ 别改回 `_settings.Current.AlwaysOnTop`；浮窗各自按 PaletteOnTop / SidebarTopMostMode 走。
            Topmost = false;

            // ⚠️ 存档尺寸必须**按当前屏幕夹一次**：存档里那对 1280×655 是上一台机器/上一个分辨率
            //    留下的，换台机器（或换了缩放）之后可能比现在的屏幕还大，窗口就会长到屏幕外面去，
            //    用户看到的现象正是"程序在跑，主界面不显示"（实测反馈）。
            //    上下限都按屏幕算：屏幕本身就矮（老投影机 1024×768）时，下限要让步，否则窗口永远装不下。
            var primary = Screens.Primary;
            var work = primary?.WorkingArea ?? new PixelRect(0, 0, 1920, 1080);
            var scale = primary?.Scaling ?? 1.0;
            if (scale <= 0) scale = 1.0;

            var workW = (int)(work.Width / scale);
            var workH = (int)(work.Height / scale);

            var maxW = Math.Max(640, workW - 40);          // 留 40dip 余量，别贴着边
            var maxH = Math.Max(480, workH - 60);
            var minW = Math.Min(900, maxW);
            var minH = Math.Min(600, maxH);

            MinWidth = minW;
            MinHeight = minH;

            // 记住大小=关：构造期就按工作区大小，别先摆成上次的窗口尺寸再最大化（那就是"抽两下"）
            if (_settings.Current.RememberWindowBounds)
            {
                Width = Math.Clamp(_settings.Current.WindowWidth, minW, maxW);
                Height = Math.Clamp(_settings.Current.WindowHeight, minH, maxH);
            }
            else
            {
                Width = maxW;
                Height = maxH;
            }

            // 夹完之后把真正生效的尺寸写回去，免得下次启动又拿旧的超大值来夹
            if (_settings.Current.WindowWidth != (int)Width || _settings.Current.WindowHeight != (int)Height)
            {
                _settings.Current.WindowWidth = (int)Width;
                _settings.Current.WindowHeight = (int)Height;
                try { _settings.Save(); } catch { }
            }

            // 位置 / 大小 / 最大化：恢复上次的，并按屏幕夹一趟
            LoadWindowBounds();

            // 拖动 / 缩放时**防抖**落盘（每次移动都写文件太费）
            PositionChanged += (_, _) => ScheduleBoundsSave();
            SizeChanged += (_, _) => ScheduleBoundsSave();
        }
        catch { }

        Opened += (_, _) => EnsureStartMaximized();

        // 更新日志（自上游 dv1.2.5-insider1.1 移植，2026-12-19）：升级后首次真正打开界面时自动弹。
        // App 启动时置位 PendingChangelog；这里在第一次显示后补弹一次（托盘唤回用 ShowFromTray）。
        // 静默 / 自动更新的托盘启动（--minimized / --palette / RelaunchToTray）先不弹，
        // 等用户从托盘唤回主界面时由 ShowFromTray 里的 FlushPendingChangelogNow 补弹。
        Opened += (_, _) =>
        {
            if (_startMinimized || _startPalette || App.RelaunchToTray) return;
            try { FlushPendingChangelogNow(); }
            catch (Exception ex) { Core.AppLog.Catch("changelog", "弹出更新日志", ex, Core.LogLevel.Debug); }
        };

        Closing += (_, _) =>
        {
            Core.AppLog.Info("exit", "主窗 Closing｜阶段=保存窗口状态");
            SaveWindowState();
        };

        // 点右上角 × 默认收进托盘（可在设置 / 内置工具页关掉）
        Closing += (_, args) =>
        {
            Core.AppLog.Info("exit", $"主窗 Closing｜exitRequested={_exitRequested}"
                + $"｜closeToTray={_settings.Current.CloseToTray}｜trayReady={_tray?.IsReady}"
                + $"｜trayErr={_tray?.LastError}");

            // 这一支是"真的要走"（托盘退出 / 用户关掉了「收进托盘」）。
            // ⚠️ 必须打上全局退出标记：工具浮窗与 Q 群反馈窗的 Closing 会把关闭拦成"收起来"，
            //    而 desktop.Shutdown() 撞上被取消的关闭就会中止整条退出流程 ——
            //    结果就是"窗口都关了、托盘也摘了、进程却一直不走"（实测确认）。
            if (_exitRequested || !_settings.Current.CloseToTray)
            {
                App.IsExiting = true;
                Core.AppLog.Info("exit", "主窗 Closing｜裁决=放行｜原因=已请求退出或未启用收起托盘");
                return;
            }

            if (_tray?.IsReady != true)
            {
                // 用户要的是「收进托盘」，但托盘根本没挂上 —— 直接退出等于把程序弄没了，
                // 用户只会觉得"点一下 × 程序就崩了"（实机反馈）。
                // 托盘挂不上最常见的原因是 UIPI：explorer.exe 以管理员身份运行（High），
                // 本进程是普通权限（Medium），NIM_ADD 直接被拒（err=5），与程序代码无关。
                //   · 第一次点 × ：最小化 + 说明一次（窗口还在，点桌面图标也能唤回）
                //   · 再点一次 × ：放行退出 —— 不能让人没有退出路径
                if (_trayUnavailableCloses++ == 0)
                {
                    args.Cancel = true;
                    Core.AppLog.Info("exit", "主窗 Closing｜裁决=取消关闭｜原因=托盘不可用（第 1 次）｜处置=最小化并提示");
                    try { WindowState = WindowState.Minimized; } catch { }
                    ShowTrayUnavailableOnce();
                    return;
                }

                App.IsExiting = true;
                Core.AppLog.Info("exit", "主窗 Closing｜裁决=放行｜原因=托盘不可用（第 2 次）");
                return;
            }

            args.Cancel = true;
            Core.AppLog.Info("exit", "主窗 Closing｜裁决=取消关闭｜处置=收进托盘");
            HideToTray();
            ShowTrayHideHintOnce();
        };

        Resized += (_, _) => OnWindowGeometryChanged();
        PositionChanged += (_, _) => OnWindowGeometryChanged();

        // 最小化 = 用户看不见窗口了 → 把内存还给系统（教学机 8G）。
        // ⚠️ 不要挪到切页时做 —— 那条路会把 GC 卡在用户正要滚动的瞬间（见 Services/MemoryTrimmer.cs）。
        //    可见时的回收由 MemoryTrimmer 自己的巡检线程负责（水位 + 停手）。
        // ⚠️ 移植说明：原版挂 <c>AppWindow.Changed</c>（<c>args.DidPresenterChange &amp;&amp; IsMinimized()</c>）；
        //    Avalonia 没有那个回调，等价做法是监听窗口的 <c>WindowState</c> 属性变化。
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty && WindowState == WindowState.Minimized)
                Services.MemoryTrimmer.TrimLater(2500);
        };

        // 让内存回收知道"用户此刻看不看得见窗口"：
        //   藏进托盘 / 最小化 → 立刻收（不等水位、不等停手，这是最该收的时候）；
        //   看得见            → 走"水位 + 停手"那条路（见 Services/MemoryTrimmer.cs）。
        Services.MemoryTrimmer.IsIdle = () => !IsWindowVisible() || IsMinimized();

        // 可见时也得能收 —— 后台巡检线程就是那条路唯一的触发点（
        // 起因：用户一直可见地乱点也能把占用顶到半个 G，而原来只在最小化时收）。
        // ⚠️ 必须**注完 IsIdle 再起**，否则头几轮巡检会按"看得见"判、空转。
        Services.MemoryTrimmer.StartWatch();
    }

    /// <summary>窗口大小 / 位置 / 最大化状态变了：重算网页落点、圆角、标题栏几何。</summary>
    /// <remarks>
    /// ⚠️ 性能：拖拽改大小时系统每动一像素就改一次尺寸，<c>Resized</c> 与
    ///    <c>PositionChanged</c> 会**各**触发一次，这个方法原来每次都要发一遍网页脚本
    ///    （<c>ExecuteScriptAsync</c> 是跨进程往返，最贵的一项），于是拖起来一顿一顿的。
    ///    现在分两级：
    ///      · 「跟着窗口走」的极廉价项（圆角、最大化图标）立刻做；
    ///      · 重活（网页脚本 / 浮层落点）在**拖拽结束后**或**本帧末尾**合并成一次。
    /// </remarks>
    private void OnWindowGeometryChanged()
    {
        ApplyWindowRounding();               // 最大化 / 还原 → 圆角跟着切换（最大化必须直角）
        NativeShell.UpdateCaptionGlyphs();    // 自绘模式下「最大化 / 向下还原」两个图标跟着切

        // 拖拽进行中：重活全部攒着，等松手（WM_EXITSIZEMOVE）一次做完
        if (_frame?.InSizeMove == true)
        {
            _heavyGeometryPending = true;
            return;
        }

        QueueHeavyGeometryWork();
    }

    /// <summary>拖拽期间被推迟的重活还欠着没做。</summary>
    private bool _heavyGeometryPending;

    /// <summary>本帧的重活已经排过队（同一帧里 Resized + PositionChanged 会各来一次，合并掉）。</summary>
    private bool _heavyGeometryQueued;

    /// <summary>
    /// 把"重活"合并到本帧末尾做一次：
    /// <see cref="SendCaptionInsets"/>（推网页状态）、<see cref="RequestTitlebarRegions"/>（跑网页 JS）、
    /// <see cref="RepositionSheetHost"/>（挪网页宿主子窗口）。
    /// </summary>
    private void QueueHeavyGeometryWork()
    {
        if (_heavyGeometryQueued) return;
        _heavyGeometryQueued = true;

        Dispatcher.UIThread.Post(() =>
        {
            _heavyGeometryQueued = false;
            RunHeavyGeometryWork();
        }, DispatcherPriority.Background);
    }

    /// <summary>一次把攒下的重活做完（拖拽结束时也直接调它，不再等下帧）。</summary>
    private void RunHeavyGeometryWork()
    {
        _heavyGeometryPending = false;
        try
        {
            SendCaptionInsets();
            RequestTitlebarRegions();
            RepositionSheetHost();
            ToolHostGeometryChanged?.Invoke();
        }
        catch
        {
            // 网页还没起来 / 宿主子窗口没建好，都不该影响窗口拖动
        }
    }

    /// <summary>
    /// 混合标题栏：应用内那条 48px 就是标题栏；三个窗口按钮由系统画（新系统）或我们自己画（Win7）。
    ///
    /// ⚠️⚠️ 标题栏方案的选择与理由（对应任务「适配点 1」）：
    ///   【Win10/11 首选】用 Avalonia 的客户区扩展还原原版观感：
    ///       ExtendClientAreaToDecorationsHint = true
    ///       ExtendClientAreaChromeHints      = PreferSystemChrome（系统三大金刚按钮由系统画）
    ///       ExtendClientAreaTitleBarHeightHint = ShellConfig.TitleBarHeight（48）
    ///   【Win7】自己接管窗口非客户区（见 <see cref="Core.SelfDrawnFrame"/>）：
    ///       理由：客户区扩展在 Win7 上要拿到「系统绘制的三大金刚按钮」得靠 DWM 的
    ///       DwmExtendFrameIntoClientArea，而教室机常见 DWM 合成关闭；一旦拿不到，用户就会得到
    ///       一个**没有最小化/最大化/关闭按钮**的窗口 —— 那比多一条原生标题栏严重得多。
    ///       做法：**一个字节的窗口样式都不改**（WS_CAPTION / WS_THICKFRAME 全留着），
    ///       只在消息层 WM_NCCALCSIZE 声明「非客户区 0 像素」、WM_NCHITTEST 自己报边缘与标题栏命中。
    ///       于是原生边框消失、48px 的应用内标题栏真正顶到窗口上沿，而
    ///       **拖拽缩放、Aero 吸附、双击最大化、任务栏右键菜单仍然由系统执行**。
    ///   ⚠️ 无论哪条路，应用内 48px 的 <c>TitleBarArea</c> 结构都保持与原版一致；拖动统一走
    ///      <see cref="BeginWindowDrag"/>（ReleaseCapture + WM_NCLBUTTONDOWN/HTCAPTION，原版同款，
    ///      Win7 完整可用），双击走 <see cref="ToggleWindowMaximize"/>。
    /// </summary>
    private static readonly bool UseExtendedTitleBar = !OsInfo.IsWindows7;

    /// <summary>自绘窗口框架（只在 Win7 路线上非 null；见 <see cref="AttachSelfDrawnFrame"/>）。</summary>
    private SelfDrawnFrame? _frame;

    private void ConfigureTitleBar()
    {
        if (!UseExtendedTitleBar)
        {
            AttachSelfDrawnFrame();
            ApplyWindowRounding();   // ⚠️ 必须在窗口装饰定下来之后（那一步会把圆角偏好按回 Default）
            return;
        }

        try
        {
            ExtendClientAreaToDecorationsHint = true;
            // 注意：左侧属性名与右侧类型同名，必须全限定类型，否则被实例属性遮蔽（CS0176）
            ExtendClientAreaChromeHints = Avalonia.Platform.ExtendClientAreaChromeHints.PreferSystemChrome;
            ExtendClientAreaTitleBarHeightHint = ShellConfig.TitleBarHeight;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("chrome", "定制主窗标题栏（保持系统默认）", ex, Core.LogLevel.Debug);
        }

        ApplyWindowRounding();   // ⚠️ 必须在扩展客户区之后 —— 那一步会把圆角偏好按回 Default(直角)
        AttachCaptionHitTest();  // 扩展客户区不会自动给出 HTCAPTION，标题栏拖动得自己补
    }

    /// <summary>
    /// 标题栏右侧留给**系统绘制的三大金刚**的宽度（dip）。
    /// 与 ShellPage 里 <c>TitleBarActions</c> 的右边距（<c>Margin="0,0,170,0"</c>）同值 ——
    /// 改一处必须改两处，否则要么点按钮变成拖窗口，要么按钮左边多出一条拖不动的死区。
    /// </summary>
    private const double SystemCaptionZoneWidth = 170;

    /// <summary>
    /// Windows 10/11（扩展客户区路线）的标题栏命中测试。
    ///
    /// <para>
    /// ⚠️（用户报告「Win10 以上拖不动窗口，Win7 可以」）两条路线的拖动能力原来并不一致。
    ///    Win7 的 <see cref="Core.SelfDrawnFrame"/> 会把标题栏报成 <c>HTCAPTION</c>，系统自己去跑移动循环；
    ///    Win10/11 走 Avalonia 的扩展客户区，而 Avalonia 不处理 <c>WM_NCHITTEST</c>
    ///    （实测整条标题栏一律 <c>HTCLIENT=1</c>，只有四周缩放带是 HTLEFT/…），
    ///    于是**没有任何地方产生 HTCAPTION** —— 鼠标压在标题栏上拖，系统根本不会进入移动循环。
    /// </para>
    ///
    /// <para>
    /// 这一层补的正是它：先让 DefWindowProc 算（缩放边照旧），它报 HTCLIENT 时才在
    /// 「标题栏高度内、且不在交互控件 / 系统三大金刚上」报 HTCAPTION。
    /// 报了之后拖动、拖到顶部最大化、贴边吸附、双击最大化由系统提供，与 Win7 那条路线同一套机制。
    /// </para>
    /// </summary>
    private void AttachCaptionHitTest()
    {
        try
        {
            if (PlatformImpl is null)
            {
                // 构造期平台实现还没建：等窗口真正显示出来再补挂（只补这一次）
                Opened += (_, _) =>
                {
                    try { AttachCaptionHitTest(); }
                    catch (Exception ex) { Core.AppLog.Catch("chrome", "挂载标题栏命中测试", ex, Core.LogLevel.Debug); }
                };
                return;
            }

            var implName = PlatformImpl.GetType().FullName ?? "";
            if (implName.IndexOf("Win32", StringComparison.Ordinal) < 0)
            {
                Platform.PortLog.Step("MainWindow: 非 Win32 后端，跳过标题栏命中测试（" + implName + "）");
                return;
            }

            Win32Properties.AddWndProcHookCallback(this, OnCaptionHitTest);
            Platform.PortLog.Step("MainWindow: 已接管标题栏命中测试（HTCAPTION，右侧 " +
                                  SystemCaptionZoneWidth + "dip 系统按钮区除外）");
        }
        catch (Exception ex)
        {
            // 挂不上不影响其它功能：最坏就是标题栏拖不动（和修复前一样）
            Core.AppLog.Catch("chrome", "挂载标题栏命中测试", ex, Core.LogLevel.Debug);
            Platform.PortLog.Step("MainWindow: 标题栏命中测试挂载失败 - " + ex.Message);
        }
    }

    private IntPtr OnCaptionHitTest(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != NativeMethods.WM_NCHITTEST) return IntPtr.Zero;

        if (!NativeMethods.GetWindowRect(hWnd, out var wr)) return IntPtr.Zero;

        // lParam 是屏幕坐标，高低 16 位各一个有符号 short
        var sx = unchecked((short)(long)lParam);
        var sy = unchecked((short)(((long)lParam >> 16) & 0xFFFF));
        var x = sx - wr.Left;
        var y = sy - wr.Top;

        var scale = RenderScaling;
        if (scale <= 0) scale = 1;

        var titlePx = (int)Math.Round(ShellConfig.TitleBarHeight * scale);
        var sysZonePx = (int)Math.Round(SystemCaptionZoneWidth * scale);

        // ── ⓪ 交互控件优先于一切，且必须排在 DefWindowProc 之前 ──
        // ⚠️ 老写法是「先问 DefWindowProc，非 HTCLIENT 一律 handled=true; return sys」。
        //    注释里「实测整条标题栏一律 HTCLIENT」只是开发机（Win11 + 默认主题）的结论：
        //    Win10 1809 / 21H2、经典配色下 DefWindowProc 仍按 WS_CAPTION 老格子报
        //    HTCAPTION / HTMINBUTTON / HTMAXBUTTON / HTCLOSE，于是下面这段控件判定
        //    根本执行不到 —— 搜索框、主题键、返回键点不动，点一下反而去拖窗口。
        //    与 Win7 的 SelfDrawnFrame 同源，两条路线必须一起按「控件优先」处理。
        // 三大金刚区（右侧 sysZonePx）由应用自绘，也要显式声明 HTCLIENT，
        // 不能 handled=false 放回去，否则 DWM 会在那个位置画出原生按钮。
        if (y >= 0 && y < titlePx && x < wr.Width - sysZonePx &&
            IsOverTitleBarControl(x / scale, y / scale))
        {
            return CaptionHitClient(ref handled);
        }

        // ── ① 再听系统的：只照传缩放类 / 中性命中 ──
        var sys = NativeMethodsShell.DefWindowProc(hWnd, NativeMethods.WM_NCHITTEST, IntPtr.Zero, lParam);
        var code = sys.ToInt32();
        if (code != NativeMethodsEx.HTCLIENT && NativeMethodsEx.IsPassthroughHit(code))
        {
            handled = true;
            return sys;
        }

        // 被拦下的陈旧命中：后面凡是「不归我们管」的分支都必须显式返回 HTCLIENT。
        // 若沿用原来的 `return IntPtr.Zero`（handled=false），Avalonia 的默认路径会
        // 再问一次 DefWindowProc，把刚拦下的 HTCAPTION / HTCLOSE 原样带回来。
        var stale = code != NativeMethodsEx.HTCLIENT;

        if (y < 0 || y >= titlePx) return stale ? CaptionHitClient(ref handled) : IntPtr.Zero;
        if (x >= wr.Width - sysZonePx) return stale ? CaptionHitClient(ref handled) : IntPtr.Zero;

        // 顶边留给缩放：扩展客户区之后 DefWindowProc 不再上报顶部缩放带（实测顶端整条报 HTCLIENT），
        // 不补的话顶边既拖不动大小、又变成拖窗口 —— 与原生窗口（顶 10px 报 HTTOP）不一致。
        // 与 Win7 路线一致：缩放带宽度 6dip，且排在交互控件之后（控件优先）。
        var bandPx = (int)Math.Round(6 * scale);
        if (bandPx < 1) bandPx = 1;
        if (y < bandPx)
        {
            handled = true;
            if (x < bandPx) return new IntPtr(NativeMethodsEx.HTTOPLEFT);
            if (x >= wr.Width - bandPx) return new IntPtr(NativeMethodsEx.HTTOPRIGHT);
            return new IntPtr(NativeMethodsEx.HTTOP);
        }

        // ② 标题栏空白处照旧交给系统的拖动循环（吸附 / 双击最大化 / 右键菜单）。
        //    即便 DefWindowProc 在这里报的是 HTCAPTION，也不照传：由我们按 48dip 的
        //    实际标题栏高度重新确认，避免旧 caption 高度把下半截按钮区也算成拖动区。
        handled = true;
        return new IntPtr(NativeMethods.HTCAPTION);
    }

    /// <summary>显式声明「这里是普通客户区」，阻止系统 / DWM 按旧样式画原生标题栏按钮。</summary>
    private static IntPtr CaptionHitClient(ref bool handled)
    {
        handled = true;
        return new IntPtr(NativeMethodsEx.HTCLIENT);
    }

    private bool IsOverTitleBarControl(double xDip, double yDip)
    {
        try
        {
            var pt = new Point(xDip, yDip);
            foreach (var r in TitleBarInteractiveRegions())
            {
                if (r.Width > 0 && r.Height > 0 && r.Contains(pt)) return true;
            }
        }
        catch
        {
            // 控件树正在重建时取不到坐标：按"不在控件上"处理，最坏是这一下拖动了窗口
        }
        return false;
    }

    /// <summary>
    /// Win7 路线：自己接管窗口的非客户区 —— 原生标题栏/边框不再绘制，
    /// 应用内那条 48px 标题栏成为真正的窗口顶边，但**系统缩放与吸附原样保留**。
    ///
    /// ⚠️ 为什么可以放心大胆地挂：这条路**完全没有碰窗口样式**。万一挂载失败（后端异常等），
    ///    窗口就是一个普普通通带原生标题栏的窗口 —— 退回原生样式是「完整可用」的，
    ///    不会出现"既没有原生按钮、又没有自绘按钮"的空窗（这正是原注释担心的那种情况）。
    /// </summary>
    private void AttachSelfDrawnFrame()
    {
        try
        {
            ExtendClientAreaToDecorationsHint = false;

            _frame = SelfDrawnFrame.Attach(this);
            _frame.ResizeBorder = 6;                              // 四周 6dip 的可拖拽缩放带
            _frame.TitleBarHeight = ShellConfig.TitleBarHeight;   // 48dip 以内返回 HTCAPTION
            _frame.InteractiveRegions = TitleBarInteractiveRegions;

            // 缩放时"新暴露的那条带"要填成页面底色 —— Avalonia 的窗口类背景刷是 NULL（实测），
            // 不填就会留上一帧的残影，在无 DWM 合成的机器上看着就像"原生边框又冒出来了"。
            // 颜色每次擦的时候现取，换主题自动生效。
            _frame.EraseColorProvider = SelfDrawnFrame.EraseColorFrom(RootGrid);

            // 拖拽缩放结束（鼠标松开）→ 把拖拽期间攒下的重活一次做完，界面立刻收敛到正确状态。
            // 这就是"拖起来顺滑、松手后图标/网页落点立刻对齐"的来源。
            _frame.SizeMoveFinished += (_, _) =>
            {
                if (_heavyGeometryPending) RunHeavyGeometryWork();
            };

            // 系统不再提供三大金刚了，改由应用内标题栏自己画
            NativeShell.UseSelfDrawnCaption();

            Platform.PortLog.Step("MainWindow: 已接管非客户区（自绘标题栏 48dip，系统缩放/吸附保留）");
        }
        catch (Exception ex)
        {
            _frame = null;
            Core.AppLog.Catch("window", "挂载主窗自绘框架（已退回原生标题栏）", ex, Core.LogLevel.Debug);
            Platform.PortLog.Step("MainWindow: 自绘窗口框架挂载失败，退回原生标题栏 - " + ex.Message);
        }
    }

    /// <summary>
    /// 标题栏里「点了不该拖动窗口」的区域（dip，窗口坐标）。
    /// <see cref="SelfDrawnFrame"/> 用它把按钮从 HTCAPTION 区域里挖出来 ——
    /// 不挖的话，点主题切换键/最小化键会被系统当成拖窗口，点击直接丢失。
    /// </summary>
    private IReadOnlyList<Rect> TitleBarInteractiveRegions()
    {
        var list = new List<Rect>(4);

        foreach (var control in NativeShell.CaptionInteractiveControls)
        {
            try
            {
                if (!control.IsVisible || control.Bounds.Width <= 0 || control.Bounds.Height <= 0) continue;

                var origin = control.TranslatePoint(new Point(0, 0), this);
                if (origin is null) continue;

                list.Add(new Rect(origin.Value.X, origin.Value.Y,
                                  control.Bounds.Width, control.Bounds.Height));
            }
            catch
            {
                // 控件树正在重建时可能取不到坐标：跳过这一个就行，顶多那一下点不动
            }
        }

        return list;
    }

    /// <summary>
    /// 主窗口四角圆角（Win 11 原生观感）。
    ///
    /// 为什么得手动兜：一旦扩展进标题栏，窗口圆角偏好就留在 Default —— 实测 Win 11 上就是**直角**，
    /// 和系统别处的窗口并排看很出戏。显式写 ROUND 即可复原（见 WindowChrome.SetRounded 的实测记录）。
    ///
    /// ⚠️ 最大化时反而要写 DONOTROUND：贴边的窗口不该削角，万一某个版本认了 ROUND，
    ///    屏幕四角就会露出底下的桌面 —— 全屏时钟当初踩的就是这个坑。
    /// </summary>
    private void ApplyWindowRounding()
    {
        try
        {
            var hwnd = TryGetHwnd();
            if (hwnd == IntPtr.Zero) return;
            WindowChrome.SetRounded(hwnd, WindowState != WindowState.Maximized);
        }
        catch { }
    }

    private double GetScale() => RenderScaling > 0 ? RenderScaling : 1.0;

    private IntPtr TryGetHwnd() => Backdrop.TryGetHwnd(this);

    /// <summary>
    /// 启动自检：把「这台机器上程序到底长什么样」一次性写进 <c>startup.log</c>。
    ///
    /// 为什么要有这个：装机环境千差万别（尤其 Win7），远端排障来回问十句不如一份日志。
    /// 一次记录就能回答"主窗口到底显示没有 / 托盘挂上没有 / 侧边栏在哪 / 显示器怎么摆的"，
    /// 这几项恰好是"点了没反应、界面不显示、托盘没图标"这类症状的分水岭。
    /// </summary>
    private void WriteStartupTrace(string stage)
    {
        try
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"===== 启动自检（{stage}） {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} =====");
            sb.AppendLine("系统: " + Platform.OsInfo.Describe()
                          + $" | DWM合成={(Platform.OsInfo.IsDwmCompositionEnabled ? "开" : "关")}"
                          + $" | 窗口缩放={(RenderScaling * 100):0}%");

            var screens = Screens.All;
            sb.AppendLine($"显示器: {screens.Count} 台");
            foreach (var s in screens)
                sb.AppendLine($"   · 边界=({s.Bounds.X},{s.Bounds.Y})-({s.Bounds.Right},{s.Bounds.Bottom})"
                              + $" 工作区=({s.WorkingArea.X},{s.WorkingArea.Y})-({s.WorkingArea.Right},{s.WorkingArea.Bottom})"
                              + $" 缩放={s.Scaling * 100:0}% 主屏={s.IsPrimary}");

            var hwnd = TryGetHwnd();
            var onScreen = "?";
            var rect = "(拿不到矩形)";
            if (hwnd != IntPtr.Zero && NativeMethods.GetWindowRect(hwnd, out var r))
            {
                rect = $"({r.Left},{r.Top})-({r.Right},{r.Bottom})";
                var box = new PixelRect(r.Left, r.Top, r.Width, r.Height);
                foreach (var s in screens)
                {
                    var inter = s.WorkingArea.Intersect(box);
                    if (inter.Width > 40 && inter.Height > 40) { onScreen = "是"; break; }
                    onScreen = "否（界面会看不见）";
                }
            }
            sb.AppendLine($"主窗口: 可见={IsVisible} 状态={WindowState} 矩形={rect} 在屏幕内={onScreen} hwnd={hwnd}");

            sb.AppendLine($"托盘图标: 主界面={_tray?.IsReady} 常用工具={_trayTools?.IsReady}"
                          + "（false = 没挂上，此时点 × 直接退出、不会把用户困在后台）");

            var sbr = Views.ToolSidebarWindow.CurrentRect;
            sb.AppendLine($"工具侧边栏: 矩形={(sbr is null ? "(没显示)" : $"({sbr.Value.X},{sbr.Value.Y})-({sbr.Value.Right},{sbr.Value.Bottom})")}"
                          + $" 设置=开:{_settings.Current.SidebarEnabled} 边:{_settings.Current.SidebarEdge} 模式:{_settings.Current.SidebarMode}");

            sb.AppendLine($"设置: 材质={_settings.Current.Backdrop} 主题={_settings.Current.Theme}"
                          + $" 关窗收托盘={_settings.Current.CloseToTray} 开机最小化启动={_startMinimized}");
            sb.AppendLine();

            var path = Path.Combine(Services.SettingsStore.Dir, "startup.log");
            Directory.CreateDirectory(Services.SettingsStore.Dir);
            File.AppendAllText(path, sb.ToString());
        }
        catch { }
    }

    /// <summary>是否是当前可见的窗口（托盘"显示/收起"切换用）。</summary>
    private bool IsWindowVisible()
    {
        try { return NativeMethods.IsWindowVisible(TryGetHwnd()); }
        catch { return IsVisible; }
    }

    /// <summary>
    /// 窗口此刻是不是最小化状态（托盘隐藏走的另一条路，见 <see cref="HideToTray"/>）。
    /// ⚠️ 移植说明：原版判 <c>AppWindow.Presenter is OverlappedPresenter { State: Minimized }</c>；
    ///    Avalonia 没有 presenter 那套，等价判据是 <see cref="Window.WindowState"/>。
    /// </summary>
    private bool IsMinimized() => WindowState == WindowState.Minimized;

    /// <summary>
    /// 把右侧标题栏占位（系统按钮宽度）报给网页。
    /// ⚠️ 移植说明：原版从 <c>AppWindow.TitleBar.RightInset/LeftInset/Height</c> 取真实值；
    ///    Avalonia 没有这套 API，这里按 <c>SystemOverlay</c> 的常见值给个近似（并与缩放对齐）。
    ///    因为网页只出现在 WebSheet 浮层里，这个值仅用于网页顶栏留白，近似即可。
    /// </summary>
    private void SendCaptionInsets()
    {
        try
        {
            var scale = GetScale();
            // 系统画三大金刚时右侧占位 ≈138；自绘模式下是「主题切换键 + 三个 46dip 方块」≈188
            var right = UseExtendedTitleBar ? 138d : 188d;
            _bridge.Send("shell.captionInset", new
            {
                value = right,
                height = ShellConfig.TitleBarHeight,
                left = 0d,
                scale
            });
        }
        catch { }
    }

    private void RequestTitlebarRegions()
        => _ = ExecuteScriptAsync("window.cshShell && window.cshShell.post('titlebarUpdate');");

    // ============================================================
    // 拖动 / 最大化
    // ============================================================

    /// <summary>
    /// 网页判定「这里是空白拖动区」后调用：
    /// ReleaseCapture() 释放鼠标捕获，再 SendMessage(WM_NCLBUTTONDOWN, HTCAPTION) 把事件重定向到非客户区，
    /// 交给系统的窗口拖动机制（含贴边、双击最大化）。
    ///
    /// ⚠️ 与 PORTING.md 说的 <c>Window.BeginMoveDrag(PointerPressedEventArgs)</c> 的区别：
    ///    那条 API 需要一个指针事件参数，而本方法是从**网页桥接消息**里调用的（没有事件参数）；
    ///    原版这里本来就是 Win32 做法，且在 Win7 上完整可用，所以照搬原版实现（语义一字不差）。
    /// </summary>
    public void BeginWindowDrag()
    {
        try
        {
            var hwnd = TryGetHwnd();
            if (hwnd == IntPtr.Zero) return;
            NativeMethods.ReleaseCapture();
            NativeMethods.SendMessage(hwnd, NativeMethods.WM_NCLBUTTONDOWN, new IntPtr(NativeMethods.HTCAPTION), IntPtr.Zero);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("window", "拖动主窗口", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>双击空白区：在 Maximize / Restore 间切换。</summary>
    public void ToggleWindowMaximize() => HandleWindowCommand("toggleMaximize");

    /// <summary>
    /// 网页算好的「可拖动矩形」。
    /// 默认不注册成原生 caption 区域（按规格书走网页→原生消息），
    /// 但保留开关 settings.NativeCaptionRegions 以便对比手感。
    /// </summary>
    public void ApplyTitleBarRegions(JsonObject payload)
    {
        _webCaptionRects.Clear();

        if (_settings.Current.NativeCaptionRegions)
        {
            var scale = GetScale();
            if (payload["caption"] is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    if (item is not JsonObject o) continue;
                    var x = Num(o, "x");
                    var y = Num(o, "y");
                    var w = Num(o, "w");
                    var h = Num(o, "h");
                    if (w < 8 || h < 8) continue;
                    _webCaptionRects.Add(new Rect(x * scale, y * scale, w * scale, h * scale));
                }
            }
        }

        ApplyCaptionRegions();
    }

    private static double Num(JsonObject o, string key)
    {
        try { return o[key]?.GetValue<double>() ?? 0; }
        catch { return 0; }
    }

    /// <summary>网页上报主题：原生跟着走（系统按钮颜色对齐）。</summary>
    public void OnWebThemeReported(string theme)
    {
        if (string.IsNullOrWhiteSpace(theme)) return;
        var normalized = theme.Trim().ToLowerInvariant();
        if (normalized is not ("light" or "dark")) return;

        _themeFromWeb = true;
        var variant = normalized == "dark" ? ThemeVariant.Dark : ThemeVariant.Light;
        if (RequestedThemeVariant != variant)
        {
            // 网页驱动的主题：直接设本窗口（Window 是 TopLevel，有 RequestedThemeVariant）
            RequestedThemeVariant = variant;
            if (_settings.Current.Backdrop == "solid")
                RootGrid.Background = new SolidColorBrush(FallbackSolidColor());
            else
                ApplyBackdrop(_settings.Current.Backdrop);
            ApplyDarkTitleBar();
        }
    }

    /// <summary>
    /// 记住窗口大小 / 位置 / 是否最大化（自上游 1.2.0 移植）。
    /// ⚠️ 最大化时不写尺寸与位置 —— 那会把"最大化时的窗口框"存成下一次的普通尺寸。
    /// </summary>
    private void SaveWindowState()
    {
        try
        {
            _settings.Current.WindowMaximized = WindowState == WindowState.Maximized;
            if (WindowState == WindowState.Maximized) return;

            _settings.Current.WindowWidth = (int)Width;
            _settings.Current.WindowHeight = (int)Height;

            // 位置（屏幕坐标，dip）。
            var pos = Position;
            _settings.Current.WindowLeft = pos.X;
            _settings.Current.WindowTop = pos.Y;

            _settings.Save();
        }
        catch { }
    }

    /// <summary>窗口随时在动，别每拖一帧都落一次盘（1.2 秒防抖，与上游一致）。</summary>
    private Avalonia.Threading.DispatcherTimer? _boundsSaveTimer;

    private void ScheduleBoundsSave()
    {
        try
        {
            if (_boundsSaveTimer is null)
            {
                _boundsSaveTimer = new Avalonia.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(1200),
                };
                _boundsSaveTimer.Tick += (_, _) =>
                {
                    _boundsSaveTimer?.Stop();
                    SaveWindowState();
                };
            }

            _boundsSaveTimer.Stop();
            _boundsSaveTimer.Start();
        }
        catch { /* 记不住窗口位置不影响使用 */ }
    }

    /// <summary>
    /// 恢复上次的窗口位置/大小/最大化，并按**当前屏幕**夹一趟（自上游 1.2.0 移植）。
    /// ⛔ 不夹的话，换回一台更小的机器时窗口会落到屏幕外 —— 用户看到的就是"程序在跑，主界面不显示"。
    /// </summary>
    /// <summary>启动要最大化：Show 之后还要补一次状态。</summary>
    private bool _startMaximized;

    private void LoadWindowBounds()
    {
        try
        {
            // 2026-11-28（用户：先大后小）＋「记住上次窗口大小（默认开）」：
            //   记住 → 还原上次的尺寸/位置/最大化状态，但**第一帧就摆好**，不让框架事后覆盖造成跳动；
            //   不记住 → 直接按工作区大小最大化。
            var primary = Screens.Primary;
            var work = primary?.WorkingArea ?? new PixelRect(0, 0, 1920, 1080);
            var scale = primary?.Scaling ?? 1.0;
            if (scale <= 0) scale = 1.0;

            var w = (int)(work.Width / scale);
            var h = (int)(work.Height / scale);

            if (!_settings.Current.RememberWindowBounds)
            {
                if (w > 0 && h > 0)
                {
                    if (MinWidth > w) MinWidth = w;
                    if (MinHeight > h) MinHeight = h;
                    Width = w;
                    Height = h;
                }

                _startMaximized = true;
                WindowState = WindowState.Maximized;
                Core.AppLog.Info("window", "启动窗口｜记住大小=关｜状态=最大化｜工作区=" + w + "x" + h);
                return;
            }

            // 记住：先用老逻辑摆位置/尺寸（此时尚未 Show，不会闪），再按上次状态定最大化
            LoadWindowBoundsLegacy();

            if (_settings.Current.WindowMaximized && w > 0 && h > 0)
            {
                // 第一帧就按工作区大小，避免"先窗口态再最大化"的视觉跳变
                if (MinWidth > w) MinWidth = w;
                if (MinHeight > h) MinHeight = h;
                Width = w;
                Height = h;
                _startMaximized = true;
            }

            Core.AppLog.Info("window", "启动窗口｜记住大小=开｜尺寸=" + (int)Width + "x" + (int)Height
                + "｜上次最大化=" + _settings.Current.WindowMaximized);
            return;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("window", "恢复窗口位置", ex);
        }
    }

    /// <summary>老实现：按上次尺寸/位置还原（现在启动不走这条，留着给"记住窗口大小"的开关用）。</summary>
    private void LoadWindowBoundsLegacy()
    {
        try
        {
            var s = _settings.Current;
            var primary = Screens.Primary;
            var work = primary?.WorkingArea ?? new PixelRect(0, 0, 1920, 1080);
            var scale = primary?.Scaling ?? 1.0;
            if (scale <= 0) scale = 1.0;

            var workX = (int)(work.X / scale);
            var workY = (int)(work.Y / scale);
            var workW = (int)(work.Width / scale);
            var workH = (int)(work.Height / scale);

            if (s.WindowLeft != int.MinValue && s.WindowTop != int.MinValue)
            {
                // 位置也得在屏幕里有交集才算数，否则不恢复位置（让系统自己居中）
                var visible =
                    s.WindowLeft + (int)Width > workX + 60 &&
                    s.WindowLeft < workX + workW - 60 &&
                    s.WindowTop + (int)Height > workY + 60 &&
                    s.WindowTop < workY + workH - 60;

                if (visible)
                    Position = new PixelPoint(s.WindowLeft, s.WindowTop);
                else
                {
                    Core.AppLog.Info("window", "恢复窗口位置｜结果=跳过｜原因=上次位置不在当前显示器工作区内｜处置=居中显示");
                    s.WindowLeft = int.MinValue;
                    s.WindowTop = int.MinValue;
                }
            }

            if (s.WindowMaximized) WindowState = WindowState.Maximized;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("window", "恢复窗口位置", ex);
        }
    }

    private void OnWindowClosed(object? sender, EventArgs args)
    {
        Core.AppLog.Info("exit", $"主窗口已关闭｜exitRequested={_exitRequested}");
        DownloadManager.Current.Finished -= OnDownloadFinished;
        try { _settings.Save(); } catch { }
        try { _sheetHost?.Dispose(); } catch { }
        _sheetHost = null;
        try { _tray?.Dispose(); } catch { }
        _tray = null;
        try { _trayTools?.Dispose(); } catch { }
        _trayTools = null;

        // 全局快捷键必须显式注销：窗口关了但热键还挂着，那些组合键会被系统一直算作已占用
        try { _hotkeys?.Dispose(); } catch { }
        _hotkeys = null;

        NativeMethods.DestroyIcon(_hIconBig);
        NativeMethods.DestroyIcon(_hIconSmall);
        _hIconBig = IntPtr.Zero;
        _hIconSmall = IntPtr.Zero;

        // 走到这儿说明主窗口是**真的关掉了**（"收进托盘"那条路在 Closing 里被 cancel，压根到不了 Closed）
        // → 应用就该退出了。
        // ⛔ Avalonia 也是"主窗关了不等于进程退"：侧边栏 / 工具浮窗还活着，消息循环就被撑住，
        //    进程会一直挂在任务管理器里。实测：把「关闭时收进托盘」关掉后点 ×
        //    （= 任务栏右键「关闭窗口」）必现残留。所以这里自己把剩下的窗口收掉并请应用退出。
        //    已经由 ExitApp 发起时（_exitRequested 已是 true）不重复走 —— 那条路自己会收尾。
        if (!_exitRequested)
        {
            _exitRequested = true;
            App.IsExiting = true;
            FinishExit();
        }
    }

    // ============================================================
    // caption 区域（原生侧，可选）
    // ============================================================

    /// <summary>
    /// ⚠️ 移植说明：原版用 WinUI 的 <c>InputNonClientPointerSource.SetRegionRects(Caption, …)</c> 把网页上报的
    ///    拖动区注册成原生 caption；**Avalonia 没有等价 API**。这里保留字段与解析逻辑（配置开关仍能记录用户意图），
    ///    但注册动作退化为 no-op —— 拖动完全走「网页判断 + 桥接消息」的规格书路径（原版默认路径）。
    /// </summary>
    private void ApplyCaptionRegions()
    {
        // no-op（见方法注释）。保留 _webCaptionRects 供排障时查看。
    }

    // ============================================================
    // 外观：背景（亚克力 / Mica / 纯色）与主题
    // ============================================================

    /// <summary>切换背景材质（网页 / 设置页调）。</summary>
    public void SetBackdrop(string kind)
    {
        ApplyBackdrop(kind);
        _settings.Save();
    }

    /// <summary>
    /// 窗口背景：一律交给 <see cref="Backdrop.Apply"/>（Win11 云母 / Mica Alt → Win10 合成亚克力
    /// → Win8 Aero 毛玻璃 → 纯色；Win7 固定壁纸模糊，系统材质画不出来时也退纯色）。
    /// ⚠️ 不要在这里自己写 SystemBackdrop 等价逻辑，也别绕过 Backdrop 直接调 DWM。
    /// </summary>
    private void ApplyBackdrop(string kind)
    {
        // ── 自定义背景图（2026-11-27）────────────────────────────────────
        // 先把系统材质关干净（否则亚克力/云母会在图上再糊一层，图就发灰），再把图铺到底层。
        if (string.Equals(kind, "image", StringComparison.OrdinalIgnoreCase))
        {
            BackdropTheme.Apply(this, RootGrid, "solid", primaryWindow: true);
            var ok = Platform.BackdropImage.ApplyTo(RootGrid, this);
            if (!ok)
            {
                // 图没了/读不到：别把窗口留成一片白，退回亚克力并把设置修正回来
                AppLog.Warn("appearance", "背景图不可用，退回亚克力（检查设置里的图片路径）");
                _settings.Current.Backdrop = "acrylic";
                ApplyBackdrop("acrylic");
                return;
            }
            _settings.Current.Backdrop = "image";        // 别写 applied（那是 solid）
            Shell?.SetNavVeil(true);                     // 左侧导航压一层蒙版：照片不抢字
            _bridge.Send("shell.backdropChanged", new { value = "image" });
            return;
        }

        Shell?.SetNavVeil(false);                        // 非图片模式：撤掉导航蒙版，别把材质压灰

        // ⚠️ 走 BackdropTheme 而不是 Backdrop：Win10 的亚克力着色必须跟深浅色走
        //    （Backdrop 里写死 60% 白，深色下会糊成奶白雾），顺带补深色标题栏。
        //    primaryWindow: true —— 只有主窗口能接受「整窗全透明 + 清空根面板底色」，
        //    浮窗那样做在 Win10 上会整个消失（见 Backdrop.ApplyWin10Acrylic）。
        var applied = BackdropTheme.Apply(this, RootGrid, kind, primaryWindow: true);
        _settings.Current.Backdrop = applied;
        _bridge.Send("shell.backdropChanged", new { value = applied });
    }

    /// <summary>
    /// Win10 1809+ 的 <c>DWMWA_USE_IMMERSIVE_DARK_MODE</c>：深色主题下把窗口外圈
    /// 那条系统边框 / 系统绘制的部分切成深色。Win11 上也有效，Win7/8 上是空操作。
    /// </summary>
    private void ApplyDarkTitleBar()
    {
        try
        {
            var hwnd = TryGetHwnd();
            if (hwnd != IntPtr.Zero)
                WindowChrome.SetDarkMode(hwnd, RootGrid.ActualThemeVariant == ThemeVariant.Dark);
        }
        catch { }
    }

    private Color FallbackSolidColor()
        => RootGrid.ActualThemeVariant == ThemeVariant.Dark
            ? Color.FromArgb(255, 32, 32, 32)
            : Color.FromArgb(255, 243, 243, 243);

    /// <summary>切换主题（网页 / 设置页调）。</summary>
    public void SetTheme(string theme)
    {
        ApplyTheme(theme, notifyWeb: true);
        _settings.Save();
    }

    private void ApplyTheme(string theme, bool notifyWeb = false)
    {
        theme = string.IsNullOrWhiteSpace(theme) ? "system" : theme.Trim().ToLowerInvariant();
        _settings.Current.Theme = theme;

        // ⚠️ 实测核验：RequestedThemeVariant 不在 StyledElement 上，只在 Application / TopLevel / ThemeVariantScope。
        //    本窗口自己是 TopLevel（Window），直接设它即可；再 Notify 一次让登记过的外部组件（侧栏/浮窗/截图窗）一起换。
        //    ⚠️ 本窗口的根必须登记成 **main 作用域**：以前所有根共用一个"当前设置"，
        //    开了「外部组件单独外观」后 Notify 会把外部组件的外观也算给主窗口 —— 浅色主界面上
        //    全是深色那套的白字，整个设置页白底白字看不清（用户截图证实）。
        RequestedThemeVariant = ThemeCompat.Map(theme);
        ThemeCompat.Apply(RootGrid);   // 登记本窗口根（幂等），后续 Notify 才会把它算进去
        ThemeCompat.Notify();

        if (_settings.Current.Backdrop == "solid")
            RootGrid.Background = new SolidColorBrush(FallbackSolidColor());
        else
            ApplyBackdrop(_settings.Current.Backdrop);   // 主题变了 → tint 颜色跟着重算

        ApplyDarkTitleBar();

        Services.ThemeBrush.Probe(RootGrid, "MainWindow.ApplyTheme(" + theme + ")");
        _bridge.Send("shell.themeChanged", new { value = theme, actual = RootGrid.ActualThemeVariant.ToString() });

        if (notifyWeb)
            _bridge.Send("shell.applyWebTheme", new { value = theme });
    }

    public void SetWebTransparent(bool transparent)
    {
        _settings.Current.WebTransparent = transparent;
        _bridge.Send("shell.webTransparent", new { value = transparent });
        _settings.Save();
    }

    public void SetTitleBarColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return;
        try { _settings.Current.TitleBarTint = hex.Trim(); } catch { }
    }

    public void SetWebZoom(double zoom)
    {
        _settings.Current.WebZoom = Math.Clamp(zoom, 0.5, 3.0);
        RepositionSheetHost();
        _ = ExecuteScriptAsync(
            $"document.documentElement.style.zoom = '{_settings.Current.WebZoom.ToString(CultureInfo.InvariantCulture)}';");
        _settings.Save();
    }

    // ============================================================
    // 启动 / WebView2 初始化
    // ============================================================

    private Task BootAsync()
    {
        // 原生界面完全不依赖 WebView2 —— 所以缺了也照常进主界面。
        // 只有应用内网页浮层（WebSheet）需要它，那边会给「去安装 / 用浏览器打开」的兜底。
        _runtime.Probe();

        // 记一笔"这台电脑运行过的版本"（更新页的「历史版本」读的就是这份记录）
        Services.VersionHistory.Record();

        // 原生界面优先：启动时不加载任何网页。
        return Task.CompletedTask;
    }

    // ============================================================
    // 桥接动作
    // ============================================================

    public void HandleWindowCommand(string action)
    {
        switch (action)
        {
            case "minimize":
                WindowState = WindowState.Minimized;
                break;
            case "maximize":
                WindowState = WindowState.Maximized;
                break;
            case "restore":
                WindowState = WindowState.Normal;
                break;
            case "toggleMaximize":
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                break;
            case "close":
                Close();
                break;
        }
        _bridge.Send("shell.state", BuildStatePayload());
    }

    /// <summary>
    /// 主窗口置顶开关（Web 壳的 <c>shell.setAlwaysOnTop</c> 还在调）。
    ///
    /// <para>
    /// ⚠️ 2026-12-05：主窗口**不再允许置顶**，这里只保留接口与存档字段（旧存档 / 旧 Web 壳不会因为找不到方法而报错），
    /// 实际的 <c>Topmost</c> 恒为 <c>false</c>。要置顶的是常用工具浮窗（<c>PaletteOnTop</c>）与侧边栏
    /// （<c>SidebarTopMostMode</c>），不是主界面。
    /// </para>
    /// </summary>
    public void SetAlwaysOnTop(bool value)
    {
        if (value)
            Core.AppLog.Info("window", "主窗口置顶请求被忽略｜原因=主界面固定不置顶（置顶的是常用工具浮窗与侧边栏）");

        _settings.Current.AlwaysOnTop = false;
        Topmost = false;
        _settings.Save();
        _bridge.Send("shell.state", BuildStatePayload());
    }

    public void SetTelemetryEnabled(bool value)
    {
        _settings.Current.TelemetryEnabled = value;
        _settings.Current.TelemetryAsked = true;
        _settings.Save();
    }

    public void SetAutoStart(bool value)
    {
        _settings.Current.AutoStart = value;
        ApplyAutoStart();
        _settings.Save();
        _bridge.Send("shell.state", BuildStatePayload());
    }

    /// <summary>开机最小化启动（依赖开机自启：不打开自启时不会被用到）。</summary>
    public void SetMinimizeOnStart(bool value)
    {
        _settings.Current.MinimizeOnStart = value;
        ApplyAutoStart();
        _settings.Save();
        _bridge.Send("shell.state", BuildStatePayload());
    }

    /// <summary>点关闭时收进托盘（true）/ 直接退出（false）。</summary>
    public void SetCloseToTray(bool value)
    {
        _settings.Current.CloseToTray = value;
        _settings.Save();
    }

    /// <summary>工具浮窗是否始终置顶。</summary>
    public void SetPaletteOnTop(bool value)
    {
        _settings.Current.PaletteOnTop = value;
        _settings.Save();
        Views.ToolPaletteWindow.ApplyOnTopSetting();
    }

    // ============================================================
    // 托盘图标：主窗口藏起来、工具浮窗、退出都从这儿走
    // ============================================================

    /// <summary>
    /// 全局快捷键（自上游 dv1.2.3-insider1.2 移植）。
    /// 主窗口句柄建好后挂一次，之后设置改了调 <see cref="ApplyHotkeys"/> 重新注册。
    /// </summary>
    private void InitHotkeys()
    {
        try
        {
            _hotkeys = new Services.HotkeyService(this, OnHotkey);
            ApplyHotkeys();
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("hotkey", ex, "初始化全局快捷键");
        }
    }

    /// <summary>
    /// 设置迁移导入之后把「立刻看得出差别」的那几项重新应用一次
    /// （自上游 dv1.2.3-insider1.1 移植）。
    ///
    /// <para>
    /// 只重放**不需要重启**的项：主题、材质、置顶、托盘开关、侧边栏模块、全局快捷键。
    /// ⛔ 不要在这里重建主窗口 —— 迁移包里可能有窗口尺寸，重建会让整扇界面闪一下。
    /// </para>
    /// </summary>
    public void ReloadSettingsAfterMigration()
    {
        try
        {
            // _settings 是 readonly 字段，但它指向的就是 App.Settings 这个单例 ——
            // 迁移写的是同一实例的 Current，所以不需要（也不能）重新赋值。
            ApplyTheme(_settings.Current.Theme);
            ApplyBackdrop(_settings.Current.Backdrop);
            Topmost = _settings.Current.AlwaysOnTop;

            ApplyHotkeys();
            Views.ToolSidebarWindow.ApplyModules();

            Core.AppLog.Step("migration", "设置迁移后已重新应用主题 / 材质 / 置顶 / 快捷键 / 侧边栏");
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("migration", ex, "迁移后重新应用设置");
        }
    }

    /// <summary>按当前设置重新注册全部组合键（设置页改完调它）。</summary>
    public void ApplyHotkeys()
    {
        try
        {
            _hotkeys?.Apply(_settings.Current);
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("hotkey", ex, "重新注册全局快捷键");
        }
    }

    /// <summary>没注册上的组合键说明（设置页用来逐项提示「被哪个程序占用了」）。</summary>
    public IReadOnlyList<string> HotkeyConflicts => _hotkeys?.Conflicts ?? Array.Empty<string>();

    /// <summary>录制新组合键之前先把全部组合键撤下，录完再 <see cref="ApplyHotkeys"/>。</summary>
    public void SuspendHotkeys() => _hotkeys?.Suspend();

    /// <summary>快捷键按下去之后要干什么。全部走「开窗口 / 切页面」，不弹模态框。</summary>
    private void OnHotkey(Services.HotkeyAction action)
    {
        try
        {
            switch (action)
            {
                case Services.HotkeyAction.ShowMain:
                    ShowFromTray();
                    break;

                case Services.HotkeyAction.Announce:
                    ShowFromTray();
                    Shell.NavigateTo("announce");
                    break;

                case Services.HotkeyAction.Timer:
                    ShowFromTray();
                    Shell.NavigateTo("tools");
                    break;

                case Services.HotkeyAction.PptTouch:
                    ShowFromTray();
                    Shell.NavigateTo("ppttouch");
                    break;

                case Services.HotkeyAction.FileSearch:
                    Views.FileSearchWindow.ShowWindow();
                    break;
            }

            Core.AppLog.Info("hotkey", $"快捷键触发｜动作={Services.HotkeyService.ActionName(action)}");
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("hotkey", ex, $"处理快捷键动作｜动作={action}");
        }
    }

    private void InitTray()
    {
        try
        {
            var swTray = System.Diagnostics.Stopwatch.StartNew();
            // 托盘图标一：主界面（左键 = 主窗口显示/收起）
            _tray = new Win32TrayIcon(IconPath());
            _tray.LeftClick += ToggleMainWindow;
            _tray.CommandInvoked += OnTrayCommand;
            _tray.BalloonClicked += OnBalloonClicked;
            _tray.MenuItems.Add(new TrayMenuItem { Text = "打开主界面", Command = "show", IsDefault = true, Glyph = "\uE80F" });
            _tray.MenuItems.Add(new TrayMenuItem { Text = "常用工具", Command = "palette", Glyph = "\uE71D" });

            // 自上游 dv1.2.3-insider1.3 移植：把侧边栏里最常用的几件直接搬到托盘 ——
            // 讲台上不必先开主界面再点。
            _tray.MenuItems.Add(new TrayMenuItem { Text = "Markdown 写作", Command = "tool-markdown", Glyph = "\uE70F" });
            _tray.MenuItems.Add(new TrayMenuItem { Text = "文件快搜", Command = "file-search", Glyph = "\uE721" });
            _tray.MenuItems.Add(new TrayMenuItem { Text = "截屏贴图", Command = "screenshot", Glyph = "\uE722" });
            _tray.MenuItems.Add(new TrayMenuItem { Text = "自由视角", Command = "free-view", Glyph = "\uE890" });
            _tray.MenuItems.Add(new TrayMenuItem { Text = "放大镜", Command = "mag", Glyph = "\uE8A3" });
            _tray.MenuItems.Add(new TrayMenuItem { Text = "二维码分享", Command = "tool-qrcode", Glyph = "\uE72D" });
            _tray.MenuItems.Add(new TrayMenuItem { Text = "打开悬浮窗", Command = "sidebar", Glyph = "\uE8A0" });
            _tray.MenuItems.Add(new TrayMenuItem { Separator = true });
            _tray.MenuItems.Add(new TrayMenuItem { Text = "检查更新", Command = "update", Glyph = "\uE72C" });
            _tray.MenuItems.Add(new TrayMenuItem { Text = "重启应用", Command = "restart", Glyph = "\uE777" });
            _tray.MenuItems.Add(new TrayMenuItem { Separator = true });
            _tray.MenuItems.Add(new TrayMenuItem { Text = "退出", Command = "exit", Glyph = "\uE7E8" });

            if (!_tray.Setup(ShellConfig.WindowTitle))
                Core.AppLog.Warn("tray", "托盘挂载｜结果=失败｜影响=关闭主窗将直接退出（不再收进托盘）");

            // 托盘图标二：常用工具（左键 = 直接开工具窗口，不用先进主界面）—— 学校电脑是触屏，少点几下
            _trayTools = new Win32TrayIcon(ToolIconPath());
            _trayTools.LeftClick += () => Views.ToolPaletteWindow.TogglePalette();
            _trayTools.CommandInvoked += OnTrayCommand;
            _trayTools.MenuItems.Add(new TrayMenuItem { Text = "打开常用工具", Command = "palette", IsDefault = true, Glyph = "\uE71D" });
            _trayTools.MenuItems.Add(new TrayMenuItem { Text = "打开主界面", Command = "show", Glyph = "\uE80F" });
            _trayTools.MenuItems.Add(new TrayMenuItem { Text = "打开悬浮窗", Command = "sidebar", Glyph = "\uE8A0" });
            _trayTools.MenuItems.Add(new TrayMenuItem { Separator = true });
            _trayTools.MenuItems.Add(new TrayMenuItem { Text = "退出", Command = "exit", Glyph = "\uE7E8" });

            if (!_trayTools.Setup("常用工具"))
                Core.AppLog.Warn("tray", "托盘挂载｜结果=失败｜项=常用工具图标｜影响=只能从主界面打开常用工具");

            // 屏幕右边那条工具侧边栏（全屏放 PPT 时也够得着工具）
            // ⛔ 初次配置期间先不摆：向导是那时唯一的窗口，侧边栏压上来会抢镜；
            //    向导收尾时 WelcomeWindow.ApplySettings 会按用户刚选的值把它摆出来。
            ProbeStep("两个托盘图标 Setup 完成", swTray.ElapsedMilliseconds);

            //
            // ⛔⛔ 2026-12-10：**这里试过把侧边栏推迟到首帧之后再建，已回退。**
            //    动机是对的：它确实占掉构造函数 1.5~1.7 秒（建的是第二个完整顶层窗口）。
            //    但实测三次，推迟后「主窗口首帧」只提前了约 1 秒，而**侧边栏自己晚出现 5.5 秒**——
            //    因为首帧之后 UI 线程立刻被更新检查 / 条款拉取 / 内容同步 / 希沃探测占满，
            //    250ms 的定时器回调排不进去（试过 Background 优先级，更糟，6.3 秒）。
            //    净效果是"主界面早一秒，侧边栏晚五秒"，整体体验更差，所以退回原位：
            //    侧边栏跟主窗口一起在首帧前就绪，用户打开就是完整的。
            //    ⚠️ 真要再优化这一段，必须先解决"首帧后 UI 线程被启动任务占满"这个前提，
            //       而不是单独把侧边栏往后挪。
            if (!App.ShellDeferredForOobe)
            {
                var swSidebar = System.Diagnostics.Stopwatch.StartNew();
                Views.ToolSidebarWindow.ApplySetting();
                ProbeStep("侧边栏 ApplySetting", swSidebar.ElapsedMilliseconds);
            }

            // 记着"上一次在用的窗口"（点了侧边栏之后前台就变成我们自己了，"关前台应用"得知道原本是谁）
            Services.TeachingActions.StartFocusWatcher();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("tray", "初始化托盘", ex);
        }
    }

    /// <summary>通知被点开：按"这条通知是关于什么的"分流（更新 / 下载完成 / 下载失败）。</summary>
    private void OnBalloonClicked()
    {
        var action = _balloonAction;
        _balloonAction = null;

        if (action is not null)
        {
            try { action(); } catch { }
            return;
        }

        // 没登记动作的（老路子）：把界面调出来 + 同时查一次更新
        ShowFromTray();
        _ = CheckUpdateManualAsync();
    }

    private void OnTrayCommand(string command)
    {
        switch (command)
        {
            case "show":
                ShowFromTray();
                break;
            case "palette":
                Views.ToolPaletteWindow.ShowTool();
                break;
            case "file-search":
                Views.FileSearchWindow.ShowWindow();
                break;

            // 自上游 dv1.2.3-insider1.3 移植：讲台上最常用的几件直接放托盘，不必先开主界面
            case "tool-markdown":
                Views.MarkdownStudioWindow.Show();
                break;
            case "tool-qrcode":
                Views.QrShareWindow.Show();
                break;
            case "free-view":
                Views.FreeViewWindow.Show();
                break;
            case "screenshot":
                Views.SnipOverlayWindow.Begin(240);
                break;
            case "mag":
                // 动作型模块统一走 TeachingActions；失败时把原因摆到托盘气泡里
                {
                    var why = Services.TeachingActions.Run("mag");
                    if (why is { Length: > 0 }) _tray?.ShowBalloon("放大镜", why);
                }
                break;

            case "sidebar":
                Views.ToolSidebarWindow.ShowSidebar();
                break;
            case "update":
                ShowFromTray();
                _ = CheckUpdateManualAsync();
                break;
            case "restart":
                RestartApp();
                break;
            case "exit":
                ExitApp();
                break;
        }
    }

    /// <summary>左键点托盘图标：主窗口显示/收起来回切。</summary>
    public void ToggleMainWindow()
    {
        try
        {
            if (IsWindowVisible()) HideToTray();
            else ShowFromTray();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("tray", "托盘菜单切换窗口", ex);
        }
    }

    /// <summary>
    /// 窗口可见性看门狗：主窗口"本该看得见、系统侧却是隐藏状态"时，把它拉回来。
    ///
    /// 为什么需要（实机日志证实）：
    ///   出问题的那个实例，枚举它的顶层窗口是这样的 ——
    ///       · 可见 40x220   标题=「工具侧边栏」
    ///       · 隐藏 2480x1135 标题=「ClassSoftwareHub」   ← 主窗口是"隐藏"的
    ///   也就是说，用户看到的「主界面不显示、只有侧边栏可用」，
    ///   本质就是**主窗口停在隐藏状态**，而侧边栏是另一个顶层窗口、照样露着。
    ///
    /// ⚠️ 判据必须问 Win32（<see cref="Platform.WindowProbe.IsShown"/>），
    ///    不能看 Avalonia 的 <c>IsVisible</c> —— 外部 ShowWindow(SW_HIDE) 时它是不会更新的。
    ///
    /// 纪律：用户/启动参数**故意**收起来的窗口（<see cref="_hiddenToTray"/>、--minimized、--palette）
    /// 绝对不去碰。本看门狗只负责"没道理地不见了"这一种情况。
    /// </summary>
    private void StartWindowVisibilityWatchdog()
    {
        if (_visibleWatchdogStarted) return;
        if (_startMinimized || _startPalette) return;   // 这两种模式一开始就是故意不收脸的
        if (_shellPending) return;                       // 等向导那一轮：主窗口本就该没显示，装了会把它当场亮出来

        _visibleWatchdogStarted = true;

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timer.Tick += (_, _) =>
        {
            try
            {
                if (_exitRequested || _hiddenToTray) return;     // 是我们自己收的 → 别多管闲事

                var hwnd = TryGetHwnd();
                if (hwnd == IntPtr.Zero) return;                 // 窗口还没建出来 → 交给 App 的启动看门狗

                if (!Platform.WindowProbe.IsShown(hwnd))
                {
                    // 只记前几次：真修不好时会每 5 秒命中一次，别把 port.log 刷爆
                    if (_visibleWatchdogHits++ < 3)
                        Platform.PortLog.Step("可见性看门狗: 主窗口在系统侧处于隐藏状态 → 强制拉出来");
                    ShowFromTray();
                }
            }
            catch { /* 看门狗自己绝不能把程序带崩 */ }
        };
        timer.Start();
    }

    /// <summary>主窗口藏进托盘（任务栏上不留最小化按钮）。</summary>
    public void HideToTray()
    {
        _hiddenToTray = true;
        try { Hide(); } catch { }
        try { _sheetHost?.Hide(); } catch { }
        // 藏起来没人看的时候把内存还给系统（教学机 8G，不能白白占着）
        Services.MemoryTrimmer.TrimLater(1200);
    }

    /// <summary>
    /// 第一次「点 × 收进托盘」时提示一次（只提示一次，之后不再打扰）。
    ///
    /// 用户场景：关掉窗口后以为程序退了，去点桌面图标毫无反应，
    /// 托盘图标又不一定在看得见的地方 —— 只能去任务管理器。这条提示把"程序还在后台"
    /// 与"两条回来的路"一次讲清，点气泡本身也直接叫回窗口。
    /// </summary>
    private void ShowTrayHideHintOnce()
    {
        if (_settings.Current.TrayHideHintShown) return;

        _settings.Current.TrayHideHintShown = true;
        try { _settings.Save(); } catch { }

        ShowBalloon("程序仍在后台运行",
            "点「×」是把窗口收进托盘，程序并没有退出。点托盘图标或桌面图标都可以重新打开主界面。",
            () => ShowFromTray());
    }

    /// <summary>
    /// 托盘挂不上时，第一次点关闭说明一次（每次运行只弹一次）。
    ///
    /// 不说清楚，用户看到的就是"点了 × 程序直接没了"，反复重装也找不到原因 ——
    /// 实机环境（explorer 是管理员权限、本程序是普通权限）就卡在这里。
    /// </summary>
    private static bool _trayUnavailableHintShown;

    private void ShowTrayUnavailableOnce()
    {
        if (_trayUnavailableHintShown) return;
        _trayUnavailableHintShown = true;

        var detail = _tray?.LastError == 5
            ? "最常见原因：资源管理器（explorer.exe）以管理员身份运行，完整性级别比本程序高，"
              + "系统因此拒绝了托盘注册。\n\n"
              + "解决办法（任选其一）：\n"
              + "  · 右键本程序 →「以管理员身份运行」；\n"
              + "  · 把资源管理器恢复成普通权限后，重新启动本程序。"
            : "系统拒绝了托盘图标的注册（错误详见 app.log 里 [tray] 开头的行）。";

        App.WarnUserVisible("托盘图标没能挂上，窗口关不到托盘里。\n\n" + detail
            + "\n\n这次已改为最小化，程序仍在运行；再点一次关闭才会真正退出。");
    }

    /// <summary>从托盘把主窗口叫回来。</summary>
    /// <summary>
    /// 本次启动是不是升级后首次打开界面，且还没弹过更新日志（自上游 dv1.2.5-insider1.1 移植）。
    /// 由 App 启动时置位；弹出后记下 LastChangelogVersion，避免下次重复弹。
    /// </summary>
    public bool PendingChangelog { get; set; }

    /// <summary>
    /// 真正把主界面显示给用户时调一次：升级后首次打开界面就弹更新日志窗，并记下「已看到该版本」。
    /// 普通启动在 Opened 事件里调；静默 / 自动更新后的托盘启动，等用户从托盘唤回时（ShowFromTray）再调。
    /// </summary>
    public void FlushPendingChangelogNow()
    {
        if (!PendingChangelog) return;
        PendingChangelog = false;

        try
        {
            _settings.Current.LastChangelogVersion = ShellConfig.ShellVersion;
            _settings.Save();
        }
        catch { /* 记不下就下次再弹，不影响本次 */ }

        // 让主界面先把首帧画出来，再把更新日志窗叠上去（否则两个窗口同时抢前台）。
        Dispatcher.UIThread.Post(() =>
        {
            try { Views.ChangelogWindow.Show(); }
            catch (Exception ex) { Core.AppLog.Catch("changelog", "弹出更新日志", ex); }
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    public void ShowFromTray()
    {
        try
        {
            // 静默 / 自动更新后的托盘启动：用户第一次把主界面唤出来时，再补弹更新日志
            // （自上游 dv1.2.5-insider1.1 移植，2026-12-19）。
            FlushPendingChangelogNow();
            _hiddenToTray = false;

            // 2026-11-28（用户：从侧栏「打开应用」叫主窗口会先抖一下）：
            //   以前是 Show() 先按窗口态露一帧，再用 SW_RESTORE 拉回来、之后才最大化 —— 那一帧就是抖动。
            //   现在**在 Show 之前**就把状态定成最大化，系统直接以最大化的形态创建显示。
            var wantMax = _settings.Current.WindowMaximized || !_settings.Current.RememberWindowBounds;
            if (wantMax && WindowState != WindowState.Maximized) WindowState = WindowState.Maximized;

            Show();
            if (!wantMax && WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();

            var hwnd = TryGetHwnd();
            if (hwnd != IntPtr.Zero)
            {
                // ⚠️⚠️ 只靠 Avalonia 的 Show() **救不回被外部/异常路径隐藏的窗口**：
                //     Avalonia 自己以为窗口已经显示，于是 Show() 变成空操作，系统侧那道
                //     「隐藏」状态就永远是隐藏的。
                //
                //     实机就是这个状态：用户双击 → 旧实例确实收到了唤醒请求 →
                //     也确实调了 ShowFromTray → 界面照样不出现。本机也复现出同样结果：
                //     看门狗每 5 秒都检测到"隐藏"，调 ShowFromTray 却拉不回来。
                //
                //     所以这里必须再压一道 Win32，把**系统侧**的状态硬掰回来。
                //     SW_RESTORE 对"隐藏"和"最小化"两种情况都管用（激活并显示、必要时还原尺寸）。
                // 要最大化就直接 SW_MAXIMIZE（SW_RESTORE 会先还原成窗口态，又是一次抖动）
                NativeMethods.ShowWindow(hwnd, wantMax ? 3 /*SW_MAXIMIZE*/ : NativeMethods.SW_RESTORE);
                NativeMethods.SetForegroundWindow(hwnd);
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("tray", "托盘菜单显示主窗口", ex);
        }
    }

    /// <summary>
    /// 工具浮窗里的「详细设置」：把主界面叫出来，并直接跳到对应的工具页
    /// （浮窗太小，放不下那些自定义项 —— 但用户想细调时得有条路进去）。
    /// </summary>
    public void OpenToolSettings(Type pageType)
    {
        try
        {
            ShowFromTray();
            Shell.NavigateToTool(pageType);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("palette", "从浮窗打开工具设置", ex);
        }
    }

    /// <summary>托盘菜单「检查更新」：查到新版就走更新流程，没有就明确说一声。</summary>
    private async Task CheckUpdateManualAsync()
    {
        try
        {
            var service = Services.Updating.UpdateService.CreateDefault();
            if (!service.Source.IsConfigured) return;

            var channel = Services.Updating.UpdateChannels.Parse(_settings.Current.UpdateChannel);
            var result = await service.CheckAsync(channel, ShellConfig.ShellVersion);

            if (result is { HasUpdate: true, Release: { } release })
            {
                // 记下"有新版本"：首页那颗「立即更新」靠它（自上游 1.2.0 移植）
                Services.Updating.UpdateNotice.Set(release);

                // 一样先问，绝不替用户做主（返回值是三态：Later / Now / Background）
                var choice = await Services.Updating.UpdateFlow.AskAsync(release, this);
                if (choice == Services.Updating.UpdateFlow.UpdateChoice.Now)
                    await Services.Updating.UpdateFlow.RunAsync(service, release, owner: this);
                else if (choice == Services.Updating.UpdateFlow.UpdateChoice.Background)
                    Services.Updating.UpdateFlow.StartBackgroundDownload(service, release);
                return;
            }

            // 已经是最新：清掉首页那颗「发现新版本」入口
            Services.Updating.UpdateNotice.Clear();

            await new AvaloniaDialog
            {
                Title = "当前已是最新版本",
                Content = $"当前：dv{ShellConfig.ShellVersion}\n通道：{Services.Updating.UpdateChannels.ToDisplay(channel)}",
                CloseButtonText = "确定",
            }.ShowAsync(this);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("update", "检查更新", ex);
        }
    }

    /// <summary>把自启项写进注册表 Run；开着「开机最小化」时附带 --minimized 参数。</summary>
    private void ApplyAutoStart()
    {
        try
        {
            const string runKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
            const string valueName = "ClassSoftwareHubDesktop";
            using var key = Registry.CurrentUser.OpenSubKey(runKey, writable: true);
            if (key is null) return;

            if (_settings.Current.AutoStart)
            {
                var exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe)) return;

                // ⛔ 跑的是构建产物（路径含 \bin\）时，别把自启指到 bin 下 ——
                //    那个目录随时会被清理/重建（重新编译就没了），指过去就是
                //    「开机时什么都没启动」、界面上开关却还开着。装了正式版就让自启走正式版。
                if (exe.Contains(@"\bin\", StringComparison.OrdinalIgnoreCase))
                {
                    var installed = System.IO.Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "Programs", "ClassSoftwareHub", "ClassSoftwareHub.exe");
                    if (System.IO.File.Exists(installed)) exe = installed;
                }

                var cmd = _settings.Current.MinimizeOnStart ? $"\"{exe}\" --minimized" : $"\"{exe}\"";

                // 值没变就别写：避免每次启动都碰注册表（时间戳变了，排查问题时会误导）
                var current = key.GetValue(valueName) as string;
                if (!string.Equals(current, cmd, StringComparison.OrdinalIgnoreCase))
                {
                    key.SetValue(valueName, cmd);
                    AppLog.Info("startup",
                        $"开机自启项校正｜原值={(string.IsNullOrEmpty(current) ? "(无)" : current)}｜新值={cmd}");
                }
            }
            else if (key.GetValue(valueName) is not null)
            {
                key.DeleteValue(valueName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("startupitem", "设置开机自启", ex);
        }
    }

    /// <summary>
    /// 把链接交给系统浏览器处理（只有「必须用外部程序」的场景才该走这里）。
    ///
    /// ⚠️ 必须限协议。这里最终是 `Process.Start(UseShellExecute = true)`，等于把 URL 直接交给
    /// shell 解析 —— 放行任意协议的话，一个 `file:///C:/Windows/...` 或者攻击者自定义注册的协议
    /// 就能拉起本机程序。而 URL 的来源（软件条目的 website、网页浮层里的链接）并不都是我们自己写的，
    /// 所以这里只留真正需要的三个，其余一律拒绝并记日志。
    /// </summary>
    public void OpenExternal(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;

        if (!AllowedExternalSchemes.Contains(uri.Scheme))
        {
            Core.AppLog.Warn("links", $"打开外部链接｜结果=拒绝｜原因=协议不在白名单｜协议={uri.Scheme}");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("links", "打开外部链接", ex);
        }
    }

    /// <summary>允许交给系统的协议：网页、微软商店。其余（file / 自定义协议等）不放行。</summary>
    private static readonly HashSet<string> AllowedExternalSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "http",
        "https",
        "ms-windows-store",
    };

    /// <summary>
    /// 打开 Microsoft Store 链接：先转成商店协议拉起身上的「微软商店」应用；
    /// 转不出来（不是商店链接）就当普通网页开在浮层里；商店应用不在再退回浏览器。
    /// </summary>
    public void OpenStore(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            OpenExternal(url);
            return;
        }

        var storeUri = Core.StoreLink.ToStoreUri(url);
        if (storeUri is null)
        {
            ShowWebSheet(url);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(storeUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("links", "打开商店应用（已改用网页）", ex);
            OpenExternal(url);
        }
    }

    /// <summary>
    /// 用系统的默认关联打开一个本地文件（刚下载完的安装包之类）。
    /// ⚠️ 故意不加 shell 参数：安装包会按自己的清单弹 UAC，我们不该替它提权。
    /// </summary>
    public void OpenFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("links", "打开文件", ex);
        }
    }

    /// <summary>在资源管理器里定位到某个文件。</summary>
    public void RevealFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("links", "在资源管理器中定位文件", ex);
        }
    }

    // ============================================================
    // 应用内网页浮层（官网 / 网页版）：由下往上淡入的「窗中窗」
    // ============================================================

    /// <summary>
    /// 在应用内浮层里打开一个网页（http/https）。缺 WebView2 时退化成「去安装 / 用浏览器打开」。
    ///
    /// ⚠️ 移植说明：网页宿主由 <see cref="Views.WebSheetHost"/>（子窗口 + CoreWebView2）承担，
    ///    它建不出来（没有运行时 / 建窗失败）时会**立刻退回系统浏览器**（原版没有这条，因为原版一定有控件）。
    /// </summary>
    public async void ShowWebSheet(string? url, string? title = null)
    {
        // ⛔ async void 里逃逸的异常会**直接终止进程**（不是抛给调用方）。
        //    这里整个方法体都包在 try 里：外壳转调 Async 版本，与仓库里
        //    其它 async void 事件处理器（如 DictionaryPage.WordBox_TextChanged）同一范式。
        try { await ShowWebSheetAsync(url, title); }
        catch (Exception ex) { Core.AppLog.Catch("web", "打开网页面板", ex); }
    }

    private async Task ShowWebSheetAsync(string? url, string? title)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        var href = url.Trim();

        if (!href.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            OpenExternal(href);   // ms-windows-store: 这类协议只能交给系统
            return;
        }

        if (!_runtime.IsAvailable && !_runtime.Probe())
        {
            await ShowRuntimeMissingDialogAsync(href);
            return;
        }

        _sheetUrl = href;
        if (!string.IsNullOrWhiteSpace(title))
        {
            WebSheetTitle.Text = title!;
        }
        else
        {
            try { WebSheetTitle.Text = new Uri(href).Host; } catch { WebSheetTitle.Text = "网页"; }
        }

        WebSheetRing.IsActive = true;
        WebSheet.IsVisible = true;
        PlaySheetAnimation(show: true);

        try
        {
            if (!_sheetReady)
            {
                var hwnd = TryGetHwnd();
                var host = await Views.WebSheetHost.CreateAsync(hwnd, _runtime);
                if (host is null)
                {
                    // 宿主建不出来 → 别白屏，直接用系统浏览器打开
                    CloseWebSheet();
                    OpenExternal(href);
                    return;
                }

                _sheetHost = host;
                _sheetHost.NavigationStarting += () => Dispatcher.UIThread.Post(() => WebSheetRing.IsActive = true);
                _sheetHost.NavigationCompleted += ok => Dispatcher.UIThread.Post(() =>
                {
                    WebSheetRing.IsActive = false;
                    if (!ok) WebSheetTitle.Text = "网页无法打开";
                });
                _sheetHost.TitleChanged += t => Dispatcher.UIThread.Post(() =>
                {
                    if (!string.IsNullOrWhiteSpace(t)) WebSheetTitle.Text = t;
                });
                _sheetHost.NewWindowRequested += u => Dispatcher.UIThread.Post(() =>
                {
                    if (u.StartsWith("http", StringComparison.OrdinalIgnoreCase)) _sheetHost?.Navigate(u);
                    else OpenExternal(u);
                });
                _sheetHost.WebMessageReceived += (json, source) =>
                {
                    // ⛔ 只认本家站点：浮层里的第三方页面（网盘 / 软件官网）也会执行 shim，
                    //    不校验来源等于把 setAutoStart / setTelemetry / 窗口命令交出去。
                    if (!IsTrustedBridgeSource(source))
                    {
                        Core.AppLog.Warn("bridge", "桥接消息被拒｜原因=来源不是本应用页面｜来源=" + (source ?? "未知"));
                        return;
                    }
                    _bridge.HandleWebMessage(json);
                };

                _sheetReady = true;
            }

            _sheetHost?.Navigate(href);
            RepositionSheetHost();
        }
        catch (Exception ex)
        {
            WebSheetRing.IsActive = false;
            WebSheetTitle.Text = "网页无法打开：" + ex.Message;
        }
    }

    /// <summary>
    /// 桥接消息的来源校验：只接受官网本体/子域与自有服务端点。
    /// 消息地址必须是绝对 http(s)；<c>about:blank</c>、<c>file:</c>、第三方域名一律拒绝。
    /// </summary>
    private static bool IsTrustedBridgeSource(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return false;
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return false;
        return Core.ShellConfig.IsTrustedWebHost(uri.Host);
    }

    /// <summary>把网页宿主摆到 <c>SheetWeb</c> 占位块的位置（父窗口客户区坐标，物理像素）。</summary>
    private void RepositionSheetHost()
    {
        if (_sheetHost is null) return;
        try
        {
            if (!WebSheet.IsVisible) { _sheetHost.Hide(); return; }

            var p = SheetWeb.TranslatePoint(new Point(0, 0), this);
            if (p is null) return;

            var scale = GetScale();
            var size = SheetWeb.Bounds.Size;
            _sheetHost.ShowAt(
                (int)Math.Round(p.Value.X * scale),
                (int)Math.Round(p.Value.Y * scale),
                (int)Math.Round(size.Width * scale),
                (int)Math.Round(size.Height * scale),
                scale);
        }
        catch { }
    }

    /// <summary>显示/收起浮层：位移 + 透明度一起动（由下往上淡入）。</summary>
    private void PlaySheetAnimation(bool show)
    {
        try
        {
            if (show)
            {
                WebSheetCard.Opacity = 0;
                WebSheetShift.Y = 150;
                RunAnim(WebSheetCard, Visual.OpacityProperty, 0, 1, 220, true,
                    () => { WebSheetCard.Opacity = 1; RepositionSheetHost(); });
                RunAnim(WebSheetShift, TranslateTransform.YProperty, 150, 0, 320, true, () => WebSheetShift.Y = 0);
            }
            else
            {
                RunAnim(WebSheetCard, Visual.OpacityProperty, WebSheetCard.Opacity, 0, 160, false,
                    () =>
                    {
                        WebSheetCard.Opacity = 0;
                        WebSheet.IsVisible = false;
                        _sheetHost?.Hide();
                    });
                RunAnim(WebSheetShift, TranslateTransform.YProperty, WebSheetShift.Y, 150, 190, false,
                    () => WebSheetShift.Y = 150);
            }
        }
        catch
        {
            // 动画起不来就直接落值
            WebSheetCard.Opacity = show ? 1 : 0;
            WebSheetShift.Y = show ? 0 : 150;
            WebSheet.IsVisible = show;
            if (show) RepositionSheetHost(); else _sheetHost?.Hide();
        }
    }

    /// <summary>
    /// 起一段属性补间（对应原版的 Storyboard/DoubleAnimation）。
    /// ⚠️ Avalonia 的动画跑完会**回到基准值**，所以这里一律"基准值 = 目标值"：
    ///    调用方在 done 里把基准值写成终值（相当于原版的 FillBehavior.Stop + 先写基准值）。
    /// </summary>
    private static void RunAnim(Animatable target, AvaloniaProperty prop, double from, double to, int ms,
                                bool easeOut, Action? done)
    {
        var anim = new Animation
        {
            Duration = TimeSpan.FromMilliseconds(ms),
            Easing = easeOut ? new CubicEaseOut() : new CubicEaseIn(),
            Children =
            {
                new KeyFrame { Cue = new Cue(0d), Setters = { new Setter(prop, from) } },
                new KeyFrame { Cue = new Cue(1d), Setters = { new Setter(prop, to) } },
            }
        };

        _ = anim.RunAsync(target).ContinueWith(_ =>
        {
            try { Dispatcher.UIThread.Post(() => done?.Invoke()); } catch { }
        });
    }

    private void CloseWebSheet() => PlaySheetAnimation(show: false);

    private void WebSheetClose_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => CloseWebSheet();

    private void WebSheetScrim_Tapped(object? sender, TappedEventArgs e) => CloseWebSheet();

    private void WebSheetExternal_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var url = _sheetUrl;
        try { url = _sheetHost?.Core?.Source ?? url; } catch { }
        OpenExternal(url);
    }

    // ============================================================
    // 原生下载（不跳浏览器）
    // ============================================================

    /// <summary>
    /// 原生下载一个文件。
    ///
    /// ⚠️ 下载本身跑在 <see cref="DownloadManager"/> 里，**跟这个弹窗解绑**：
    ///   · 点「后台继续」把弹窗收掉，下载在后台接着跑；
    ///   · 想反悔就按「取消下载」，或者去左侧「任务进行」页取消；
    ///   · 下完/失败会弹系统通知，通知点开直接跳到「任务进行」。
    /// 弹窗还开着的时候跑完了，更省事：直接在这儿弹「下载完成」。
    ///
    /// <paramref name="directory"/> 只在「这一次换个地方存」时给（详情页的「下载到其他文件夹…」）；
    /// 不给就按用户设的默认下载文件夹走（见 <see cref="DownloadService.SaveDir"/>）。
    /// </summary>
    public async void DownloadFile(string? url, string? suggestedName = null,
        DownloadRoute route = DownloadRoute.Setting, string? directory = null,
        string? expectedHash = null)
    {
        // ⛔ async void 里逃逸的异常**不会被调用方接住**：Release 下被全局兜底吞掉并把界面
        //    永久卡住（进度卡片停在 100%、按钮禁用、也不弹完成框），DEBUG 下直接带走进程。
        //    下载是这个程序最常用的动作，而它后面 2649 / 2658 / 2676 三个 ShowAsync 全都
        //    没兜 —— 更常见的是主窗口收进托盘时 ContentDialog 找不到宿主直接抛。
        //    所以整段包一层，一次兜到底。
        try
        {
            await DownloadFileCoreAsync(url, suggestedName, route, directory, expectedHash);
        }
        catch (Exception ex)
        {
            AppLog.Exception("download", ex, "下载流程收尾");
        }
    }

    private async Task DownloadFileCoreAsync(string? url, string? suggestedName,
        DownloadRoute route, string? directory, string? expectedHash = null)
    {
        if (string.IsNullOrWhiteSpace(url)) return;

        var task = DownloadManager.Current.Start(url, suggestedName, suggestedName, route, directory, expectedHash);
        _dialogDownloadTaskIds[task.Id] = 0;   // 这条由本方法负责收尾，别让系统通知重复报一次

        // 同一时刻只允许一个 ContentDialog：上一条下载的弹窗先收掉（它自己的下载转后台继续）
        if (_downloadDialog is { } previous)
        {
            try { previous.Hide(); } catch { }
            await Task.Yield();
        }

        var bar = new ProgressBar { Minimum = 0, Maximum = 100, IsIndeterminate = true };
        var status = new TextBlock { Text = "正在连接", FontSize = 12, Opacity = 0.75, TextWrapping = TextWrapping.Wrap };
        var hint = new TextBlock
        {
            Text = $"保存到：{directory ?? DownloadService.SaveDir}\n单击「后台继续」后，下载任务转入后台运行。",
            FontSize = 11.5,
            Opacity = 0.6,
            TextWrapping = TextWrapping.Wrap,
        };
        var panel = new StackPanel { Spacing = 10, MinWidth = 340 };
        panel.Children.Add(bar);
        panel.Children.Add(status);
        panel.Children.Add(hint);

        var dialog = new AvaloniaDialog
        {
            Title = "下载 " + task.Title,
            Content = panel,
            PrimaryButtonText = "后台继续",     // 只是把弹窗收掉，下载继续
            CloseButtonText = "取消下载",
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.CloseButtonClick += (_, _) => DownloadManager.Current.Cancel(task.Id);

        void Sync()
        {
            bar.IsIndeterminate = task.BarIndeterminate;
            bar.Value = task.BarValue;
            status.Text = task.StatusText;
        }

        void OnTaskChanged(object? _, PropertyChangedEventArgs __)
        {
            Sync();
            // 跑完了（成功/失败/取消）→ 把进度框收掉，下面接着弹结果
            if (task.IsFinished)
            {
                try { dialog.Hide(); } catch { }
            }
        }

        task.PropertyChanged += OnTaskChanged;
        Sync();

        if (task.IsRunning)
        {
            _downloadDialog = dialog;
            try { await dialog.ShowAsync(this); }
            catch { }
            finally
            {
                task.PropertyChanged -= OnTaskChanged;
                if (ReferenceEquals(_downloadDialog, dialog)) _downloadDialog = null;
            }
        }
        else
        {
            // 极端情况：还没来得及弹就被下完了（只在"上一张弹窗还停着"那种空档里可能发生）
            task.PropertyChanged -= OnTaskChanged;
        }

        // 从这儿往后是**收尾**：完成 / 失败由下面自己弹，不再叠一条系统通知
        _dialogDownloadTaskIds.TryRemove(task.Id, out _);

        // 「后台继续」→ 任务还在跑：放手让它下，收尾交给系统通知
        if (task.IsRunning) return;
        if (task.State == DownloadState.Canceled) return;    // 自己取消的，不用报错

        if (task.State == DownloadState.Failed)
        {
            await new AvaloniaDialog
            {
                Title = "下载失败",
                Content = new TextBlock
                {
                    Text = $"{task.Title}\n\n{task.Error}\n\n可在左侧「任务进行」页单击「重试」。",
                    TextWrapping = TextWrapping.Wrap,
                },
                CloseButtonText = "确定",
            }.ShowAsync(this);
            return;
        }

        var done = new AvaloniaDialog
        {
            Title = "下载完成",
            Content = new TextBlock
            {
                Text = $"{task.FileName}\n{DownloadProgress.Size(task.Bytes)}\n\n{task.Path}",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "立即打开",
            SecondaryButtonText = "打开所在文件夹",
            CloseButtonText = "完成",
            DefaultButton = ContentDialogButton.Primary,
        };

        switch (await done.ShowAsync(this))
        {
            case ContentDialogResult.Primary:
                OpenFile(task.Path);
                break;
            case ContentDialogResult.Secondary:
                RevealFile(task.Path);
                break;
        }
    }

    /// <summary>缺 WebView2 时的统一提示（官网浮层、提交软件都用它）。</summary>
    private async Task ShowRuntimeMissingDialogAsync(string? fallbackUrl = null)
    {
        var target = string.IsNullOrWhiteSpace(fallbackUrl) ? ShellConfig.SiteUrl : fallbackUrl!;

        // 自上游 dv1.2.5-insider1.1 移植：记住用户的「不再提示」选择。
        var choice = _settings.Current.WebView2MissingChoice;
        if (choice == "browser")
        {
            OpenExternal(target);
            return;
        }
        if (choice == "install")
        {
            OpenExternal(ShellConfig.WebView2DownloadUrl);
        }

        var noPrompt = new CheckBox
        {
            Content = "不再提示（以后直接按本次的选择处理）",
            IsChecked = choice.Length > 0,
            Margin = new Thickness(0, 10, 0, 0),
        };
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock
        {
            Text = "本页面需要系统安装 WebView2 运行时（Microsoft Edge 内核组件，免费）。\n\n" +
                   "可立即安装，也可使用浏览器打开，内容一致。",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(noPrompt);

        var dialog = new AvaloniaDialog
        {
            Title = "缺少 WebView2 运行时",
            Content = panel,
            PrimaryButtonText = "安装 WebView2",
            SecondaryButtonText = "浏览器打开",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };

        switch (await dialog.ShowAsync(this))
        {
            case ContentDialogResult.Primary:
                if (noPrompt.IsChecked == true)
                {
                    _settings.Current.WebView2MissingChoice = "install";
                    _settings.Save();
                }
                OpenExternal(ShellConfig.WebView2DownloadUrl);
                break;
            case ContentDialogResult.Secondary:
                if (noPrompt.IsChecked == true)
                {
                    _settings.Current.WebView2MissingChoice = "browser";
                    _settings.Save();
                }
                OpenExternal(target);
                break;
        }
    }

    /// <summary>
    /// 重启应用（自上游 1.8 移植）：安排一个延迟启动的新实例，再走正常退出流程。
    /// <para>
    /// ⚠️ **不能**先 <c>Process.Start</c> 再退出：本进程持有单实例互斥体，新进程一起来就发现
    /// 「已经有一个实例在跑」，按 <c>App</c> 的启动逻辑去"敲门"叫醒旧实例、然后自己 <c>Exit(0)</c> ——
    /// 结果就是旧的一退、新的也没了，用户看到的是"点了重启软件直接消失"。
    /// 所以先安排一个**延迟 2 秒**的启动命令，让旧进程有时间退干净、把互斥体放开，再走正常退出流程。
    /// </para>
    /// <para>
    /// 用 <c>ping -n</c> 而不是 <c>timeout</c> 做延时：timeout.exe 在没有交互式控制台时会直接报错
    /// 「输入重定向不支持」，等于没延时。
    /// </para>
    /// </summary>
    public void RestartApp()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
        {
            Core.AppLog.Warn("exit", "重启应用失败｜原因=无法获取自身可执行文件路径");
            return;
        }

        try
        {
            // -n 4 = 约 3 秒。给足时间：ExitApp 里有 1.5 秒硬退兜底，余下 1.5 秒留给互斥体释放。
            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c ping 127.0.0.1 -n 4 >nul & start \"\" \"{exe}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
            };

            System.Diagnostics.Process.Start(psi);
            Core.AppLog.Info("exit", "安排重启｜延时=约 2 秒｜可执行文件=" + exe);
        }
        catch (Exception ex)
        {
            // 安排不成就别退出 —— 否则用户既没重启成，手上的窗口也没了
            Core.AppLog.Fail("exit", ex, "安排重启｜处置=放弃退出并保留当前进程");
            return;
        }

        ExitApp();
    }

    /// <summary>
    /// 处理一条应用链接（<c>csh://…</c> 或 <c>ms-settings:…</c>），需求 1:18。
    ///
    /// <para>
    /// 来源有三处：① 命令行（Windows 唤起协议时把链接当参数传进来）；② 第二个实例通过
    /// <c>AppLinks</c> 的信箱递过来再敲叫醒事件；③ 将来文档库文章里的超链接。
    /// 三处都汇到这里，避免"点文章里的链接"和"点浏览器里的链接"走两套逻辑。
    /// </para>
    ///
    /// <para>
    /// ⚠️ 先 <see cref="ShowFromTray"/>：链接要跳到某个页面，窗口隐在托盘里就等于"点了没反应"。
    /// </para>
    /// </summary>
    public System.Threading.Tasks.Task HandleAppUriAsync(string uri)
    {
        try
        {
            var target = Core.AppUri.Parse(uri);
            if (target is null)
            {
                // 本应用不认识的链接：交给系统（ms-settings: 这类），其余只留痕不弹窗 ——
                // 一条坏链接不该打断用户手上的事。
                if (uri.StartsWith(Core.AppUri.SystemSchemePrefix, StringComparison.OrdinalIgnoreCase))
                {
                    OpenSystemUri(uri);
                }
                else
                {
                    Core.AppLog.Warn("links", "链接被忽略｜原因=既非本应用 scheme 也非 ms-settings｜链接=" + uri);
                }
                return System.Threading.Tasks.Task.CompletedTask;
            }

            ShowFromTray();
            Core.AppLog.Step("links", $"处理链接｜类型={target.Kind}｜目标={target.Target}");

            switch (target.Kind)
            {
                case Core.AppUriKind.Settings:
                    Shell?.NavigateToSettings(target.Target);
                    break;

                case Core.AppUriKind.Page:
                case Core.AppUriKind.Tool:
                    // 两者走同一条路：工具子项的 tag 就是 ToolCatalog 的 Id，NavigateTagCore
                    // 会先按 Id 反查工具表（连带载体选择），认不出才当普通页面 tag 处理。
                    Shell?.NavigateTo(target.Target);
                    break;

                case Core.AppUriKind.Article:
                    // 文档库正文页（需求 1:15，2026-11-05 自上游 1.10 移植）。
                    // 找不到这篇文章时由页面自己给出人话提示。
                    Shell?.NavigateToDocArticle(target.Target);
                    break;

                case Core.AppUriKind.System:
                    OpenSystemUri(target.Raw);
                    break;
            }

            return System.Threading.Tasks.Task.CompletedTask;
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("links", ex, "处理应用链接");
            return System.Threading.Tasks.Task.CompletedTask;
        }
    }

    /// <summary>
    /// 把 <c>ms-settings:</c> 交给系统。
    /// <para>
    /// ⚠️ 不走 <see cref="OpenExternal"/>：那条路的协议白名单刻意只放行网页与商店；
    ///    这里的前缀在上游已经校验过，只可能是 <c>ms-settings:</c>。
    /// </para>
    /// </summary>
    private void OpenSystemUri(string url)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url)
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            // Win7 没有 ms-settings: 处理器 —— 打不开就只留痕，不打扰用户
            Core.AppLog.Catch("links", "交由系统处理 ms-settings 链接", ex);
        }
    }

    /// <summary>
    /// 真的要退出应用（不是"收进托盘"）。
    ///
    /// ⚠️ public：<c>Services/Updating/UpdateFlow.ExitAppNow()</c> 走静默安装**必须**从
    ///    更新流程里调到它 —— 直接 <c>desktop.Shutdown()</c> 会被本窗的关闭逻辑当成"用户点了 ×"、
    ///    只把窗口藏起来，进程不退 → 安装程序查到 Mutex 占用 → 静默模式自动取消（这就是
    ///    「1.2 无法更新到 1.3」的根因）。
    /// </summary>
    public void ExitApp()
    {
        try { Services.VirtualKeyboard.VirtualKeyboardService.Stop(); } catch { }
        Core.AppLog.Info("exit", "退出流程开始｜触发=ExitApp()");
        _exitRequested = true;
        // 让工具浮窗 / Q 群反馈窗的 Closing 放行（它们默认是"关掉 = 收起来"）。
        // ⚠️ 实测：程序化的 Window.Close() 与 desktop.Shutdown() **都不保证**触发
        //    Avalonia 的 Closing（取决于关闭路径），所以真正保证退干净的是 FinishExit() 里的显式关窗；
        //    这个标记是防御性的 —— 万一某条路径让程序化关闭也走 Closing，它保证那两个窗不会被自己的 args.Cancel 拦下。
        App.IsExiting = true;
        try { _settings.Save(); } catch { }
        try { _sheetHost?.Dispose(); } catch { }
        _sheetHost = null;
        try { _tray?.Dispose(); } catch { }
        _tray = null;
        try { _trayTools?.Dispose(); } catch { }
        _trayTools = null;

        // 同上：全局快捷键必须显式注销，否则退出后那几个组合键仍被算作占用
        try { _hotkeys?.Dispose(); } catch { }
        _hotkeys = null;

        FinishExit();
    }

    /// <summary>
    /// 退出流程的后半段：摘钩子 → 关掉所有自家窗口 → <c>desktop.Shutdown()</c> → 1.5 秒硬退兜底。
    /// 两个入口共用：<see cref="ExitApp"/>（托盘「退出」/ 更新安装器要接管），
    /// 以及 <see cref="OnWindowClosed"/>（用户点了 × 且没开「关闭时收进托盘」）。
    /// </summary>
    private void FinishExit()
    {
        // 防重入：ExitApp 与 OnWindowClosed 两条路都可能走到这儿。
        if (_finishing) return;
        _finishing = true;

        // ① 先摘钩子 / 还原注册表（虚拟键盘）。必须在任何硬退兜底之前 —— 硬退会跳过清理，
        //    把"系统键盘不自动弹"这种脏状态留在用户机器上。

        // ② 显式关掉我们自己建的每一个窗口，再请应用退出。
        //    ⛔ 不能只依赖 desktop.Shutdown()，实测它会漏窗口：
        //       没关掉的窗口把消息循环撑住，结果就是「主界面没了、托盘图标也没了，
        //       进程却一直挂在任务管理器里」—— 正是用户反馈的"点了退出，任务管理器里还有残留"。
        Core.AppLog.Info("exit", "退出流程｜步骤=显式关闭全部自建窗口");
        try { Views.ToolPaletteWindow.CloseForExit(); } catch { }
        try { Views.QqFeedbackGuideWindow.CloseForExit(); } catch { }
        try { Views.ToolSidebarWindow.CloseForExit(); } catch { }
        try { Views.MessageWindow.CloseForExit(); } catch { }   // 桌面留言悬浮窗（可拖动、置顶，同样会撑住消息循环）
        try { Views.LogDetailWindow.CloseForExit(); } catch { }
        try { Views.SubjectToolsWindow.CloseForExit(); } catch { }   // 学科工具独立窗口（1.3） // 日志详细视图（独立窗口，开发者排障用）
        try { Views.FileSearchWindow.CloseForExit(); } catch { }     // 文件快搜浮窗（1.4）
        try { PptResumeService.Current.Shutdown(); } catch { }          // 课件续页（卡片 + 面板 + 引擎）
        try { Views.QuickLookupWindow.CloseForExit(); } catch { }    // 查阅单词浮窗（1.8）
        try { Views.HashCheckWindow.CloseForExit(); } catch { }      // 哈希校验浮窗（1.8）
        try { Views.ImageColorWindow.CloseForExit(); } catch { }     // 图片取色浮窗（1.10）
        try { Views.PptMenuWindow.CloseForExit(); } catch { }        // PPT 触控长按菜单（1.10）
        try { Views.TypedownWindow.CloseForExit(); } catch { }       // Typedown 网页编辑器（自上游 insider1.4 移植）
        try { Views.MarkdownStudioWindow.CloseForExit(); } catch { } // Markdown 工作台（自上游 insider1.4 移植）
    try { Views.ChangelogWindow.CloseForExit(); } catch { }     // 更新日志窗口（自上游 dv1.2.5-insider1.1 移植）
    try { Views.AnnounceStickyWindow.CloseForExit(); } catch { } // 喊话桌面便签（自上游 dv1.2.5-insider1.1 移植）

        // 兜底扫一遍：其它自建窗口（贴纸 / 音量 / 截图 / 虚拟键盘…）一并收掉，
        // 谁家窗口忘了自己关，这里统一兜住。App.IsExiting 已经置位，拦关闭的窗口会放行。
        try
        {
            if (Application.Current?.ApplicationLifetime
                is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
            {
                foreach (var w in desktop.Windows.ToList())
                {
                    try { w.Close(); } catch { }
                }
            }
        }
        catch { }

        Core.AppLog.Info("exit", "退出流程｜步骤=全部窗口已请求关闭");

        try
        {
            if (Application.Current?.ApplicationLifetime
                is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime d2)
                d2.Shutdown();
            else
                Environment.Exit(0);
        }
        catch { Environment.Exit(0); }
        Core.AppLog.Info("exit", "退出流程｜步骤=Shutdown() 已返回｜判据=此后进程仍存在即消息循环未退出");

        // ③ 最后一道保险：desktop.Shutdown() 偶尔仍会让消息循环卡住不退。
        //    1.5 秒还没走就硬退 —— 走到这里该做的清理都已做完（设置已存、托盘已摘、键盘钩子已还原），硬退是安全的。
        new System.Threading.Thread(() =>
        {
            System.Threading.Thread.Sleep(1500);
            Core.AppLog.Info("exit", "退出流程｜步骤=强制退出兜底｜等待=1.5 秒｜说明=消息循环未退出");
            Environment.Exit(0);
        })
        { IsBackground = true, Name = "csh-exit-watchdog" }.Start();
    }

    private async Task ExecuteScriptAsync(string script)
    {
        try
        {
            if (_sheetHost is { IsReady: true } host)
                await host.ExecuteScriptAsync(script);
        }
        catch { }
    }

    // ============================================================
    // 给网页的信息
    // ============================================================

    public object BuildInfoPayload() => new
    {
        appName = ShellConfig.AppName,
        appVersion = ShellConfig.ShellVersion,
        // ⚠️ 站点外壳脚本按 "winui3" 分支（它不懂 Avalonia）；移植版刻意保留这个值，避免网页侧行为变化。
        shell = "winui3",
        shellVersion = ShellConfig.ShellVersion,
        siteVersionTarget = ShellConfig.SiteVersionTarget,
        os = OsInfo.Describe(),
        osBuild = OsInfo.Version.Build,
        isWin11 = OsInfo.IsWindows11,
        webView2 = _runtime.Version ?? string.Empty,
        theme = _settings.Current.Theme,
        actualTheme = RootGrid.ActualThemeVariant.ToString(),
        backdrop = _settings.Current.Backdrop,
        alwaysOnTop = false,   // 主窗口固定不置顶（2026-12-05），字段保留是因为站点外壳脚本还在读
        autoStart = _settings.Current.AutoStart,
        telemetryEnabled = _settings.Current.TelemetryEnabled,
        webTransparent = _settings.Current.WebTransparent,
        zoom = _settings.Current.WebZoom,
        titleBarHeight = ShellConfig.TitleBarHeight,
        themeFromWeb = _themeFromWeb,
        siteUrl = ShellConfig.SiteUrl
    };

    public object BuildStatePayload() => new
    {
        theme = _settings.Current.Theme,
        actualTheme = RootGrid.ActualThemeVariant.ToString(),
        backdrop = _settings.Current.Backdrop,
        alwaysOnTop = false,   // 主窗口固定不置顶（2026-12-05），字段保留是因为站点外壳脚本还在读
        autoStart = _settings.Current.AutoStart,
        telemetryEnabled = _settings.Current.TelemetryEnabled,
        webTransparent = _settings.Current.WebTransparent,
        zoom = _settings.Current.WebZoom,
        isMaximized = WindowState == WindowState.Maximized,
        navigated = _sheetHost is { IsReady: true },
    };

    /// <summary>
    /// 启动最大化：Opened 后补一次，下一个 UI 轮次再确认一次
    /// （Show 之后框架会用 Width/Height 覆盖一次状态，只补一次有时会被吃掉）。
    /// </summary>
    private void EnsureStartMaximized()
    {
        if (!_startMaximized) return;
        try
        {
            if (WindowState != WindowState.Maximized) WindowState = WindowState.Maximized;

            // Avalonia 的 WindowState 会在 Show 之后被 Width/Height 覆盖一次（这就是"看着不全屏"的原因）。
            // 这里再用 Win32 的 SW_MAXIMIZE 兜一次：HWND 级别最大化，谁也覆盖不掉。
            var hwnd = Platform.Backdrop.TryGetHwnd(this);
            if (hwnd != IntPtr.Zero)
            {
                Platform.NativeMethods.ShowWindow(hwnd, 3 /*SW_MAXIMIZE*/);
                Core.AppLog.Info("window", "启动最大化｜SW_MAXIMIZE 已下发｜状态=" + WindowState);
            }

            // 下一轮再确认一次（框架补尺寸是异步的），确认完只记日志，不再反复 Maximize
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    var h = Platform.Backdrop.TryGetHwnd(this);
                    if (h != IntPtr.Zero && !Platform.NativeMethods.IsZoomed(h))
                        Platform.NativeMethods.ShowWindow(h, 3);
                    Core.AppLog.Info("window", "启动最大化｜补正完成｜状态=" + WindowState + "｜zoomed=" + (h != IntPtr.Zero && Platform.NativeMethods.IsZoomed(h)));
                }
                catch { }
            }, Avalonia.Threading.DispatcherPriority.Loaded);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("window", "启动最大化补正", ex, Core.LogLevel.Debug);
        }
    }

}
