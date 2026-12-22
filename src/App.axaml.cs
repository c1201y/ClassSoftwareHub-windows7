using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop;

/// <summary>
/// 应用对象。对应 WinUI 原版的 <c>App.xaml.cs</c>。
///
/// ⚠️ 时序差异（WinUI → Avalonia，必须理清）：
///   · WinUI：<c>App</c> 构造函数里先 <c>InitializeComponent()</c>，然后
///     <c>OnLaunched</c> 里 <c>Settings.Load()</c> 并 <c>new MainWindow()</c>。
///   · Avalonia：生命周期是「构造函数 → <see cref="Initialize"/>（载入 XAML）→
///     <see cref="OnFrameworkInitializationCompleted"/>（这时才能建窗口）」。
///     所以：**单实例判定仍旧放在构造函数里**（与 WinUI 完全同刻，能立刻抢互斥体）；
///     <c>Settings.Load()</c> 与主窗口创建挪到 <see cref="OnFrameworkInitializationCompleted"/>。
///     互斥体名 / 事件名必须一字不差，否则和安装包的 AppMutex 对不上，升级时会提示"程序正在运行"。
/// </summary>
public partial class App : Application
{
    /// <summary>主窗口。对应原版 <c>App.MainWindow</c>。</summary>
    public static MainWindow? MainWindow { get; private set; }

    /// <summary>
    /// 「应用正在退出」的全局标记（对齐上游 dv1.1.0-insider1.7）。
    ///
    /// ⛔ 为什么必须有：工具浮窗（<c>ToolPaletteWindow</c>）和 Q 群反馈窗（<c>QqFeedbackGuideWindow</c>）
    ///    都把窗口关闭拦下来当"收起来"用（<c>args.Cancel = true</c>），这是它们自己的正常语义。
    ///    但 Avalonia 的 <c>desktop.Shutdown()</c> 与 WinUI 的 <c>Application.Exit()</c> 一样是**逐个关窗**的，
    ///    碰到被取消的就中止整条退出流程 —— 结果：只要这两个窗里任意一个开着，托盘菜单「退出」就会变成
    ///    「主窗关了、托盘图标摘了、**进程却一直赖在任务管理器里**」。
    ///    退出流程一开始就把它置 true，那两个窗口的 Closing 看到它就放行，不再拦。
    /// </summary>
    public static bool IsExiting { get; set; }

    /// <summary>
    /// 全应用**共享**的 WebView2 运行时服务（自上游移植）。
    /// ⛔ 必须是同一个实例：同一个 UserDataFolder 建两个环境，WebView2 会互相打架。
    /// 主窗口的网页浮层、工具宿主页都从这里取环境。
    /// </summary>
    public static Services.WebViewRuntimeService WebRuntime { get; } = new();

    /// <summary>
    /// 主窗口是否**至少显示过一次**（首次 Activated 时置位）。
    ///
    /// 为什么要单独记：退出那一刻窗口往往已经被关掉，<c>IsVisible</c> 必然为 false，
    /// 会把「用户正常用完主动关闭」误判成「界面压根没出来」。只有「曾经显示过」才是判据，
    /// 启动看门狗也靠它决定该不该兜底显示。
    /// </summary>
    internal static bool MainShownOnce { get; private set; }

    /// <summary>由 MainWindow 的首次 Activated 调用。</summary>
    internal static void NoteMainShown() => MainShownOnce = true;

    /// <summary>设置存储。对应原版 <c>App.Settings</c>（<c>SettingsStore</c> 静态实例）。</summary>
    public static SettingsStore Settings { get; } = new();

    /// <summary>软件内容（原生界面用）。启动时 Load 一次，内含容错解析与问题清单。</summary>
    public static Core.ContentStore Content { get; } = new();

    /// <summary>埋点。⚠️ 具体实现由服务层提供（原版是 <c>ITelemetryService</c>）。</summary>
    public static ITelemetryService Telemetry { get; internal set; } =
        new NoopTelemetryService(Settings);

    public App()
    {
        // ═══════════════════════════════════════════════════════════════════════
        //  提权助手模式（2026-10-18 自上游 1.2.0 移植）
        //
        //  「应用卸载」清残留 / 「系统修复」执行命令都需要管理员权限，做法是：
        //  普通权限先跑一遍，只有**提权部分**才用 runas 起一个本程序的助手进程，
        //  助手按传入的清单干完活、写结果文件、立刻退出。
        //
        //  ⛔ 必须放在**最前面**，在 InitializeComponent / 单实例 / 主窗口之前：
        //     这是另一个进程，不建界面、不碰互斥体、不往托盘里塞图标。
        //     放后面的话，它会因为单实例判定去"叫醒"那个非提权实例、或者弹出主窗口，
        //     用户看到的只是一个莫名其妙的窗口闪一下。
        // ═══════════════════════════════════════════════════════════════════════
        var argv = Environment.GetCommandLineArgs();
        for (var i = 0; i < argv.Length - 1; i++)
        {
            // 卸载残留清理的提权补刀
            if (argv[i].Equals(Services.LeftoverCleaner.ApplySwitch, StringComparison.OrdinalIgnoreCase))
            {
                // 自上游 2026-12-11 security hardening 移植（2026-12-19）：先验清单签名与时效，
                // 不通过直接退出，不进 ApplyElevated（防普通进程在 UAC 前把清单换掉）。
                if (!Core.ElevationGuard.Verify(argv[i + 1], out var cleanupWhy))
                {
                    Core.AppLog.Warning("elevate", "拒绝未签名清单：" + cleanupWhy);
                    Environment.Exit(0);
                    return;
                }
                Services.LeftoverCleaner.ApplyManifestElevated(argv[i + 1]);
                Environment.Exit(0);
                return;
            }

            // 系统修复的提权执行
            if (argv[i].Equals(Services.SystemRepair.AdminSwitch, StringComparison.OrdinalIgnoreCase))
            {
                if (!Core.ElevationGuard.Verify(argv[i + 1], out var repairWhy))
                {
                    Core.AppLog.Warning("elevate", "拒绝未签名清单：" + repairWhy);
                    Environment.Exit(0);
                    return;
                }
                Services.SystemRepair.RunElevated(argv[i + 1]);
                Environment.Exit(0);
                return;
            }
        }

        // ── 开机启动项的提权助手（与上面同一个套路） ──
        //  「所有用户」级的启动项，启用状态位在 HKLM 下，普通权限写不动。
        //  ⛔ 同样必须在**最前面**接管：不建界面、不碰互斥体、不往托盘塞图标，干完就走。
        for (var i = 0; i < argv.Length - 1; i++)
        {
            if (!argv[i].Equals(Services.StartupItems.AdminSwitch, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!Core.ElevationGuard.Verify(argv[i + 1], out var startupWhy))
            {
                Core.AppLog.Warning("elevate", "拒绝未签名清单：" + startupWhy);
                Environment.Exit(0);
                return;
            }
            Services.StartupItems.ApplyElevated(argv[i + 1]);
            Environment.Exit(0);
            return;
        }

        // ── 虚拟内存（分页文件）的提权助手（自上游 dv1.2.0-insider1.8 移植） ──
        //  PagingFiles 在 HKLM 下，普通权限写不动；助手按清单写 REG_MULTI_SZ、重读校验、写回结果。
        for (var i = 0; i < argv.Length - 1; i++)
        {
            if (!argv[i].Equals(Services.PageFileService.AdminSwitch, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!Core.ElevationGuard.Verify(argv[i + 1], out var pageFileWhy))
            {
                Core.AppLog.Warning("elevate", "拒绝未签名清单：" + pageFileWhy);
                Environment.Exit(0);
                return;
            }
            Services.PageFileService.ApplyElevated(argv[i + 1]);
            Environment.Exit(0);
            return;
        }

        // ── 残留清理链路的无人值守体检（诊断用） ──
        // 见 Services/LeftoverDoctor.cs 顶部的说明。⛔ 同样必须在最前面接管：
        // 它要跑完就退出，不建窗口、不碰互斥体。
        for (var i = 0; i < argv.Length - 1; i++)
        {
            var isFull = argv[i].Equals(Services.LeftoverDoctor.FullSwitch, StringComparison.OrdinalIgnoreCase);
            var isScan = argv[i].Equals(Services.LeftoverDoctor.ScanSwitch, StringComparison.OrdinalIgnoreCase);
            if (!isFull && !isScan) continue;

            // ⛔⛔ 必须包一层 `Task.Run`：这里是构造函数的**启动线程**，
            //    直接 .GetAwaiter().GetResult() 等一个内部有 await 的方法，
            //    续体会被排回没人泵的消息队列 ⇒ 当场死锁。丢进线程池跑就没这个问题。
            var code = Task.Run(() => Services.LeftoverDoctor.RunAsync(argv[i + 1], isScan))
                           .GetAwaiter().GetResult();

            Environment.Exit(code);
            return;
        }

        // 离屏诊断（--resource-check）只借 Avalonia 加载 App.axaml 的资源字典，不开窗口。
        // ⛔ 必须在下面的单实例互斥体**之前**返回：否则这个短命进程会去"叫醒"正式实例，
        //    或者因为抢不到互斥体直接退出，自检结果根本打不出来。
        if (Program.OffscreenDiagnostic) return;

        // ⚠️ Avalonia 的全局 UI 线程异常事件挂在 Dispatcher 上（Application 本身没有），
        //    见 OnUnhandledException 的移植说明。这里在构造里就挂上，尽早生效。
        Dispatcher.UIThread.UnhandledException += OnUnhandledException;

        // ⛔ 另外三个全局钩子（对齐上游的打点采纳）：
        //   只挂 UI 线程的 UnhandledException 有个巨大盲区 —— **非 UI 线程崩了连 crash.log 都不留**，
        //   而"应用突然自己消失了"恰恰是最需要日志的那类问题。
        //   三个各有各的盲区：AppDomain = 非 UI 线程的终止级异常；UnobservedTask = 后台 Task 静默失败；
        //   ProcessExit = 正常终止的终局标记（反过来说，"最后一行不是它"就说明上次是被杀/崩的）。
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;

        // 让每条异常日志自动带上"当时在哪一页、窗口多大"（Core 层不引用 Pages 层，所以用委托注入）
        Core.AppLog.ContextProvider = CurrentScene;

        // 单实例。这个命名的互斥体同时也是安装程序 [Setup] AppMutex 用的名字 —— 装/升级时 Inno 靠它
        // 判断"应用还在跑"，所以进程活着期间必须一直持有，不能释放。
        var mutex = new Mutex(initiallyOwned: true, Core.ShellConfig.MutexName, out var isFirstInstance);

        if (isFirstInstance)
        {
            _instanceMutex = mutex;
            TryCreateActivateSignal();
            return;
        }

        // ═══════════════════════════════════════════════════════════════════════
        //  已经有一个实例在跑 —— 来的是"用户又点了一次图标"
        //
        //  ⛔ 这条路径先后写错过两版，必须记下来：
        //
        //     第一版：一句 Environment.Exit(0)。界面、提示、日志全无。
        //     第二版：敲一下"叫醒"事件，然后**看互斥体还在不在**决定退不退。
        //             看似合理，实则致命 —— 互斥体只证明"对方进程活着"，
        //             **完全不证明"对方看得见界面"**。
        //
        //             实机日志里那个 PID=4040 就是这种僵尸：启动后
        //             活了一整天、常驻内存只剩 4MB、主窗口从头到尾没露过面。它把之后
        //             **每一次**双击都吃掉了，每次都静默退出 3 秒 ——
        //             用户看到的就是「控制台几秒就没了 / 双击没反应 / 界面不出来」，
        //             而真相是：当晚那 8 次启动，界面一次都没有被真正启动过。
        //
        //  现在改成：以「对方有没有一个看得见的主窗口」为唯一判据。
        //     看得见 → 正常唤醒，本实例退出（绝大多数情况，和以前一样）。
        //     看不见 → 判定僵尸，结束它、由本实例接管启动。用户双击就一定能用上程序。
        // ═══════════════════════════════════════════════════════════════════════
        mutex.Dispose();

        // 这次启动如果是**被链接唤起的**（浏览器 / 文档里点了 csh://…，需求 1:18），
        // 先把链接留给正在跑的那个实例 —— ⚠️ 必须在敲事件**之前**写，否则对方醒来时信箱还是空的。
        try
        {
            if (Services.AppLinks.ExtractFromCommandLine() is { Length: > 0 } incoming)
            {
                Services.AppLinks.Queue(incoming);
                _startupLinkHandedOff = true;   // 已交给对方，本进程不再处理这条链接
                Core.AppLog.Info("links", "链接转交｜目标=运行中实例｜链接=" + incoming);
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("links", "转交链接｜目标=运行中实例", ex);
        }

        // 右键菜单（自上游 dv1.2.4 移植，B3）：应用已经在跑时，把「要打开的文件」交给现有实例，
        // 别让参数白丢 —— 否则右键打开 zip / md / 图片只会把主窗口叫出来，目标被静默丢掉。
        // ⚠️ 同样必须在敲事件之前写：对方醒来时信箱得已经就位。
        try
        {
            if (CaptureShellTargetFromCommandLine() is { } pending)
            {
                Services.ShellTargetQueue.Write(pending.Kind, pending.Path);
                Core.AppLog.Info("shell", $"右键目标转交｜目标=运行中实例｜{pending.Kind} {pending.Path}");
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("shell", "转交右键目标｜目标=运行中实例", ex);
        }

        var shouldExit = ResolveSingleInstanceConflict();
        Core.AppLog.Debug("links", $"单实例判定完成｜shouldExit={shouldExit}｜exitReason={_exitReason}");
        if (shouldExit)
        {
#if CSH_CONSOLE
            // Environment.Exit 不执行 finally，收尾代码会被整个跳过 ——
            // 退出原因必须在这里显式说出来，并且停住窗口，否则控制台跟着一起消失，死无对证。
            Platform.DiagConsole.NoteExit(_exitReason);
            Platform.DiagConsole.Pause();
#endif
            Environment.Exit(0);
            return;
        }

        // 僵尸已经清掉了 —— 踏踏实实重新抢一次互斥体（等它真正释放出来再拿）。
        for (var i = 0; i < 50; i++)
        {
            var m = new Mutex(initiallyOwned: true, Core.ShellConfig.MutexName, out var first);
            if (first)
            {
                _instanceMutex = m;
                break;
            }
            m.Dispose();
            Thread.Sleep(100);
        }

        // ⛔ 5 秒都没抢到 ⇒ 另一个实例在这期间抢先启动了。绝不能继续往下走：
        //    没有互斥体护体，两个实例会同时建托盘、同时监听热键、共用同一份设置文件。
        if (_instanceMutex is null)
        {
            _exitReason = "检测到另一个 ClassSoftwareHub 实例正在启动，本程序将退出。"
                        + "如果没有看到窗口，请稍后重新运行，或在任务管理器中结束 ClassSoftwareHub.exe 后再试。";
            Core.AppLog.Warning("single", "互斥体重抢失败｜尝试=50 次／5 秒｜处置=按已有实例处理并退出");
            Platform.PortLog.Step("单实例: 重抢互斥体失败，退出");

#if CSH_CONSOLE
            Platform.DiagConsole.NoteExit(_exitReason);
            Platform.DiagConsole.Pause();
#endif
            Environment.Exit(0);
            return;
        }

        TryCreateActivateSignal();
    }

    private static Mutex? _instanceMutex;

    /// <summary>第一个实例监听用的"叫醒"事件。</summary>
    private static EventWaitHandle? _activateSignal;

    /// <summary>
    /// 本次启动带进来的应用链接（<c>csh://…</c>，需求 1:18）。
    /// <para>
    /// 由 <see cref="Services.AppLinks.ExtractFromCommandLine"/> 在启动时填好，
    /// 等主窗口画出第一帧（<c>MainWindow.OnFirstActivated</c>）才取走执行 ——
    /// 早了 Shell 里的 Frame 还没就绪，<c>NavigateTo</c> 会落到首页。
    /// </para>
    /// </summary>
    private static string? _startupLink;

    /// <summary>
    /// 本次启动的链接已经**转交给运行中实例**。
    ///
    /// <para>
    /// ⚠️ 2026-12-11（实测 bug）：单实例冲突时，本进程先把链接写进队列转交，
    /// 但随后 <c>ResolveSingleInstanceConflict()</c> 可能判定"对方是僵尸、本进程接管"，
    /// 于是不退出、继续启动流程，并且再次调用 <c>ExtractFromCommandLine()</c> 把**同一个链接**
    /// 填进 <see cref="_startupLink"/> —— 结果本进程自己也处理了一遍链接，
    /// 而队列文件留在原地直到 30 秒后过期。用户看到的是"点链接后界面没跳/跳错"。
    /// 这个标记让"已转交"的链接即便本进程接管也不会再被处理一次。
    /// </para>
    /// </summary>
    private static bool _startupLinkHandedOff;

    /// <summary>取走本次启动带的链接（取一次即清空，免得重启窗口时重复跳转）。</summary>
    public static string? TakeStartupLink()
    {
        var link = _startupLink;
        _startupLink = null;
        return link;
    }

    /// <summary>
    /// 资源管理器右键菜单的一次性入口（自上游 dv1.2.3-insider1.1 移植）。
    ///
    /// <para>
    /// <see cref="Services.ShellMenu"/> 写进注册表的是
    /// <c>"csh.exe" --qr "%1"</c> / <c>--hash</c> / <c>--color</c> / <c>--ghost</c> / <c>--md</c> 这几条。
    /// 它们都是「针对一个文件开一扇独立窗」，不该把主界面拉出来盖住资源管理器。
    /// </para>
    ///
    /// <para>
    /// ⚠️ 一律推到首帧之后再执行：窗口在建主界面的过程中抢焦点，用户会看到
    /// 主界面闪一下又被压下去。
    /// </para>
    /// </summary>
    private static void ScheduleShellMenuEntry()
    {
        string? switchName = null;

        try
        {
            var argv = Environment.GetCommandLineArgs();

            // 只认第一个出现的开关；后面的第一个非开关参数当文件路径
            foreach (var arg in argv)
            {
                var normalized = arg.Trim().ToLowerInvariant();
                if (normalized is "--qr" or "--hash" or "--color" or "--ghost" or "--md")
                {
                    switchName = normalized;
                    break;
                }
            }

            if (switchName is null) return;

            // 开关之后第一个存在的东西当目标路径（右键菜单总是把它放在最后，带引号）
            string? target = null;
            for (var i = 0; i < argv.Length; i++)
            {
                if (!argv[i].Trim().Equals(switchName, StringComparison.OrdinalIgnoreCase)) continue;

                for (var j = i + 1; j < argv.Length; j++)
                {
                    var candidate = argv[j].Trim().Trim('"');
                    if (candidate.Length == 0 || candidate.StartsWith("--", StringComparison.Ordinal)) continue;
                    target = candidate;
                    break;
                }

                break;
            }

            if (target is null) return;

            Core.AppLog.Info("shell", $"右键菜单入口｜动作={switchName}｜目标={target}");
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("shell", "解析右键菜单启动参数", ex);
            return;
        }

        var action = switchName;
        var path = Environment.GetCommandLineArgs()
            .SkipWhile(a => !a.Trim().Equals(action, StringComparison.OrdinalIgnoreCase))
            .Skip(1)
            .Select(a => a.Trim().Trim('"'))
            .FirstOrDefault(a => a.Length > 0 && !a.StartsWith("--", StringComparison.Ordinal));

        if (path is null) return;

        DispatcherTimer.RunOnce(() =>
        {
            try
            {
                // kind 归一成不带横杠的形式（"qr"/"md"/…），与 ShellTargetQueue 存的一致
                HandleShellTarget(action.TrimStart('-'), path);
            }
            catch (Exception ex)
            {
                Core.AppLog.Exception("shell", ex, $"右键菜单动作失败｜动作={action}");
            }
        }, TimeSpan.FromMilliseconds(600));
    }

    /// <summary>
    /// 按 kind 处理右键文件目标（自上游 ShellLauncher.Open 的语义移植，B3）。
    ///
    /// <para>
    /// 两条路共用：<b>①</b> 本次启动参数直接带的（<see cref="ScheduleShellMenuEntry"/>）；
    /// <b>②</b> 应用已运行时第二实例经 <see cref="Services.ShellTargetQueue"/> 转交来的
    /// （<see cref="StartActivateListener"/>）。一律开独立窗口，不经过主界面导航；
    /// <c>ghost</c> 例外 —— 幽灵文件清理是主窗口里的一页，不是独立小窗。
    /// </para>
    /// </summary>
    private static void HandleShellTarget(string kind, string path)
    {
        switch (kind)
        {
            case "qr":
                Views.QrShareWindow.Show(path);
                break;

            case "md":
                // 自上游 dv1.2.5-insider1.1 对齐（2026-12-19）：.md 打开统一走 Markdown 工作台，
                // 与导航/侧边栏/托盘同一入口；旧写作窗不再作为默认。
                Views.MarkdownStudioWindow.Show(null, path);
                break;

            case "hash":
                Views.HashCheckWindow.ShowWithFile(path);
                break;

            case "color":
                Views.ImageColorWindow.ShowWithFile(path);
                break;

            case "ghost":
                // 幽灵文件清理要扫整个盘，不是单个文件 —— 拉出主界面并跳到该页更合适
                MainWindow?.OpenToolSettings(typeof(Pages.GhostFilePage));
                break;

            default:
                Core.AppLog.Warn("shell", "认不出的右键目标类型：" + kind);
                break;
        }
    }

    /// <summary>
    /// 从命令行解析右键菜单目标（<c>--md/--color/--qr/--hash/--ghost</c> + 文件路径），
    /// 自上游 dv1.2.4 的 <c>CaptureShellTarget</c> 移植（B3）。
    ///
    /// <para>
    /// 用于<b>第二实例</b>：应用已经在跑时用户又右键打开了一个文件，
    /// 把解析结果交给 <see cref="Services.ShellTargetQueue"/> 转交，别让参数白丢。
    /// 目标必须是真实存在的文件或目录（幽灵文件清理针对文件夹，其余几项针对文件 —— 两种都要认）。
    /// </para>
    /// </summary>
    private static (string Kind, string Path)? CaptureShellTargetFromCommandLine()
    {
        var argv = Environment.GetCommandLineArgs();

        for (var i = 0; i < argv.Length - 1; i++)
        {
            var kind = argv[i].ToLowerInvariant() switch
            {
                "--md" => "md",
                "--color" => "color",
                "--qr" => "qr",
                "--hash" => "hash",
                "--ghost" => "ghost",
                _ => null,
            };

            if (kind is null) continue;

            var path = (argv[i + 1] ?? "").Trim().Trim('"');

            if (path.Length == 0
                || (!File.Exists(path) && !Directory.Exists(path))) continue;

            Core.AppLog.Info("shell", $"右键菜单打开：{kind} {path}");
            return (kind, path);
        }

        return null;
    }

    /// <summary>
    /// 本次启动要不要走初次配置（OOBE，自上游 dv1.2.0-insider1.8 移植）。
    /// 由 <see cref="OnFrameworkInitializationCompleted"/> 在读出存档后置位，
    /// 之后一直有效到 <see cref="EndOobeAndShowMainWindow"/>。
    /// <para>
    /// ⚠️ 隐藏式启动（<c>--minimized</c> / <c>--palette</c>）不会置位：那两种启动本来就是
    /// "主窗口别露脸"，压一扇欢迎窗上去等于把用户从托盘里拽出来。此时**不动** OobeState，
    /// 还是 Pending，下次正常启动接着问。
    /// </para>
    /// </summary>
    private static bool _oobePending;

    /// <summary>
    /// 主窗口要不要把 Shell 初始化推迟到初次配置结束。
    /// ⚠️ 只有"这次真的会弹向导"才为真 —— 新装带 <c>--minimized</c> / <c>--palette</c> 时
    /// <see cref="_oobePending"/> 仍是 true 但向导不弹，那种情况不能推迟，否则 Shell 永远是空的。
    /// </summary>
    internal static bool ShellDeferredForOobe { get; private set; }

    /// <summary>
    /// 这一趟启动是「下载完成后自动安装」装完由安装包拉回来的（自上游 1.2.4 移植）：
    /// 主窗口只进托盘、不抢前台 —— 用户没点过任何按钮，别把窗口顶到他脸上。
    /// 标记只认一次（启动早期由 <see cref="Services.Updating.UpdateFlow.ConsumeTrayRelaunchFlag"/> 吃掉），
    /// 用户手动再开应用时恢复正常。
    /// </summary>
    internal static bool RelaunchToTray { get; private set; }

    /// <summary>建"叫醒"事件。建不出来（极罕见）只是丢掉这条兜底路径，不影响启动。</summary>
    private static void TryCreateActivateSignal()
    {
        try
        {
            _activateSignal = new EventWaitHandle(
                initialState: false, EventResetMode.AutoReset, Core.ShellConfig.ActivateEventName);
        }
        catch (Exception ex)
        {
            _activateSignal = null;
            Core.AppLog.Catch("single", "创建唤醒事件", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>上一次"为什么退出"的原因。给诊断控制台 <c>NoteExit</c> 用。</summary>
    private static string _exitReason = "检测到已有 ClassSoftwareHub 实例正在运行。";

    /// <summary>
    /// 本实例该不该退出 —— 单实例冲突的全部决策都在这里。
    ///
    /// 返回 <c>true</c>  = 对方是好好的（或刚启动、值得再等），本实例退出。
    /// 返回 <c>false</c> = 对方是「进程活着但界面永远不显示」的僵尸，已经清掉了，本实例接管启动。
    ///
    /// ⚠️ 判据是「**对方有没有一个看得见的主窗口**」，绝不是「互斥体还在不在」。
    ///    这是这次修复的全部要点 —— 详见构造函数里那段说明。
    /// </summary>
    private static bool ResolveSingleInstanceConflict()
    {
        var name = Process.GetCurrentProcess().ProcessName;

        // 1) 先敲门：请现有实例把主窗口亮出来。
        //    --takeover 时跳过这步，直接进入"拿不出窗口就清场"。
        if (!Program.ForceTakeover) KnockExistingInstance();

        // 2) 最多等 6 秒，反复确认对方到底有没有把主窗口露出来。
        //    ⚠️ 这段必须放在**带超时的后台线程**上跑：
        //       枚举别的进程的窗口走的是 P/Invoke（EnumWindows / GetWindowRect），
        //       对面如果是个**挂死**的进程，这些调用有可能卡住不返回 ——
        //       单实例判定卡在这儿，用户看到的就是"双击后毫无反应"，和要修的毛病一样糟。
        //       超时一律按"拿不出窗口"处理（僵尸），这是安全的那一侧。
        if (WaitForVisibleWindowOrExit(name, 6000)) return true;

        // 3) 对方占着互斥体整整 6 秒，却始终拿不出一个看得见的主窗口。
        //    先给「老机器启动慢」留余地：进程刚起来没多久就别急着杀。
        if (!Program.ForceTakeover && Platform.WindowProbe.SiblingStartedWithin(name, TimeSpan.FromSeconds(20)))
        {
            _exitReason = "检测到另有一个 ClassSoftwareHub 正在启动中（进程刚起来不到 20 秒），已向它发出唤醒请求。"
                        + "请再等几秒；如果界面一直不出来，重新运行本程序即可 —— 新版会自动清理掉卡住的实例。";
            return true;
        }

        // 4) 判定僵尸 → 结束它，本实例接管。
        Platform.PortLog.Step("单实例: 现有实例活着但主窗口始终不可见 → 判定为僵尸，开始清理");

        if (!Platform.WindowProbe.TrySiblingPids(name, out var siblings))
        {
            _exitReason = "检测到一个没有界面的 ClassSoftwareHub 实例，但无法读取进程列表（权限不足）。"
                        + "请打开任务管理器，结束所有 ClassSoftwareHub.exe，然后再运行本程序。";
            WarnUser(_exitReason);
            return true;
        }

        var killed = 0;
        var failed = new List<string>();
        foreach (var pid in siblings)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                p.Kill();
                p.WaitForExit(3000);
                killed++;
                Platform.PortLog.Step($"单实例: 已结束卡住的实例 PID={pid}");
            }
            catch (Exception ex)
            {
                failed.Add($"PID={pid}（{ex.GetType().Name}）");
            }
        }

        if (failed.Count > 0)
        {
            // 没权限清掉 → 别硬撑，给一句人能照做的话，别让程序静默消失。
            _exitReason = "检测到一个卡住的 ClassSoftwareHub 实例（进程活着但界面不显示），"
                        + "但本程序没有权限结束它：" + string.Join("、", failed)
                        + "。请打开任务管理器，结束所有 ClassSoftwareHub.exe，然后再运行本程序。";
            WarnUser(_exitReason);
            return true;
        }

        if (killed > 0)
        {
            Platform.PortLog.Step($"单实例: 僵尸实例已清理（{killed} 个）—— 本次以干净状态启动");
            return false;
        }

        // 一个都没杀到、也没报错 → 它们刚好在枚举与结束之间自己退了
        return true;
    }

    /// <summary>
    /// 在后台线程上轮询：现有实例是不是**要么自己退了、要么把主窗口露出来了**。
    ///
    /// 返回 <c>true</c> = 两者之一成立（本实例该退出）。
    /// 返回 <c>false</c> = 超时，或者探测线程被对面的挂死进程卡住 —— 一律按"僵尸"处理。
    ///
    /// 为什么要专门起线程：见调用点的说明（对面挂死时 EnumWindows/GetWindowRect 可能不返回）。
    /// </summary>
    private static bool WaitForVisibleWindowOrExit(string processName, int timeoutMs)
    {
        var ok = false;
        using var done = new ManualResetEventSlim(false);

        var probe = new Thread(() =>
        {
            try
            {
                var deadline = Environment.TickCount64 + timeoutMs;
                while (Environment.TickCount64 < deadline)
                {
                    // ⛔ 枚举失败（权限等）不等于"对方已退出"：当成退出会让僵尸还在时本实例静默消失。
                    if (!Platform.WindowProbe.TrySiblingPids(processName, out var siblings))
                    {
                        Thread.Sleep(100);
                        continue;
                    }

                    if (siblings.Count == 0) { ok = true; break; }                            // 对方自己退了
                    if (Platform.WindowProbe.HasVisibleMainWindow(siblings)) { ok = true; break; }  // 界面看得见
                    Thread.Sleep(100);
                }
            }
            catch { /* 探测本身出问题 → 保持 ok=false，按僵尸处理 */ }
            finally { try { done.Set(); } catch { } }
        })
        {
            IsBackground = true,          // 万一真被卡住，绝不能拖住进程退出
            Name = "csh-single-probe",
        };

        probe.Start();
        done.Wait(timeoutMs + 1500);      // 线程卡住时这里到点就返回，不死等
        return ok;
    }

    /// <summary>
    /// 敲一下"叫醒"事件，请已经在跑的那个实例把主窗口亮出来。
    /// 敲不敲得响都不影响后面的判据 —— 最终看的是"窗口有没有出现"。
    /// </summary>
    private static void KnockExistingInstance()
    {
        var name = Core.ShellConfig.ActivateEventName;

        // 第一个实例理论上可能还卡在启动途中（事件还没建出来），给它几秒。
        for (var attempt = 0; attempt < 30; attempt++)
        {
            try
            {
                using var handle = EventWaitHandle.OpenExisting(name);
                handle.Set();
                return;
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                Thread.Sleep(100);
            }
            catch (Exception ex)
            {
                // 打不开又不是"不存在"（多半是权限）→ 放弃敲门，交给窗口判据决定
                Core.AppLog.Catch("single", "打开唤醒事件", ex, Core.LogLevel.Debug);
                return;
            }
        }
    }

    /// <summary>
    /// 在 GUI 版里也必须把话说到 —— 单实例冲突是"双击了但什么都没发生"的头号原因，
    /// 让程序静默退出等于又把用户推回猜谜。
    /// </summary>
    private static void WarnUser(string message)
    {
#if CSH_CONSOLE
        // 控制台版：调用方紧接着会 NoteExit + Pause 把内容呈现出来，
        // 这里再弹系统对话框反而会挡住控制台，所以只交给控制台。
        _ = message;
#else
        try
        {
            MessageBoxW(IntPtr.Zero, message, "ClassSoftwareHub", MB_OK | MB_ICONWARNING | MB_SETFOREGROUND);
        }
        catch { }
#endif
    }

    /// <summary>
    /// 给主窗口用的"必须让用户看到"的提示（托盘挂不上、关闭不生效这类）。
    /// 与单实例冲突共用同一个 MessageBox，避免各写一套 P/Invoke。
    /// </summary>
    internal static void WarnUserVisible(string message) => WarnUser(message);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW")]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    private const uint MB_OK = 0x00000000;
    private const uint MB_ICONWARNING = 0x00000030;
    private const uint MB_SETFOREGROUND = 0x00010000;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        // 初次配置（OOBE）到底该不该弹，**必须在 Load 之前**取这个事实。
        // ⛔ 不要改成 Load 之后再 File.Exists：Load 里的数据整备（新用户补侧边栏模块等）会 Save，
        //    一 Save 文件就存在了，"这是新装"这个事实当场丢失，OOBE 永远弹不出来。
        var hadSettingsFile = System.IO.File.Exists(Settings.FilePath);

        // 对应原版 OnLaunched：先读设置，再建主窗口。
        Settings.Load();

        // 调试预览：--oobe-preview 强制预览一次向导，不写 OobeState、不应用设置。
        // ⚠️ 原版只在 DEBUG 构建里有；移植版 Release 也留着（不写任何设置，跑完即退）。
        var previewOobe = Environment.GetCommandLineArgs().Any(a =>
            a.Equals("--oobe-preview", StringComparison.OrdinalIgnoreCase));

        // 两种要弹：① 新装（存档本来就不存在）；② 上次配到一半没走完（Pending）。
        // 升级上来的老用户存档在、但这个字段是 Unknown → 不弹，也不写盘（免得白改一次用户文件）。
        if (previewOobe)
        {
            _oobePending = true;
        }
        else if (!hadSettingsFile || Settings.Current.OobeState == Services.OobeStates.Pending)
        {
            Settings.Current.OobeState = Services.OobeStates.Pending;
            Settings.Save();                 // 立刻落盘：之后就算被强杀，下次仍认得出"没走完"
            _oobePending = true;
        }

        // 设置里选了「下次启动时安装」：在创建任何界面之前把待装包装掉（自上游 1.2.4 移植）。
        // 返回 true = 已安排安装并结束进程，后面不用再建窗口。
        // ⛔ 首次运行的引导流程里不做 —— 那会儿还没有"下次启动"这回事。
        //
        // ⛔⛔ 必须包一层 Task.Run，与上面 LeftoverDoctor 那条同一个理由（见 143-145 行）：
        //    这里是框架生命周期回调，跑在**还没有消息泵的启动线程**上；直接同步等一个内部
        //    有 await 的方法，续体会被排回没人泵的队列 ⇒ 当场死锁（表现为黑窗口、日志停在
        //    "构造函数"之后再无下文）。而且下面 VerifyPendingPackageAsync 要给 100 MB+ 的
        //    安装包算 MD5/SHA256，在机械盘教室机上光这一步就够卡住启动好几秒。
        //    丢进线程池跑，等待期间 UI 线程是空闲的，不会自锁。
        if (!_oobePending
            && Task.Run(() => Services.Updating.UpdateFlow.TryInstallOnNextLaunchAsync())
                   .GetAwaiter().GetResult())
        {
            return;
        }

        // 数据目录分区（自上游 dv1.1.3 会话化体系）：
        //   ① LegacyCleanup 收掉旧结构遗留在根上的死文件（旧素材副本 / 旧日志 / 调试 dump）；
        //   ② LogHome 把上一版「按模块平铺的 logs\*.log」归档成 _legacy-{日期}，再定下本次运行的会话目录
        //      （logs\{启动时间}\，见 AppLog.Dir）；
        //   ③ CacheHome.Ensure 定下本次运作用的版本缓存目录（cache\{版本}-{…}\）。
        // 尽早跑 —— 后面任何模块一写日志就落进本次会话目录了。
        try
        {
            Services.LegacyCleanup.Run();
            Services.LogHome.MigrateLegacy();
            Services.LogHome.Ensure();
            Services.CacheHome.Ensure();
            // ⚠️ 原版这里还调 EmbeddedAssets.MigrateLegacyCache()（把旧版堆在**数据根目录**的
            //    图片/图标搬进 cache\）。自上游 dv1.1.3 起这套搬迁已并进 LegacyCleanup.Run()：
            //    旧素材直接收掉即可（下一次用到会重新解包进 cache\{版本}\），不必再搬。
        }
        catch { /* 迁移失败不影响启动，文件留在原地 */ }

        // 设备标识预热：Win10+ 要激活一次 WinRT 工厂（会加载 combase，毫秒级），
        // Win7 只读注册表与卷序列号。放后台线程，别顶到首帧；
        // 预热失败也不要紧 —— 首次发请求时惰性再算一次。
        _ = System.Threading.Tasks.Task.Run(Shared.Backend.DeviceIdentity.WarmUp);

        // 共享层的联网后端要建"带鉴权"的客户端；两个仓库的鉴权类名不同，由这里一行装进来。
        Shared.SharedHost.AuthWrapper =
            static inner => new Services.License.ClientAuthHandler { InnerHandler = inner };

        // 共享层的后台轮询（教室喊话）收到消息要回 UI 线程才能建窗口。
        // Avalonia 的 Dispatcher.UIThread 在 Application 初始化后始终可用，Post 本身线程安全。
        Shared.SharedHost.UiPost = static action => Avalonia.Threading.Dispatcher.UIThread.Post(action);

        // 共享层要读的那几项设置：它不认识 App（两侧是不同的类），由这里装一个"每次现取"的取数委托。
        // ⚠️ 必须现取，不能在这里算一份快照存进闭包 —— 用户改了设置要立刻生效，重启才生效就是 bug。
        Shared.SharedConfig.Provider = static () =>
        {
            var s = Settings.Current;
            return new Shared.SharedSettings
            {
                AnnounceEnabled = s.AnnounceEnabled,
                AnnounceIntervalSec = s.AnnounceIntervalSec,
                AnnounceQuietMode = s.AnnounceQuietMode,
                AnnounceSpeakText = s.AnnounceSpeakText,
                DownloadFolder = s.DownloadFolder,
                GithubDownloadRoute = s.GithubDownloadRoute,
                InstallerKeepCount = s.InstallerKeepCount,
                UpdatePendingPath = s.UpdatePendingPath ?? "",
            };
        };

        // 崩溃转储的启动状态在这里才落盘，不在 Program.Main 的 CrashDump.Init 里 ——
        // 本方法只有「确认是第一实例」才会走到，提前写会把会话目录建在第二实例的路径上。
        // 详见 CrashDump.Init 的注释。
        Platform.CrashDump.LogStartupStatus();

        // 异常日志的"现场"描述：当时在哪一页（Core 层不反依赖 Pages 层，走委托注入）。
        Core.AppLog.ContextProvider = () =>
        {
            try
            {
                return "页 " + Pages.ShellPage.CurrentTag;
            }
            catch { return ""; }
        };
        // UI 线程卡死看门狗：现场「偶尔无响应、等一会儿自己好了」不抛异常，现有三个全局
        // 异常钩子一个字都抓不到。这里在后台线程反向探活 UI 线程的排队延迟，
        // 超过阈值就把「卡了多久 + 当时在哪一页 + GC/线程池读数」写进日志。
        // ⚠️ 必须排在 ContextProvider 装配之后 —— 它靠它记录卡在哪一页。
        Platform.HangWatchdog.Start();
        Platform.HangWatchdog.RunSelfTestIfRequested(Environment.GetCommandLineArgs());

        Telemetry = new NoopTelemetryService(Settings);
        Telemetry.Track("app_launch", new Dictionary<string, object?>
        {
            ["shellVersion"] = Core.ShellConfig.ShellVersion,
            // ⛔ 不用 Environment.OSVersion 判版本（见 OsInfo），这里只是埋点，取真实内核版本更准
            ["osBuild"] = Platform.OsInfo.Version.Build
        });

        // TLS 口径留痕：Win7 上「检查更新/投稿永远网络错误」最常见的原因就是系统默认协议没开 TLS 1.2。
        // 全工程出网客户端都走 Core.HttpTls（显式指定协议），这里把实际配置写进日志，方便对账。
        Core.AppLog.Info("net", "出网 TLS｜" + Core.HttpTls.Describe()
            + "｜系统分支=" + (Platform.OsInfo.IsWindows7 ? "Win7" : "Win10+"));

        // Win7 系统 DPI 缩放补齐：Avalonia 11.2.8 在 Win7 上不会读系统 DPI，
        // RenderScaling 永远 1.0，导致界面字号/尺寸与系统不一致（文字看着发虚）。
        // 必须在第一扇窗口创建之前挂好，这里正好是位置。
        Platform.Win7Dpi.Install();

        // 弹出层（下拉菜单等）在深色模式下会露白边 —— 在无 DWM 合成的机器上，
        // 弹窗窗口没有逐像素透明度，圆角之外那圈露出的是窗口自己的白底。
        // 修复必须在任何弹窗出现之前挂好（设置页那个主题下拉框首帧就要用到）。
        Platform.PopupSurfaceFix.Install();
        Platform.PopupSurfaceFix.LogDecision();

        // 本次启动是否要把主窗口的显示/外壳初始化推迟到初次配置结束（下面桌面生命周期里定）。
        var deferForOobe = false;

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // ⚠️ 软件 gamma 调光是**系统级**状态（改的是显卡输出查找表，不属于本进程）——
            //    程序退出时必须还原，否则用户关掉程序之后屏幕还一直暗着，只能重启才恢复。
            desktop.Exit += (_, _) =>
            {
                try { Services.BrightnessService.RestoreGamma(); } catch { }

                // 停止卡死看门狗：Dispatcher 关掉之后再 Post 只会一直抛异常空转，
                // 而且退出阶段本来就有正常等待（关窗、释放 WebView2），不该报成卡死。
                try { Platform.HangWatchdog.Stop(); } catch { }

                // 停止置顶守卫：摘掉 WinEvent 钩子与定时器，别让退出阶段还在改窗口层级。
                try { Services.TopmostGuard.Stop(); } catch { }
            };

            // 侧边栏「未钉住时点别处收起」的触摸路径：触摸走 WM_POINTER，不会置 VK_LBUTTON，
            // 只能靠进程内每个窗口的按下通知（见 ToolSidebarWindow.TrackWindowForOutsideClick）。
            // 必须在主窗口创建之前挂好，否则第一扇窗口就漏了。
            try
            {
                Window.WindowOpenedEvent.AddClassHandler<Window>(
                    (w, _) => Views.ToolSidebarWindow.TrackWindowForOutsideClick(w));
            }
            catch (Exception ex)
            {
                Core.AppLog.Catch("sidebar", "注册窗口鼠标按下钩子", ex, Core.LogLevel.Debug);
            }

            // 置顶守卫（2026-12-06 上游 dv1.2.3-insider1.5 移植）：
            // 启动时按设置上电；每扇侧边栏窗口打开就登记、关闭就摘掉。
            // 上游把 Track/Untrack 挂在 ToolSidebarWindow 构造里；本仓库该文件不归本次改动碰，
            // 这里走与上面 TrackWindowForOutsideClick 相同的类处理器路子等价接线。
            // 主窗口不登记：本仓库主窗口固定不置顶（2026-12-05），与上游「守卫只管侧边栏」一致。
            try
            {
                Services.TopmostGuard.Apply(Settings.Current.TopmostGuardMode);

                Window.WindowOpenedEvent.AddClassHandler<Views.ToolSidebarWindow>(
                    (w, _) =>
                    {
                        try
                        {
                            var hwnd = Platform.Backdrop.TryGetHwnd(w);
                            if (hwnd != IntPtr.Zero) Services.TopmostGuard.Track(hwnd);
                        }
                        catch (Exception ex)
                        {
                            Core.AppLog.Catch("topmost-guard", "登记侧边栏窗口", ex, Core.LogLevel.Debug);
                        }
                    });
                Window.WindowOpenedEvent.AddClassHandler<Views.ToolSidebarWindow>(
                    (w, _) => w.Closed += (_, _) =>
                    {
                        try { Services.TopmostGuard.Untrack(Platform.Backdrop.TryGetHwnd(w)); } catch { }
                    });
            }
            catch (Exception ex)
            {
                Core.AppLog.Catch("topmost-guard", "初始化置顶守卫", ex, Core.LogLevel.Debug);
            }

            // 本次启动是不是"故意不露脸"（开机最小化 / 只开工具浮窗）。放这么前是因为它同时决定
            // 初次配置要不要弹、主窗口要不要立刻显示。
            // 「下载完成后自动安装」重启回来的这一趟也算（自上游 1.2.4 移植）：
            // 标记只认一次，用户手动再开应用时恢复正常。
            RelaunchToTray = Services.Updating.UpdateFlow.ConsumeTrayRelaunchFlag();

            var startupHidesWindow = RelaunchToTray
                || Environment.GetCommandLineArgs().Any(a =>
                    a.Equals("--minimized", StringComparison.OrdinalIgnoreCase) ||
                    a.Equals("--palette", StringComparison.OrdinalIgnoreCase));

            // ⛔ 初次配置（自上游 dv1.2.0-insider1.8 移植）：主窗口**只建不显示**，等 OOBE 走完再亮出来。
            //    顺序是「先配置、再出主界面」，不是以前那样两扇窗同时出现。
            //    ⚠️ 建窗不能省：托盘、csh:// 协议注册、右键钩子、后台巡检全挂在 MainWindow 身上。
            deferForOobe = _oobePending && !startupHidesWindow;
            ShellDeferredForOobe = deferForOobe;
            Platform.PortLog.Step("App: 开始构造主窗口");
            // 提前触发构建身份判定：启动日志里留一行「官方 / 社区」，排障时不用猜用户装的是哪个包
            var swStartup = System.Diagnostics.Stopwatch.StartNew();
            _ = Core.BuildIdentity.BuildId;
            Platform.PortLog.Step($"启动计时: BuildIdentity 完成 = {swStartup.ElapsedMilliseconds} ms");
            try
            {
                swStartup.Restart();
                MainWindow = new MainWindow();
                Platform.PortLog.Step($"启动计时: new MainWindow() 完成 = {swStartup.ElapsedMilliseconds} ms");

                // ⚠️ 等向导的那一轮**先别交给 Avalonia**：框架在 OnFrameworkInitializationCompleted
                //    返回后会把这个窗口直接 Show 出来，向导就被压在主界面底下了。
                //    向导收尾时（EndOobeAndShowMainWindow）再交给框架并 Show。
                if (!deferForOobe) desktop.MainWindow = MainWindow;

            // 开发/自测：--vkbd-test 直接摊开自绘虚拟键盘（核对透明度/圆角/键帽用）
        if (Environment.GetCommandLineArgs().Any(a => a.Equals("--vkbd-test", StringComparison.OrdinalIgnoreCase)))
            Views.VirtualKeyboardWindow.Toggle();

        // 开发/自测：--panel-test 直接打开「课件续页」面板页（截图核对样式用）
            if (Environment.GetCommandLineArgs().Any(a => a.Equals("--panel-test", StringComparison.OrdinalIgnoreCase)))
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    try { MainWindow?.Shell.NavigateToTool(typeof(Pages.Tools.PptResumePage)); }
                    catch (Exception ex) { Core.AppLog.Catch("panel", "自测打开面板页", ex, Core.LogLevel.Debug); }
                }, Avalonia.Threading.DispatcherPriority.Background);
            }

                Platform.PortLog.Step("App: 主窗口对象构造完成（接下来交给 Avalonia 显示）");
            }
            catch (Exception ex)
            {
                // ⚠️⚠️ 这条路径从前是**完全静默**的，而且它恰好能解释「侧边栏有、主界面不出来」：
                //     · 侧边栏是在 MainWindow 构造函数的**前段**（InitTray）挂上去的，所以它还活着；
                //     · 主窗口构造若在中后段抛异常，整个窗口对象就废了，永远不会显示；
                //     · Release 下 Dispatcher 会把 UI 线程异常标记为 Handled —— 进程继续跑，
                //       界面却永远不出来，用户只能看到一个孤零零的侧边栏。
                //     所以这里必须留下铁证，并且给用户一个**能读到原因**的窗口。
                Platform.PortLog.Fail("App: 主窗口构造失败（界面永远不会出来）", ex);

                try
                {
                    Directory.CreateDirectory(SettingsStore.Dir);
                    File.AppendAllText(Path.Combine(SettingsStore.Dir, "crash.log"),
                        $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] [MainWindow ctor] {ex}\n\n");
                }
                catch { }

                MainWindow = null;
                desktop.MainWindow = BuildStartupFailureWindow(ex);

                // 主窗口未建出时不再弹出向导 —— 用户需要看到的是失败原因。
                deferForOobe = false;
                ShellDeferredForOobe = false;
                _oobePending = false;
            }
        }

        // 更新日志（自上游 dv1.2.5-insider1.1 移植，2026-12-19）：升级后首次真正打开主界面时自动弹。
        // 全新安装 / 首次配置不弹，只记下当前版本，免得新装也报「本次更新」；
        // 静默 / 自动更新后的托盘启动先不弹，等用户唤回主界面（MainWindow.ShowFromTray）时再补。
        try
        {
            var changelogPending = hadSettingsFile
                && !_oobePending
                && !string.Equals(Settings.Current.LastChangelogVersion, Core.ShellConfig.ShellVersion, StringComparison.Ordinal);

            if (!hadSettingsFile || _oobePending)
            {
                Settings.Current.LastChangelogVersion = Core.ShellConfig.ShellVersion;
                Settings.Save();
            }
            else if (changelogPending && MainWindow is not null)
            {
                MainWindow.PendingChangelog = true;
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("changelog", "记录更新日志已读版本", ex, Core.LogLevel.Debug);
        }

        // 应用链接（csh://，需求 1:18）：
        //  ① 把协议指向当前 exe（已指对就只读一下，不写注册表）；
        //  ② 记住本次启动带的链接，等首帧之后由 MainWindow 执行。
        // ⚠️ 放在主窗口之后：注册要取 exe 路径，很快，但不该占首帧的时间。
        try
        {
            Services.AppLinks.RegisterProtocol();
            // ⚠️ 已在单实例冲突时转交给运行中实例的链接，本进程不再处理（见 _startupLinkHandedOff）。
            _startupLink = _startupLinkHandedOff ? null : Services.AppLinks.ExtractFromCommandLine();
            if (_startupLink is { Length: > 0 }) Core.AppLog.Info("links", "启动参数含链接｜链接=" + _startupLink);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("links", "初始化应用链接（协议注册＋启动参数解析）", ex);
        }

        // 资源管理器右键菜单带过来的文件（自上游 dv1.2.3-insider1.1 移植）。
        // Services/ShellMenu 注册的是 `csh.exe --qr "%1"` 这类命令，这里负责接住：
        // ⚠️ 必须在主窗口之后、退出链路挂好之前调度 —— 这些入口都是"开一扇独立窗就干完活"，
        //    不应该把主界面拉出来。用 DispatcherTimer.RunOnce 推到首帧之后，
        //    免得窗口在建主界面的过程中抢焦点。
        ScheduleShellMenuEntry();

        // 让注册表里的右键菜单项与设置保持一致（升级后 exe 换了路径也要重写）。
        // ⚠️ 放到首帧之后：读写注册表虽快，但不该占启动那几百毫秒的预算。
        DispatcherTimer.RunOnce(() =>
        {
            try
            {
                var wanted = Settings.Current.ShellMenuEnabled;

                // 开关关着但注册表里还有旧版本留下的项 → 清掉（升级场景）
                if (!wanted)
                {
                    if (Services.ShellMenu.IsAppliedToCurrentExe()) Services.ShellMenu.Remove();
                    return;
                }

                if (!Services.ShellMenu.IsAppliedToCurrentExe()) Services.ShellMenu.Apply(true);
            }
            catch (Exception ex)
            {
                Core.AppLog.Catch("shell", "同步资源管理器右键菜单", ex);
            }
        }, TimeSpan.FromSeconds(3));

        // 起一条后台线程守"叫醒"事件：用户又点了一次桌面图标 → 第二个实例 Set 这个事件 →
        // 这里回到 UI 线程把主窗口叫出来（ShowFromTray 对"已可见"的窗口也会重新激活并抢前台）。
        StartActivateListener();

        // 看门狗：正常情况下 Avalonia 会把 MainWindow 显示出来。万一某个环境上它没显示
        // （用户看到的就是「进程活着、侧边栏有、主界面不出来」），这里兜一次，保证界面能出现。
        // 只对「从未显示过」的窗口动手 —— 所以 --minimized / --palette 那种故意收起来的场景
        // 不会被误拉出来（那两种情况在首次 Activated 里就置位过了）。
        // ⚠️ 等初次配置的那一轮不装：主窗口本就该没显示，装了会把它当场亮出来、压住向导
        //    （自上游 dv1.2.0-insider1.8）。
        if (!deferForOobe)
        {
            DispatcherTimer.RunOnce(() =>
            {
                try
                {
                    if (MainShownOnce) return;
                    if (MainWindow is not { } win) return;

                    Platform.PortLog.Step("看门狗: 启动 6 秒后主窗口仍未显示过 → 强制 Show() 兜底");
                    win.Show();
                    win.Activate();
                }
                catch (Exception ex)
                {
                    Platform.PortLog.Fail("看门狗强制显示主窗口失败", ex);
                }
            }, TimeSpan.FromSeconds(6));
        }

        // 两个实验性功能的到点巡检。⚠️ 都靠本进程内的定时器 —— 本程序没在跑就不会查杀
        //    （设计约定：不往系统里装计划任务）。
        //    「白板专杀」与「程序专杀」各跑各的定时器、各存各的配置，刻意不合并（白板要求独立）。
        Data.EasiNoteGuard.Start();
        Data.ProcessGuard.Start();

        // 自动关机（实验性功能，自上游 dv1.1.3 移植）：总开关默认关，巡检开着也无副作用
        // —— Enabled=false 时 Tick 第一眼就 return（见 Data.AutoShutdown）。
        Data.AutoShutdown.Start();

        // PowerPoint 触控优化（需求 2，2026-11-01；自上游 dv1.2.0-insider1.9 移植）。
        // Start 内部看开关，默认关 —— 它装的是全局鼠标钩子 + 补真实点击，
        // 只在用户主动打开后才会上电。
        try
        {
            Services.PptTouch.Start();
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("ppttouch", ex, "启动轻点翻页");
        }

        // 日志 / 缓存的保留期巡检（自上游 dv1.1.3 移植）：日志留最近 N 天、缓存留最近 N 个版本；
        // 当前正在用的会话目录 / 版本目录永远不删（见 LogHome.Clean / CacheHome.Clean）。
        Services.CacheHome.Start();
        Services.LogHome.Start();

        // 虚拟键盘（实验性功能）：总开关单一，关着时 Start() 第一句就 return。
        Services.VirtualKeyboard.VirtualKeyboardService.Start();

        // 虚拟键盘（实验性功能）：总开关是单一的 —— 关着的时候 Start() 第一句就 return，
        // 触摸钩子、UIA 探测、注册表接管一个都不会上电（见 VirtualKeyboardService）。

        // 更新安装包自动清理：updates 目录只留最近 N 个（默认 3），更早的删掉。
        // 走后台线程，不沾首帧；新版本装完后的第一次启动正好把旧包收掉。
        Services.Updating.InstallerCleanup.Start();

        // 文件快搜的索引（insider1.4）：晚 5 秒再碰磁盘，避免与首帧、内容包抢 I/O。
        // 已有缓存时这 5 秒后几乎是空跑；缓存过期才真的全盘遍历（旧索引在重建完成前仍可用）。
        //
        // ⛔ 2026-12-22（Win7 性能）：**Win7 不在启动时建索引**。真机日志（i3-4160 / 4 线程 /
        //    机械盘）实测一次全盘遍历 97096 条、耗时 109.8 秒，期间 CPU 负载 98%，
        //    和首屏、内容同步、图标下载抢 CPU 与磁盘，UI 线程阻塞 2~12 秒就发生在这段时间里。
        //    文件快搜是偶尔才用的工具，没人要求开机就索引到就绪：Win7 改成**用户打开页面/浮窗时
        //    才启动**（FileSearchPage / FileSearchView / 侧边栏模块都会调 EnsureStarted）。
        //    Win10+ 维持原来的开机预热。
        try
        {
            if (Platform.OsInfo.IsWindows7)
                Core.AppLog.Info("file-search", "索引预热跳过｜原因=Win7 全盘遍历代价高（实测百秒级），改为打开文件快搜时再建");
            else
                Services.FileSearchService.Current.EnsureStarted(delayMs: 5000);
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("file-search", ex, "启动文件索引");
        }

        // 课件续页（2026-10-31）：后台 STA 线程每隔两秒问一下正在放映的 PPT 停在第几页，
        // 按科目记下来。没有 PPT 在跑时只是一句进程检查，开销可以忽略。
        try
        {
            // 2026-12-11：加总开关。以前这里无条件启动 —— worker / 钩子 / 希沃轮询 /
            // 本机 API(47822) 一直跑，用户关不掉（老师报的「课件续页没法关闭」）。
            if (Services.PptResumeService.Current.IsEnabledBySettings)
                Services.PptResumeService.Current.EnsureStarted();
            else
                Core.AppLog.Info("ppt-resume", "课件续页已关闭｜跳过启动（设置里可重新开启）");
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("ppt-resume", ex, "启动课件续页服务");
        }

        // 在线心跳：与喊话开关无关。后台要知道「这台机器开着客户端」，而喊话出厂默认关，
        // 靠它统计在线会把绝大多数设备漏掉。每分钟一次 GET /api/ping，只带设备码。
        try
        {
            Shared.Backend.PresenceHeartbeat.Start();
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("presence", ex, "启动在线心跳");
        }

        // 「内置工具 → 教室喊话」主动打开后才真正上电 —— 不替所有用户默认后台轮询。
        try
        {
            Services.AnnounceService.Start();
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("announce", ex, "启动喊话轮询");
        }

        // 教室喊话的局域网通道（发现 + 收件）。同样看开关，默认关。
        try
        {
            Services.AnnounceLanService.Start();
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("announce-lan", ex, "启动局域网通道");
        }

        // 初次配置放最后弹：前面这些起完，用户关掉 OOBE 时主界面是"随时可用"的状态，
        // 不会出现"配置完了、主界面还在初始化"的空档（自上游 dv1.2.0-insider1.8）。
        if (deferForOobe)
        {
            if (previewOobe) Views.WelcomeWindow.ShowPreview(EndOobeAndShowMainWindow);
            else Views.WelcomeWindow.ShowForFirstRun(EndOobeAndShowMainWindow);
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// 初次配置结束（完成 / 关窗）后亮主窗口 —— 这是新装首启时主窗口的**唯一**显示时机。
    ///
    /// <para>
    /// ⚠️ 四件事缺一不可：把窗口交给桌面生命周期（等向导那一轮刻意没交）、
    /// <see cref="MainWindow.StartShell"/> 补做被推迟的首页初始化、<c>Show/Activate</c> 让窗口出现、
    /// <c>ArmStartupVisibleWatchdog</c> 补上启动时被跳过的那道兜底。
    /// </para>
    /// </summary>
    private static void EndOobeAndShowMainWindow()
    {
        Core.AppLog.Info("oobe", "初次配置结束｜动作=显示主窗口");

        var desktop = Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;

        // 向导期间故意没建 Shell 首页（见 MainWindow 构造函数），露脸前先补上。
        try
        {
            MainWindow?.StartShell();
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("oobe", ex, "向导结束后初始化 Shell 失败");
        }

        try
        {
            if (MainWindow is { } win)
            {
                if (desktop is not null) desktop.MainWindow = win;
                win.Show();
                win.Activate();
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("oobe", "激活主窗口", ex);
        }

        try
        {
            MainWindow?.ArmStartupVisibleWatchdog();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("oobe", "安装主窗口可见性兜底看门狗", ex);
        }
    }

    /// <summary>
    /// 主窗口构造失败时的兜底窗口 —— 把异常原样摊开给用户看。
    ///
    /// 为什么值得专门做一个：Win7 教室机上，用户既看不到界面、也未必找得到日志文件。
    /// 有了这个窗口，「把上面这段发给我」就变成一句可执行的话，而不是再猜一轮。
    /// </summary>
    private static Window BuildStartupFailureWindow(Exception ex)
    {
        var body = new TextBlock
        {
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Margin = new Thickness(24),
            Text = "ClassSoftwareHub 启动失败\n\n"
                 + "主界面没能创建出来（这是程序自身的问题，不是操作失误）。\n"
                 + "下面这段是具体原因，请整段复制或截图发给我：\n\n"
                 + ex,
        };

        return new Window
        {
            Title = "ClassSoftwareHub · 启动失败",
            Width = 960,
            Height = 600,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = new ScrollViewer { Content = body },
        };
    }

    /// <summary>
    /// 起一条后台线程守"叫醒"事件：用户又点了一次桌面图标 → 第二个实例 Set 这个事件 →
    /// 这里回到 UI 线程把主窗口叫出来（<see cref="MainWindow.ShowFromTray"/> 对"已可见"的窗口
    /// 也会重新激活并抢前台，所以"程序开着但被压在后面"时点图标同样有效）。
    ///
    /// ⚠️ <c>IsBackground = true</c>：这条线程绝不能拦住进程退出。
    /// ⚠️ 事件是 AutoReset 的 —— 第二次点击如果发生在处理途中，信号不会丢。
    /// ⚠️ 移植说明：原版用 <c>DispatcherQueue.TryEnqueue</c>，Avalonia 里是 <c>Dispatcher.UIThread.Post</c>。
    /// </summary>
    private static void StartActivateListener()
    {
        var signal = _activateSignal;
        if (signal is null) return;

        var listener = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    if (!signal.WaitOne()) break;
                }
                catch
                {
                    break;
                }

                // 落一条日志：这条链路出问题时，日志是唯一能分辨"根本没收到"还是"收到了但窗口没出来"的依据
                Core.AppLog.Info("single", "唤醒事件到达｜处置=显示主窗口");

                Dispatcher.UIThread.Post(() =>
                {
                    try
                    {
                        // 初次配置还开着时，主窗口是**故意没显示**的 —— 叫醒它只会让主界面
                        // 从向导底下冒出来；把向导提到前面才是用户想要的（再点一次桌面图标）。
                        if (ShellDeferredForOobe)
                        {
                            Views.WelcomeWindow.BringToFront();
                            return;
                        }

                        if (MainWindow is null)
                        {
                            Core.AppLog.Info("single", "唤醒事件到达｜处置=忽略｜原因=主窗口尚未创建（见 startup 记录）");
                            return;
                        }

                        // 右键菜单（自上游 dv1.2.4 移植，B3）：只开对应的小窗口，
                        // **不把主界面叫到前台** —— 上游语义是「有右键目标就 return」，
                        // 别让主窗口盖住资源管理器。⚠️ 必须在 ShowFromTray 之前判。
                        try
                        {
                            if (Services.ShellTargetQueue.TryTake() is { } target)
                            {
                                Core.AppLog.Step("single", $"唤醒请求要打开：{target.Kind} {target.Path}");
                                HandleShellTarget(target.Kind, target.Path);
                                return;
                            }
                        }
                        catch (Exception ex)
                        {
                            Core.AppLog.Catch("shell", "处理唤醒带来的右键目标", ex);
                        }

                        MainWindow.ShowFromTray();

                        // 这次唤醒可能**带着链接**：用户在浏览器 / 文档里点了 csh:// 链接，
                        // 第二个进程把链接写进邮箱（Services/AppLinks）再敲这个事件（需求 1:18）。
                        // 取到就执行；取不到说明只是一次普通的"再点一下图标"，上面的 ShowFromTray 已经够了。
                        try
                        {
                            var link = Services.AppLinks.TryTakeQueued();
                            if (link is { Length: > 0 })
                            {
                                Core.AppLog.Step("single", "唤醒请求附带链接｜链接=" + link);
                                _ = MainWindow.HandleAppUriAsync(link);
                            }
                        }
                        catch (Exception ex)
                        {
                            Core.AppLog.Catch("links", "处理唤醒携带的链接", ex);
                        }
                    }
                    catch (Exception ex)
                    {
                        Core.AppLog.Catch("single", "显示主窗口（唤醒）", ex);
                    }
                });
            }
        })
        {
            IsBackground = true,
            Name = "csh-activate-listener",
        };

        listener.Start();
    }

    /// <summary>
    /// 「当时在哪一页、窗口多大」—— 崩溃 / 布局问题的第一现场。
    /// 挂到 <see cref="Core.AppLog.ContextProvider"/> 上之后，**每一条异常日志都会自动带上它**。
    /// ⚠️ 全程 try/catch：崩溃那一刻什么状态都有可能，取不到就当没有，绝不能再抛。
    /// </summary>
    private static string CurrentScene()
    {
        try
        {
            var s = "page=" + Pages.ShellPage.CurrentTag;
            if (MainWindow is { } win) s += $" window={win.ClientSize.Width:0}x{win.ClientSize.Height:0}";
            return s;
        }
        catch { return ""; }
    }

    /// <summary>
    /// 非 UI 线程上没人接的异常。CLR 从 .NET Core 起**没有"忽略并继续"这回事** ——
    /// 它一定会终止进程，所以这里做的是"临死前把现场留下来"，不是"救回来"。
    /// </summary>
    private static void OnDomainUnhandledException(object sender, System.UnhandledExceptionEventArgs e)
    {
        try
        {
            var tail = $"CLR 未处理异常｜进程即将终止={e.IsTerminating}";
            if (e.ExceptionObject is Exception ex) Core.AppLog.Exception("crash", ex, tail);
            else Core.AppLog.Error("crash", tail + "｜异常对象=" + e.ExceptionObject);
        }
        catch { }
    }

    /// <summary>
    /// 后台 <see cref="Task"/> 里**没人 await** 的异常。CLR 默认既不崩也不报、直接丢掉 ——
    /// 那是最糟的一种"功能悄悄坏了"。所以：记一条，再 <c>SetObserved</c> 免得它升级成进程级。
    /// </summary>
    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        try { Core.AppLog.Exception("crash", e.Exception, "后台任务未观察异常｜处置=标记已观察，不升级为进程级"); }
        catch { }
        try { e.SetObserved(); } catch { }
    }

    /// <summary>
    /// 进程走完了**正常终止**路径（区别于被 taskkill / 被杀软 / 被崩溃带走）。
    /// 它的真正价值是"缺席即证据"：会话目录里最后一行不是它 ⇒ 上次没走正常流程。
    ///
    /// ⚠️ 单实例那条"敲门后自退"的分支（<c>Environment.Exit(0)</c>）也会触发它 ——
    ///    用 <see cref="Services.LogHome.Established"/> 挡掉，否则用户每点一次图标就会
    ///    多出一个只写了一行的空会话目录。
    /// </summary>
    private static void OnProcessExit(object? sender, EventArgs e)
    {
        try
        {
            if (!Services.LogHome.Established) return;

            // 先摘「活着」标记，再记日志：走到 ProcessExit 本身就足以证明不是崩溃/强杀，
            // 不能因为后面写日志失败而让下次启动误判成「上次横死」。
            Services.LogHome.MarkCleanExit();

            Core.AppLog.Info("exit", $"进程终止｜方式=正常｜退出码={Environment.ExitCode}");
        }
        catch { }
        finally
        {
            // 日志走的是常驻句柄（见 AppLog），这里主动关掉，否则退出后日志目录仍被占用、
            // 用户看着「删不掉」会当成新问题。
            try { Core.AppLog.Shutdown(); } catch { }
        }
    }

    /// <summary>
    /// 全局兜底。在原版里 <c>UnhandledException</c> 主要干两件事：写一份排障用的 crash.log、别让页面级异常把进程带走。
    ///
    /// ⚠️ 移植说明（Avalonia 没有 1:1 的等价物，这里是**尽力而为**）：
    ///    · Avalonia 的 <c>Application</c> 没有 WinUI 那种「XamlRoot 级、可 Handled」的全局异常事件；
    ///      对应机制是 <c>Dispatcher.UIThread.UnhandledException</c>（<see cref="DispatcherUnhandledExceptionEventArgs"/>），
    ///      它覆盖 UI 线程上未被捕获的异常，**能记日志、也能标记 <c>Handled</c> 让进程别死**。
    ///    · 原版对「布局循环」(LayoutCycleException) 单独网开一面（DEBUG 下照样炸以便定位）；
    ///      Avalonia 没有这个异常类型，故不做该特判 —— TODO(win7)：若将来 Avalonia 侧出现同类布局异常，再补判断。
    /// </summary>
    private void OnUnhandledException(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var ex = e.Exception;

        try
        {
            if (ex is not null) Telemetry.TrackException(ex, "xaml_unhandled");

            // 排障信息（当时停在哪一页 + 窗口多大）由 AppLog.ContextProvider 自动附上 ——
            // 「特定尺寸下才冒出来」这类问题，没有那两个数根本无从复现。
            if (ex is not null)
                Core.AppLog.Exception("crash", ex, "UI 线程未处理异常");
            else
                Core.AppLog.Error("crash", "UI 线程未处理异常｜异常对象=空｜处置=按已处理吞掉");
        }
        catch { /* 记录失败也不影响 */ }

        // 开发期不静默退出，异常直接炸出来方便定位（VS 里能断到现场）。
        // 发布版必须兜底：老师正在上课，任何一个页面级异常都不该让整个应用消失、界面状态全丢
        // —— 那比"这个功能坏了"严重得多。上面已经写进 crash.log 了，事后能查；这里只负责"别死"。
#if DEBUG
        e.Handled = false;
#else
        e.Handled = true;
        NotifyUiFailure(ex);
#endif
    }

    private static readonly object AlertGate = new();
    private static int _uiAlertsShown;
    private static long _lastUiAlertAt;

    /// <summary>
    /// 发布版「不崩」不等于「静默」。
    ///
    /// <para>
    /// 以前 Release 下 UI 异常一律 <c>Handled=true</c> 且不提示：老师看到的是「按钮点了没反应 /
    /// 页面一直转圈」，日志在 <c>%LOCALAPPDATA%</c> 深处，没人会去翻。这里补一次可见提示，
    /// 但仍限流（20 秒一次、每次运行最多 3 次）—— 连环异常弹一屏对话框同样上不了课。
    /// </para>
    /// </summary>
    private static void NotifyUiFailure(Exception? ex)
    {
        lock (AlertGate)
        {
            var now = Environment.TickCount64;
            if (_uiAlertsShown >= 3 || now - _lastUiAlertAt < 20_000) return;
            _uiAlertsShown++;
            _lastUiAlertAt = now;
        }

        var message = "刚才的操作出错了，但程序会继续运行。\n\n"
                      + (string.IsNullOrWhiteSpace(ex?.Message) ? "未知错误" : ex!.Message)
                      + "\n\n详细信息已写入日志（设置 → 日志）。";

        try
        {
            // 给弹窗指定主窗口为 owner：无 owner 的 MessageBox 可能落到主窗口后面，老师看不到。
            // 句柄取不到时回落到 IntPtr.Zero（MB_SETFOREGROUND 仍会把它提到前台）。
            IntPtr owner = IntPtr.Zero;
            try
            {
                owner = MainWindow?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            }
            catch { }
            MessageBoxW(owner, message, "ClassSoftwareHub",
                MB_OK | MB_ICONWARNING | MB_SETFOREGROUND);
        }
        catch { /* 提示失败也不能再抛 */ }
    }
}
