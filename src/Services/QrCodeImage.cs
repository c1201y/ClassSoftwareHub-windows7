using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using QRCoder;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// 二维码位图生成（Win7 移植版，2026-12-05 自 Win10 版 <c>Services/QrCodeImage.cs</c> 移植）。
///
/// <para>
/// 与原版的差别只在「怎么把像素变成图」这一层：
/// 原版走 WinRT 的 <c>WriteableBitmap</c> + <c>BitmapEncoder</c>，Avalonia 没有那一套，
/// 这里改用 <see cref="WriteableBitmap"/>（BGRA8888）直接写帧缓冲，PNG 交给 <see cref="Bitmap.Save(Stream)"/>。
/// 矩阵生成、留白 4、配色（深 0x1A / 浅 0xFF）与原版一致 —— 这三样决定扫不扫得出来，⛔ 别改。
/// </para>
/// </summary>
public static class QrCodeImage
{
    private const byte Dark = 0x1A;
    private const byte Light = 0xFF;

    /// <summary>生成二维码位图。8 是每模块像素数（原版默认值，192~260 大小的码最好扫）。</summary>
    public static QrRenderResult Render(string text, int modulePixels = 8)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M, forceUtf8: true);

        var matrix = data.ModuleMatrix;
        var modules = matrix.Count;
        const int quiet = 4;                     // 二维码四周必须留白，少了扫不出
        var pixelsPerModule = Math.Max(2, modulePixels);
        var size = (modules + quiet * 2) * pixelsPerModule;
        var pixels = new byte[size * size * 4];

        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = Light;
            pixels[i + 1] = Light;
            pixels[i + 2] = Light;
            pixels[i + 3] = 0xFF;
        }

        for (var y = 0; y < modules; y++)
        {
            var row = matrix[y];
            for (var x = 0; x < modules; x++)
            {
                if (!row[x]) continue;
                FillBlock(pixels, size, (x + quiet) * pixelsPerModule, (y + quiet) * pixelsPerModule,
                    pixelsPerModule, Dark);
            }
        }

        var bitmap = new WriteableBitmap(new PixelSize(size, size), new Vector(96, 96),
            PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var fb = bitmap.Lock())
        {
            for (var y = 0; y < size; y++)
            {
                var src = y * size * 4;
                var dst = IntPtr.Add(fb.Address, y * fb.RowBytes);
                System.Runtime.InteropServices.Marshal.Copy(pixels, src, dst, size * 4);
            }
        }

        return new QrRenderResult
        {
            Bitmap = bitmap,
            Pixels = pixels,
            Width = size,
            Height = size,
        };
    }

    /// <summary>把位图编码成 PNG 字节（保存到文件用）。</summary>
    public static Task<byte[]> EncodePngAsync(Bitmap bitmap)
    {
        using var stream = new MemoryStream();
        bitmap.Save(stream);
        return Task.FromResult(stream.ToArray());
    }

    private static void FillBlock(byte[] pixels, int width, int left, int top, int size, byte value)
    {
        for (var y = 0; y < size; y++)
        {
            var row = (top + y) * width;
            for (var x = 0; x < size; x++)
            {
                var offset = (row + left + x) * 4;
                pixels[offset] = value;
                pixels[offset + 1] = value;
                pixels[offset + 2] = value;
                pixels[offset + 3] = 0xFF;
            }
        }
    }
}

/// <summary>二维码渲染结果：位图 + 原始像素（保存 PNG 时两样都要）。</summary>
/// <remarks>本工程是 C# 10（.NET 6），⛔ 不能用 <c>required</c>（C# 11 特性），改用 init 默认值。</remarks>
public sealed class QrRenderResult
{
    public WriteableBitmap Bitmap { get; init; } = null!;
    public byte[] Pixels { get; init; } = Array.Empty<byte>();
    public int Width { get; init; }
    public int Height { get; init; }
}
