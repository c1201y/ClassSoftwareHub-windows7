using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// 侧边栏「快捷应用」的启动与增删（自上游 dv1.2.3-insider1.1 移植）。
///
/// <para>
/// 一条快捷项可能是普通程序，也可能是 <c>shell:AppsFolder\&lt;AUMID&gt;</c>（商店应用）——
/// 后者没有 .exe 入口，必须交给 explorer 去解析，⛔ 不能直接 Process.Start。
/// </para>
/// </summary>
public static class PinnedAppLauncher
{
    /// <summary>显示名：用户填了就用，没填退回文件名（不要扩展名）。</summary>
    public static string DisplayName(PinnedApp app) =>
        string.IsNullOrWhiteSpace(app.Name)
            ? Path.GetFileNameWithoutExtension(app.Path)
            : app.Name;

    /// <summary>
    /// 启动一条快捷项。成功返回 null，失败返回给用户看的一句话。
    /// </summary>
    public static string? Launch(PinnedApp app)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(app.Path)) return "快捷方式路径为空";

            if (IsShellItem(app.Path))
            {
                var explorer = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                if (!File.Exists(explorer)) return "找不到文件资源管理器";

                // 商店应用只能由 shell 解析，explorer 是唯一稳的入口
                Process.Start(new ProcessStartInfo(explorer, Quote(app.Path))
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
                return null;
            }

            if (!File.Exists(app.Path)) return "找不到文件：" + app.Path;

            Process.Start(new ProcessStartInfo(app.Path, app.Arguments ?? "")
            {
                UseShellExecute = true,
            });
            return null;
        }
        catch (Exception ex)
        {
            Core.AppLog.Warn("pinapp", $"启动 {app.Path} 失败：{ex.Message}");
            return "启动失败：" + ex.Message;
        }
    }

    /// <summary>老存档里没有 Id 的项补一个（首次读取时调，幂等）。</summary>
    public static void EnsureIds()
    {
        var apps = App.Settings.Current.PinnedApps;
        if (apps is null) return;

        var changed = false;
        foreach (var app in apps)
        {
            if (string.IsNullOrWhiteSpace(app.Id))
            {
                app.Id = Guid.NewGuid().ToString("N");
                changed = true;
            }
        }

        if (changed) App.Settings.Save();
    }

    public static PinnedApp? FindById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;

        EnsureIds();
        return App.Settings.Current.PinnedApps.FirstOrDefault(a => a.Id == id);
    }

    public static bool RemoveById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;

        EnsureIds();
        var apps = App.Settings.Current.PinnedApps;
        var index = apps.FindIndex(a => a.Id == id);
        if (index < 0) return false;

        apps.RemoveAt(index);
        App.Settings.Current.SidebarAppHotkeys?.Remove(id);
        App.Settings.Save();
        return true;
    }

    /// <summary>按下标移除（界面上拖出来删掉时用）。</summary>
    public static bool RemoveAt(int index)
    {
        var apps = App.Settings.Current.PinnedApps;
        if (index < 0 || index >= apps.Count) return false;

        var id = apps[index].Id;
        apps.RemoveAt(index);
        if (!string.IsNullOrWhiteSpace(id)) App.Settings.Current.SidebarAppHotkeys?.Remove(id);
        App.Settings.Save();
        return true;
    }

    /// <summary>是不是 shell 项（商店应用 / 控制面板这类没有实体 exe 的入口）。</summary>
    public static bool IsShellItem(string path) =>
        path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("::{", StringComparison.Ordinal);

    private static string Quote(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";
}
