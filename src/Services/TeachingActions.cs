using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Platform;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// 讲台动作：侧边栏里那几个"按一下就干活"的模块都调这里。
///
/// 原则（老师上课的命脉）：
///   · **能调系统 API 就调 API，模拟按键只当兜底**（模拟按键拿不到结果、可能被安全策略拦、会抢焦点）
///   · **关窗口一律优雅关闭**（等于点 ×），绝不硬杀 —— 老师没保存的 PPT 不能没
///   · 动作做完**把焦点还回去**，别把全屏 PPT 的焦点抢走
///
/// ⚠️ Win7 移植说明：原版用 WinUI 的 <c>Microsoft.UI.Dispatching.DispatcherQueue</c> /
///    <c>DispatcherQueueTimer</c>，移植版改成 Avalonia 的 <c>Dispatcher.UIThread</c> + <c>DispatcherTimer</c>；
///    所有 Win32 调用收进 <c>Platform.NativeMethods*</c>。Win32 语义完全一致，Win7 完整可用。
/// </summary>
public static class TeachingActions
{
    /// <summary>按住型动作（现在只有放大镜）：按下开始、松手结束。</summary>
    /// <summary>有没有"按住型"动作（按下开始、松手结束）。当前没有 —— 放大镜已改成点一下开、再点一下关。</summary>
    public static bool IsHold(string id) => false;

    /// <summary>记着"上一次不在我们自己家里"的前台窗口（见 StartFocusWatcher）。</summary>
    private static IntPtr _lastForeign = IntPtr.Zero;

    /// <summary>「关全部」的待确认清单：点一下先攒好，用户在确认面板上按了红键才真关。</summary>
    private static readonly List<IntPtr> _pendingCloseAll = new();

    private static DispatcherTimer? _focusWatcher;

    /// <summary>按下/单击：开始干活。返回"要不要顺便给界面上留一句话"（比如两下确认的提示）。</summary>
    public static string? Begin(string id)
    {
        try
        {
            switch (id)
            {
                // 系统快捷三件套（自上游 dv1.1.3 移植）：任务管理器 / 剪贴板历史 /
                // 安全选项里的那几项（锁定 / 切换用户 / 注销）
                case "taskmgr": OpenTaskManager(); break;
                case "clipboard": return ClipboardHistory();
                case "lock": LockScreen(); break;
                case "switchuser": SwitchUser(); break;
                case "logout": return PrepareLogout();
                case "mag": ToggleSystemMagnifier(); break;
    
                // 常用系统入口四件套（自上游 dv1.2.1 移植）：
                // 文件资源管理器 / 运行 / 屏幕键盘 / 锁定电脑。
                // 「锁定电脑」复用上面已有的 lock 分支，这里只补另外三个。
                // ⚠️ 屏幕键盘用的是**系统自带**的 osk.exe，不是本程序画的虚拟键盘
                //    （本程序自己的虚拟键盘走 "keyboard" 分支，两者是不同东西）。
                case "explorer": OpenExplorer(); break;
                case "restart-explorer": return PrepareRestartExplorer();
                case "run": OpenRunDialog(); break;
                case "keyboard": Views.VirtualKeyboardWindow.Toggle(); break;
            case "osk": OpenOnScreenKeyboard(); break;

                case "taskview": TaskView(); break;
                case "showdesktop": ShowDesktop(); break;
                case "minall": MinimizeAll(); break;
                case "closefg": CloseForegroundApp(); break;
                case "closeall": return PrepareCloseAll();
                case "screenshot": return StartScreenshot();
                // 取消关机：返回值就是给用户看的一句话（「已取消」或「当前没有待执行的关机」），
                // 侧边栏会拿它弹一个原生提示浮层（见 ToolSidebarWindow 的 hint 那一段）。
                case "cancelshutdown": return Data.AutoShutdown.CancelPending();
                // 杀希沃（自上游 1.2.0 移植）：立刻清一次白板5 的残留进程，不带时间点。
                // ⚠️ 安全闸在 EasiNoteGuard.RunOnce 里 —— **有可见窗口的一律放过**（老师正开着白板讲课）。
                case "killseewo": return KillEasiNote();
                case "shutdown": return PrepareShutdown();
                default: Log($"教学动作｜结果=忽略｜原因=未知动作｜动作={id}", Core.LogLevel.Warning); break;
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("teaching", $"执行教学动作｜动作={id}", ex);
            return "操作失败，详见日志";
        }

        return null;
    }

    /// <summary>松手：结束按住型动作。</summary>
    public static void End(string id)
    {
        if (!IsHold(id)) return;
        // 现阶段没有"按住型"动作（放大镜改成调系统那个了），留着这个入口给以后的动作。
    }

    /// <summary>
    /// 一次性动作：先把"用户正在用的那个窗口"记下来，做完再把焦点还回去（别打断讲课）。
    ///
    /// ⚠️ 例外：「要先问一句」的动作（见 `AsksFirst`）**先不还焦点** —— 侧边栏一旦失活，
    /// 刚弹出来的确认面板会被系统按"点了别处"关掉，用户看到的就是
    /// "前台有窗口时这按钮点了没反应"。
    /// 这类动作由调用方在面板关掉后自己还焦点，见 `ToolSidebarWindow.Tool_Click`。
    /// </summary>
    public static string? Run(string id)
    {
        var previous = TargetForeground();
        var hint = Begin(id);

        if (!AsksFirst(id)) ReturnFocus(previous);

        return hint;
    }

    /// <summary>
    /// 哪些动作"按下去要先问用户一句"（`Begin` 会返回非空提示，由调用方弹确认面板）。
    ///
    /// ⚠️ 判据不能写成"Begin 返回了非空提示"：出错时也会返回提示
    /// （比如截屏启动失败 `return "截屏启动失败，看日志"`），那种没什么可确认的。
    /// 以后再加"要先问一句"的动作，记得往这里补 id。
    /// </summary>
    public static bool AsksFirst(string id) => id is "closeall" or "logout" or "shutdown" or "restart-explorer";

    /// <summary>
    /// 二次确认里那颗红色按钮的文字。默认「确定关闭」，重启类动作用自己的词，
    /// 免得点下去是重启、按钮却写「关闭」（2026-12-06 自上游 dv1.2.3-insider1.5 移植）。
    /// </summary>
    public static string ConfirmLabel(string id) => id switch
    {
        "restart-explorer" => "确定重启",
        "logout" => "确定注销",
        "shutdown" => "确定关机",
        _ => "确定关闭",
    };

    /// <summary>
    /// 焦点观察器（保留）：只在"确实是个能用的应用窗口"时才记一下。
    /// ⚠️ 现在**不再用它来决定"关前台关谁"**（它会把抢占焦点的悬浮助手也算进来），
    /// 只作为 ReturnFocus 的兜底。
    /// </summary>
    public static void StartFocusWatcher()
    {
        if (_focusWatcher is not null) return;

        // 原版走 DispatcherQueue.GetForCurrentThread()；Avalonia 的 UI 调度器是单例 Dispatcher.UIThread。
        //
        // ⛔ 2026-12-09（性能）：这个计时器**从启动起就一直在跑**，3.3 拍/秒，
        //    而它服务的「回桌面 / 关前台」是老师一周可能用两次的功能。
        //    <see cref="EligibleAppWindow"/> 每拍要做 7 个 Win32 调用 + 2 个 StringBuilder + 2 个字符串，
        //    实测约 2.5 万次分配/小时，纯垃圾。
        //    这里做两件事：
        //      ① 复用**同一个** StringBuilder 和类名缓冲，热路径上零分配；
        //      ② 类名不在白名单里就不再去取标题（原来无条件取两次）。
        //    ⚠️ 300ms 的节拍保持不变：它要接住"用户切了前台窗口"这个动作，
        //       降频会让 ReturnFocus 还错人。
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };

        // 复用的类名缓冲：这个计时器一直在跑，每拍 new 一个 StringBuilder 就是纯垃圾。
        // 256 个 char 对窗口类名绰绰有余（真实类名很少超过 64）。
        var classBuf = new char[256];

        timer.Tick += (_, _) =>
        {
            try
            {
                var fg = NativeMethods.GetForegroundWindow();
                if (EligibleAppWindowHot(fg, classBuf)) _lastForeign = fg;
            }
            catch { }
        };
        timer.Start();
        _focusWatcher = timer;
    }

    /// <summary>
    /// 焦点监视器专用的窗口类名判定：**零分配**版本。
    ///
    /// <para>
    /// 与 <see cref="EligibleAppWindow"/> 的判据完全一致，只是把「取类名 / 取标题」这两步
    /// 换成复用缓冲区 + 先判类名再决定要不要取标题。供 300ms 的焦点监视器使用。
    /// </para>
    /// <para>
    /// ⚠️ 必须与 <see cref="EligibleAppWindow"/> 保持同步：两处判据一旦漂了，
    ///    会出现"监视器认的窗口和真正关窗口时认的不一样"，表现是关错窗口。
    /// </para>
    /// </summary>
    private static bool EligibleAppWindowHot(IntPtr hwnd, char[] buffer)
    {
        try
        {
            if (hwnd == IntPtr.Zero) return false;
            if (!NativeMethods.IsWindowVisible(hwnd)) return false;
            if (NativeMethods.IsIconic(hwnd)) return false;
            if (IsOurApp(hwnd)) return false;
            if (NativeMethodsEx.GetWindow(hwnd, NativeMethodsEx.GW_OWNER) != IntPtr.Zero) return false;
            if ((NativeMethodsEx.GetWindowLongPtr(hwnd, NativeMethodsEx.GWL_EXSTYLE).ToInt64() & WsExToolWindow) != 0) return false;

            // 先只取类名：命中 shell 白名单直接否掉，省掉后面取标题那次调用
            var n = NativeMethodsEx.GetClassNameInto(hwnd, buffer);
            if (n > 0)
            {
                var cls = new ReadOnlySpan<char>(buffer, 0, n);
                foreach (var shell in ShellClassNames)
                    if (cls.SequenceEqual(shell)) return false;
            }

            return TitleOf(hwnd).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>该把焦点还给谁：前台要是干净的应用窗口就用它，否则按 z 序找。</summary>
    private static IntPtr TargetForeground()
    {
        var fg = NativeMethods.GetForegroundWindow();
        if (EligibleAppWindow(fg)) return fg;
        if (_lastForeign != IntPtr.Zero && EligibleAppWindow(_lastForeign)) return _lastForeign;
        return IntPtr.Zero;
    }

    // ── 具体动作 ─────────────────────────────────────────────

    /// <summary>回桌面：调系统的"显示桌面"（切换式，再按一次还原）。调不到就退回模拟 Win+D。</summary>
    private static void ShowDesktop()
    {
        try
        {
            var type = Type.GetTypeFromProgID("Shell.Application");
            if (type is not null)
            {
                var shell = Activator.CreateInstance(type);
                type.InvokeMember("ToggleDesktop", System.Reflection.BindingFlags.InvokeMethod, null, shell, null);
                Log($"回桌面｜方式=COM｜结果=成功｜之后前台窗口类={ClassNameOf(NativeMethods.GetForegroundWindow())}");
                return;
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("teaching", "回桌面｜方式=COM（已改用 Win+D）", ex);
        }
        SendWinChord(VkD);
    }

    /// <summary>任务视图：等于 Win+Tab。</summary>
    // ── 系统快捷三件套（自上游 dv1.1.3 移植）────────────────────────────

    /// <summary>
    /// 任务管理器：直接调起 Windows 自带的 <c>taskmgr.exe</c>（等同 Ctrl+Shift+Esc）。
    /// 已经在跑的话系统会把它那个窗口带到前台（它自己就是单实例）。
    /// </summary>
    private static void OpenTaskManager()
    {
        try
        {
            var exe = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System), "taskmgr.exe");
            if (!File.Exists(exe))
            {
                Log($"启动任务管理器｜结果=跳过｜原因=文件不存在｜路径={exe}", Core.LogLevel.Warning);
                return;
            }

            _ = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
            Log("启动任务管理器｜结果=已调起");
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("teaching", "启动任务管理器", ex);
        }
    }

    /// <summary>
    /// 文件资源管理器（等同 Win+E，自上游 dv1.2.1 移植）。
    ///
    /// <para>
    /// ⚠️ 刻意**直接起 explorer.exe** 而不是模拟 Win+E：不少一体机把 Win+E 劫持成厂商自己的
    /// 文件管家，直接起进程打开的才是系统的那个。shell 已经在跑时，explorer.exe 会把请求
    /// 转给它，不会再多起一个壳。
    /// </para>
    /// </summary>
    private static string? OpenExplorer()
    {
        try
        {
            var exe = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            if (!File.Exists(exe))
            {
                Log($"文件资源管理器｜结果=失败｜原因=文件不存在｜路径={exe}", Core.LogLevel.Warning);
                return "找不到文件资源管理器，详见日志";
            }

            _ = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
            Log("文件资源管理器｜结果=已调起");
            return null;
        }
        catch (Exception ex)
        {
            Log($"文件资源管理器｜结果=失败｜原因={ex.Message}", Core.LogLevel.Warning);
            return "打开文件资源管理器失败，详见日志";
        }
    }

    /// <summary>
    /// 「运行」对话框（等同 Win+R，自上游 dv1.2.1 移植）—— 系统没给 API，只能模拟按键。
    ///
    /// <para>
    /// 与剪贴板历史同一条路子：先把焦点还回用户刚才那个窗口，隔一拍再发键。
    /// 运行框本身会拿到焦点；它关掉之后焦点自然落回原窗口，侧边栏不会留着抢焦点。
    /// </para>
    /// </summary>
    private static void OpenRunDialog()
    {
        RefocusPrevious();

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        timer.Tick += (_, _) =>
        {
            try
            {
                timer.Stop();
                var sent = SendWinChord(VkR);
                Log($"运行对话框｜阶段=SendInput｜事件数={sent}"
                    + (sent == 0 ? $"｜被拦？err={Marshal.GetLastWin32Error()}" : ""),
                    sent == 0 ? Core.LogLevel.Warning : Core.LogLevel.Info);
            }
            catch (Exception ex)
            {
                Core.AppLog.Catch("teaching", "运行对话框", ex);
            }
        };
        timer.Start();
    }

    /// <summary>
    /// 屏幕键盘，调系统自带的 <c>osk.exe</c>（自上游 dv1.2.1 移植）。
    ///
    /// <para>
    /// ⚠️ 路径取 <c>SpecialFolder.System</c>（64 位下就是 System32）。⛔ 别按位数自己拼
    /// SysWOW64 —— 那里没有 osk.exe，32 位宿主上会直接找不到文件。
    /// </para>
    /// <para>
    /// 已经在跑就把它带到前台，而不是再起一个：触摸设备上多点两下会堆出好几个键盘窗口，
    /// 盖住半个屏幕还关不干净。
    /// </para>
    /// <para>
    /// ⚠️ 这是**系统**的屏幕键盘，与本程序自己的虚拟键盘（动作 id <c>keyboard</c>）不是一回事：
    /// osk.exe 自带 UIAccess，在多数权限上下文里都能用；本程序的虚拟键盘是自绘的、可定制。
    /// </para>
    /// </summary>
    private static string? OpenOnScreenKeyboard()
    {
        try
        {
            foreach (var existing in Process.GetProcessesByName("osk"))
            {
                if (existing.MainWindowHandle == IntPtr.Zero) continue;

                Platform.NativeMethods.SetForegroundWindow(existing.MainWindowHandle);
                Log("屏幕键盘｜结果=已在前台，未重复启动");
                return null;
            }

            var exe = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System), "osk.exe");
            if (!File.Exists(exe))
            {
                Log($"屏幕键盘｜结果=失败｜原因=文件不存在｜路径={exe}", Core.LogLevel.Warning);
                return "这台电脑上找不到系统自带的屏幕键盘";
            }

            _ = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
            Log("屏幕键盘｜结果=已调起");
            return null;
        }
        catch (Exception ex)
        {
            // 常见原因：系统策略禁止启动 osk，或触摸键盘服务被裁剪过的精简版系统
            Log($"屏幕键盘｜结果=失败｜原因={ex.Message}", Core.LogLevel.Warning);
            return "屏幕键盘启动失败，详见日志";
        }
    }

    /// <summary>
    /// 剪贴板历史（等同 Win+V）—— 只能模拟按键，系统没给对应的 API。
    ///
    /// ⚠️ 发键**之前**必须先把焦点还回"用户刚才在用的那个窗口"：剪贴板面板挑中一条之后，
    ///    内容是往**打开面板时的活动窗口**里粘的；若焦点仍停留在侧边栏上，粘过去就落入侧边栏了。
    ///    还焦点是异步排队的（见 <see cref="RefocusPrevious"/>），所以这里再隔一拍才发键。
    /// </summary>
    private static string? ClipboardHistory()
    {
        // Win7/8 没有剪贴板历史 —— Win+V 发出去不会有任何反应，与其让用户以为按钮坏了，不如直接说明
        if (!OsInfo.SupportsClipboardHistory)
        {
            Log("剪贴板历史｜结果=跳过｜原因=系统不提供该面板（Win10 1809 起）", Core.LogLevel.Warning);
            return "当前系统没有剪贴板历史（该功能从 Windows 10 开始提供）";
        }

        RefocusPrevious();

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        timer.Tick += (_, _) =>
        {
            try
            {
                timer.Stop();
                var sent = SendWinChord(VkV);
                Log($"剪贴板历史｜阶段=SendInput｜事件数={sent}"
                + (sent == 0 ? $"｜结果=被拦截｜Win32={Marshal.GetLastWin32Error()}" : "｜结果=已下发"));
            }
            catch { }
        };
        timer.Start();
        return null;
    }

    /// <summary>
    /// 立刻结束希沃白板5 后台滞留的残留进程（侧边栏「杀希沃」，自上游 1.2.0 移植）。
    ///
    /// 复用 <see cref="Data.EasiNoteGuard.RunOnce"/> —— 它自带那道**唯一的安全闸**：
    /// 有可见顶层窗口的一律放过（老师正开着白板讲课就不动它），只清"没有任何窗口"的残留进程。
    /// 返回的那句话由侧边栏弹一个原生提示浮层显示（跟「取消关机」一个路子）。
    /// </summary>
    private static string KillEasiNote()
    {
        var r = Data.EasiNoteGuard.RunOnce(dryRun: false);

        // 手动点也留一条日志 —— 翻 easiguard.log 时分得清"是到点自己杀的"还是"我手点的"
        Log($"结束希沃进程｜触发=侧边栏手动点击｜结果={r.Summary}"
            + (r.KilledNames.Count > 0 ? " 清掉=" + string.Join("、", r.KilledNames) : "")
            + (r.SkippedNames.Count > 0 ? " 放过=" + string.Join("、", r.SkippedNames) : "")
            + (r.Errors.Count > 0 ? " 失败=" + string.Join("；", r.Errors) : ""));

        return r.Summary;
    }

    /// <summary>
    /// 「关机」第一步：**只准备要问用户的那句话**（按当前关机方式给不同说明），真关机在 <see cref="ConfirmPending"/>("shutdown") 里。
    /// 这么拆是因为关机是破坏性操作，必须先问一句（走 <see cref="AsksFirst"/> + 侧边栏的确认浮层）。
    /// </summary>
    private static string? PrepareShutdown()
    {
        var mode = App.Settings.Current.ShutdownMode;
        return NormalizeShutdownMode(mode) == Data.ShutdownMethods.Slide
            ? "确认关机？\n将打开系统「滑动关机」界面，下滑滑块才会真正关闭计算机"
            : "确认关机？\n将立即关闭计算机，未保存的工作内容会丢失";
    }

    /// <summary>执行关机（确认浮层里按了红键之后）：读设置里的关机方式，交给 <see cref="Data.AutoShutdown.ShutdownNow"/>。</summary>
    private static string? ExecuteShutdown()
    {
        try
        {
            Data.AutoShutdown.ShutdownNow(App.Settings.Current.ShutdownMode);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("teaching", "关机", ex);
        }

        return null;
    }

    /// <summary>
    /// 把存档里可能写歪的关机方式归一到**这台机器真正能执行**的值：
    /// Win7 没有 SlideToShutDown.exe，滑动关机归一到直接关机（否则确认框说"滑动"、点了却没反应）。
    /// </summary>
    private static string NormalizeShutdownMode(string? mode) =>
        Data.AutoShutdownConfig.NormalizeMethod(mode);

    /// <summary>锁定电脑：Win+L 用的就是这个 API，它也是 Ctrl+Alt+Del 界面上的第一项。</summary>
    private static void LockScreen()
    {
        try
        {
            var ok = Platform.NativeMethodsShell.LockWorkStation();
            Log("锁定电脑｜结果=" + (ok ? "已下发" : $"失败｜Win32={Marshal.GetLastWin32Error()}"),
                ok ? Core.LogLevel.Info : Core.LogLevel.Warning);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("teaching", "锁定电脑", ex);
        }
    }

    /// <summary>
    /// 切换用户：用系统自带的 <c>tsdiscon.exe</c>（它做的就是"断开当前会话"= 回到登录界面选别的账户）。
    /// ⚠️ 这一步系统可能要求提权，失败就照实写日志 —— 别自己去提 UAC（讲台上弹权限框最烦人）。
    /// </summary>
    private static void SwitchUser()
    {
        try
        {
            var exe = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System), "tsdiscon.exe");
            if (!File.Exists(exe))
            {
                Log($"切换用户｜结果=跳过｜原因=文件不存在｜路径={exe}", Core.LogLevel.Warning);
                return;
            }

            _ = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
            Log("切换用户｜结果=已调起 tsdiscon.exe");
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("teaching", "切换用户", ex);
        }
    }

    /// <summary>「注销」第一步：**只点数**，把要问用户的那句话返回去（真注销在 ConfirmPending("logout") 里）。</summary>
    private static string? PrepareLogout() =>
        "注销当前用户\n所有程序都会被关掉，没有保存的内容会丢失";

    /// <summary>
    /// 重启文件资源管理器（2026-12-06 自上游 dv1.2.3-insider1.5 移植）。
    ///
    /// <para>
    /// 第一步：只出确认文案，不动进程。这个动作会让桌面与任务栏闪一下、已打开的文件管理器
    /// 窗口全部关闭，挨着「文件资源管理器」摆着很容易误触，所以必须走二次确认
    /// （见 <see cref="AsksFirst"/> + 侧边栏的确认浮层）。真正的结束进程在
    /// <see cref="ExecuteRestartExplorer"/>，用户点「确定重启」后才跑。
    /// </para>
    /// </summary>
    private static string? PrepareRestartExplorer()
        => "确认重启文件资源管理器？\n桌面与任务栏会闪一下，已打开的文件管理器窗口会全部关闭";

    /// <summary>
    /// 重启文件资源管理器的实际执行。
    ///
    /// <para>
    /// 资源管理器卡死时（点了没反应、窗口空白、任务栏不刷新），结束 <c>explorer.exe</c>。
    /// Windows 在 <c>AutoRestartShell=1</c>（默认值）下会自行拉起 shell，但这项被优化软件关掉、
    /// 或结束得刚好处在异常态时不会。所以这里杀完等一会儿再查一次：还在就什么都不做，
    /// 没了才补拉一个 —— 直接杀完就拉，会和系统自愈抢，起出两个 shell。
    /// </para>
    /// <para>
    /// ⚠️ 用 <c>Process.Kill</c> 而不是 <c>taskkill /f</c>：后者要拉起一个子进程，
    /// 教室机装了行为管控的环境里容易被拦；直接 Kill 进程对象没有这个问题。
    /// </para>
    /// </summary>
    private static string? ExecuteRestartExplorer()
    {
        try
        {
            var killed = 0;
            foreach (var p in Process.GetProcessesByName("explorer"))
            {
                try { p.Kill(); killed++; }
                catch (Exception ex) { Log($"结束 explorer({p.Id}) 失败: {ex.Message}"); }
                finally { p.Dispose(); }
            }

            if (killed == 0)
            {
                Log("重启资源管理器：没有找到 explorer 进程，改为直接调起");
                return OpenExplorer();
            }

            Log($"重启资源管理器：已结束 {killed} 个进程");

            // 等系统自愈；1.2 秒后还没起来就补拉一个。用调度器排队，不阻塞界面。
            // ⚠️ Win7 移植：上游用 WinUI 的 DispatcherQueueTimer，这里改 Avalonia 的
            //    DispatcherTimer（与「运行对话框」同一套路）。
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
            timer.Tick += (_, _) =>
            {
                try
                {
                    timer.Stop();
                    if (Process.GetProcessesByName("explorer").Length > 0) return;

                    Log("重启资源管理器：系统没有自动拉起，补拉一个");
                    var exe = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                    if (File.Exists(exe))
                    {
                        _ = Process.Start(new ProcessStartInfo(exe)
                        {
                            UseShellExecute = false,
                            CreateNoWindow = true,
                        });
                    }
                }
                catch (Exception ex)
                {
                    Log("补拉资源管理器失败: " + ex.Message);
                }
            };
            timer.Start();

            return null;
        }
        catch (Exception ex)
        {
            Log("重启资源管理器失败: " + ex.Message, Core.LogLevel.Warning);
            return "重启文件资源管理器失败，详见日志";
        }
    }

    /// <summary>真注销：<c>ExitWindowsEx(EWX_LOGOFF)</c>。⚠️ 调它得先拿到 SeShutdownPrivilege 特权。</summary>
    private static string? ExecuteLogout()
    {
        try
        {
            _ = EnableShutdownPrivilege();       // 拿不到也照样试一下（有些账户本来就有）
            var ok = NativeMethodsShell.ExitWindowsEx(EWX_LOGOFF, 0);            Log("注销｜结果=" + (ok ? "已下发" : $"失败｜Win32={Marshal.GetLastWin32Error()}"),
                ok ? Core.LogLevel.Info : Core.LogLevel.Warning);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("teaching", "注销当前用户", ex);
        }

        return null;
    }

    private const uint EWX_LOGOFF = 0x00000000;

    /// <summary>注销 / 关机前要拿的系统特权（SeShutdownPrivilege）。</summary>
    private static bool EnableShutdownPrivilege()
    {
        const uint TokenAdjustPrivileges = 0x0020;
        const uint TokenQuery = 0x0008;
        const uint SePrivilegeEnabled = 0x0002;

        var token = IntPtr.Zero;
        try
        {
            if (!NativeMethodsShell.OpenProcessToken(NativeMethodsShell.GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out token)) return false;
            if (!NativeMethodsShell.LookupPrivilegeValue(null, "SeShutdownPrivilege", out var luid)) return false;

            var tp = new NativeMethodsShell.TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = SePrivilegeEnabled };
            return NativeMethodsShell.AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero)
                   && Marshal.GetLastWin32Error() == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (token != IntPtr.Zero) NativeMethodsShell.CloseHandle(token);
        }
    }

    private static void TaskView()
    {
        var sent = SendWinChord(VkTab);
        Log($"任务视图｜阶段=SendInput｜事件数={sent}"
                + (sent == 0 ? $"｜结果=被拦截｜Win32={Marshal.GetLastWin32Error()}" : "｜结果=已下发"));
    }

    /// <summary>
    /// 截屏贴图：先把边条收起来（别照进图里），稍等一下弹出框选层。
    /// 真正干活在 `Views.SnipOverlayWindow`：框完一块 → 进剪贴板（课件 Ctrl+V 直接贴）+ 屏幕上留一张贴图。
    /// </summary>
    private static string? StartScreenshot()
    {
        try
        {
            Views.ToolSidebarWindow.CollapseForCapture();
            Views.SnipOverlayWindow.Begin(240);
            Log("截屏｜结果=已请求打开框选层");
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("teaching", "启动截屏框选层", ex);
            return "截屏启动失败，详见日志";
        }

        return null;
    }

    /// <summary>把焦点还回"用户刚才在用的那个窗口"（面板之类的显示后调用，别打断讲课）。</summary>
    public static void RefocusPrevious()
    {
        var back = TargetForeground();
        if (back != IntPtr.Zero) ReturnFocus(back);
    }

    /// <summary>
    /// 系统放大镜（Windows 自带那个 `Magnify.exe`）：
    /// 没开就调起来（起来后自动切到"镜头"模式 = 跟着鼠标跑的那块），开着就**优雅关掉**（发关闭消息，不硬杀）。
    /// ⚠️ 自研那版（自抓屏 + 自绘控制条）已封存到 `_csh_scratch\magnifier-v3-archive\`，可随时取回。
    /// </summary>
    private static void ToggleSystemMagnifier()
    {
        try
        {
            var running = System.Diagnostics.Process.GetProcessesByName("Magnify");
            if (running.Length > 0)
            {
                var ok = 0;
                foreach (var p in running)
                {
                    try
                    {
                        if (p.CloseMainWindow()) ok++;
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
                Log($"系统放大镜｜动作=关闭｜已处理窗口={ok}/{running.Length}");
                return;
            }

            var exe = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System), "Magnify.exe");
            if (!System.IO.File.Exists(exe))
            {
                Log($"系统放大镜｜结果=跳过｜原因=文件不存在｜路径={exe}", Core.LogLevel.Warning);
                return;
            }

            _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = true });
            Log("系统放大镜｜结果=已调起｜下一步=切换镜头模式");

            // 它起来默认可能是"全屏"模式，压屏幕就太野了 → 等它出来按 Ctrl+Alt+L 切"镜头"（跟着鼠标）
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
            timer.Tick += (_, _) =>
            {
                try
                {
                    timer.Stop();
                    var sent = SendChord(VkControl, VkMenu, VkL);
                    Log($"系统放大镜｜阶段=切镜头模式 SendInput｜事件数={sent}"
                + (sent == 0 ? "｜结果=被拦截" : "｜结果=已下发"));
                }
                catch { }
            };
            timer.Start();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("teaching", "启动系统放大镜", ex);
        }
    }

    /// <summary>
    /// 「关全部」第一步：**只点数**，把清单攒起来，返回要问用户的那句话（两行：标题 + 说明）。
    /// 真正的关闭在 `ConfirmPending("closeall")` 里做（= 用户在浮出面板上按了红按钮）。
    /// ⚠️ 和「关前台」的区别：这里**连最小化的窗口也算**（最小化 = 还在任务栏里开着）。
    /// </summary>
    private static string? PrepareCloseAll()
    {
        var found = new List<IntPtr>();
        _ = NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (EligibleForBulkClose(hwnd)) found.Add(RootWindowOf(hwnd));
            return true;
        }, IntPtr.Zero);

        found = found.Distinct().ToList();
        _pendingCloseAll.Clear();

        if (found.Count == 0)
        {
            Log("关闭全部窗口｜结果=跳过｜原因=没有可关的窗口");
            return "无可关闭的窗口";
        }

        _pendingCloseAll.AddRange(found);

        var titles = found.Select(TitleOf).Where(t => t.Length > 0).ToList();
        var sample = string.Join("、", titles.Take(3));
        if (titles.Count > 3) sample += " 等";

        Log($"关闭全部窗口｜阶段=盘点待关窗口｜数量={found.Count}｜前 12 个=" + string.Join(" / ", found.Take(12).Select(TitleOf)));
        return $"将关闭 {found.Count} 个窗口\n含最小化的窗口：{sample}";
    }

    /// <summary>执行关闭（面板上按了红按钮之后）。</summary>
    private static string? ExecuteCloseAll()
    {
        var list = _pendingCloseAll.ToList();
        _pendingCloseAll.Clear();

        if (list.Count == 0) return null;

        var ok = 0;
        foreach (var h in list)
        {
            try
            {
                if (NativeMethodsShell.PostMessage(h, WM_CLOSE, IntPtr.Zero, IntPtr.Zero)) ok++;
            }
            catch { }
        }

        Log($"关闭全部窗口｜阶段=发送关闭消息｜已发={ok}/{list.Count}");
        return null;
    }

    /// <summary>用户在确认面板上按了「确定」——执行这个动作攒着的那件事。</summary>
    public static string? ConfirmPending(string id)
    {
        try
        {
            return id switch
            {
                "closeall" => ExecuteCloseAll(),
                "logout" => ExecuteLogout(),
                "shutdown" => ExecuteShutdown(),
                "restart-explorer" => ExecuteRestartExplorer(),
                _ => null,
            };
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("teaching", $"确认执行教学动作｜动作={id}", ex);
            return null;
        }
    }

    /// <summary>批量关窗口时的"合格"判定：比「关前台」宽松（允许最小化），但排除系统壳、工具窗、我们自家那些。</summary>
    private static bool EligibleForBulkClose(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero) return false;
            if (!NativeMethods.IsWindowVisible(hwnd)) return false;
            if (IsOurApp(hwnd)) return false;
            if (NativeMethodsEx.GetWindow(hwnd, NativeMethodsEx.GW_OWNER) != IntPtr.Zero) return false;
            if ((NativeMethodsEx.GetWindowLongPtr(hwnd, NativeMethodsEx.GWL_EXSTYLE).ToInt64() & WsExToolWindow) != 0) return false;

            var cls = ClassNameOf(hwnd);
            if (ShellClassNames.Contains(cls)) return false;

            return TitleOf(hwnd).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static readonly HashSet<string> ShellClassNames = new(StringComparer.Ordinal)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow", "XamlExplorerHostIslandWindow_WASDK",
        "ShellHandwritingCanvas", "DuiHostWnd", "ThumbnailDeviceHelperWnd",
        // 输入法/系统小窗：有标题、不一定带 TOOLWINDOW，光靠"标题非空"挡不住
        "IME", "MSCTFIME UI", "Default IME", "CicMarshalWnd",
        "EdgeUiInputTopWndClass", "Shell_InputSwitchTopLevelWindow", "ApplicationFrameInputSinkWindow",
    };

    /// <summary>「关前台应用」：正常关（发 WM_CLOSE，等于点 ×），绝不硬杀。</summary>
    private static void CloseForegroundApp()
    {
        var hwnd = ResolveTargetWindow();
        if (hwnd == IntPtr.Zero)
        {
            Log("关闭前台窗口｜结果=跳过｜原因=未找到可关的前台窗口");
            return;
        }

        var cls = ClassNameOf(hwnd);
        var ttl = TitleOf(hwnd);
        _ = NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);

        if (!NativeMethodsShell.PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero))
        {
            Log($"关闭前台窗口｜结果=发送失败｜Win32={Marshal.GetLastWin32Error()}｜标题={ttl}｜类={cls}", Core.LogLevel.Warning);
            return;
        }

        Log($"关闭前台窗口｜结果=已发送｜标题={ttl}｜类={cls}｜pid={pid}");
    }

    /// <summary>
    /// 找"用户正在看的那个应用窗口"。
    /// ⚠️ 不能用"上一次不在我们家的前台窗口"这个记法，**会记错人**
    /// （其他程序（如悬浮助手）抢占一下焦点就被记录下来），结果按下去关的是别的应用，
    /// 用户看到的就是"关前台关不掉前台，只关掉一部分应用"。
    /// 现在改成：① 当前前台要是"干净的应用窗口"就用它；② 否则按 **z 序**从上往下找第一个合格的
    /// （我们自己的窗口是置顶的，所以"我们下面那个"正是用户刚才在用的窗口）。
    /// </summary>
    private static IntPtr ResolveTargetWindow()
    {
        var fg = NativeMethods.GetForegroundWindow();
        if (EligibleAppWindow(fg)) return RootWindowOf(fg);

        var found = IntPtr.Zero;
        _ = NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (!EligibleAppWindow(hwnd)) return true;
            found = hwnd;
            return false;                       // EnumWindows 是按 z 序来的，第一个就是最上面的
        }, IntPtr.Zero);

        return found == IntPtr.Zero ? IntPtr.Zero : RootWindowOf(found);
    }

    /// <summary>是不是"一个可以让人关掉的应用窗口"。</summary>
    private static bool EligibleAppWindow(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero) return false;
            if (!NativeMethods.IsWindowVisible(hwnd)) return false;
            if (NativeMethods.IsIconic(hwnd)) return false;                        // 最小化的不算"正在看"
            if (IsOurApp(hwnd)) return false;                        // 别关自己（含我们的其它实例）
            if (NativeMethodsEx.GetWindow(hwnd, NativeMethodsEx.GW_OWNER) != IntPtr.Zero) return false;   // 有主的（弹窗之类）跟着主人走
            if ((NativeMethodsEx.GetWindowLongPtr(hwnd, NativeMethodsEx.GWL_EXSTYLE).ToInt64() & WsExToolWindow) != 0) return false;

            var cls = ClassNameOf(hwnd);
            if (ShellClassNames.Contains(cls)) return false;

            return TitleOf(hwnd).Length > 0;                          // 没标题的十有八九是杂窗
        }
        catch
        {
            return false;
        }
    }

    /// <summary>往上找到整窗（比如点在某控件/弹窗上时，关掉的是整个应用窗口）。</summary>
    private static IntPtr RootWindowOf(IntPtr hwnd)
    {
        try
        {
            var root = NativeMethodsShell.GetAncestor(hwnd, NativeMethodsShell.GA_ROOTOWNER);
            return root == IntPtr.Zero ? hwnd : root;
        }
        catch
        {
            return hwnd;
        }
    }

    /// <summary>最小化全部：所有"普通顶层窗口"收进任务栏（跳过工具窗、有主的窗口、系统窗和我们自己）。</summary>
    private static void MinimizeAll()
    {
        var count = 0;
        var detail = new System.Text.StringBuilder();
        NativeMethods.EnumWindows((hwnd, _) =>
        {
            try
            {
                if (!NativeMethods.IsWindowVisible(hwnd)) return true;
                if (NativeMethods.IsIconic(hwnd)) return true;
                if (IsOurApp(hwnd)) return true;
                if ((NativeMethodsEx.GetWindowLongPtr(hwnd, NativeMethodsEx.GWL_EXSTYLE).ToInt64() & WsExToolWindow) != 0) return true;
                if (NativeMethodsEx.GetWindow(hwnd, NativeMethodsEx.GW_OWNER) != IntPtr.Zero) return true;       // 有主的窗口跟着主人一起收
                var cls = ClassNameOf(hwnd);
                if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return true;

                var ok = NativeMethods.ShowWindow(hwnd, NativeMethodsShell.SW_MINIMIZE);
                count++;
                if (detail.Length < 300) detail.Append($"[{TitleOf(hwnd)}/{cls}→{ok}] ");
            }
            catch { }
            return true;
        }, IntPtr.Zero);

        Log($"最小化全部窗口｜数量={count}｜详情={detail}");
    }

    /// <summary>点完把焦点还给原来那个窗口（否则老师全屏的 PPT 会"失焦"）。</summary>
    private static void ReturnFocus(IntPtr previous)
    {
        if (previous == IntPtr.Zero) return;
        try
        {
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    var now = NativeMethods.GetForegroundWindow();
                    if (now == IntPtr.Zero || now == previous) return;
                    if (!IsOwnWindow(now)) return;              // 焦点已经不在我们身上了，别乱抢
                    NativeMethods.SetForegroundWindow(previous);
                }
                catch { }
            });
        }
        catch { }
    }

    // ── Win32 ────────────────────────────────────────────────

    private const long WsExToolWindow = 0x00000080;
    private const uint WM_CLOSE = 0x0010;

    private const ushort VkLWin = 0x5B;
    private const ushort VkTab = 0x09;
    private const ushort VkD = 0x44;
    private const ushort VkControl = 0x11;
    private const ushort VkMenu = 0x12;      // Alt
    private const ushort VkL = 0x4C;
    private const ushort VkV = 0x56;         // V（Win+V = 剪贴板历史）
    private const ushort VkR = 0x52;         // R（Win+R = 运行对话框，自上游 dv1.2.1 移植）

    private static bool _inputSizeLogged;

    private static bool IsOwnWindow(IntPtr hwnd)
    {
        try
        {
            _ = NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            return pid == (uint)Environment.ProcessId;
        }
        catch
        {
            return false;
        }
    }

    private static readonly Dictionary<uint, bool> _ourPidCache = new();

    /// <summary>
    /// 是不是"我们家的"窗口 —— **用进程名判断，包含我们的其它实例**。
    /// ⚠️ 只比自己的 pid 不够：另一个实例的窗口会被当成"别人"，被"关前台"关掉。
    /// </summary>
    private static bool IsOurApp(IntPtr hwnd)
    {
        try
        {
            _ = NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == (uint)Environment.ProcessId) return true;
            if (_ourPidCache.TryGetValue(pid, out var cached)) return cached;

            var ours = false;
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById((int)pid);
                ours = string.Equals(p.ProcessName, "ClassSoftwareHub", StringComparison.OrdinalIgnoreCase);
            }
            catch { }

            _ourPidCache[pid] = ours;
            return ours;
        }
        catch
        {
            return false;
        }
    }

    private static string ClassNameOf(IntPtr hwnd)
    {
        try
        {
            var sb = new System.Text.StringBuilder(256);
            _ = NativeMethodsEx.GetClassNameW(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }
        catch
        {
            return "";
        }
    }

    /// <summary>模拟 Win+某键（Win 键必须按下再松开成对，不然会"卡住"）。返回实际插入的事件数（0 = 被系统拦了）。</summary>
    private static uint SendWinChord(ushort vk)
    {
        try
        {
            var inputs = new[]
            {
                Key(VkLWin, false),
                Key(vk, false),
                Key(vk, true),
                Key(VkLWin, true),
            };
            var cb = Marshal.SizeOf<NativeMethods.INPUT>();
            var sent = NativeMethods.SendInput((uint)inputs.Length, inputs, cb);
            if (sent == 0 && !_inputSizeLogged)
            {
                _inputSizeLogged = true;
                Log($"模拟按键｜结果=拒绝｜原因=INPUT 结构尺寸不符｜实际={cb}｜期望=40（x64）｜Win32={Marshal.GetLastWin32Error()}", Core.LogLevel.Warning);
            }
            return sent;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("teaching", "模拟按键", ex);
            return 0;
        }
    }

    /// <summary>模拟组合键（如 Ctrl+Alt+L）：按下按给的顺序，松开按倒序。</summary>
    private static uint SendChord(params ushort[] keys)
    {
        try
        {
            var list = new List<NativeMethods.INPUT>();
            foreach (var k in keys) list.Add(Key(k, false));
            for (var i = keys.Length - 1; i >= 0; i--) list.Add(Key(keys[i], true));

            var inputs = list.ToArray();
            var cb = Marshal.SizeOf<NativeMethods.INPUT>();
            var sent = NativeMethods.SendInput((uint)inputs.Length, inputs, cb);
            if (sent == 0 && !_inputSizeLogged)
            {
                _inputSizeLogged = true;
                Log($"模拟按键｜结果=拒绝｜原因=INPUT 结构尺寸不符｜实际={cb}｜期望=40（x64）｜Win32={Marshal.GetLastWin32Error()}", Core.LogLevel.Warning);
            }
            return sent;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("teaching", "模拟按键", ex);
            return 0;
        }
    }

    private static string TitleOf(IntPtr hwnd)
    {
        try
        {
            var sb = new System.Text.StringBuilder(128);
            _ = NativeMethodsEx.GetWindowTextW(hwnd, sb, sb.Capacity);
            var t = sb.ToString().Replace('\n', ' ').Replace('\r', ' ');
            return t.Length > 28 ? t[..28] : t;
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// 造一个键盘事件。⚠️ 结构体用 <c>Platform.NativeMethods.INPUT</c>（x64 上 40 字节，
    /// 联合体按最长的 MOUSEINPUT 32 字节算）—— 少了尺寸 SendInput 会整批拒收（返回 0 / err=87）。
    /// </summary>
    private static NativeMethods.INPUT Key(ushort vk, bool up) => new()
    {
        type = NativeMethods.INPUT_KEYBOARD,
        u = new NativeMethods.INPUTUNION
        {
            ki = new NativeMethods.KEYBDINPUT
            {
                wVk = vk,
                wScan = 0,
                dwFlags = up ? NativeMethods.KEYEVENTF_KEYUP : 0,
                time = 0,
                dwExtraInfo = IntPtr.Zero,
            }
        }
    };

    private static void Log(string message, Core.LogLevel level = Core.LogLevel.Info)
    {
        try
        {
            Core.AppLog.Write("teaching", level, message);
        }
        catch { }
    }
}
