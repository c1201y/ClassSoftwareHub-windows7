// TODO(win7): 上游用 Microsoft.UI.Dispatching.DispatcherQueue.CreateTimer()（IsRepeating=false）起单次定时器，
//   移植版换成 Avalonia.Threading.DispatcherTimer（默认重复，Tick 里自己 Stop()，语义等价）；
//   "当前线程没有 DispatcherQueue" 的分支改由 Dispatcher.UIThread.CheckAccess() 表达。
// TODO(win7): 上游 Log(...) 走 Core.AppLog.Info("memory", ...)；本仓库已有 Core.AppLog，照用，
//   不再自己写 memory.log 文件（那是旧基线的做法）。
// TODO(win7): kernel32 / psapi / user32 的 P/Invoke 按上游在文件内自带（EmptyWorkingSet / GetLastInputInfo），
//   不依赖 Platform/NativeMethodsMemory。
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia.Threading;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// 内存回收（教学机 8G 内存，不能一路涨上去）。
///
/// 两步走：
///   ① 先让东西能被放掉 —— 页面不再被 Frame 永久钉住（CacheSize 有限）、
///      每个页面自己 Unloaded 时停掉自己的定时器（定时器会通过委托把页面对象钉在内存里）
///   ② 再把内存真还给系统 —— GC + EmptyWorkingSet（把闲置页丢进系统 standby list，
///      进程的工作集会立刻降下来，别的程序要用内存时系统优先回收）
///
/// ⛔⛔ **切页路径的回收绝不能在 UI 线程上做**（"跳一页收一次"的激进思路可以保留，实现不能照旧）。
///   被否掉的实现：在 **UI 线程**上跑 `GC.Collect` + `WaitForPendingFinalizers`【阻塞】，还延时 3 秒 ——
///   正好落在用户"切过去、刚开始滚动/点击"的瞬间，所以是"切过去先顿一下、回来更顿"；
///   现在这版：触发点只做一次节流判断，回收本体走的还是 <see cref="DoTrim"/> 的**后台线程**、
///   `blocking:false`、不阻塞 UI；并且由调用方错开约 0.6 秒（等切页动画与首帧过去）再触发。
///   也就是说："顿"的根源（UI 线程阻塞回收）不能回来，回来的只是"收得勤"。
///
/// 触发条件（用户可见地乱点，占用也能顶到半个 G）：
///   若只在"窗口看不见"（托盘 / 最小化）时收 —— 用户不最小化就永远收不到，等于没有回收。
///   所以**三条路都能收**：
///     · 窗口看不见 → 立刻收（最该收的时候，不等水位、不等停手）
///     · 切一页   → 停稳约 0.6 秒收一次（见上）
///     · 窗口可见 → **水位 + 停手** 双条件，由 <see cref="StartWatch"/> 起的巡检线程每 5 秒问一次
///   "停手"用系统级最后输入时间（<c>GetLastInputInfo</c>）判断：不挂钩子、零侵入、也不区分
///   用户在我们窗口里还是别的窗口里 —— 反正他此刻没在操作，收一下就不会被感觉到。
///   水位分两档：软水位等停手 10 秒（多半在看内容），硬水位只等 2.5 秒（再涨就要出事，宁可顿一下）。
///
/// ⚠️ 软水位会**自适应抬高**：回收完工作集仍然高于水位，说明那部分是刚需（内容包 / WebView2 常驻），
///    于是把水位抬上去 —— 否则每 30 秒白收一次，抖动比多占那点内存更伤（见 <see cref="_softFloor"/>）。
/// </summary>
public static class MemoryTrimmer
{
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    // ══════════ 触发参数（改之前先想清楚代价）══════════

    /// <summary>软水位初始值：工作集超过它就"想收"了，但要等用户停手。</summary>
    private const long SoftWaterMarkBytes = 320L * 1024 * 1024;

    /// <summary>硬水位：到这儿就别等了（只在用户正按着鼠标那一下躲一躲）。</summary>
    private const long HardWaterMarkBytes = 512L * 1024 * 1024;

    /// <summary>软水位下要"停手"多久才算没在用。</summary>
    private const int IdleSoftMs = 10000;

    /// <summary>硬水位下要"停手"多久 —— 只是躲开"手正按着"那一下。</summary>
    private const int IdleHardMs = 2500;

    private const int CooldownSoftMs = 30000;
    private const int CooldownHardMs = 10000;
    /// <summary>回收冷却（不可见态）。⛔ 必须明显大于 <see cref="PollMs"/>，否则等于"每拍必收"。</summary>
    /// <remarks>
    /// 2026-12-08：原来是 4000（小于 PollMs=5000），于是托盘态下每 5 秒一定回收一次 ——
    /// 每小时 720 次 Gen2 GC + EmptyWorkingSet。提到 60 秒后变成每小时最多 60 次，
    /// 且下面还加了水位前置条件，正常情况（工作集没过软水位）一次都不会收。
    /// </remarks>
    private const int CooldownHiddenMs = 60000;

    /// <summary>巡检间隔。</summary>
    private const int PollMs = 5000;

    /// <summary>切页回收的节流：连着点导航时不要每一下都 GC（两下导航间隔常小于 1 秒）。</summary>
    private const int NavCooldownMs = 1200;

    /// <summary>切页之后等这么久再收 —— 让切页动画和首帧先过去，别跟在建的页面抢内存页。</summary>
    private const int NavDelayMs = 600;

    /// <summary>"够水位了但还没收"的观察日志最小间隔（别把日志刷爆）。</summary>
    private const int ObserveLogMs = 60000;

    /// <summary>基线日志间隔：每 5 分钟记一行"现在多少"。</summary>
    private const int BaselineLogMs = 5 * 60 * 1000;

    /// <summary>回收后仍高于水位时，往上抬多少作余量。</summary>
    private const long SoftFloorPaddingBytes = 64L * 1024 * 1024;

    /// <summary>当前是否处于「窗口不可见」的连续回收段（只记第一枪与最后汇总，中间静默）。</summary>
    private static bool _hiddenTrimActive;

    /// <summary>该段里被静默掉的回收次数（回到可见时汇总成一条日志）。</summary>
    private static int _hiddenQuietCount;

    private static DateTimeOffset _last = DateTimeOffset.MinValue;
    private static readonly object Gate = new();
    private static Thread? _watch = null;
    private static DateTimeOffset _lastObserve = DateTimeOffset.MinValue;
    private static DateTimeOffset _lastBaseline = DateTimeOffset.MinValue;

    /// <summary>
    /// 软水位的**自适应下限**：回收完工作集仍然高于水位，说明那部分是刚需
    /// （内容包 / WebView2 常驻之类），就把水位抬上去。
    /// 否则一旦基线本来就高于水位，会每 30 秒白收一次 —— 抖动比多占那点内存更伤。
    /// 上限不超过硬水位；只升不降（降下去只会在下次回收时再抬回来，白折腾）。
    /// </summary>
    private static long _softFloor = SoftWaterMarkBytes;

    /// <summary>
    /// 由 <c>MainWindow</c> 注入：返回 true 表示"窗口此刻用户看不见"（收进托盘 / 最小化）。
    /// 看不见时**不做水位与停手判断，直接收** —— 这是最该收的时候。
    /// 没注入时按"看得见"处理（只走水位那条路，保守但不会把界面卡住）。
    /// </summary>
    public static Func<bool>? IsIdle { get; set; }

    /// <summary>上一次回收把托管堆压下去多少（字节），界面上可以显示。</summary>
    public static long LastFreedBytes { get; private set; }

    /// <summary>累计回收次数（排查用）。</summary>
    public static int TrimCount { get; private set; }

    /// <summary>最近一次测到的**进程工作集**（字节）——日志与排查用。</summary>
    public static long LastWorkingSetBytes { get; private set; }

    /// <summary>
    /// 起巡检线程（幂等，重复调用不会起第二条）。
    /// ⚠️ <c>IsBackground = true</c>：这条线程绝不能拦住进程退出。
    /// 由 <c>MainWindow</c> 在注入 <see cref="IsIdle"/> 之后调用一次。
    /// </summary>
    public static void StartWatch()
    {
        lock (Gate)
        {
            if (_watch is { IsAlive: true }) return;

            _watch = new Thread(WatchLoop)
            {
                IsBackground = true,
                Name = "csh-mem-watch",
            };
            _watch.Start();
        }
    }

    /// <summary>巡检：定时问一次"现在该不该收"。判定全在 <see cref="Trim"/> 里，这里不重复写一遍。</summary>
    private static void WatchLoop()
    {
        while (true)
        {
            try { Thread.Sleep(PollMs); }
            catch { return; }

            try { Trim(); }
            catch { /* 巡检绝不能把进程搞崩 */ }
        }
    }

    /// <summary>
    /// 收一次。判定与节流都在这里，调用方不用自己判断。
    /// <paramref name="force"/> = 用户主动触发，忽略一切判断与节流。
    /// </summary>
    public static void Trim(bool force = false)
    {
        if (force) { Run("用户主动", 0); return; }

        var hidden = IsIdle is { } idleFn && SafeCall(idleFn);
        var ws = CurrentWorkingSet();
        LastWorkingSetBytes = ws;

        // 基线日志（每 5 分钟一行，第一次调用就会记 —— 相当于"启动基线"）。
        // 为什么必须有：工作集没到水位时上面几条路一条都不会写日志，memory.log 就是空的 ——
        // 而"到底涨到多少、涨得快不快"正是排查内存问题的第一手信息。
        MaybeBaseline(ws);

        if (hidden)
        {
            // ⛔⛔ 降噪（自上游 dv1.1.3 移植）：窗口不可见时每 5 秒就能收一次，若**每次都记一条**，
            //     日志的绝大部分都是重复的「第 N 次（窗口不可见）」，把真正有用的东西全冲掉了。
            //     现在：**只在刚切到不可见时记一条**（那是"什么时候开始看不见"的锚点），
            //     之后照常回收但日志静默；等回到可见再汇总记一次次数。
            //     ⚠️ 回收本身一次都没少 —— 静默的只是日志。
            //
            // ⛔⛔⛔ 2026-12-08（性能，实测）：这条分支原来**不看水位**，只要窗口不可见就收，
            //     而 CooldownHiddenMs=4000 比巡检间隔 PollMs=5000 还短 ⇒ 等于**每 5 秒必收一次**。
            //     即：应用收进托盘（教室机上整天就是这个状态）时，
            //       每分钟 12 次、每小时 720 次、一个上午约 3000 次
            //       "两次阻塞式 Gen2 GC + WaitForPendingFinalizers + EmptyWorkingSet"。
            //     危害不只是白烧 CPU：EmptyWorkingSet 会把 Avalonia / Skia 刚画好的页、
            //     字形缓存整个换出去，下一次重绘全靠**硬缺页从磁盘重新读**。
            //     在机械盘教室机上，这正是"用着用着就卡了"的成因。
            //     处置：窗口不可见这条路也**必须先过水位**，并且把冷却拉长到 60 秒；
            //     托盘态下真正需要回收时（工作集涨过软水位）依然会收，只是不再无脑每 5 秒收一次。
            if (ws >= _softFloor && !_hiddenTrimActive)
            {
                if (Run("窗口不可见", CooldownHiddenMs))
                {
                    _hiddenTrimActive = true;
                    _hiddenQuietCount = 0;
                }
            }
            else if (ws >= _softFloor && Run("窗口不可见", CooldownHiddenMs, quiet: true))
            {
                _hiddenQuietCount++;
            }
            return;
        }

        if (_hiddenTrimActive)
        {
            _hiddenTrimActive = false;
            if (_hiddenQuietCount > 0)
                Log($"静默回收汇总｜窗口=不可见｜次数={_hiddenQuietCount}｜说明=同类事件已合并，不再逐条记录");
            _hiddenQuietCount = 0;
        }

        if (ws < _softFloor) return;

        var idle = HostIdleMs();
        var hard = ws >= HardWaterMarkBytes;
        var needIdle = hard ? IdleHardMs : IdleSoftMs;

        if (idle < needIdle)
        {
            // 够水位了，但用户还在动 —— 记一条观察日志（节流），
            // 好让事后能回答"当时涨到多少、为什么没收"。
            Observe(ws, idle, hard);
            return;
        }

        Run($"{Mb(ws):0}MB / 停手 {idle / 1000.0:0.#}s{(hard ? " / 硬水位" : "")}",
            hard ? CooldownHardMs : CooldownSoftMs);
    }

    /// <summary>
    /// 切完一页之后调（<c>Pages/ShellPage.xaml.cs</c> 的 <c>ContentFrame.Navigated</c>）。
    ///
    /// 行为：错开 <see cref="NavDelayMs"/> 再收一次；连点导航时由 <see cref="NavCooldownMs"/> 节流。
    /// **不看水位、不等停手** —— "跳一页收一次"。
    ///
    /// ⚠️ 回收绝不在 UI 线程上同步做（详见类注释）。这里只是"触发"：UI 线程上仅有一次节流判断，回收本体在后台线程。
    /// </summary>
    public static void ScheduleAfterNavigate()
    {
        try
        {
            // ⚠️ 移植：原版 DispatcherQueue.GetForCurrentThread() 在非 UI 线程返回 null → 直接收。
            //    Avalonia 的等价判定是 Dispatcher.UIThread.CheckAccess()。
            if (!Dispatcher.UIThread.CheckAccess()) { OnNavigated(); return; }

            // ⚠️ 移植：原版 DispatcherQueue.CreateTimer() + IsRepeating=false（单次）。
            //    Avalonia 的 DispatcherTimer 默认重复，Tick 里自己 Stop() 即单次语义。
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(NavDelayMs) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                OnNavigated();
            };
            timer.Start();
        }
        catch
        {
            OnNavigated();
        }
    }

    /// <summary>
    /// 切页回收本体（节流走 <see cref="Run"/> 那个共享的"上次回收时间"，不会跟别的路重复收）。
    ///
    /// ⛔⛔ 切页这条**只做后台 GC，绝不动工作集**（2026-11-03 修正）。
    ///
    ///   之前的写法是切页 600ms 后照样 EmptyWorkingSet，理由是"跳一页收一次"。实测日志：
    ///       <c>第 1 次（切页）：工作集 191.2 → 30.4 MB，托管堆 19.8 → 19.8 MB</c>
    ///   工作集被砍掉 161MB，托管堆一个字节没降 —— 说明被丢掉的全是**刚渲染好的页面资源**
    ///   （字形缓存、位图、渲染表面），不是垃圾。那 600ms 正好是用户切过去开始滚动 / 点击的时刻，
    ///   接下来每一次绘制都要把这些页从 standby 或磁盘调回来。内存紧张的机器上（8G 还开着
    ///   希沃 / PPT / 浏览器）这些页早已被换到磁盘，回来就是**硬页错误** ——
    ///   "切过去先顿一下"就是这么来的。
    ///
    ///   ⚠️ 移后台线程并不能解决：EmptyWorkingSet 影响的是**整个进程**的物理页，
    ///      UI 线程下一次访问照样要 page fault。要改的是**时机**，不是线程。
    ///
    ///   现在：切页只清垃圾（GC），工作集留给"窗口不可见"和"用户停手够久"两条路去收 ——
    ///   那两个时机用户本来就没在操作，换页无感。
    /// </summary>
    private static void OnNavigated()
    {
        var ws = CurrentWorkingSet();

        // ⛔ 2026-12-22（Win7 性能）：Win7 机器工作集常年在 300~350MB（里层大半是 Skia/原生字形与
        //    位图页，托管堆只有 50~120MB），于是「超软水位」几乎一直成立，切一页就排一次全代 GC。
        //    真机日志：一分钟内 17 次「原因=切页｜仅 GC」，而托管堆 117.5 → 117.5 MB 分毫未降 ——
        //    这几十次 gen2 全是在 4 线程老车上白白让 UI 线程停一下。
        //    处置：Win7 的切页回收门槛抬到**硬水位**；真正到 512MB 才用「切页」这条路收。
        //    Win10+ 保持原样（内存宽裕，且这里只是个便宜的兜底判断）。
        var navFloor = Platform.OsInfo.IsWindows7 ? HardWaterMarkBytes : _softFloor;

        // 没到水位就不收：用户连点导航时，每 1.2 秒一次全代 GC 本身就是负担。
        if (ws < navFloor) return;

        Run("切页", NavCooldownMs, trimWorkingSet: false);
    }

    /// <summary>
    /// 过节流就真收（换后台线程做）。返回 <c>true</c> = 这次真的收了（没过节流）。
    /// <paramref name="quiet"/> = 收但**不写日志**（只用于"窗口不可见"那种反复触发的场合）。
    /// <paramref name="trimWorkingSet"/> = 是否连工作集一起砍（<c>false</c> = 只做 GC，不换页）。
    /// </summary>
    private static bool Run(string reason, int cooldownMs, bool quiet = false, bool trimWorkingSet = true)
    {
        lock (Gate)
        {
            var now = DateTimeOffset.Now;
            if ((now - _last).TotalMilliseconds < cooldownMs) return false;
            _last = now;
            TrimCount++;
        }

        // 换后台线程做：GC / EmptyWorkingSet 都不需要 UI 线程，别在这儿堵界面
        System.Threading.Tasks.Task.Run(() => DoTrim(reason, quiet, trimWorkingSet));
        return true;
    }

    private static void DoTrim(string reason, bool quiet = false, bool trimWorkingSet = true)
    {
        try
        {
            var wsBefore = CurrentWorkingSet();
            var before = GC.GetTotalMemory(false);

            // ⛔ 只收一次，不要收两次，也不要等终结器。
            //
            //   2026-12-08（性能）：原来这里是
            //        GC.Collect(...) → GC.WaitForPendingFinalizers() → GC.Collect(...)
            //   WaitForPendingFinalizers 会**阻塞当前线程直到所有终结器跑完**，
            //   而教室机上常见的终结器（上一轮的 Bitmap / WebView2 / COM RCW）可能要几十上百毫秒。
            //   第二次 GC 是为第一次没能回收的对象补一刀 —— 但那部分恰恰是终结器队列里的东西，
            //   阻塞等完再收的收益远小于它带来的停顿，而且这条路径在托盘态下本来就已降到低频。
            //   现在收一次、不等终结器：托管堆该收的照样收，工作集交给下面的 EmptyWorkingSet。
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false, compacting: false);

            var after = GC.GetTotalMemory(false);
            LastFreedBytes = Math.Max(0, before - after);

            // 切页那条路不换页（理由见 OnNavigated 的长注释）：丢掉的全是刚渲染好的页面资源。
            if (trimWorkingSet) EmptyWorkingSet(GetCurrentProcess());

            var wsAfter = CurrentWorkingSet();
            LastWorkingSetBytes = wsAfter;

            // 工作集是**真实占用**，托管堆只是其中一部分 —— 两个数都记，
            // 才能分清"内存被托管对象占着"（GC 能收回来）还是"被非托管/常驻模块占着"（收了也不降）。
            // ⚠️ quiet 的一枪不写这一行（见 Run 的注释）；失败那条仍然照写，不受 quiet 影响。
            if (!quiet)
                Log($"内存回收｜次数={TrimCount}｜原因={reason}｜工作集={Mb(wsBefore):0.#} → {Mb(wsAfter):0.#} MB" +
                    $"｜托管堆={Mb(before):0.#} → {Mb(after):0.#} MB｜换页={(trimWorkingSet ? "已执行" : "未执行（仅 GC）")}");

            // 只有真砍过工作集，这个读数才能回答"哪部分是刚需"。
            // 没砍就抬水位 = 把闸门自己顶穿，之后再也不收了。
            if (trimWorkingSet) RaiseFloorIfNeeded(wsAfter);
        }
        catch (Exception ex)
        {
            // 回收失败是要能查的事，固定按警告记（发布版里 Debug.WriteLine 没人监听、
            // 调试级日志又会被「调试」筛选拦掉）。
            Core.AppLog.Catch("memory", "回收工作集内存", ex);
        }
    }

    /// <summary>收完还是那么高 → 那部分是刚需，把软水位抬上去，免得每 30 秒白收一次。</summary>
    private static void RaiseFloorIfNeeded(long wsAfter)
    {
        if (wsAfter <= _softFloor) return;

        var raised = Math.Min(wsAfter + SoftFloorPaddingBytes, HardWaterMarkBytes);
        if (raised <= _softFloor) return;

        _softFloor = raised;
        Log($"软水位自适应｜原因=回收后工作集仍高于软水位（属刚需部分）｜回收后={Mb(wsAfter):0.#}MB｜新软水位={Mb(raised):0.#}MB");
    }

    /// <summary>
    /// 基线日志：每 5 分钟记一行"现在多少"（第一次调用就记，等于启动基线）。
    /// 工作集没到水位的时候，上面几条路一条都不会写日志 —— memory.log 会是空的。
    /// 而"到底涨到多少、涨得快不快"正是这条日志首先要回答的问题。
    /// </summary>
    private static void MaybeBaseline(long ws)
    {
        lock (Gate)
        {
            var now = DateTimeOffset.Now;
            if ((now - _lastBaseline).TotalMilliseconds < BaselineLogMs) return;
            _lastBaseline = now;
        }

        Log($"内存基线｜工作集={Mb(ws):0.#} MB｜托管堆={Mb(GC.GetTotalMemory(false)):0.#} MB");
    }

    /// <summary>
    /// 记一条"够水位了但没到停手条件"的观察日志（节流 60 秒）。
    /// 没有它，日志里只剩"回收了几次"，看不出什么时候涨起来、为什么没被收 ——
    /// 而"涨到半个 G"这类问题的第一问正是这个。
    /// </summary>
    private static void Observe(long ws, int idle, bool hard)
    {
        lock (Gate)
        {
            var now = DateTimeOffset.Now;
            if ((now - _lastObserve).TotalMilliseconds < ObserveLogMs) return;
            _lastObserve = now;
        }

        Log($"内存观察｜工作集={Mb(ws):0.#}MB｜水位={(hard ? "已过硬水位" : "超软水位")}" +
            $"｜用户停手={idle / 1000.0:0.#}s｜处置=暂不回收");
    }

    /// <summary>
    /// 等界面渲染停稳再收（托盘 / 最小化那条路调它）。
    /// ⚠️ 真正决定收不收的是 <see cref="Trim"/> —— 这个延时只是让"刚最小化又马上还原"这种
    ///    一秒钟的来回不要白忙。
    /// </summary>
    public static void TrimLater(int delayMs = 3000, bool force = false)
    {
        try
        {
            // ⚠️ 移植：原版不在 UI 线程时 GetForCurrentThread() 为 null → 直接收。
            //    Avalonia 的等价判定是 Dispatcher.UIThread.CheckAccess()。
            if (!Dispatcher.UIThread.CheckAccess()) { Trim(force); return; }

            // ⚠️ 移植：原版 DispatcherQueue.CreateTimer() + IsRepeating=false（单次）。
            //    DispatcherTimer 默认重复，Tick 里自己 Stop() 即单次语义。
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delayMs) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                Trim(force);
            };
            timer.Start();
        }
        catch
        {
            Trim(force);
        }
    }

    /// <summary>进程当前工作集（64 位）。读不到返回 0 —— 调用方按"低于水位"处理即可。</summary>
    private static long CurrentWorkingSet()
    {
        // ⚠️ 用 Environment.WorkingSet 而不是 Process.GetCurrentProcess().WorkingSet64：
        //    后者每次都要 OpenProcess 自己的句柄再 Dispose，而本方法是 5 秒一次的巡检热路径。
        //    Environment.WorkingSet 是同一份数据的托管读取，零句柄、零分配。
        try { return Environment.WorkingSet; }
        catch { return 0; }
    }

    /// <summary>
    /// 系统级"用户停手多久了"（毫秒）。读数失败返回 0（当作他正在操作 —— 宁可不收）。
    /// </summary>
    private static int HostIdleMs()
    {
        try
        {
            var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
            if (!GetLastInputInfo(ref info)) return 0;

            // ⚠️ 必须用 uint 减法：Environment.TickCount 是 32 位、约 49.7 天回绕一次，
            //    直接相减会在回绕点得到一个巨大的负数（那一次就永远等不到"停手"）。
            var elapsed = unchecked((uint)Environment.TickCount - info.dwTime);
            return elapsed > int.MaxValue ? 0 : (int)elapsed;
        }
        catch { return 0; }
    }

    private static bool SafeCall(Func<bool> f)
    {
        try { return f(); }
        catch { return false; }      // 判断不了就当作"看得见"（保守：只走水位那条路）
    }

    private static double Mb(long bytes) => bytes / 1048576.0;

    private static void Log(string message)
    {
        try
        {
            // ⚠️ 走「调试」而不是「信息」（自上游 dv1.1.3 移植，降噪）：内存回收每次切页都写，
            //    若按信息级记会成为全部日志里最大的一头。它不是"发生了什么"，而是"探针读数" ——
            //    归到调试级别，日志页把「调试」滤掉即可，需要深挖时再勾回来。
            Core.AppLog.Debug("memory", message);
        }
        catch { }
    }
}
