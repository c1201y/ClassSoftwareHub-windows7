using System;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace ClassSoftwareHub.Shared.Updating;

/// <summary>
/// 这台机器能不能装「不含运行时」的瘦包（2026-12-06 上游新增，Win7 版移植）。
///
/// <para>
/// 瘦包是框架依赖发布：本机必须已经有目标框架的 <b>桌面运行时</b>。
/// 缺了它，装上去就是打不开 —— 而且是以"更新完应用起不来"的形式出现，比不更新更糟。
/// </para>
/// <para>
/// 所以更新器选包之前先问这里：能跑才优先下瘦包，否则老老实实下完整包。
/// 只装了完整包的老用户机器上**通常没有**系统级运行时（完整包是自包含的，不写系统级运行时），
/// 这里就会答"不能"，于是继续下完整包 —— 这正是期望行为。
/// </para>
///
/// <para>
/// <b>Win7 版口径（与上游 Win10/11 版的差异）</b>：
/// · 目标运行时是 <b>.NET 6 桌面运行时</b>（本仓库 <c>TargetFramework=net6.0-windows7.0</c>），
///   不是上游的 .NET 10；
/// · 上游还要查 <b>Windows App Runtime 2.5+</b>（WinUI 3 的框架包，按 MSIX 包仓库枚举）——
///   Win7 没有 MSIX/AppX 体系，也永远不会有 Windows App Runtime，这一条在 Win7 版里恒不成立。
///   但发布线沿用上游约定：一旦本仓库也开始发 <c>-slim</c> 包，缺运行时的机器必须走完整包，
///   所以本类保留 <see cref="CanRunSlim"/> 的完整语义（桌面运行时目录探测 + 注册表探测），
///   注册表那段当前按 Win7 的现实恒返回 false —— 与上游逐条对应，删掉反而丢掉"为什么"。
/// </para>
/// </summary>
public static class SlimPackageGate
{
    /// <summary>本机是否满足瘦包的运行前提。</summary>
    public static bool CanRunSlim()
    {
        try
        {
            return HasDesktopRuntime() && HasWin7SlimPrerequisite();
        }
        catch
        {
            // 判断不了就当不能 —— 宁可多下几十 MB，也不要让用户更新完打不开。
            return false;
        }
    }

    /// <summary>
    /// 有没有 .NET 6 桌面运行时。
    /// 按目录判断，不查注册表：.NET 5+ 的 sharedfx 在很多机器上不写 SSE 键（本机就没有）。
    /// </summary>
    private static bool HasDesktopRuntime()
    {
        var roots = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "dotnet", "shared", "Microsoft.WindowsDesktop.App"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "dotnet", "shared", "Microsoft.WindowsDesktop.App"),
        };

        foreach (var root in roots)
        {
            try
            {
                if (!Directory.Exists(root)) continue;

                // 目录名就是版本号（6.0.25 之类），主版本 6 即可。
                var hit = Directory.EnumerateDirectories(root)
                    .Select(Path.GetFileName)
                    .Any(name => name is not null && name.StartsWith("6.", StringComparison.Ordinal));

                if (hit) return true;
            }
            catch
            {
                // 某个位置读不到就试下一个
            }
        }

        return false;
    }

    /// <summary>
    /// 瘦包的另一半前提（上游：Windows App Runtime 2.5+）。
    ///
    /// <para>
    /// 上游按当前用户的 AppModel 包仓库（MSIX 框架包）枚举
    /// <c>Microsoft.WindowsAppRuntime.2_*</c> 并比较版本。Win7 没有 MSIX 体系，
    /// 这个键不存在、Windows App Runtime 也装不上去 —— 保留这段与上游逐条对应的实现，
    /// 让"Win7 版这一条恒不成立"是有据可查的代码，而不是一个被删掉的前提。
    /// </para>
    /// </summary>
    private static bool HasWin7SlimPrerequisite()
    {
        const string repo = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

        using var key = Registry.CurrentUser.OpenSubKey(repo);
        if (key is null) return false;

        foreach (var name in key.GetSubKeyNames())
        {
            if (!name.StartsWith("Microsoft.WindowsAppRuntime.2_", StringComparison.OrdinalIgnoreCase)) continue;

            // 从 "Microsoft.WindowsAppRuntime.2_<版本>_<arch>__<publisher>" 里取版本
            var rest = name["Microsoft.WindowsAppRuntime.2_".Length..];
            var versionText = rest.Split('_')[0];

            if (Version.TryParse(versionText, out var version) && version >= new Version(2, 5))
                return true;
        }

        return false;
    }
}
