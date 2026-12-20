using System;
using System.Net;
using System.Net.Sockets;

namespace ClassSoftwareHub.Desktop.Core;

/// <summary>
/// 判断一个地址是不是指向本机或内网：用于拒绝那些不该被当成公网资源去取的地址。
///
/// <para>
/// 2026-12-19 自 Win10/11 上游 <c>Core/UrlGuard.cs</c> 移植（上游 2026-12-11 security hardening 那批）。
/// 目前有两处调用：
///   <list type="bullet">
///     <item><c>Shared/Net/MirrorSign.cs</c> 解析节点返回的签名下载地址时，要求是公网 http(s)
///           —— 防止节点被劫持/配置错误后把用户导到内网地址（SSRF 面）；</item>
///     <item><c>Services/HubAi/AiClient.cs</c> 在测试 / 流式请求前，拒绝「非回环的明文 http」——
///           本地模型（127.0.0.1 / localhost）走 http 是正常用法，公网明文 http 会让密钥裸奔。</item>
///   </list>
/// </para>
///
/// <para>
/// ⚠️ 这里只做**字符串层面**的判断（不看 DNS 解析后的地址）。逐跳 DNS 内网守卫在
/// <c>Services/HubAi/WebTools.cs</c> 里，那边更强、且不归本次移植改（⛔ 不要拿这一个替换那边）。
/// </para>
/// </summary>
public static class UrlGuard
{
    /// <summary>是不是一个「公网上的 http(s) 地址」。拒 localhost / 内网 / 非 http(s)。</summary>
    public static bool IsPublicHttp(string? value, out string reason)
    {
        reason = "";
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            reason = "地址无效";
            return false;
        }
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            reason = "只支持 http/https";
            return false;
        }

        var host = uri.Host;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            reason = "地址指向本机";
            return false;
        }
        if (IPAddress.TryParse(host, out var ip) && !IsPublic(ip))
        {
            reason = "地址指向本机或内网";
            return false;
        }
        return true;
    }

    /// <summary>地址是不是本机回环（http 只在这些地址上才允许，用于本地模型）。</summary>
    public static bool IsLoopbackHttp(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return IPAddress.TryParse(uri.Host, out var ip)
               && (IPAddress.Loopback.Equals(ip) || IPAddress.IPv6Loopback.Equals(ip));
    }

    /// <summary>逐个网段排除：本机 / 私网 / 链路本地 / CGNAT / 文档网段 / 组播 / 保留段。</summary>
    private static bool IsPublic(IPAddress ip)
    {
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (IPAddress.IPv6Loopback.Equals(ip) || IPAddress.IPv6Any.Equals(ip)) return false;
            var b = ip.GetAddressBytes();
            if (b[0] == 0xfc || b[0] == 0xfd) return false;                       // ULA fc00::/7
            if (b[0] == 0xfe && (b[1] & 0xc0) == 0x80) return false;             // 链路本地 fe80::/10
            return true;
        }

        var bytes = ip.GetAddressBytes();
        if (bytes.Length != 4) return false;
        if (bytes[0] == 10 || bytes[0] == 127 || bytes[0] == 0) return false;
        if (bytes[0] == 169 && bytes[1] == 254) return false;
        if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return false;
        if (bytes[0] == 192 && bytes[1] == 168) return false;
        if (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127) return false;
        if (bytes[0] == 192 && bytes[1] == 0 && bytes[2] == 0) return false;
        if (bytes[0] == 198 && (bytes[1] == 18 || bytes[1] == 19)) return false;
        if (bytes[0] == 224 || bytes[0] >= 240) return false;
        return true;
    }
}
