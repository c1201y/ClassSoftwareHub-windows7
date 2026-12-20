using System;

namespace ClassSoftwareHub.Shared.Updating;

/// <summary>
/// 这台机器能不能装「不含运行时」的瘦包（自上游 Shared/Updating/SlimPackageGate.cs 移植，2026-12-18）。
///
/// <para>
/// 瘦包是框架依赖发布：本机必须已经有 <b>.NET 6 桌面运行时</b> 与 <b>VC++ 运行库</b>。
/// 缺任何一样装上去就是打不开 —— 而且是以「更新完应用起不来」的形式出现，比不更新更糟。
/// </para>
/// <para>
/// 所以更新器选包之前先问这里：能跑才优先下瘦包，否则老老实实下完整包。
/// 只装了完整包的老用户机器上**通常没有**这些系统级运行时（完整包是自包含的，不写系统运行时），
/// 这里就会答"不能"，于是继续下完整包 —— 这正是期望行为。
/// </para>
/// <para>
/// ⛔ 具体检测项一律走 <see cref="RuntimeProbe"/>，本类不再自己实现。检测散在两处就一定会有一处漏。
/// </para>
/// <para>
/// <b>Win7 版口径（与上游 Win10/11 版的差异）</b>：
/// · 目标运行时是 <b>.NET 6 桌面运行时</b>（本仓库 <c>TargetFramework=net6.0-windows7.0</c>），不是上游的 .NET 10；
/// · 上游还要查 <b>Windows App Runtime 2.5+</b>（WinUI 3 的框架包，按 MSIX 包仓库枚举）——
///   Win7 没有 MSIX/AppX 体系，也永远不会有 Windows App Runtime；<see cref="RuntimeProbe"/> 保留该字段，
///   但不让它参与 <c>Ready</c>（见 RuntimeReport 注释）。
/// · 旧实现查 <c>WindowsAppRuntime.2_*</c> 恒为 false ⇒ 更新器永选瘦包；2026-12-18 已按上游 main
///   改为只看 <see cref="RuntimeProbe"/>。旧注释里的「保留完整语义、注册表段恒 false」一并作废。
/// </para>
/// </summary>
public static class SlimPackageGate
{
    /// <summary>本机是否满足瘦包的运行前提。</summary>
    public static bool CanRunSlim() => Explain().Ready;

    /// <summary>
    /// 同上，但把「为什么」一并带出来 —— 更新选包时写进日志，
    /// 以后排查「怎么老是下完整包」不用再猜。
    /// </summary>
    public static SlimDecision Explain()
    {
        try
        {
            // 上游 main（2026-12-15）去掉了「当前目录是完整包（有 coreclr.dll）→ 不能换瘦包」的拦截：
            // 瘦包安装器会在复制前清掉旧的自包含负载，完整包与瘦包可以互相覆盖；
            // 这里只负责判断本机运行库够不够跑瘦包 —— 运行库齐就能装。
            // （Win7 安装器同批补了清理逻辑，见 installer/ClassSoftwareHub-Win7.iss 的 OldWasFull / DeleteDirContents。）
            var report = RuntimeProbe.Check();
            return new SlimDecision(report.Ready, report.Describe());
        }
        catch (Exception ex)
        {
            // 判断不了就当不能 —— 宁可多下几十 MB，也不要让用户更新完打不开。
            return new SlimDecision(false, "检测运行环境时出错：" + ex.Message);
        }
    }
}

/// <summary>能否用瘦包 + 原因。</summary>
/// <param name="Ready">能跑瘦包。</param>
/// <param name="Reason">不能跑时缺什么；能跑时是各组件版本。</param>
public sealed record SlimDecision(bool Ready, string Reason);
