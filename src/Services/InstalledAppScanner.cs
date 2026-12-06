using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// 扫描到的一个可添加快捷项（自上游 dv1.2.3-insider1.1 移植）。
///
/// <para>
/// <c>Path</c> 可能是文件路径，也可能是 <c>shell:AppsFolder\&lt;AUMID&gt;</c> ——
/// 商店应用没有 .exe 入口，只能靠应用模型 ID 启动，
/// <see cref="ToolSidebarWindow"/> 的 shell 项分支已经认这种写法。
/// </para>
/// </summary>
public sealed record ScannedApp(string Name, string Path);

/// <summary>
/// 扫描本机能点开的应用（自上游 dv1.2.3-insider1.1 移植，「添加快捷应用时列出本机已装程序」）。
///
/// <para>
/// 两条来源：
/// <list type="number">
/// <item>开始菜单与桌面上的快捷方式 —— Win32 程序的事实标准，Windows 自己的开始菜单也靠它；</item>
/// <item>商店应用 —— 从开始菜单里的 <c>shell:AppsFolder</c> 拿不到，只能走包清单；
/// 这里用本地 <see cref="InstalledApps.EnumerateStorePackages"/> 的 AUMID 拼 <c>shell:</c> 路径。</item>
/// </list>
/// </para>
///
/// <para>
/// ⛔ 不读注册表卸载项：那里面混着运行库、补丁和卸载程序，列出来反而更难找 ——
/// 这正是它与 <see cref="InstalledApps"/> 的分工差异：
/// 那边列「装了什么软件」，这边列「能点开的程序」。
/// </para>
/// </summary>
public static class InstalledAppScanner
{
    /// <summary>明显不是应用的条目，扫到直接丢掉。</summary>
    private static readonly string[] NoiseWords =
    {
        "卸载", "uninstall", "readme", "说明", "帮助", "help", "文档",
        "license", "许可", "changelog", "更新日志", "website", "官网",
    };

    /// <summary>扫一遍，按名字去重排序。可能耗时几百毫秒，调用方应在后台线程跑。</summary>
    public static List<ScannedApp> Scan()
    {
        var found = new List<ScannedApp>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // ① 开始菜单与桌面上的快捷方式
        foreach (var dir in ShortcutFolders())
        {
            if (!Directory.Exists(dir)) continue;

            try
            {
                // 开始菜单是分层的（厂商 / 套件 / 组件），要递归
                foreach (var file in Directory.EnumerateFiles(dir, "*.lnk", SearchOption.AllDirectories))
                {
                    var name = Path.GetFileNameWithoutExtension(file);
                    if (IsNoise(name)) continue;
                    if (!seen.Add(name)) continue;

                    found.Add(new ScannedApp(name, file));
                }
            }
            catch
            {
                // 某个目录读不了就跳过，其余照常
            }
        }

        // ② 商店应用：包清单里有 AUMID 的才能用 shell:AppsFolder 启动
        try
        {
            foreach (var app in InstalledApps.EnumerateStorePackages())
            {
                if (IsNoise(app.Name)) continue;

                var aumid = StoreAumid(app);
                if (aumid.Length == 0) continue;

                // 商店应用的显示名可能和快捷方式重名，加个后缀区分来源
                var key = app.Name;
                if (!seen.Add(key)) continue;

                found.Add(new ScannedApp(app.Name, @"shell:AppsFolder\" + aumid));
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Warn("appscan", "扫描商店应用失败：" + ex.Message);
        }

        return found
            .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>商店应用的应用模型 ID。优先用包清单里记的那个，没有就用包全名拼。</summary>
    private static string StoreAumid(InstalledApp app)
    {
        // 本地的 InstalledApp 没保存 AUMID 字段时，用 PackageFullName + 包族名拼一个
        // shell:AppsFolder\<PackageFamilyName>!<AppId>。拿不到包族名就返回空（宁可漏列，不要列个点不开的）。
        if (string.IsNullOrWhiteSpace(app.PackageFullName)) return "";

        try
        {
            var family = FamilyNameOf(app.PackageFullName);
            if (family.Length == 0) return "";

            // AppId 一般是应用清单里的 Id；没有更精确来源时用可执行名兜底
            var appId = string.IsNullOrWhiteSpace(app.IconPath)
                ? "App"
                : Path.GetFileNameWithoutExtension(app.IconPath);

            return family + "!" + appId;
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// 从包全名（<c>Name_Version_Arch__PublisherHash</c>）推出包族名（<c>Name_PublisherHash</c>）。
    /// </summary>
    private static string FamilyNameOf(string packageFullName)
    {
        var parts = packageFullName.Split('_');
        if (parts.Length < 5) return "";

        // Name_Version_Arch__PublisherHash → Name + PublisherHash
        return parts[0] + "_" + parts[^1];
    }

    private static IEnumerable<string> ShortcutFolders()
    {
        yield return Environment.GetFolderPath(Environment.SpecialFolder.StartMenu);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
    }

    private static bool IsNoise(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;

        foreach (var word in NoiseWords)
            if (name.Contains(word, StringComparison.OrdinalIgnoreCase))
                return true;

        return false;
    }
}
