using System;
using System.IO;
using System.Linq;
using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// 一次性清掉「旧结构」遗留在数据根上的死文件。
///
/// 背景：以前所有东西都堆在数据根上 —— 解包的图片/图标、十几个模块各自的 <c>.log</c>。
/// 后来虽然分批改到 <c>cache\</c> / <c>logs\</c>，但两处搬迁函数都写成
/// 「目标已存在就跳过」（<c>if (File.Exists(target)) continue;</c>），而旧副本与新文件恰好同名，
/// 于是一个都没搬走，全部卡在根目录里当僵尸文件。
///
/// 这里直接**清掉**（而不是再搬）：这些文件全是可再生的 ——
/// 素材下一次用到会重新解包进 <c>cache\{版本}\</c>，日志在 <c>logs\</c> 里已有更新的那一份。
/// 同时把 <c>cache\</c> 根下"旧结构散装素材"也一并收掉，让 <c>cache\</c> 下**只剩版本目录**。
///
/// ⛔ 安全边界（白名单，别扩大）：
///  - 只删**文件**，绝不删目录；
///  - 数据根下只认 <c>*.png</c> / <c>*.ico</c> / <c>*.log</c> 与两个调试 dump；
///    其中日志还要求 <c>logs\</c> 里已有同名文件（证明它是"搬完剩下的旧那份"），否则留着；
///  - <c>cache\</c> 根下只认 <c>*.png</c> / <c>*.ico</c> / <c>*.wav</c>（旧结构遗留的散装素材）；
///  - <c>*.json</c>、其它 <c>*.txt</c>（settings.json、*-base.txt、*-endpoint.txt…）、子目录一律不碰；
///  - 每一步异常都落日志，禁止空 catch。
/// </summary>
public static class LegacyCleanup
{
    private static bool _done;

    /// <summary>数据根下属于「旧版堆上来的素材副本」的扩展名。</summary>
    private static readonly string[] RootAssetPatterns = { "*.png", "*.ico" };

    /// <summary>调试期留下的窗口/对话框 dump。</summary>
    private static readonly string[] RootDumpFiles = { "pane-dump.txt", "dlg-dump.txt" };

    /// <summary><c>cache\</c> 根下「旧结构散装素材」的扩展名。</summary>
    private static readonly string[] CacheRootPatterns = { "*.png", "*.ico", "*.wav" };

    /// <summary>应用启动早期调一次（内部保证同一次运行只跑一遍）。</summary>
    public static void Run()
    {
        if (_done) return;
        _done = true;

        try
        {
            var removed = CleanDataRoot() + CleanCacheRoot();
            if (removed > 0)
                AppLog.Info("legacy", $"清理旧版遗留文件｜已删除={removed}");
        }
        catch (Exception ex)
        {
            AppLog.Catch("legacy", "清理旧版遗留文件", ex);
        }
    }

    /// <summary>数据根：旧素材副本、旧日志、调试 dump。</summary>
    private static int CleanDataRoot()
    {
        var root = SettingsStore.Dir;
        if (!Directory.Exists(root)) return 0;

        var removed = 0;

        // ① 旧素材副本 —— 现在解包进 cache\{版本}\ 了
        foreach (var pattern in RootAssetPatterns)
            foreach (var file in Directory.GetFiles(root, pattern))
                if (TryDelete(file)) removed++;

        // ② 旧日志 —— 只在 logs\ 里已有同名时才删（否则它是唯一的一份，留着）
        //    ⚠️ logs\ 下面已改为「启动一次一个会话目录」的层级结构，
        //       所以这里不能只看 logs\ 根，得连会话目录一起看。
        //
        // ⛔ 2026-12-09（启动性能）：原来每处理一个 root 下的 stray *.log，就调一次
        //    ExistsUnder → `Directory.EnumerateFiles(logRoot, fileName, AllDirectories)`，
        //    也就是**每个候选文件都把整个 logs\ 递归遍历一遍**。
        //    7 天保留期、一天开几次、若干 stray 文件叠加起来，就是成百上千次目录遍历，
        //    每一次都要被杀软逐个文件拦截 —— 实测能吃掉几百毫秒，而且这段跑在**启动同步路径**上。
        //    改成：整个 logs\ 只遍历**一次**，把文件名收进 HashSet，之后 O(1) 查表。
        var logRoot = AppLog.Root;
        var strayLogs = Directory.GetFiles(root, "*.log");
        if (strayLogs.Length > 0)
        {
            var existing = IndexLogNames(logRoot);
            foreach (var file in strayLogs)
            {
                if (!existing.Contains(Path.GetFileName(file))) continue;
                if (TryDelete(file)) removed++;
            }
        }

        // ③ 调试 dump
        foreach (var name in RootDumpFiles)
        {
            var file = Path.Combine(root, name);
            if (File.Exists(file) && TryDelete(file)) removed++;
        }

        return removed;
    }

    /// <summary><c>cache\</c> 根下的散装素材（只扫顶层，版本目录里的东西不动）。</summary>
    private static int CleanCacheRoot()
    {
        var cache = CacheHome.Root;
        if (!Directory.Exists(cache)) return 0;

        var removed = 0;
        foreach (var pattern in CacheRootPatterns)
            foreach (var file in Directory.GetFiles(cache, pattern))
                if (TryDelete(file)) removed++;

        return removed;
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Catch("legacy", $"删除遗留文件｜文件={Path.GetFileName(path)}", ex, LogLevel.Debug);
            return false;
        }
    }

    /// <summary>
    /// 把 <c>logs\</c> 下（含各会话子目录）出现过的**文件名**收集成一个集合，只遍历一次。
    ///
    /// <para>
    /// 用来替代原来的「每个候选文件都递归扫一遍 logs\」——见调用处的说明。
    /// 遍历本身仍可能失败（权限 / 目录被占用），失败就返回空集：
    /// 那只是"这次少删几个旧副本"，绝不会误删唯一的那一份。
    /// </para>
    /// </summary>
    private static HashSet<string> IndexLogNames(string logRoot)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!Directory.Exists(logRoot)) return set;
            foreach (var f in Directory.EnumerateFiles(logRoot, "*.log", SearchOption.AllDirectories))
                set.Add(Path.GetFileName(f));
        }
        catch (Exception ex)
        {
            AppLog.Catch("legacy", "索引日志目录文件名", ex, LogLevel.Debug);
        }
        return set;
    }
}
