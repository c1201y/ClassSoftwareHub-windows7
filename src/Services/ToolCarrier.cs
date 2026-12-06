using System;
using System.IO;
using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>一个工具由谁来渲染。</summary>
public enum ToolCarrierKind
{
    /// <summary>网页内核（功能更全，需 WebView2 运行时 + 本地工具包）。</summary>
    Web,

    /// <summary>原生页面（兜底，永远是可用的那一个）。</summary>
    Native,
}

/// <summary>交给 <c>ToolHostPage</c> 的导航参数。</summary>
/// <param name="WebToolId">工具 id（与内容里的目录名一致）。</param>
/// <param name="EntryFile">入口 html 的完整路径。</param>
/// <param name="Folder">入口所在目录 —— 会映射成虚拟主机根。</param>
/// <param name="NativePage">退回去时导航到哪个原生页。</param>
/// <param name="NativeParameter">退回去时带给原生页的参数。</param>
public sealed record ToolHostRequest(
    string WebToolId, string EntryFile, string Folder, Type NativePage, object? NativeParameter);

/// <summary>
/// 工具载体选择（上游）。
///
/// <para>
/// 策略：<b>Web 优先，原生兜底，而且用户无感</b> ——
/// Web 版能力更全；检测不到 WebView2 运行时、或者本地还没有这个工具包时，
/// 静默走原生页，不弹任何提示（别加 InfoBar / 角标：那是把内部实现暴露给用户）。
/// </para>
/// <para>
/// 两个条件必须<b>同时</b>满足才算 Web 可用：
/// ① 系统装了 WebView2 运行时；② 本地真有这个工具的 <c>index.html</c>（内容是网上下载的，首启时可能还没有）。
/// 只满足一条就硬上 Web，结果是白屏（比走原生糟得多）。
/// </para>
/// <para>Win7 版与上游唯一的差别是渲染载体：Avalonia 没有 WebView2 控件，宿主页用
/// <see cref="Views.WebSheetHost"/>（子窗口 + CoreWebView2）承载，本类只负责判定与出参数。</para>
/// </summary>
public static class ToolCarrier
{
    /// <summary>虚拟主机名。改这里要同步改 html 里的资源相对路径思路（用相对路径就不用改）。</summary>
    public const string HostName = "csh.tools";

    /// <summary>
    /// 工具包根目录。
    /// 故意<b>不放在 content 下面</b>：那个目录由内容同步整体镜像，
    /// 仓库里没有的文件会被删掉 —— 本地工具包放进去会被清空。
    /// </summary>
    public static string Root => Path.Combine(AppPaths.DataDir, "tools");

    /// <summary>兜底位置：内容仓库里若也开始下发工具，就从这里取（先查本地包，再查内容包）。</summary>
    private static string ContentRoot => Path.Combine(AppPaths.DataDir, "content", "工具");

    /// <summary>
    /// 随应用安装包附带的网页工具包根目录（程序目录下 <c>WebTools/</c>）。
    /// <para>
    /// 与 <see cref="Root"/> 不同：这里的内容随安装包发出去、出厂即带，不会被内容同步清掉，
    /// 适合「联网前就有、不依赖下载」的工具（例如数学函数绘图）。<see cref="EntryOf"/> 把它放在最后查，
    /// 这样内容仓库若日后下发了同名工具，会以仓库版为准。
    /// </para>
    /// </summary>
    public static string BundledRoot => Path.Combine(AppContext.BaseDirectory, "WebTools");

    /// <summary>这个工具的入口文件在哪；没有就返回 null。</summary>
    public static string? EntryOf(string? webToolId)
    {
        if (string.IsNullOrWhiteSpace(webToolId)) return null;

        // 顺序：本地数据目录 → 内容仓库兜底 → 随包附带。后者只在前面都没有时才兜底。
        foreach (var root in new[] { Root, ContentRoot, BundledRoot })
        {
            try
            {
                var entry = Path.Combine(root, webToolId, "index.html");
                if (File.Exists(entry)) return entry;
            }
            catch { /* 路径非法就当没有 */ }
        }

        return null;
    }

    /// <summary>能不能用 Web 渲染。</summary>
    public static bool CanHost(string? webToolId) =>
        WebViewRuntimeService.IsRuntimeInstalled() && EntryOf(webToolId) is not null;

    /// <summary>
    /// 离开工具页之后**先挂起、过一会儿才关**的工具（自上游 insider1.4 移植，2026-12-06）。
    /// <para>
    /// 目前只有「数学实验室」（<c>function-plot</c>）：2.4 MB 的脚本加上画布状态，
    /// 重进有可感延迟。本地的 <see cref="Pages.ToolHostPage"/> 对**所有** Web 工具都统一
    /// 「离开先挂起、闲置十分钟没回来才关」（自上游 dv1.2.2 移植），比上游的
    /// 「一次性查阅类离开即关」更宽容，所以这个方法在本地只作语义标记，
    /// 供将来若要对齐上游分档策略时使用。
    /// </para>
    /// </summary>
    public static bool KeepsAlive(string? webToolId) =>
        string.Equals(webToolId, "function-plot", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 决定这个工具走哪条路。Web 可用就返回导航参数，否则返回 null（调用方走原生页）。
    /// </summary>
    public static ToolHostRequest? RequestFor(string? webToolId, Type nativePage, object? nativeParameter)
    {
        var entry = EntryOf(webToolId);
        if (entry is null) return null;
        if (!WebViewRuntimeService.IsRuntimeInstalled()) return null;

        return new ToolHostRequest(
            webToolId!,
            entry,
            Path.GetDirectoryName(entry) ?? Root,
            nativePage,
            nativeParameter);
    }
}
