using System;
using System.Collections;
using System.Reflection;
using Avalonia;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace ClassSoftwareHub.Desktop.Platform;

/// <summary>
/// 把「滚动手势识别器」从视觉树上摘掉 —— 本项目 0xC00000FD 崩溃的根因处置。
///
/// <para>
/// 崩溃链条（三次 dump 完全一致）：
///    <c>ScrollGestureRecognizer</c> 在 PointerReleased 之后延时发 <c>ScrollGesture</c>
///    → <c>ScrollContentPresenter.OnScrollGesture</c> 里 <c>SetCurrentValue(Offset)</c>
///    → <c>ScrollViewer.Offset</c> 的**双向模板绑定**把值推回 presenter
///    → presenter 的 <c>OnPropertyChanged</c> 再写一次 Offset ……
///    只要 <c>CoerceOffset</c> 的结果与传入值不等（NaN / extent、viewport 未定），环就**永不收敛**，
///    栈直接爆。触发场景包括「点侧边栏再点导航」和
///    「窗口在托盘静置、无任何人工输入」（幽灵手势）。
/// </para>
/// <para>
/// 走过的弯路（别再试）：
///    · 页面根上注册 Tunnel 的 ScrollGesture 处理器 —— 无效：该事件注册路由是 <c>Bubble</c>，没有隧道阶段。
///    · 只查 <c>ScrollViewer.GestureRecognizers</c> —— 恒为空；识别器是 <c>ScrollContentPresenter</c> 自己挂的。
///    · 反射字段名写 <c>_items</c> —— 实际是 <c>_recognizers</c>（写错时静默返回）。
///    · 每隔 1 秒全树遍历一次 —— CPU 开销过大。**扫描必须是一次性的**。
/// </para>
/// <para>
/// 现行方案：每个根只扫**三次**（立刻 / 下一个后台调度 / 600ms 后）—— 覆盖"模板应用时才挂识别器"的时序；
///    页面每次导航都会重建并重新调 <see cref="Install"/>，新页面同样覆盖。
///    摘掉之后手势事件根本不会产生，递归的触发源消失。
/// </para>
/// <para>
/// 副作用：触摸 / 触控板**两指平移**失效；滚轮、滚动条、键盘翻页、代码设置 Offset 全部正常。
/// </para>
/// </summary>
internal static class ScrollGestureFix
{
    /// <summary>防重入：摘识别器会牵动布局回调，避免重入遍历。</summary>
    private static bool _stripping;

    /// <summary>反射字段取不到的告警只记一次（每个控件都会走到 Fix，避免刷屏）。</summary>
    private static bool _reflectionWarned;

    /// <summary>
    /// 本次 Strip 摘掉的识别器总数。原来每摘一个控件就打一条「调试」日志 ——
    /// 日志是同步落盘并逐行 Flush 的，Win7 机械盘 + 杀软实时扫描时一行要 10~50ms，
    /// 一页几十个 ScrollContentPresenter 乘以三次遍历，光写日志就能把 UI 线程拖住几百毫秒。
    /// 现在改成整次遍历结束后合并成一行。
    /// </summary>
    private static int _removedInPass;

    /// <summary>在某个根上安装（幂等）。调用方：PageBase 构造、MainWindow 构造。</summary>
    public static void Install(InputElement root)
    {
        try
        {
            Strip(root);

            Dispatcher.UIThread.Post(() => Strip(root), DispatcherPriority.Background);

            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                Strip(root);
            };
            timer.Start();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("ui", "安装滚动手势兼容修复", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>遍历子树，把所有滚动手势识别器摘掉。</summary>
    public static void Strip(Visual root)
    {
        if (_stripping) return;

        try
        {
            _stripping = true;
            _removedInPass = 0;
            Walk(root);
        }
        catch
        {
            // 视觉树在遍历中被改是常态，忽略
        }
        finally
        {
            _stripping = false;

            // 合并成一行（原来是每控件一行）：降低落盘次数，也便于从日志里数出一次扫描摘了多少。
            if (_removedInPass > 0)
            {
                Core.AppLog.Debug("ui",
                    $"滚动手势兼容修复｜控件=整页｜已移除识别器={_removedInPass}｜针对=0xC00000FD 栈溢出");
                _removedInPass = 0;
            }
        }
    }

    private static void Walk(Visual root)
    {
        if (root is InputElement element) Fix(element);

        foreach (var child in root.GetVisualChildren())
            Walk(child);
    }

    private static void Fix(InputElement element)
    {
        try
        {
            var coll = element.GestureRecognizers;
            if (coll is null) return;

            // 内部是 List<GestureRecognizer> _recognizers（公开 API 只有 Count、没有 Remove）
            //
            // ⚠️ 2026-12-06 修：这里原来只在**当前类型**上找字段（默认 BindingFlags 不含继承链），
            //    实测日志显示类型是对的（GestureRecognizerCollection）、字段也确实存在，
            //    但 GetField 返回 null —— 说明字段定义在**基类**上，而运行时类型是它的子类。
            //    改成沿继承链逐级往上找。
            var collType = coll.GetType();
            System.Reflection.FieldInfo? field = null;
            for (var t = collType; t is not null && field is null; t = t.BaseType)
                field = t.GetField("_recognizers", BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);

            if (field?.GetValue(coll) is not IList items)
            {
                // ⚠️ 2026-12-06：这里以前**只要取不到字段就报「修复失效」**，是误报。
                //    实测启动时那条告警紧跟着就是好几条「已移除识别器=1」——
                //    说明修复本身是好的。真正的原因是控件还没 realize 时
                //    GestureRecognizers 集合尚未把内部 list 建起来（字段为 null），
                //    此时不是"反射坏了"，只是"这会儿没东西可摘"。
                //
                //    所以现在只在**反射本身失败**（字段在这个类型上根本不存在）时才告警；
                //    字段存在但值为 null → 静默跳过，等 Strip 的重试轮次再来。
                if (field is not null) return;

                if (!_reflectionWarned)
                {
                    _reflectionWarned = true;
                    // 2026-12-06：以前这里只报「取不到」，看不出到底哪里不对（类型变了？字段没了？
                    // 还是拿到的是别的集合？）。把运行时类型和它实际有的字段一起记下来。
                    var actualType = coll.GetType();
                    var fieldNames = string.Join(",", actualType
                        .GetFields(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)
                        .Select(f => f.Name));
                    Core.AppLog.Warn("ui",
                        "滚动手势修复失效｜原因=私有字段 _recognizers 取不到（Avalonia 版本变化？）"
                        + $"｜实际类型={actualType.FullName}｜该类型字段=[{fieldNames}]"
                        + "｜影响=0xC00000FD 栈溢出可能回归");
                }
                return;
            }

            var removed = 0;
            for (var i = items.Count - 1; i >= 0; i--)
            {
                var name = items[i]?.GetType().Name ?? "";
                if (name.Contains("ScrollGestureRecognizer", StringComparison.Ordinal))
                {
                    items.RemoveAt(i);
                    removed++;
                }
            }

            if (removed > 0) _removedInPass += removed;

            // 摘掉识别器会连触屏滑动一起废掉 —— 用我们自己的安全实现补回来
            // （只动 Offset、带有限性夹取，不走那条会递归的绑定路径）。
            if (element is Avalonia.Controls.Presenters.ScrollContentPresenter presenter)
                TouchPanScroll.Attach(presenter);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("ui", "移除滚动手势识别器", ex, Core.LogLevel.Debug);
        }
    }
}
