using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ClassSoftwareHub.Desktop.Services;

public sealed class QrFileShareServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly string? _filePath;
    private readonly string? _text;
    private readonly string? _link;
    private readonly string _token;
    private readonly string _fileName;

    private QrFileShareServer(TcpListener listener, string address, string? filePath, string? text, string? link,
        string token, string fileName, TimeSpan? lifetime)
    {
        _listener = listener;
        _filePath = filePath;
        _text = text;
        _link = link;
        _token = token;
        _fileName = fileName;

        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Url = filePath is null
            ? $"http://{address}:{port}/{token}"
            : $"http://{address}:{port}/{token}/{Uri.EscapeDataString(fileName)}";
        ExpiresAt = lifetime is null ? null : DateTimeOffset.UtcNow.Add(lifetime.Value);
        _ = Task.Run(AcceptLoopAsync);
    }

    /// <summary>
    /// .NET 6 的 <c>StreamReader.ReadLineAsync</c> 没有带 CancellationToken 的重载（.NET 7 才有），
    /// 这里用同步读取 + 取消检查包一层。本方法只跑在服务端后台线程上，不会卡 UI。
    /// </summary>
    private static Task<string?> ReadLineCompatAsync(StreamReader reader, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(reader.ReadLine());
    }

    public string Url { get; }
    public DateTimeOffset? ExpiresAt { get; }
    public bool IsExpired => ExpiresAt is { } expires && DateTimeOffset.UtcNow >= expires;

    public static QrFileShareServer Start(string filePath, TimeSpan? lifetime)
    {
        if (!File.Exists(filePath)) throw new FileNotFoundException("文件不存在", filePath);
        return Create(filePath, null, null, Path.GetFileName(filePath), lifetime);
    }

    public static QrFileShareServer StartText(string text, TimeSpan? lifetime)
        => Create(null, text, null, "content.txt", lifetime);

    public static QrFileShareServer StartLink(string link, TimeSpan? lifetime)
        => Create(null, null, link, "link", lifetime);

    private static QrFileShareServer Create(string? filePath, string? text, string? link,
        string fileName, TimeSpan? lifetime)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var address = FindLanAddress();
        var listener = new TcpListener(IPAddress.Any, 0);
        listener.Start();
        return new QrFileShareServer(listener, address, filePath, text, link, token, fileName, lifetime);
    }

    /// <summary>单个连接允许空等多久（毫秒）。超过就断开 —— 防 Slowloris 占线程。</summary>
    private const int ClientIdleTimeoutMs = 10_000;

    /// <summary>同时处理的连接数上限。正常只有手机上的一两个请求，12 已经非常宽松。</summary>
    private const int MaxClients = 12;

    /// <summary>当前在处理的连接数（<see cref="MaxClients"/> 的闸门）。</summary>
    private int _activeClients;

    private async Task AcceptLoopAsync()
    {
        var token = _cts.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(token);

                // ⛔ 连接数要有上限：不限的话，局域网里一台机器循环连上来就能把
                //    线程池和生活期都耗在这上面（每连接一个后台任务，且底下是同步读）。
                //    超限的**直接关掉**，不排队 —— 排队只是把问题从"占线程"变成"占内存"。
                if (Interlocked.Increment(ref _activeClients) > MaxClients)
                {
                    Interlocked.Decrement(ref _activeClients);
                    try { client.Dispose(); } catch { }
                    continue;
                }

                _ = HandleClientAsync(client, token);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            Core.AppLog.Warn("qrcode", "内容分享监听停止：" + ex.Message);
        }
    }

    /// <summary>
    /// 请求路径是否携带本服务的令牌。
    ///
    /// <para>
    /// 接受的形态只有两种：<c>/TOKEN</c>（分享文本 / 链接）与 <c>/TOKEN/文件名</c>（分享文件）。
    /// ⛔ 不要写成 <c>StartsWith("/" + _token)</c> —— 那是前缀匹配，
    /// <c>/TOKEN任意后缀</c> 都会通过，等于把令牌校验降级成"前 32 个字符对不对"。
    /// 比较用定长比较，避免按字节提前返回。
    /// </para>
    /// </summary>
    private bool MatchesToken(string target)
    {
        if (target.Length < _token.Length + 1) return false;
        if (target[0] != '/') return false;

        var given = target.Substring(1, _token.Length);
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(given), Encoding.ASCII.GetBytes(_token)))
            return false;

        // 令牌之后要么结束，要么是 "/文件名"
        return target.Length == _token.Length + 1 || target[_token.Length + 1] == '/';
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken token)
    {
        try
        {
            using (client)
            {
                client.NoDelay = true;

                // ⛔ 必须设超时：ReadLineCompatAsync 底下是**同步阻塞**的 ReadLine（.NET 6 的
                //    StreamReader 没有带 CancellationToken 的 ReadLineAsync 重载）。不设超时的话，
                //    局域网里任何一台机器开几个连接、每个连接一个字节都不发，就能把线程池线程
                //    一直占着 —— 连接数不设上限，等于送给对方一条拖垮进程的路。
                try
                {
                    client.ReceiveTimeout = ClientIdleTimeoutMs;
                    client.SendTimeout = ClientIdleTimeoutMs;
                }
                catch { /* 个别实现不支持设置超时，退化为原来的行为 */ }

                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, false, 2048, leaveOpen: true);

                var requestLine = await ReadLineCompatAsync(reader, token);
                if (string.IsNullOrEmpty(requestLine)) return;

                var parts = requestLine.Split(' ');
                if (parts.Length < 2) return;

                var method = parts[0];
                var target = parts[1].Split('?')[0].TrimEnd('/');

                for (var i = 0; i < 40; i++)
                {
                    var line = await ReadLineCompatAsync(reader, token);
                    if (string.IsNullOrEmpty(line)) break;
                }

                if (method is not ("GET" or "HEAD"))
                {
                    await WriteStatusAsync(stream, "405 Method Not Allowed", token);
                    return;
                }

                if (IsExpired)
                {
                    await WriteStatusAsync(stream, "410 Gone", token);
                    return;
                }

                // ⛔ 必须比**整段**、不能用 StartsWith 前缀比：
                //    前缀比意味着 `/TOKEN 后面随便接什么` 都算通过，令牌末尾被截断的 URL
                //    同样能过。这里接受两种形态 —— `/TOKEN` 与 `/TOKEN/文件名`。
                if (!MatchesToken(target))
                {
                    await WriteStatusAsync(stream, "404 Not Found", token);
                    return;
                }

                if (_link is not null)
                {
                    var header = "HTTP/1.1 302 Found\r\nLocation: " + _link
                        + "\r\nContent-Length: 0\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(header), token);
                    return;
                }

                if (_text is not null)
                {
                    var bytes = Encoding.UTF8.GetBytes(_text);
                    var header = new StringBuilder()
                        .Append("HTTP/1.1 200 OK\r\n")
                        .Append("Content-Type: text/plain; charset=utf-8\r\n")
                        .Append("Content-Length: ").Append(bytes.Length).Append("\r\n")
                        .Append("Cache-Control: no-store\r\n")
                        .Append("Connection: close\r\n\r\n")
                        .ToString();
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(header), token);
                    if (method != "HEAD") await stream.WriteAsync(bytes, token);
                    return;
                }

                if (_filePath is null)
                {
                    await WriteStatusAsync(stream, "404 Not Found", token);
                    return;
                }

                var info = new FileInfo(_filePath);
                if (!info.Exists)
                {
                    await WriteStatusAsync(stream, "404 Not Found", token);
                    return;
                }

                var fileHeader = new StringBuilder()
                    .Append("HTTP/1.1 200 OK\r\n")
                    .Append("Content-Type: ").Append(ContentType(_filePath)).Append("\r\n")
                    .Append("Content-Length: ").Append(info.Length).Append("\r\n")
                    .Append("Content-Disposition: attachment; filename=\"download")
                    .Append(Path.GetExtension(_fileName)).Append("\"; filename*=UTF-8''")
                    .Append(Uri.EscapeDataString(_fileName)).Append("\r\n")
                    .Append("Cache-Control: no-store\r\n")
                    .Append("Connection: close\r\n\r\n")
                    .ToString();

                await stream.WriteAsync(Encoding.ASCII.GetBytes(fileHeader), token);
                if (method == "HEAD") return;

                using var file = File.OpenRead(_filePath);
                await file.CopyToAsync(stream, token);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (Exception ex)
        {
            Core.AppLog.Warn("qrcode", "内容分享响应失败：" + ex.Message);
        }
        finally
        {
            // 与 AcceptLoopAsync 里的 Increment 配对。成功、失败、取消三条路都要还回去，
            // 否则这个计数只会一直涨，最后把所有新连接都挡在门外。
            Interlocked.Decrement(ref _activeClients);
        }
    }

    private static async Task WriteStatusAsync(Stream stream, string status, CancellationToken token)
    {
        var response = $"HTTP/1.1 {status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(response), token);
    }

    private static string FindLanAddress()
    {
        var candidates = new List<IPAddress>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up
                || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback
                || nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                continue;

            foreach (var address in nic.GetIPProperties().UnicastAddresses)
            {
                if (address.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                if (address.Address.Equals(IPAddress.Loopback)) continue;
                if (address.Address.ToString().StartsWith("169.254.")) continue;
                candidates.Add(address.Address);
            }
        }

        var preferred = candidates.FirstOrDefault(IsPrivateAddress) ?? candidates.FirstOrDefault();
        if (preferred is null)
            throw new InvalidOperationException("没有可用的局域网 IPv4 地址，手机无法访问本机内容");

        return preferred.ToString();
    }

    private static bool IsPrivateAddress(IPAddress address)
    {
        var text = address.ToString();
        return text.StartsWith("10.")
            || text.StartsWith("192.168.")
            || Is172Private(text);
    }

    private static bool Is172Private(string text)
    {
        if (!text.StartsWith("172.")) return false;
        var dot = text.IndexOf('.', 4);
        if (dot < 0) return false;
        return int.TryParse(text[4..dot], out var second) && second is >= 16 and <= 31;
    }

    private static string ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".pdf" => "application/pdf",
        ".txt" or ".md" => "text/plain; charset=utf-8",
        ".csv" => "text/csv; charset=utf-8",
        ".zip" => "application/zip",
        ".7z" => "application/x-7z-compressed",
        ".rar" => "application/vnd.rar",
        ".doc" => "application/msword",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xls" => "application/vnd.ms-excel",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".ppt" => "application/vnd.ms-powerpoint",
        ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        ".mp3" => "audio/mpeg",
        ".mp4" => "video/mp4",
        ".wav" => "audio/wav",
        _ => "application/octet-stream",
    };

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        _cts.Dispose();
    }
}
