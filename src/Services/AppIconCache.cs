using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// 应用图标本地磁盘缓存。
/// 把 http(s) 图标下载并落盘到本地（按 URL 哈希命名，扩展名按原地址后缀判定），
/// 之后一律从本地 <c>file://</c> 加载，不再每次打开页面都重新联网下载
/// （也绕开了 GitHub raw 的限流/超时 —— 之前那几个图标 20s 取不到、只能显示首字母兜底，正是这个原因）。
///
/// 用法（见 <see cref="Data.SoftwareApp.IconImage"/>）：
///   · <see cref="TryGet"/>           —— 同步：本地有文件就返回 file:// 源（还会再 memo 一次），并告诉你**新不新鲜**
///   · <see cref="EnsureCachedAsync"/> —— 后台下载并存本地（fire-and-forget；按 URL 去重；走 GithubRoute 换线路）
///   · <see cref="Invalidate"/>        —— 站点数据更新后调用：整批标记陈旧，下次访问按需重下一次
///
/// **容错顺序**（网络通道先下载，超时再用本地的）：
///   1. 本地新鲜       → 直接用，零网络；
///   2. 陈旧 / 没有    → 先用网络源（走换路后的通道）取最新；
///   3. 网络拿不到     → 退回本机那张旧图显示，绝不留占位字形（见 SoftwareApp 的 fallback）。
///
/// ⚠️ 这两个方法都会创建 XAML 对象（BitmapImage / SvgImageSource），必须在 **UI 线程**上调用。
///    SoftwareApp.IconImage 本来就在 UI 线程访问，直接调即可。
/// </summary>
public static class AppIconCache
{
    private static readonly string Dir =
        Path.Combine(ShellConfig.CachedContentDir, "icons");

    // 进程内二次加速：已建好的源直接复用，省掉再读一次文件 + 再解码。
    //
    // ⛔ 2026-12-09（内存）：这张表原来是**无上限**的，而每一项是一个解码后的
    //    <see cref="IImage"/>。128px 的图标按 128×128×4 ≈ 64 KB 算，1000 个就是 64 MB，
    //    3000 个 ≈ 200 MB —— 而它只有 <see cref="Invalidate"/> 才会清。
    //    更要命的是首页推荐条每次「换一批」都随机抽 30 个新软件，浏览一节课下来
    //    被摸到的图标集合是持续膨胀的。教室机只有 2~4 GB 内存，这一条能吃掉十分之一。
    //    处置：设条目上限 + 按插入顺序淘汰最老的（图标是"看过就不太会立刻再看"的典型，
    //    FIFO 够用，没必要引入真 LRU 的复杂度）。
    private static readonly ConcurrentDictionary<string, IImage> _memo = new();

    /// <summary>进程内图标缓存条目上限。超了就按插入顺序丢掉最老的一批。</summary>
    /// <remarks>128 KB × 512 ≈ 64 MB 上限；实际图标远小于 128px，通常占用只有它的几分之一。</remarks>
    private const int MemoLimit = 512;

    /// <summary>记录插入顺序，供 <see cref="MemoAdd"/> 淘汰用。</summary>
    private static readonly ConcurrentQueue<string> _memoOrder = new();

    /// <summary>写入一条进程内图标缓存，必要时淘汰最老的条目。</summary>
    private static void MemoAdd(string url, IImage source)
    {
        if (_memo.TryAdd(url, source))
        {
            _memoOrder.Enqueue(url);

            // 多线程并发写入时这里可能"淘汰得比需要的多一点"，无害：淘汰的只是缓存副本，
            // 下次访问会重新解码。宁可多丢几个，也不要为了精确计数引入一把全局锁。
            while (_memo.Count > MemoLimit && _memoOrder.TryDequeue(out var old))
            {
                if (string.Equals(old, url, StringComparison.Ordinal)) continue;
                _memo.TryRemove(old, out _);
            }
        }
        else
        {
            // 已存在（并发下另一个线程先写进去了）：覆盖成新的，不必再入队
            _memo[url] = source;
        }
    }

    /// <summary>清空进程内缓存与顺序表（<see cref="Invalidate"/> 用）。</summary>
    private static void MemoClear()
    {
        _memo.Clear();
        while (_memoOrder.TryDequeue(out _)) { }
    }
    // 同一 URL 同时只下一个（避免列表一页几十个图标重复拉同一张）。
    // ⚠️ 存的是**共享任务**而不是一个占位标记：后到的调用方要能 await 同一个下载，
    //    否则「等文件落盘再解码」的调用方（SoftwareApp.LoadIconAsync）会在别人下载中途
    //    看到文件还不存在、直接判定失败。
    private static readonly ConcurrentDictionary<string, Task<byte[]?>> _inflight = new();

    /// <summary>
    /// 缓存「纪元」标记文件。**它的最后修改时间就是本轮缓存的起点**：
    /// 下载时间早于它的缓存文件 = 上一轮（站点换过数据之前）留下的，视为陈旧、按需重下一次。
    ///
    /// 为什么用 mtime 而不是给文件名加版本号：加版本号会让每一次失效都留下一批旧文件垃圾，
    /// 而且还得想办法回收；一个标记文件的 mtime 零垃圾、跨进程天然持久。
    /// </summary>
    private static string EpochFile => Path.Combine(Dir, ".epoch");

    private static DateTime? _epochUtc;

    private static bool IsHttp(string url) =>
        !string.IsNullOrWhiteSpace(url) &&
        url.StartsWith("http", StringComparison.OrdinalIgnoreCase);

    private static string ExtOf(string url)
    {
        var q = url.IndexOf('?');
        var path = q >= 0 ? url[..q] : url;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".svg" or ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp"
            ? ext : ".img";
    }

    private static string NameOf(string url)
    {
        using var sha = SHA256.Create();
        var bytes = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(url));
        var hex = Convert.ToHexString(bytes)[..16];   // 16 位足够区分，文件名也短
        return hex + ExtOf(url);
    }

    private static string PathOf(string url) => Path.Combine(Dir, NameOf(url));

    /// <summary>
    /// 本地缓存文件的物理路径（不论新鲜与否）。
    /// 给「拿不到网络图也必须有点东西可用」的场合 —— 目前是图标主色提取：
    /// 那张图就躺在盘上，没理由因为网络断了就把详情页色带刷成强调色。
    /// </summary>
    public static bool TryGetLocalPath(string url, out string path)
    {
        path = "";
        if (!IsHttp(url)) return false;

        var p = PathOf(url);
        if (!File.Exists(p)) return false;

        path = p;
        return true;
    }

    /// <summary>
    /// 同步尝试从本地缓存取图标源。
    /// 命中（文件在，无论新鲜与否）返回 true —— **陈旧也照样返回**，调用方据此决定要不要联网换新的。
    /// </summary>
    /// <param name="stale">true = 这是上一纪元留下的，内容可能已经换了，值得一刷。</param>
    public static bool TryGet(string url, out IImage? source, out bool stale)
    {
        source = null;
        stale = false;
        if (!IsHttp(url)) return false;
        if (_memo.TryGetValue(url, out var cached))
        {
            source = cached;
            return true;
        }
        var p = PathOf(url);
        if (!File.Exists(p)) return false;
        stale = IsStale(p);
        source = MakeSource(p);
        if (source is null) return false;   // svg / 解码失败：让调用方走占位兜底
        MemoAdd(url, source);
        return true;
    }

    /// <summary>
    /// 使本机图标缓存集体失效（标记为陈旧），下次被访问到时按需重下一次。
    /// 由 <see cref="GithubContentSync"/> 在「站点数据确实有变化」时调用 —— 软件清单换过，
    /// 里面的图标地址 / 图标本身就可能已经换了，老缓存不能当永久的用。
    ///
    /// ⛔ **故意不删文件**：删了之后、到重新下载成功之前有一段空窗，界面只能显示占位字形。
    ///    标记陈旧时旧文件还在，界面先直接走远程源显示（<see cref="Data.SoftwareApp.IconImage"/> 的分支 ②），
    ///    后台静默重下覆盖文件 —— 视觉不断档；万一这次下载失败，旧 mtime 还在，下次再来还会重试。
    /// </summary>
    public static void Invalidate()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(EpochFile, DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
            _epochUtc = SafeMtimeUtc(EpochFile);
            _memo.Clear();   // ⛔ 进程内 memo 会绕过上面的文件检查，必须同时清掉
            while (_memoOrder.TryDequeue(out _)) { }
            Core.AppLog.Info("cache", "图标缓存已标记为陈旧｜原因=软件数据更新｜处置=下次访问按需刷新");
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("cache", ex, "提升图标缓存纪元");
        }
    }

    /// <summary>这个缓存文件是不是上一纪元留下的（下载时间早于纪元起点）⇒ 内容可能已经变了。</summary>
    private static bool IsStale(string path)
    {
        var epoch = EpochUtc();
        if (epoch is null) return false;               // 还没发生过失效 ⇒ 谁都不算陈旧
        var wrote = SafeMtimeUtc(path);
        return wrote is { } w && w < epoch.Value;
    }

    private static DateTime? EpochUtc()
    {
        // ⚠️ 惰性读一次就够：纪元只会由本进程的 Invalidate 抬高，别的进程不动它（单例 + 同一按用户陷入同一目录）
        if (_epochUtc is null)
            _epochUtc = File.Exists(EpochFile) ? SafeMtimeUtc(EpochFile) : null;
        return _epochUtc;
    }

    private static DateTime? SafeMtimeUtc(string path)
    {
        try { return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null; }
        catch { return null; }
    }

    /// <summary>单条线路的超时上限。取 8 秒：图标是小文件，8 秒干不完基本就是这条线走不通了。</summary>
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(8);

    /// <summary>
    /// 共用 HttpClient。原来 <see cref="FetchAsync"/> 每次请求都 new 一个 HttpClient（连带
    /// SocketsHttpHandler），一张图标失败换 6 条线路就是 6 个 handler，几十个图标同时加载时
    /// Win7 上会压出大量 TIME_WAIT 连接、句柄和后台计时器。改为进程级共用。
    /// </summary>
    private static readonly HttpClient Http =
        new(Core.HttpTls.Handler()) { Timeout = FetchTimeout };

    /// <summary>
    /// 主机级失败退避（Win7 性能）：Win7 日志里 29 条「图标获取失败」，同一主机
    /// （api.classsoftwarehub.cn / bing / github 镜像）会在短时间内反复重试，每次都要走完
    /// 含超时在内的全部线路。失败过的主机在退避期内直接跳过网络，图标照常显示本机旧图 / 首字兜底。
    /// </summary>
    private static readonly ConcurrentDictionary<string, long> _hostBlockedUntil = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>失败日志的主机级节流：同一主机的失败只记一条，避免日志被同一个域名刷屏。</summary>
    private static readonly ConcurrentDictionary<string, long> _hostFailLoggedUntil = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 失败退避时长。取 2 分钟：足够跳过「一次打开列表就重试几十遍」的高峰，又不至于
    /// 某个图标偶发 404 就把同一主机上的其它图标长期拖进兜底。
    /// </summary>
    private const int HostBackoffMs = 2 * 60 * 1000;

    /// <summary>失败日志节流时长。</summary>
    private const int FailLogThrottleMs = 5 * 60 * 1000;

    private static bool IsHostBlocked(string host) =>
        _hostBlockedUntil.TryGetValue(host, out var until) && Environment.TickCount64 < until;

    private static void BlockHost(string host)
    {
        _hostBlockedUntil[host] = Environment.TickCount64 + HostBackoffMs;
    }

    private static void ClearHostBlock(string host)
    {
        _hostBlockedUntil.TryRemove(host, out _);
    }

    /// <summary>主机级失败日志是否还需要写（写一条后 5 分钟内不再写同一主机）。</summary>
    private static bool ShouldLogHostFailure(string host)
    {
        var now = Environment.TickCount64;
        if (_hostFailLoggedUntil.TryGetValue(host, out var until) && now < until) return false;
        _hostFailLoggedUntil[host] = now + FailLogThrottleMs;
        return true;
    }

    /// <summary>上次走通的公益镜像（进程内记住即可，下次优先试它，不必每次都从头陪一遍超时）。</summary>
    private static MirrorChannel? _lastGoodMirror;

    /// <summary>
    /// 后台把图标下载到本地缓存（幂等：新鲜或正在下则跳过）。失败静默，只在真的全线路走不通时记一条。
    /// </summary>
    public static async Task EnsureCachedAsync(string url, CancellationToken ct = default)
    {
        if (!IsHttp(url)) return;
        var target = PathOf(url);
        if (File.Exists(target) && !IsStale(target)) return;   // 有且没过期

        var host = Host(url);
        if (IsHostBlocked(host)) return;   // 该主机刚全线路失败过 → 退避期内不再重试（仍用本机旧图 / 首字兜底）

        var bytes = await DownloadSharedAsync(url, ct).ConfigureAwait(false);
        if (bytes is null || bytes.Length == 0)
        {
            BlockHost(host);
            if (ShouldLogHostFailure(host))
                Core.AppLog.Warn("cache", $"图标获取失败｜主机={host}｜已尝试=全部线路｜处置=使用本机旧图｜后续={HostBackoffMs / 1000} 秒内不再重试该主机");
            return;
        }

        try
        {
            // 覆盖写 ⇒ 文件 mtime 自动变新 ⇒ 下次 IsStale 判定为"已刷新"，不会重复拉
            await StoreAsync(target, bytes, ct).ConfigureAwait(false);
            ClearHostBlock(host);   // 这次通了 → 解除退避
            // ⛔ memo 里存的还是按旧文件建的源，须移除以让下次按新文件重建。
            //    此处不在后台线程 new ImageSource —— 必须在 UI 线程建。
            _memo.TryRemove(url, out _);        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("cache", ex, $"缓存图标｜主机={Host(url)}");
        }
    }

    /// <summary>
    /// 确保图标已落盘，并返回**本地文件路径**（供后台线程自己解码用；失败返回 null）。
    /// 与 <see cref="EnsureCachedAsync"/> 的区别只在返回值：那个是 fire-and-forget，
    /// 这个必须等到文件真的在盘上（或确认拿不到）才返回，否则调用方会解码到一个不存在的文件。
    /// </summary>
    public static async Task<string?> EnsureCachedFileAsync(string url, CancellationToken ct = default)
    {
        if (!IsHttp(url)) return null;
        var target = PathOf(url);
        if (!File.Exists(target) || IsStale(target))
            await EnsureCachedAsync(url, ct).ConfigureAwait(false);
        // 刷新失败时旧文件还在 ⇒ 照样返回旧图路径（与"陈旧先用旧图"的容错顺序一致）
        return File.Exists(target) ? target : null;
    }

    /// <summary>同一 URL 的下载只跑一次：先到的建任务，后到的 await 同一个任务。</summary>
    private static async Task<byte[]?> DownloadSharedAsync(string url, CancellationToken ct)
    {
        if (_inflight.TryGetValue(url, out var running))
            return await running.ConfigureAwait(false);

        var tcs = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_inflight.TryAdd(url, tcs.Task))
        {
            return _inflight.TryGetValue(url, out var other)
                ? await other.ConfigureAwait(false)
                : null;
        }

        try
        {
            byte[]? bytes;
            try
            {
                bytes = await DownloadAsync(url, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Core.AppLog.Exception("cache", ex, $"下载图标｜主机={Host(url)}");
                bytes = null;
            }
            tcs.SetResult(bytes);
            return bytes;
        }
        finally
        {
            _inflight.TryRemove(url, out _);
        }
    }

    /// <summary>先写临时文件再整体替换：中途失败不会留下半张图（那会被当成坏缓存读）。</summary>
    private static async Task StoreAsync(string target, byte[] bytes, CancellationToken ct)
    {
        Directory.CreateDirectory(Dir);
        var tmp = target + "." + Environment.ProcessId + ".tmp";
        await File.WriteAllBytesAsync(tmp, bytes, ct).ConfigureAwait(false);
        try { File.Move(tmp, target, overwrite: true); }
        catch { try { File.Delete(tmp); } catch { } throw; }
    }

    /// <summary>日志里只留域名就够定位了（整条 URL 可能很长还带签名）。</summary>
    private static string Host(string url)
    {
        try { return new Uri(url).Host; } catch { return url; }
    }

    /// <summary>
    /// 走网络通道取字节：**GitHub 系地址交给 <see cref="GithubRoute"/> 换线路**（官方直连 → 公益镜像 → 自建节点，
    /// 一条不通换下一条），非 GitHub 地址不做改写、直接下。
    ///
    /// 为什么这里值得多走一层：本机对 raw.githubusercontent.com 直连常年超时，
    /// 图标取不到的根子在线路不通而不是图有问题。
    /// ⛔ 只有 <see cref="Core.GithubMirror.IsMirrorableUrl"/> 认的地址才进换路流程 ——
    ///    既守"链接不许乱改写"的规矩，也避开了给每个普通 CDN 图标都刷一条换路日志。
    /// </summary>
    private static async Task<byte[]?> DownloadAsync(string url, CancellationToken ct)
    {
        if (Core.GithubMirror.IsMirrorableUrl(url))
        {
            var tried = new HashSet<string>(StringComparer.Ordinal);

            // ① 先按用户在设置里选的线路来
            foreach (var candidate in await GithubRoute.ResolveAsync(url, ct).ConfigureAwait(false))
            {
                tried.Add(candidate.Url);
                var bytes = await FetchAsync(candidate.Url, ct).ConfigureAwait(false);
                if (bytes is { Length: > 0 })
                {
                    _lastGoodMirror = null;         // 官方/自建这条通了就别惦记镜像了
                    if (!string.Equals(candidate.Url, url, StringComparison.Ordinal))
                        Core.AppLog.Step("cache", $"图标获取成功｜主机={Host(url)} → {Host(candidate.Url)}｜方式=加速线路");
                    return bytes;
                }
            }

            // ② 还是不行 ⇒ 公益镜像兜底一台一台试
            //    ⚠️ 只有图标允许这么干。安装包/更新包牵着完整性（要验 MD5/SHA256），
            //       线路必须严格按用户选的来，一步都不能让（见 Services/Updating/UpdateService）。
            //       图标是纯展示小图，取不到只会剩个占位字形，没有安全性可言。
            //    📏 直连 raw.githubusercontent.com 与部分镜像可能超时，须逐台尝试，
            //       否则无法区分「图标坏了」与「线路不通」。
            var ordered = new List<MirrorChannel>();
            var good = _lastGoodMirror;                                  // 上次走通的排最前
            if (good is not null) ordered.Add(good);
            foreach (var channel in Core.GithubMirror.Channels)
                if (!ReferenceEquals(channel, good)) ordered.Add(channel);
            foreach (var channel in ordered)
            {
                var mirror = Core.GithubMirror.MirrorUrl(url, channel);
                if (!tried.Add(mirror)) continue;
                var bytes = await FetchAsync(mirror, ct).ConfigureAwait(false);
                if (bytes is { Length: > 0 })
                {
                    _lastGoodMirror = channel;
                    Core.AppLog.Step("cache", $"图标获取成功｜主机={Host(url)}｜方式=公益镜像｜镜像={channel.Name}");
                    return bytes;
                }
            }
            return null;
        }
        return await FetchAsync(url, ct).ConfigureAwait(false);
    }

    /// <summary>单条线路的下载尝试。失败返回 null（由调用方继续换线 / 兜底），不单独记日志。</summary>
    private static async Task<byte[]?> FetchAsync(string url, CancellationToken ct)
    {
        try
        {
            return await Http.GetByteArrayAsync(url, ct).ConfigureAwait(false);
        }
        catch
        {
            return null;   // 逐线路降级属于正常流程，最终由 EnsureCachedAsync 统一处置
        }
    }

    /// <summary>把本地文件变成能绑到界面的源。⚠️ 必须在 UI 线程调。
    /// Win7/Avalonia 下用 Bitmap 替代 WinUI 的 SvgImageSource/BitmapImage；
    ///     SVG 不在 Avalonia 核心里（本移植版不引第三方 SVG 包），svg 文件返回 null，
    ///     由调用方（Data.SoftwareApp.IconImage）走"首字色块"兜底 —— 与本仓库既有行为一致。</summary>
    private static IImage? MakeSource(string file)
    {
        if (file.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
            return null;   // Avalonia 核心无 SVG 解码器；见 SoftwareApp.IconImage 的 TODO(win7)
        try
        {
            using var fs = File.OpenRead(file);
            return Bitmap.DecodeToWidth(fs, 128);
        }
        catch
        {
            return null;
        }
    }
}
