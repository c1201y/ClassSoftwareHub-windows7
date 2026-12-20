using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace ClassSoftwareHub.Shared.Updating;

/// <summary>
/// 一台机器能不能跑「不含运行时」的包，缺什么。
///
/// <para>
/// ⛔ 写成普通类而不是 <c>record</c>（上游口径）：本文件本来要被 net48 的启动壳链接编译，
///    net48 上 record 需要额外 polyfill。Win7 目前没有 net48 工程，仍按同一口径写，
///    以后把启动器也做成运行环境预检壳时可以直接复用。
/// </para>
/// </summary>
public sealed class RuntimeReport
{
    public RuntimeReport(
        bool desktopRuntime,
        string desktopRuntimeVersion,
        bool windowsAppRuntime,
        string windowsAppRuntimeVersion,
        bool vcRuntime)
    {
        DesktopRuntime = desktopRuntime;
        DesktopRuntimeVersion = desktopRuntimeVersion;
        WindowsAppRuntime = windowsAppRuntime;
        WindowsAppRuntimeVersion = windowsAppRuntimeVersion;
        VcRuntime = vcRuntime;

        // ⚠️ Win7 版：Windows App Runtime 项不适用（Win7 没有 MSIX/AppX 体系，也永远不会有
        //    Windows App Runtime）。字段保留，但 Ready 只看 .NET 桌面运行时与 VC++ 两项，
        //    不能让它在 Win7 上把 Ready 拖成 false。
        var missing = new List<string>();
        if (!desktopRuntime) missing.Add(".NET " + RuntimeProbe.MinDesktopMajor + " 桌面运行时");
        if (!vcRuntime) missing.Add("Microsoft Visual C++ 运行库（" + RuntimeProbe.VcArchName + "）");

        Missing = missing.Count == 0 ? "" : string.Join("、", missing);
        Ready = missing.Count == 0;
    }

    public bool DesktopRuntime { get; }
    public string DesktopRuntimeVersion { get; }

    /// <summary>Windows App Runtime 是否可用。<b>Win7 恒为 true（不适用，不是"已安装"）。</b></summary>
    public bool WindowsAppRuntime { get; }
    public string WindowsAppRuntimeVersion { get; }
    public bool VcRuntime { get; }

    /// <summary>两项齐了（Win7 口径：.NET 桌面运行时 + VC++）才算能跑。</summary>
    public bool Ready { get; }

    /// <summary>缺什么，顿号分隔；能跑时为空串。</summary>
    public string Missing { get; }

    /// <summary>给日志/弹窗用的一句话。</summary>
    public string Describe()
    {
        if (Ready)
        {
            return $".NET {DesktopRuntimeVersion}　VC++ 已装（Windows App Runtime 项在 Win7 不适用）";
        }

        return "缺少：" + Missing;
    }
}

/// <summary>
/// 运行环境探测（自上游 Shared/Updating/RuntimeProbe.cs 移植，2026-12-18）。
/// **这台机器现在到底能不能跑框架依赖版的 CSH**。
///
/// <para>
/// 「有 .NET 却还是起不来」的真实原因，Win7 版缺一都算不能跑：
/// ① <b>.NET 6 桌面运行时</b>（不是只有 .NET Core 运行时 —— 本版是 WindowsDesktop 目标）；
/// ② <b>VC++ 2015-2022 运行库</b>（.NET 6 的宿主/原生组件依赖 VCRUNTIME140；缺了连错误框都不出）。
/// </para>
/// <para>
/// <b>与上游的差异（Win7 口径）</b>：
/// · .NET 最低主版本是 <b>6</b>（本仓库 <c>TargetFramework=net6.0-windows7.0</c>），上游是 10；
/// · 上游的第三项 <b>Windows App Runtime 2.5+</b> 在 Win7 上<b>不适用</b>：
///   Win7 没有 MSIX/AppX 体系，也没有 Windows App Runtime，无法安装、也不存在。
///   字段保留（与上游同形状、日志里能看出为什么没查），但 <see cref="RuntimeReport.Ready"/> 不因它失败；
/// · VC++ 按进程位数选：64 位进程查 x64 运行库，32 位进程（x86 发布）查 x86 运行库
///   （上游只查 x64，因为只有 x64 包；Win7 版有 win-x86 目标，见 csproj 的 Platforms/RuntimeIdentifiers）。
/// </para>
/// <para>
/// ⛔ 本类放在 <c>Shared/</c>：桌面版更新器与启动壳共用，只能用 BCL + <c>Microsoft.Win32.Registry</c>，
/// 不许引用 WinUI / 桌面版任何类型。
/// </para>
/// </summary>
public static class RuntimeProbe
{
    /// <summary>.NET 桌面运行时的最低主版本。改 TFM 时这里跟着改。</summary>
    public const int MinDesktopMajor = 6;

    /// <summary>
    /// Windows App Runtime 的最低版本（上游口径：2.5+）。⚠️ Win7 不适用：只用于与上游字段对齐，
    /// <see cref="Check"/> 在 Win7 上不查它、恒按"不适用"处理。
    /// </summary>
    public static readonly Version MinAppRuntime = new Version(2, 5);

    /// <summary>当前进程位数对应的 VC++ 运行库架构名（"x64" / "x86"）。</summary>
    public static string VcArchName => IntPtr.Size == 4 ? "x86" : "x64";

    public static RuntimeReport Check()
    {
        var desktop = FindDesktopRuntime();

        // Win7：Windows App Runtime 不适用 —— WindowsAppRuntime 恒 true、版本写"不适用"，
        // 让 Ready 只由 .NET 6 桌面运行时 + VC++ 决定（见 RuntimeReport 注释）。
        return new RuntimeReport(
            desktop is not null, desktop ?? "未找到",
            true, "不适用",
            HasVcRuntime());
    }

    // ── .NET 桌面运行时 ──────────────────────────────────────

    /// <summary>
    /// 找 .NET 桌面运行时，返回满足主版本要求的最高版本号；没有返回 <c>null</c>。
    ///
    /// <para>
    /// 三处都扫：<c>DOTNET_ROOT</c>（自定义安装）、Program Files（机器级）、
    /// LocalAppData（用户级按用户安装）。都扫不到再查官方安装器写的 sharedfx 键兜底。
    /// </para>
    /// </summary>
    private static string? FindDesktopRuntime()
    {
        var roots = new List<string>();

        var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrWhiteSpace(dotnetRoot))
            roots.Add(Path.Combine(dotnetRoot!, "shared", "Microsoft.WindowsDesktop.App"));

        roots.Add(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "dotnet", "shared", "Microsoft.WindowsDesktop.App"));

        roots.Add(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "dotnet", "shared", "Microsoft.WindowsDesktop.App"));

        foreach (var root in roots)
        {
            var version = HighestVersionIn(root);
            if (version is not null) return version;
        }

        // 兜底：注册表 sharedfx 下每个值名就是一个版本号
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App");

            if (key is not null)
            {
                var found = key.GetValueNames()
                    .Select(name => Version.TryParse(name, out var v) ? v : null)
                    .Where(v => v is not null && v.Major >= MinDesktopMajor)
                    .OrderByDescending(v => v)
                    .FirstOrDefault();

                if (found is not null) return found.ToString();
            }
        }
        catch
        {
            // 读不到注册表不影响结论 —— 前面目录扫描已经覆盖绝大多数安装方式
        }

        return null;
    }

    /// <summary>
    /// 目录下名为版本号的子目录里，取满足主版本要求的最高一个。
    ///
    /// <para>
    /// 目录枚举可能被安全软件 / 磁盘繁忙瞬时打断（表现为「有时说有、有时说没有」）：
    /// 枚举抛异常时重试两次，别把一次瞬时 IO 失败当成没装运行时（上游 main 口径）。
    /// </para>
    /// </summary>
    private static string? HighestVersionIn(string dir)
    {
        // 目录枚举可能被安全软件 / 磁盘繁忙瞬时打断（表现为「有时说有、有时说没有」）：
        // 枚举抛异常时重试两次，别把一次瞬时 IO 失败当成没装运行时。
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (!Directory.Exists(dir)) return null;

                return Directory.EnumerateDirectories(dir)
                    .Select(Path.GetFileName)
                    .Where(name => !string.IsNullOrEmpty(name) && Version.TryParse(name, out _))
                    .Select(name => Version.Parse(name!))
                    .Where(v => v.Major >= MinDesktopMajor)
                    .OrderByDescending(v => v)
                    .Select(v => v.ToString())
                    .FirstOrDefault();
            }
            catch
            {
                if (attempt < 2)
                {
                    try { System.Threading.Thread.Sleep(80); } catch { }
                }
            }
        }

        return null;
    }

    // ── Windows App Runtime ──────────────────────────────────
    //
    // ⚠️ Win7 版不实现这一项（上游的 FindWindowsAppRuntime / ParseAppRuntimeVersion 不移植）：
    //    Win7 没有 MSIX/AppX 体系，AppModel\Repository\Packages 键不存在，Windows App Runtime
    //    永远装不上。上游那段「只认 Runtime.2_ 会漏掉 1.4」的教训在 Win7 上用不到；
    //    以后若移植到 Win10/11 平台，再按上游 main 口径补回本方法。

    // ── VC++ 运行库 ──────────────────────────────────────────

    /// <summary>
    /// 有没有 VC++ 2015-2022 运行库（按当前进程位数：x64 进程查 x64，x86 进程查 x86）。
    ///
    /// <para>
    /// 先看文件（<c>VCRUNTIME140_1.dll</c> 是 2019+ 才有的，能区分"只有老版本"）：
    /// 绿色系统 / 精简系统上注册表键经常不存在，只查键会误判成"没装"。
    /// 文件都在才认，缺一个都算没有 —— 半套 VC++ 一样会让 .NET 起不来。
    /// </para>
    /// <para>
    /// ⚠️ <c>SpecialFolder.System</c> 在 64 位系统上：64 位进程 → System32；32 位进程（WOW64）→ SysWOW64。
    ///    正好就是当前进程位数对应的那份运行库目录，所以不用自己拼路径。
    /// </para>
    /// </summary>
    private static bool HasVcRuntime()
    {
        try
        {
            var system32 = Environment.GetFolderPath(Environment.SpecialFolder.System);

            if (File.Exists(Path.Combine(system32, "VCRUNTIME140.dll"))
                && File.Exists(Path.Combine(system32, "VCRUNTIME140_1.dll"))
                && File.Exists(Path.Combine(system32, "msvcp140.dll")))
            {
                return true;
            }
        }
        catch
        {
            // System32 / SysWOW64 读不到（极少见）就走注册表
        }

        try
        {
            var arch = IntPtr.Size == 4 ? "x86" : "x64";
            var view = IntPtr.Size == 4 ? RegistryView.Registry32 : RegistryView.Registry64;

            // 当前进程位数的视图：x64 进程读 64 位视图、x86 进程读 32 位视图（HKLM\Software 重定向到 WOW6432Node）。
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var key = baseKey.OpenSubKey(
                @"SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\" + arch);

            // 上游是 `GetValue("Installed") is int installed && installed == 1`；
            // 注册表里这一项是 DWORD，按 int 取（可能被读成 int 或 long，两种都认）。
            if (key?.GetValue("Installed") is int installed) return installed == 1;
            if (key?.GetValue("Installed") is long installedLong) return installedLong == 1;
            return false;
        }
        catch
        {
            return false;
        }
    }
}
