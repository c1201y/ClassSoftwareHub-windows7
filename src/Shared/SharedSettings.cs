using System;

namespace ClassSoftwareHub.Shared;

/// <summary>
/// 共享层要用到的用户设置**快照**。
///
/// <para>
/// 为什么需要它：<c>App.Settings.Current</c> 属于界面层单例 —— 桌面版是 WinUI 的 <c>App</c>、
/// Win7 版是 Avalonia 的 <c>App</c>，两者是不同的类。共享层直接读它，能编过只是"两边恰好都有
/// 一个叫 Settings 的属性"，一旦哪边改了形状、或者共享层被搬进别的宿主，就会整片编译失败。
/// 2026-12-05 审核发现共享层里共有 9 处这种越界引用（《代码审核报告》P0-1），改为读本快照。
/// </para>
///
/// <para>
/// 用法：界面层在启动时（设置已加载、UI 线程）装一次
/// <see cref="SharedConfig.Provider"/>，共享层只读 <see cref="SharedConfig.Current"/>。
/// 快照是**每次现取**的（不是启动时定死的副本），所以用户在设置里改了下一次读就能看到。
/// </para>
///
/// <para>
/// ⛔ 加字段的前提：共享层真的用得到，且两侧设置里同名同类型。别把这里做成"设置的全量镜像"——
///    镜像越大，两边漂移的机会越多。
/// </para>
/// </summary>
public sealed class SharedSettings
{
    // ── 教室喊话 ──────────────────────────────────────────────
    /// <summary>是否开启服务器轮询（关掉就只收局域网喊话）。</summary>
    public bool AnnounceEnabled { get; init; }

    /// <summary>轮询间隔（秒）。共享层会夹到 10~120。</summary>
    public int AnnounceIntervalSec { get; init; } = 30;

    /// <summary>收到喊话时是否静音。</summary>
    public bool AnnounceQuietMode { get; init; }

    /// <summary>收到喊话时是否朗读正文。</summary>
    public bool AnnounceSpeakText { get; init; } = true;

    // ── 下载 ────────────────────────────────────────────────
    /// <summary>自定义下载目录；空 = 用默认目录。</summary>
    public string DownloadFolder { get; init; } = "";

    /// <summary>GitHub 下载选路（auto / official / selfhosted，认不出按 auto）。</summary>
    public string GithubDownloadRoute { get; init; } = "auto";

    // ── 更新 / 安装包清理 ────────────────────────────────────
    /// <summary>保留几个旧安装包。</summary>
    public int InstallerKeepCount { get; init; } = 3;

    /// <summary>已下载待安装的更新包路径（空 = 没有）。</summary>
    public string UpdatePendingPath { get; init; } = "";

    /// <summary>全部取默认值时的一份实例（Provider 未装配时用它，等价于"新装机"）。</summary>
    public static SharedSettings Default { get; } = new();
}

/// <summary>
/// 共享层读取宿主设置的唯一入口。
/// 界面层必须在启动时装配 <see cref="Provider"/>；不装配时退回 <see cref="SharedSettings.Default"/>，
/// 行为等价于"全部使用默认设置"，不会崩，但读不到用户的真实选择（所以两个仓库都要装）。
/// </summary>
public static class SharedConfig
{
    /// <summary>
    /// 取当前设置的委托。⛔ 必须是**每次现取**的（内部读实时设置），不要在启动时算一份快照存进闭包 ——
    /// 那样用户改了设置要重启才生效。
    /// </summary>
    public static Func<SharedSettings> Provider { get; set; } = static () => SharedSettings.Default;

    /// <summary>当前设置快照。</summary>
    public static SharedSettings Current
    {
        get
        {
            try { return Provider() ?? SharedSettings.Default; }
            catch { return SharedSettings.Default; }   // 设置层异常不能把联网后端带崩
        }
    }

    /// <summary>回到默认（测试用）。</summary>
    public static void Reset() => Provider = static () => SharedSettings.Default;
}
