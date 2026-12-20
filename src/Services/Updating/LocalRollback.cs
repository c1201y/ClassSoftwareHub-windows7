using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Shared.Updating;

namespace ClassSoftwareHub.Desktop.Services.Updating;

/// <summary>
/// 本地缓存回滚的「Win7 版入口」（自上游 Bootstrapper 的调用点抽出，2026-12-18）。
///
/// <para>
/// <see cref="RollbackCache"/> 在 <c>Shared/</c> 里，刻意不引用 <c>Core</c>（保持可被 net48 启动壳链接编译）；
/// 「当前版本」由调用方传入。本类是桌面侧的薄包装：当前版本固定用
/// <see cref="ShellConfig.ShellVersion"/>，所以调用点不必再各自拼参数。
/// </para>
/// <para>
/// ⚠️ 现状：Win7 版启动器（<c>src/Launcher</c>）只做转发，不做运行环境预检，
///    所以<see cref="FindNearest"/> / <see cref="Launch"/> 目前没有调用方 ——
///    它是给「以后启动器加运行环境预检」或「设置页手动从本地缓存回滚」预留的现成入口。
///    ⛔ 无论如何不联网：找不到就如实返回 null，由调用方走"无法回滚"的分支。
/// </para>
/// </summary>
public static class LocalRollback
{
    /// <summary>在 updates 目录里找比当前版本旧、且是完整包的最新一份；没有返回 null。</summary>
    public static RollbackCandidate? FindNearest() => RollbackCache.Find(ShellConfig.ShellVersion);

    /// <summary>用缓存包回滚（静默安装、由安装脚本自己拉起应用）。返回是否把安装程序启动起来。</summary>
    public static bool Launch(RollbackCandidate candidate, out string error)
        => RollbackCache.Launch(candidate, out error);
}
