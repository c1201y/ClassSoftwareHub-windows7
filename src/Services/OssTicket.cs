using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// 本站对象存储（OSS）里的私有文件 → 可下载的短时链接。
///
/// <para>
/// 背景：投稿页「上传到本站」回填的是对象键形式 <c>oss://upload/…</c>，桶是私有的，
/// 直链谁打开都是 403。后端为此准备了拿票接口 <c>POST {入口}/api/dl-ticket</c>：
/// 提交 <c>{ "key": "upload/…" }</c>，回 <c>{ success, mode, url, size, expiresIn, dailyLimit, remaining }</c>，
/// 其中 <c>url</c> 形如 <c>/api/dl?k=…&amp;e=…&amp;h=…&amp;s=…&amp;f=…&amp;m=…</c>，有效期默认 900 秒。
/// </para>
///
/// <para>
/// ⚠️ 票里的 <c>h</c>（设备/IP 摘要）与 <c>s</c>（HMAC 签名）是**一次性绑定**的：
/// 换设备码头或换出口 IP 都会让 <c>/api/dl</c> 判签名不符。所以取票与真正下载必须在
/// 同一台机器、同一条出口上，且票不能用缓存复用 —— 每次下载都重新取一张。
/// </para>
///
/// <para>
/// 本类**不抛异常**（取消失常除外）：取不到票一律返回 <see cref="Result.Fail"/>，
/// 原因放在 <see cref="Result.Reason"/> 里，由 <see cref="DownloadService"/> 决定怎么跟用户说。
/// </para>
/// </summary>
public static class OssTicket
{
    /// <summary>对象键前缀。<c>oss://upload/…</c> 换成 <c>upload/…</c> 就是这个形状。</summary>
    public const string Scheme = "oss://";

    /// <summary>单次取票的超时。取票只是签个名，不该拖住下载。</summary>
    private const int TimeoutMs = 10000;

    /// <summary>走后端签名门（带构建标识与激活凭证），与投稿、上传保持同一套出口。</summary>
    private static readonly HttpClient Http = OfficialApi.Create(timeoutSeconds: TimeoutMs / 1000);

    /// <summary>这个下载地址是不是本站对象存储的键（<c>oss://…</c>）。</summary>
    public static bool IsOssKey(string? url)
        => !string.IsNullOrWhiteSpace(url)
           && url!.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase);

    /// <summary><c>oss://upload/2026/…</c> → <c>upload/2026/…</c>；不是 oss 键时返回空串。</summary>
    public static string KeyOf(string? url)
    {
        if (!IsOssKey(url)) return "";
        return url!.Substring(Scheme.Length).Trim().TrimStart('/');
    }

    /// <summary>取票结果。<see cref="Url"/> 为空表示这次没拿到，<see cref="Reason"/> 是给用户看的一句话。</summary>
    public sealed record Result(
        string Url, long Size, int ExpiresIn, int DailyLimit, int Remaining, string Mode, string Reason = "")
    {
        public bool Ok => Url.Length > 0;

        public static Result Fail(string reason) => new("", 0, 0, 0, 0, "", reason);
    }

    /// <summary>
    /// 换一张可下载的临时链接。**不抛异常**（取消失常除外）：
    /// 拿不到时返回 <see cref="Result.Fail"/>，原因在 <see cref="Result.Reason"/> 里。
    /// </summary>
    public static async Task<Result> ResolveAsync(string ossUrl, CancellationToken ct = default)
    {
        var key = KeyOf(ossUrl);
        if (key.Length == 0) return Result.Fail("这个下载地址不是本站文件。");

        var payload = JsonSerializer.Serialize(new { key });
        var failures = new List<string>();

        foreach (var baseUrl in ShellConfig.OrderedSubmitEndpoints())
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                budget.CancelAfter(TimeoutMs);

                // ⚠️ StringContent 用完即弃：重试时拿旧的那个会抛 ObjectDisposed
                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var response = await Http
                    .PostAsync(baseUrl.TrimEnd('/') + "/api/dl-ticket", content, budget.Token)
                    .ConfigureAwait(false);

                var status = (int)response.StatusCode;
                var body = await response.Content.ReadAsStringAsync(budget.Token).ConfigureAwait(false);

                JsonElement root;
                try
                {
                    using var document = JsonDocument.Parse(body);
                    root = document.RootElement.Clone();
                }
                catch
                {
                    // 回的不是本服务的响应（nginx HTML 错误页等）→ 换下一个入口
                    failures.Add($"{HostOf(baseUrl)} 响应不是取票接口");
                    continue;
                }

                var ok = root.TryGetProperty("success", out var success)
                         && success.ValueKind == JsonValueKind.True;
                var url = Str(root, "url");

                if (ok && url.Length > 0)
                {
                    ShellConfig.RememberSubmitEndpoint(baseUrl);
                    var result = new Result(
                        url,
                        Num(root, "size"),
                        Num(root, "expiresIn"),
                        Num(root, "dailyLimit"),
                        Num(root, "remaining"),
                        Str(root, "mode"));
                    AppLog.Step("download",
                        $"取票成功｜入口={HostOf(baseUrl)}｜线路={result.Mode}｜有效期={result.ExpiresIn}s"
                        + (result.DailyLimit > 0 ? $"｜今日剩余={result.Remaining}/{result.DailyLimit}" : ""));
                    return result;
                }

                var error = Str(root, "error");

                // 429 = 当日额度用完 / 被封禁；4xx = 这个键本身不被接受。
                // 两者换入口也没用（错误是业务性的，不是线路问题），直接回。
                if (status is 429 || (status >= 400 && status < 500))
                {
                    var message = error.Length > 0 ? error : $"取票被拒绝（HTTP {status}）。";
                    AppLog.Warn("download", $"取票被拒｜入口={HostOf(baseUrl)}｜HTTP={status}｜原因={message}");
                    return Result.Fail(message);
                }

                failures.Add($"{HostOf(baseUrl)} {(error.Length > 0 ? error : $"HTTP {status}")}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                failures.Add($"{HostOf(baseUrl)} 超时");
            }
            catch (Exception ex)
            {
                failures.Add($"{HostOf(baseUrl)} {ex.GetType().Name}");
                AppLog.Warn("download", $"取票入口不可用｜入口={baseUrl}｜原因={ex.GetType().Name}: {ex.Message}｜处置=换下一个");
            }
        }

        if (failures.Count > 0) AppLog.Warn("download", "取票失败｜逐条=" + string.Join("；", failures));
        return Result.Fail("取下载链接失败（网络或服务器限制），可稍后重试。");
    }

    private static string Str(JsonElement root, string name)
        => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";

    private static int Num(JsonElement root, string name)
        => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
           && v.TryGetInt32(out var n)
            ? n
            : 0;

    private static string HostOf(string url)
    {
        try { return new Uri(url).Host; } catch { return url; }
    }
}
