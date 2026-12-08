using System;
using System.Globalization;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// 颜色换算（2026-12-06，为「颜色转换」工具移植）。
/// 口径对齐网页版 src/gallery/imageColors.ts：H 取 0–360 度，S / L 取 0–100。
/// </summary>
public static class ColorMath
{
    /// <summary>RGB(0–255) → HSL(H 0–360, S 0–100, L 0–100)。</summary>
    public static (double H, double S, double L) RgbToHsl(double r, double g, double b)
    {
        var rf = r / 255.0;
        var gf = g / 255.0;
        var bf = b / 255.0;

        var max = Math.Max(rf, Math.Max(gf, bf));
        var min = Math.Min(rf, Math.Min(gf, bf));
        var delta = max - min;

        double h = 0, s = 0;
        var l = (max + min) / 2.0;

        if (delta > 1e-9)
        {
            s = l > 0.5 ? delta / (2.0 - max - min) : delta / (max + min);

            if (Math.Abs(max - rf) < 1e-9) h = (gf - bf) / delta + (gf < bf ? 6 : 0);
            else if (Math.Abs(max - gf) < 1e-9) h = (bf - rf) / delta + 2;
            else h = (rf - gf) / delta + 4;

            h *= 60.0;
        }

        return (Math.Round(h, 1), Math.Round(s * 100.0, 1), Math.Round(l * 100.0, 1));
    }

    /// <summary>HSL(H 0–360, S 0–100, L 0–100) → RGB(0–255)。</summary>
    public static (int R, int G, int B) HslToRgb(double h, double s, double l)
    {
        var hh = ((h % 360) + 360) % 360 / 360.0;
        var ss = Math.Clamp(s, 0, 100) / 100.0;
        var ll = Math.Clamp(l, 0, 100) / 100.0;

        if (ss <= 1e-9)
        {
            var v = (int)Math.Round(ll * 255);
            return (v, v, v);
        }

        var q = ll < 0.5 ? ll * (1 + ss) : ll + ss - ll * ss;
        var p = 2 * ll - q;

        static double Hue2Rgb(double p, double q, double t)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            if (t < 1.0 / 6) return p + (q - p) * 6 * t;
            if (t < 0.5) return q;
            if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
            return p;
        }

        var r = Hue2Rgb(p, q, hh + 1.0 / 3);
        var g = Hue2Rgb(p, q, hh);
        var b = Hue2Rgb(p, q, hh - 1.0 / 3);

        return ((int)Math.Round(r * 255), (int)Math.Round(g * 255), (int)Math.Round(b * 255));
    }

    /// <summary>RGB → "#rrggbb"（小写，带 #）。</summary>
    public static string RgbToHex(int r, int g, int b)
        => "#" + Clamp255(r).ToString("x2", CultureInfo.InvariantCulture)
              + Clamp255(g).ToString("x2", CultureInfo.InvariantCulture)
              + Clamp255(b).ToString("x2", CultureInfo.InvariantCulture);

    /// <summary>解析 hex（支持 3 位与 6 位，可带 #）。失败返回 null。</summary>
    public static (int R, int G, int B)? ParseHex(string? value)
    {
        var raw = (value ?? "").Trim().TrimStart('#');
        if (raw.Length == 3)
            raw = string.Concat(raw[0], raw[0], raw[1], raw[1], raw[2], raw[2]);
        if (raw.Length != 6) return null;
        try
        {
            return (Convert.ToInt32(raw.Substring(0, 2), 16),
                    Convert.ToInt32(raw.Substring(2, 2), 16),
                    Convert.ToInt32(raw.Substring(4, 2), 16));
        }
        catch { return null; }
    }

    private static int Clamp255(int v) => Math.Clamp(v, 0, 255);
}
