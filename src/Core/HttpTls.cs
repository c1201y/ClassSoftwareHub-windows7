using System.Net.Http;
using System.Net.Security;
using System.Security.Authentication;

namespace ClassSoftwareHub.Desktop.Core;

/// <summary>
/// 全工程统一的 TLS 配置 —— **现在只是共享层 <see cref="ClassSoftwareHub.Shared.Platform.HttpTls"/> 的转发壳**。
///
/// <para>
/// 为什么还留着它：2026-12-05 两版后端统一后，TLS 实现搬到了共享层，但 Win7 仓库里还有十来个
/// 调用点（<c>DocView</c>、<c>AiClient</c>、<c>ToolPackInstaller</c>、<c>WebTools</c>、<c>LicenseClient</c>、
/// <c>AppIconCache</c>、<c>ClassIslandLink</c>、<c>GithubImport</c>、<c>LegalTextSource</c>、<c>OfficialApi</c>）
/// 写的是 <c>Core.HttpTls</c>。留着这一层，它们一行都不用改，同时**协议集合只剩一份真实现** ——
/// 不会出现"改了一边忘了另一边、某些接口能过某些不能过"的偶发 TLS 故障（见《代码审核报告》P1-1）。
/// </para>
///
/// <para>
/// ⛔ 不要在这里再写协议集合、超时、重定向之类的实现逻辑；要加能力就加到共享层。
/// ⛔ 新代码直接用 <c>ClassSoftwareHub.Shared.Platform.HttpTls</c>，别再往这里加调用点。
/// </para>
/// </summary>
public static class HttpTls
{
    /// <summary>本机可用的协议集合：TLS 1.2，Win11 上再加 TLS 1.3。</summary>
    public static SslProtocols Protocols => global::ClassSoftwareHub.Shared.Platform.HttpTls.Protocols;

    /// <summary>给 <see cref="SocketsHttpHandler"/> 用的 SSL 选项。</summary>
    public static SslClientAuthenticationOptions SslOptions()
        => global::ClassSoftwareHub.Shared.Platform.HttpTls.SslOptions();

    /// <summary>默认处理器：跟随重定向、按需解压、显式协议集合。</summary>
    public static HttpClientHandler Handler(bool allowRedirect = true, bool decompress = false,
                                            int maxConnectionsPerServer = 0)
        => global::ClassSoftwareHub.Shared.Platform.HttpTls.Handler(allowRedirect, decompress, maxConnectionsPerServer);

    /// <summary>日志/排障用的一行说明。</summary>
    public static string Describe() => global::ClassSoftwareHub.Shared.Platform.HttpTls.Describe();
}
