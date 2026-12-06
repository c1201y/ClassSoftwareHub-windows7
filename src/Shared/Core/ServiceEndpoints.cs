namespace ClassSoftwareHub.Desktop.Core;

/// <summary>
/// 自建后端（Cloudflare Worker <c>classhub</c>）的入口清单 —— **唯一的定义处**。
///
/// <para>
/// 为什么单独一个文件：这份清单被两处消费 —— 喊话 / 投稿 / 回声洞 / 反馈走
/// <see cref="ShellConfig.OrderedSubmitEndpoints"/>，投稿页与 OSS 直传走
/// <see cref="Services.SubmitEndpoint.Ordered"/>。两边**各抄一份**的时候就出现过「改一处忘一处」
/// 的隐患。现在两个入口都指向这里，就不会再漂。
/// </para>
/// <para>
/// 顺序即优先级：按顺序试，第一个拿到业务 JSON 响应的就停手，并把成功的那个记进本机文件
/// （<see cref="ShellConfig.SubmitEndpointFile"/>），下次直接先试它。
/// </para>
/// </summary>
public static class ServiceEndpoints
{
    /// <summary>
    /// 入口按顺序试。
    ///
    /// <para>
    /// 排序依据（2026-11-28 对生产后端实测核验）：
    /// <c>api.classsoftwarehub.cn</c> 是**唯一完整部署**，必须排第一 ——
    /// 它反代到 8.159.148.101 上的 csh-api（<c>127.0.0.1:8787</c>），路由表齐全。
    /// </para>
    ///
    /// <para>
    /// 另一条：<c>submit.132614.xyz</c> 是**更旧的一套部署**（Cloudflare），路由表与生产不等价，
    /// 缺少 <c>/api/ping</c>、<c>/api/status</c>、<c>/api/license/activate</c>、<c>/api/embed-sign</c>，
    /// 且 <c>/api/announce/list</c> 还是无鉴权的旧逻辑。它只作为「生产域整条挂掉」时的兜底，
    /// 因此必须排在最后，且各调用方遇到 404 要按「这条路线上没有这条路由」换入口而不是判失败。
    /// </para>
    ///
    /// <para>
    /// ⛔ <c>cshapi.132614.xyz</c> 已移除。它走第三方中转，证书是 CDN 自签
    /// （<c>CN=CDN.Server,CDN.Data.Center</c>，openssl 报 <c>verify error 21</c>），
    /// 客户端默认开启证书校验，握手阶段必然失败 —— 留在清单里只会让每轮请求白等一次超时，
    /// 还可能被 <see cref="ShellConfig.RememberSubmitEndpoint"/> 记住而排到最前。
    /// </para>
    ///
    /// <para>
    /// 顺序不是唯一防线：每轮都会按「上次成功优先」重排（见 <c>ShellConfig.OrderedSubmitEndpoints</c>），
    /// 一条入口只要成功过一次，之后的轮询就直接先试它。
    /// </para>
    /// </summary>
    public static readonly string[] All =
    {
        "https://api.classsoftwarehub.cn",
        "https://submit.132614.xyz",
    };
}
