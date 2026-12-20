using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// 资源管理器右键菜单（自上游 dv1.2.3-insider1.1 移植，insider1.2 改为二级结构）。
///
/// <para>
/// 全部写在 HKCU 下，不需要管理员权限，开关关掉即整项删除。
/// </para>
///
/// <para>
/// 改成**二级菜单**的原因：原来「生成二维码」「校验编码」注册在 <c>*</c> 上，
/// 右键任何文件都会多两行，菜单被撑得很难看。现在主菜单只有一行
/// <c>ClassSoftwareHub ▸</c>，具体动作收进子菜单。
/// </para>
///
/// <para>
/// 实现用传统注册表级联：父键写 <c>MUIVerb</c> + <c>ExtendedSubCommandsKey=&lt;父键名&gt;</c>，
/// 子项放在 <c>HKCU\Software\Classes\&lt;父键名&gt;\shell\&lt;动作&gt;</c>。
/// ⛔ 不要改回 <c>SubCommands=""</c>（上游 2026-11-28 实测 Win10）：空值只表示「没有子项」，
/// 资源管理器会画出展开箭头却查不到任何动作 —— 菜单点了没反应。
/// </para>
///
/// <para>
/// 文件与文件夹用**两个不同的父键名**，这样两边能装不同的子项；
/// 显示名都设成 ClassSoftwareHub，用户看到的是同一个入口。
/// </para>
/// </summary>
public static class ShellMenu
{
    /// <summary>子菜单里的一个动作。</summary>
    private sealed record Child(string Verb, string Label, string Argument);

    /// <summary>一个父菜单：位置 + 键名 + 子项。</summary>
    private sealed record Parent(string Location, string Key, string Label, Child[] Children);

    private static readonly Parent[] Parents =
    {
        // 任意文件
        new(@"Software\Classes\*\shell", "ClassSoftwareHub", "ClassSoftwareHub",
            new Child[]
            {
                new("PickColor", "图片取色", "--color"),
                new("QrShare", "生成二维码", "--qr"),
                new("Hash", "校验编码", "--hash"),
            }),

        // 文件夹
        new(@"Software\Classes\Directory\shell", "ClassSoftwareHub.Folder", "ClassSoftwareHub",
            new Child[]
            {
                new("GhostClean", "清理幽灵文件", "--ghost"),
            }),
    };

    /// <summary>
    /// Markdown 保留独立一级项：它要的是「打开」，和上面那几个"处理一下"不是一类；
    /// 而且只对 .md 出现，不会污染其它文件的菜单。
    /// </summary>
    private const string MarkdownRoot = @"Software\Classes\SystemFileAssociations\.md\shell";
    private const string MarkdownVerb = "ClassSoftwareHub.Markdown";

    /// <summary>
    /// .md 的 ProgID（自上游 dv1.2.3-insider1.3 移植）。
    /// 右键菜单只是"处理一下"，用户要的是**双击就能用我们打开** —— 那必须注册 ProgID。
    /// </summary>
    private const string MarkdownProgId = "ClassSoftwareHub.Markdown";

    /// <summary>旧版本铺在 <c>*</c> / <c>image</c> 上的平铺项，升级后要清掉。</summary>
    private static readonly string[] LegacyKeys =
    {
        @"Software\Classes\*\shell\ClassSoftwareHub.QrShare",
        @"Software\Classes\*\shell\ClassSoftwareHub.Hash",
        @"Software\Classes\SystemFileAssociations\image\shell\ClassSoftwareHub.PickColor",
    };

    /// <summary>写入或删除右键菜单项。返回是否成功。</summary>
    public static bool Apply(bool enabled)
    {
        try
        {
            if (!enabled)
            {
                Remove();
                return true;
            }

            var exe = ExecutablePath();
            if (string.IsNullOrEmpty(exe)) return false;

            RemoveLegacy();

            foreach (var parent in Parents)
            {
                // 父菜单：只有名字、图标与「用子菜单」这一条
                using (var verb = Registry.CurrentUser.CreateSubKey(
                           $@"{parent.Location}\{parent.Key}", writable: true))
                {
                    if (verb is null) continue;

                    verb.SetValue("MUIVerb", parent.Label);
                    verb.SetValue("Icon", $"\"{exe}\",0");
                    verb.SetValue("ExtendedSubCommandsKey", parent.Key);
                    verb.SetValue("MultiSelectModel", "Single");

                    // 旧版本写过 SubCommands=""，留着会和 ExtendedSubCommandsKey 打架
                    verb.DeleteValue("SubCommands", throwOnMissingValue: false);
                }

                foreach (var child in parent.Children)
                {
                    // 子项挂在 HKCU\Software\Classes\<父键名>\shell\<verb> 下
                    using var item = Registry.CurrentUser.CreateSubKey(
                        $@"Software\Classes\{parent.Key}\shell\{child.Verb}", writable: true);
                    if (item is null) continue;

                    item.SetValue("MUIVerb", child.Label);
                    item.SetValue("Icon", $"\"{exe}\",0");

                    using var command = item.CreateSubKey("command", writable: true);
                    command?.SetValue(null, $"\"{exe}\" {child.Argument} \"%1\"");
                }
            }

            // Markdown 独立项
            using (var md = Registry.CurrentUser.CreateSubKey(
                       $@"{MarkdownRoot}\{MarkdownVerb}", writable: true))
            {
                if (md is not null)
                {
                    md.SetValue(null, "用 ClassSoftwareHub 打开");
                    md.SetValue("Icon", $"\"{exe}\",0");
                    md.SetValue("MultiSelectModel", "Single");

                    using var command = md.CreateSubKey("command", writable: true);
                    command?.SetValue(null, $"\"{exe}\" --md \"%1\"");
                }
            }

            // .md 文件关联（自上游 dv1.2.3-insider1.3 移植）
            RegisterMarkdownAssociation(exe);

            Core.AppLog.Step("shell", "右键菜单已注册（二级菜单）");
            return true;
        }
        catch (Exception ex)
        {
            Core.AppLog.Warn("shell", "注册右键菜单失败：" + ex.Message);
            return false;
        }
    }

    public static void Remove()
    {
        foreach (var parent in Parents)
        {
            TryDelete($@"{parent.Location}\{parent.Key}");
            TryDelete($@"Software\Classes\{parent.Key}");
        }

        TryDelete($@"{MarkdownRoot}\{MarkdownVerb}");
        UnregisterMarkdownAssociation();
        RemoveLegacy();

        Core.AppLog.Step("shell", "右键菜单已撤销");
    }

    private static void RemoveLegacy()
    {
        foreach (var key in LegacyKeys) TryDelete(key);
    }

    /// <summary>
    /// 把本应用注册成 .md 的**候选**打开方式（自上游 dv1.2.3-insider1.3 移植）。
    ///
    /// <para>
    /// 三处缺一不可：ProgID 本体（双击时要执行什么）、扩展名的 <c>OpenWithProgids</c>
    /// （"打开方式"列表）、<c>RegisteredApplications</c> + <c>Capabilities</c>
    /// （"设置 → 默认应用"里能被选中）。
    /// </para>
    ///
    /// <para>
    /// ⛔ 别尝试直接写 <c>HKCU\Software\Classes\.md</c> 的默认值 —— Win10 起会被系统判定为
    /// "篡改"并重置；Win11 更进一步只认打包并签名的应用。所以这里只把本应用挂成**候选**，
    /// 由用户自己在「打开方式」或「默认应用」里选。
    /// </para>
    /// </summary>
    private static void RegisterMarkdownAssociation(string exe)
    {
        try
        {
            // ① ProgID 本体
            using (var prog = Registry.CurrentUser.CreateSubKey(
                       $@"Software\Classes\{MarkdownProgId}", writable: true))
            {
                if (prog is not null)
                {
                    prog.SetValue(null, "Markdown 文档");
                    prog.SetValue("FriendlyTypeName", "Markdown 文档");
                    // 自上游 dv1.2.5-insider1.1 对齐（2026-12-19）：.md 用专用图标（app\Assets\MarkdownFile.ico），
                // 随包没有时退回 exe 自身图标。
                var mdIco = "";
                try
                {
                    var exeDir = Path.GetDirectoryName(exe) ?? "";
                    var candidate = Path.Combine(exeDir, "Assets", "MarkdownFile.ico");
                    if (File.Exists(candidate)) mdIco = candidate;
                }
                catch { /* 取不到路径就用 exe 图标 */ }
                prog.SetValue("DefaultIcon", mdIco.Length > 0 ? $"\"{mdIco}\",0" : $"\"{exe}\",0");

                    using var command = prog.CreateSubKey("command", writable: true);
                    command?.SetValue(null, $"\"{exe}\" --md \"%1\"");
                }
            }

            // ② 扩展名的「打开方式」列表
            using (var ext = Registry.CurrentUser.CreateSubKey(
                       @"Software\Classes\.md\OpenWithProgids", writable: true))
            {
                ext?.SetValue(MarkdownProgId, Array.Empty<byte>(), RegistryValueKind.None);
            }

            // ③ 「设置 → 默认应用」里能被选中
            using (var capabilities = Registry.CurrentUser.CreateSubKey(
                       @"Software\ClassSoftwareHub\Capabilities", writable: true))
            {
                if (capabilities is not null)
                {
                    capabilities.SetValue("ApplicationName", "ClassSoftwareHub");
                    capabilities.SetValue("ApplicationDescription", "教室与机房常用的软件下载与课堂工具");

                    using var files = capabilities.CreateSubKey("FileAssociations", writable: true);
                    files?.SetValue(".md", MarkdownProgId);
                }
            }

            using (var registered = Registry.CurrentUser.CreateSubKey(
                       @"Software\RegisteredApplications", writable: true))
            {
                registered?.SetValue("ClassSoftwareHub", @"Software\ClassSoftwareHub\Capabilities");
            }

            Core.AppLog.Step("shell", ".md 已注册为候选打开方式");
        }
        catch (Exception ex)
        {
            Core.AppLog.Warn("shell", "注册 .md 文件关联失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 撤销 .md 关联（自上游 dv1.2.3-insider1.3 移植）。
    /// ⚠️ 只删自己写的那几个值，别把整片 .md 键端掉 —— 那会把系统里其它 Markdown 应用的注册一起清掉。
    /// </summary>
    private static void UnregisterMarkdownAssociation()
    {
        try
        {
            TryDelete($@"Software\Classes\{MarkdownProgId}");

            using (var ext = Registry.CurrentUser.OpenSubKey(
                       @"Software\Classes\.md\OpenWithProgids", writable: true))
            {
                ext?.DeleteValue(MarkdownProgId, throwOnMissingValue: false);
            }

            TryDelete(@"Software\ClassSoftwareHub\Capabilities");

            using (var registered = Registry.CurrentUser.OpenSubKey(
                       @"Software\RegisteredApplications", writable: true))
            {
                registered?.DeleteValue("ClassSoftwareHub", throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Warn("shell", "撤销 .md 文件关联失败：" + ex.Message);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
        }
        catch (Exception ex)
        {
            Core.AppLog.Warn("shell", "撤销右键菜单失败：" + ex.Message);
        }
    }

    /// <summary>检查当前注册的项是否指向这个 exe，用于判断要不要重写。</summary>
    public static bool IsAppliedToCurrentExe()
    {
        try
        {
            var exe = ExecutablePath();
            if (string.IsNullOrEmpty(exe)) return false;

            using var command = Registry.CurrentUser.OpenSubKey(
                @"Software\Classes\ClassSoftwareHub\shell\QrShare\command", writable: false);

            return command?.GetValue(null) is string value
                   && value.Contains(exe, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string? ExecutablePath()
    {
        try
        {
            var path = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(path)) return path;

            using var proc = Process.GetCurrentProcess();
            return proc.MainModule?.FileName;
        }
        catch
        {
            return null;
        }
    }
}
