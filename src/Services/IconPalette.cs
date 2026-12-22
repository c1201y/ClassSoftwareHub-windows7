using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using SkiaSharp;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// 从软件图标里取一个**能当主题色用**的颜色（详情页顶部渐变用，照 Microsoft Store 的做法）。
///
/// <para>
/// ⛔ 不是简单求平均：图标常常是大面积白色背景 + 一块彩色 —— 直接平均会得到一片灰。
/// 做法是逐像素转 HSV，**只统计有饱和度、亮度居中**的像素，按"饱和度 × 亮度居中程度"加权。
/// </para>
/// <para>
/// ⛔ 拿不到就返回 null，调用方退回主题强调色 —— 详情页不能因为一个图标下载失败就白屏等待。
/// 结果按 URL 缓存（同一次运行里反复进出同一个软件不重复下载）。
/// </para>
/// <para>
/// ⚠️ Win7 移植说明：WinUI 的 BitmapDecoder /
/// InMemoryRandomAccessStream 在 .NET 6 上没有，改用 **SkiaSharp** 解码到 48×48 再逐像素统计；
/// 渐变画刷/颜色全部换成 Avalonia 类型，语义与上游一致。
/// </para>
/// </summary>
public static class IconPalette
{
    private static readonly Dictionary<string, Color?> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>正在取的地址。列表预热与详情页同时要同一个图标时，只发一次请求。</summary>
    private static readonly Dictionary<string, Task<Color?>> Pending = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>取色的解码边长：48 已经足够统计主色，再大是浪费。</summary>
    private const int SampleSize = 48;

    /// <summary>⛔ 共用一个 HttpClient：每次 new 会积压 socket（列表页一次预热几十个）。</summary>
    // ⛔ 必须走 Core.HttpTls.Handler：这里取的是 GitHub / jsDelivr 上的 **https** 图标，
    //    而 Win7 的 Schannel 默认不协商 TLS 1.2 —— 不显式指定的裸 HttpClient 在没打补丁的
    //    教室机上握手必失败，症状是"图标主色永远取不到"（而且静默：取色失败本来就是允许的）。
    private static readonly HttpClient Http =
        new(Core.HttpTls.Handler()) { Timeout = TimeSpan.FromSeconds(2.5) };

    /// <summary>缓存里已有的颜色（**同步**给）。用来让详情页一进来就是最终色，别先刷强调色再跳。</summary>
    public static bool TryGetCached(string? url, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(url)) return false;

        lock (Cache)
        {
            if (Cache.TryGetValue(url, out var cached) && cached is { } c)
            {
                color = c;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 提前把颜色备好（列表页渲染完就调）。
    /// 详情页的色带只有在**点进去之前**算好才不显延迟 —— 等页面画完再去取，一定会看见颜色换一下。
    /// </summary>
    public static void Preload(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;

        lock (Cache)
        {
            if (Cache.ContainsKey(url)) return;
        }

        // ⛔ 列表预热只算**本机已缓存**的图标，不再为缺图标的软件逐个发网络请求。
        //    Win7 日志实测：软件页预热 32 个图标，缺图时每个都要等 2.5 秒超时，
        //    日志里成片「联网取图标主色失败｜TaskCanceledException」，页面的首次进入被拖慢。
        //    主色只是详情页装饰，本地没有就等用户真的点进详情页时再按需取（见 DetailPage）。
        if (!AppIconCache.TryGetLocalPath(url, out _)) return;

        _ = PickAsync(url);   // 内部全程有 catch，丢弃任务安全
    }

    public static Task<Color?> PickAsync(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return Task.FromResult<Color?>(null);
        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return Task.FromResult<Color?>(null);

        // SVG 解不了（BitmapDecoder 只吃位图），直接放弃，交给调用方兜底
        if (url.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)) return Task.FromResult<Color?>(null);

        lock (Cache)
        {
            if (Cache.TryGetValue(url, out var cached)) return Task.FromResult(cached);
        }

        lock (Pending)
        {
            if (Pending.TryGetValue(url, out var running)) return running;

            var task = FetchAsync(url);
            Pending[url] = task;
            return task;
        }
    }

    /// <summary>
    /// 从本机缓存的那张图标算主色。没有文件、或文件解不出来（格式怪 / 内容是错误页）→ null。
    /// 为什么单独走原始字节而不用 <see cref="AppIconCache.TryGet"/>：后者给的是已经解码过、
    /// 还限宽 128 的位图；主色统计要自己按 48×48 采样，必须拿到原始字节。
    /// </summary>
    private static async Task<Color?> PickFromLocalAsync(string url)
    {
        if (!AppIconCache.TryGetLocalPath(url, out var path)) return null;

        try
        {
            var bytes = await System.IO.File.ReadAllBytesAsync(path).ConfigureAwait(false);
            if (bytes.Length == 0) return null;

            var color = FromBytes(bytes);
            if (color is not null)
                Core.AppLog.Debug("palette", $"取色｜来源=本机图标缓存｜文件={System.IO.Path.GetFileName(path)}");

            return color;
        }
        catch { return null; }
    }

    private static async Task<Color?> FetchAsync(string url)
    {
        Color? picked = null;
        try
        {
            // ① 本机已经有这张图 → **直接拿它算色，不走网络**。
            //    取色只要"大致对"，而这张就是同一个 URL 下下来的，没有先等 2.5 秒超时的理由
            //    （网络不通时详情页会先顶强调色、再跳成正确色，观感就是"颜色换了一下"。）
            picked = await PickFromLocalAsync(url).ConfigureAwait(false);

            // ② 本机没有才联网；联网失败再退回本机那张试一次
            //    （覆盖"缓存是陈旧的、刚刚才被下载下来"这种本机有但时序靠后的情况）。
            if (picked is null)
            {
                try
                {
                    var bytes = await Http.GetByteArrayAsync(url).ConfigureAwait(false);
                    if (bytes.Length > 0) picked = FromBytes(bytes);
                }
                catch (Exception ex)
                {
                    // ⚠️ 联网取图标算主色失败是**预期内**的降级（离线 / 403 / 限流都会走到这里），
                    //    下面紧接着还会退回本机缓存那张、再退回调用方的强调色兜底 —— 功能不受影响。
                    //    所以记 Warning 而不是 Error：用 Exception() 会把每个图标都刷一条带堆栈的错误，
                    //    软件页几十个图标就是几十条，把日志查看器淹成"全是错"（2026-12-05 实机测试发现）。
                    Core.AppLog.Catch("palette", "联网取图标主色（将退回本机缓存 / 强调色）", ex, Core.LogLevel.Debug);
                }

                if (picked is null) picked = await PickFromLocalAsync(url).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (Pending) { Pending.Remove(url); }
        }

        lock (Cache)
        {
            if (Cache.Count > 128) Cache.Clear();
            Cache[url] = picked;
        }

        return picked;
    }

    private static Color? FromBytes(byte[] bytes)
    {
        // ⚠️ Win7 移植：SkiaSharp 解码 + 手工缩放到 48×48（等价上游 BitmapDecoder
        //    的 BitmapTransform.Fant），再走同一段 HSV 统计。
        SKBitmap? sample;
        try
        {
            using var sk = SKBitmap.Decode(bytes);
            if (sk is null) return null;
            sample = sk.Resize(new SKImageInfo(SampleSize, SampleSize), SKFilterQuality.High)
                ?? sk;
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("palette", ex, "解码图标（Skia）");
            return null;
        }

        using (sample)
        {
            var px = sample.Bytes;
            var stride = sample.RowBytes;

            double sumR = 0, sumG = 0, sumB = 0, sumW = 0;

            for (var y = 0; y < sample.Height; y++)
            {
                var row = y * stride;
                for (var x = 0; x < sample.Width; x++)
                {
                    var i = row + x * sample.BytesPerPixel;
                    if (i + 3 >= px.Length) break;

                    // SKBitmap.Decode 默认 BGRA（BytesPerPixel=4）；透明图有的解码成 BGR（3 字节）
                    double b, g, r, a;
                    if (sample.BytesPerPixel >= 4)
                    {
                        b = px[i]; g = px[i + 1]; r = px[i + 2]; a = px[i + 3];
                        if (sample.ColorType != SKColorType.Bgra8888)
                        {
                            r = px[i]; b = px[i + 2];
                        }
                    }
                    else
                    {
                        b = px[i]; g = px[i + 1]; r = px[i + 2]; a = 255;
                    }

                    if (a < 128) continue;

                    ToHsv(r, g, b, out _, out var s, out var v);

                    if (s < 0.18) continue;          // 灰白/灰黑：不是"主题色"
                    if (v < 0.12 || v > 0.96) continue;

                    // 亮度离 0.55 越远越不像配色，权重越低
                    var weight = s * (1 - Math.Abs(v - 0.55) * 1.4);
                    if (weight <= 0) continue;

                    sumR += r * weight;
                    sumG += g * weight;
                    sumB += b * weight;
                    sumW += weight;
                }
            }

            if (sumW < 1e-6) return null;

            var cr = sumR / sumW;
            var cg = sumG / sumW;
            var cb = sumB / sumW;

            // 统一拉到"能当主题色"的区间：够饱和、别太亮也别太暗，深浅主题上都压得住
            ToHsv(cr, cg, cb, out var h, out var sat, out var val);
            sat = Math.Clamp(Math.Max(sat, 0.42), 0.42, 0.85);
            val = Math.Clamp(val, 0.46, 0.72);

            return FromHsv(h, sat, val);
        }
    }

    /// <summary>
    /// 把主色做成页头色带：**竖直**由上到下淡出（照 Microsoft Store 的做法）。
    /// ⛔ 别做成斜向 —— 斜着渐变会在左上角堆出一块浓色，看着像贴了张图。
    /// 最下一档 alpha 落到 0：色带下缘**没有可见的边**，直接化进页面底色。
    /// </summary>
    public static LinearGradientBrush Gradient(Color color)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0.5, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0.5, 1, RelativeUnit.Relative),
        };

        brush.GradientStops.Add(new GradientStop { Color = WithAlpha(color, 0xB4), Offset = 0 });
        brush.GradientStops.Add(new GradientStop { Color = WithAlpha(color, 0x66), Offset = 0.52 });
        brush.GradientStops.Add(new GradientStop { Color = WithAlpha(color, 0x00), Offset = 1 });

        return brush;
    }

    private static Color WithAlpha(Color c, byte alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);

    private static void ToHsv(double r, double g, double b, out double h, out double s, out double v)
    {
        r /= 255; g /= 255; b /= 255;

        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;

        v = max;
        s = max <= 0 ? 0 : delta / max;

        if (delta <= 0) { h = 0; return; }

        if (max == r) h = 60 * (((g - b) / delta) % 6);
        else if (max == g) h = 60 * ((b - r) / delta + 2);
        else h = 60 * ((r - g) / delta + 4);

        if (h < 0) h += 360;
    }

    private static Color FromHsv(double h, double s, double v)
    {
        var c = v * s;
        var x = c * (1 - Math.Abs((h / 60) % 2 - 1));
        var m = v - c;

        (double r, double g, double b) = h switch
        {
            < 60 => (c, x, 0d),
            < 120 => (x, c, 0d),
            < 180 => (0d, c, x),
            < 240 => (0d, x, c),
            < 300 => (x, 0d, c),
            _ => (c, 0d, x),
        };

        return Color.FromArgb(255,
            (byte)Math.Round((r + m) * 255),
            (byte)Math.Round((g + m) * 255),
            (byte)Math.Round((b + m) * 255));
    }
}
