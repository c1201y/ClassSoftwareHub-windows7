using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Pages.Tools;

/// <summary>
/// 颜色转换（对齐网页版 tools/ColorConvertTool.vue，2026-12-06 移植）。
/// HEX / RGB / HSL 三向互转 + 配色方案（邻近 / 互补 / 分裂 / 三角 / 四角）。纯本地。
/// 三个输入区的联动用 _updating 挡回环。
/// </summary>
public sealed partial class ColorConvertToolPage : PageBase
{
    private bool _updating;
    private (int R, int G, int B) _rgb = (0, 120, 212);

    public ColorConvertToolPage()
    {
        InitializeComponent();
        PushAll(_rgb);
    }

    private void Hex_Changed(object? sender, TextChangedEventArgs e)
    {
        if (_updating) return;
        var parsed = ColorMath.ParseHex(HexBox.Text);
        if (parsed is null) return;
        PushAll(parsed.Value);
    }

    private void Rgb_Changed(object? sender, TextChangedEventArgs e)
    {
        if (_updating) return;
        var r = ParseInt(RBox.Text);
        var g = ParseInt(GBox.Text);
        var b = ParseInt(BBox.Text);
        if (r is null || g is null || b is null) return;
        PushAll((Math.Clamp(r.Value, 0, 255), Math.Clamp(g.Value, 0, 255), Math.Clamp(b.Value, 0, 255)));
    }

    private void Hsl_Changed(object? sender, TextChangedEventArgs e)
    {
        if (_updating) return;
        var h = ParseDouble(HBox.Text);
        var s = ParseDouble(SBox.Text);
        var l = ParseDouble(LBox.Text);
        if (h is null || s is null || l is null) return;
        var rgb = ColorMath.HslToRgb(h.Value, Math.Clamp(s.Value, 0, 100), Math.Clamp(l.Value, 0, 100));
        PushAll(rgb);
    }

    /// <summary>把 RGB 同步到三个输入区、预览与配色方案。</summary>
    private void PushAll((int R, int G, int B) rgb)
    {
        _updating = true;
        try
        {
            _rgb = rgb;
            var (h, s, l) = ColorMath.RgbToHsl(rgb.R, rgb.G, rgb.B);

            HexBox.Text = ColorMath.RgbToHex(rgb.R, rgb.G, rgb.B);
            RBox.Text = rgb.R.ToString(CultureInfo.InvariantCulture);
            GBox.Text = rgb.G.ToString(CultureInfo.InvariantCulture);
            BBox.Text = rgb.B.ToString(CultureInfo.InvariantCulture);
            HBox.Text = h.ToString("0.#", CultureInfo.InvariantCulture);
            SBox.Text = s.ToString("0.#", CultureInfo.InvariantCulture);
            LBox.Text = l.ToString("0.#", CultureInfo.InvariantCulture);

            Preview.Background = new SolidColorBrush(Color.FromRgb((byte)rgb.R, (byte)rgb.G, (byte)rgb.B));
        }
        finally { _updating = false; }

        BuildHarmonies();
    }

    private void BuildHarmonies()
    {
        HarmonyHost.Children.Clear();
        var (h, s, l) = ColorMath.RgbToHsl(_rgb.R, _rgb.G, _rgb.B);

        void AddRow(string name, params (string Label, int Delta)[] shifts)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            row.Children.Add(new TextBlock
            {
                Text = name,
                Width = 78,
                FontSize = 12,
                Opacity = 0.65,
                VerticalAlignment = VerticalAlignment.Center,
            });
            foreach (var (label, delta) in shifts)
            {
                var nh = (((h + delta) % 360) + 360) % 360;
                var (r, g, b) = ColorMath.HslToRgb(nh, s, l);
                var hex = ColorMath.RgbToHex(r, g, b);

                var btn = new Button
                {
                    Background = new SolidColorBrush(Color.FromRgb((byte)r, (byte)g, (byte)b)),
                    BorderThickness = new Thickness(1),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(40, 0, 0, 0)),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(10, 6, 10, 6),
                    Content = new TextBlock
                    {
                        Text = $"{hex}",
                        FontFamily = new FontFamily("Consolas"),
                        FontSize = 11.5,
                        Foreground = new SolidColorBrush(Luminance(r, g, b) > 0.55 ? Colors.Black : Colors.White),
                    },
                    Tag = hex,
                };
                ToolTip.SetTip(btn, $"{label}｜{hex}（单击复制）");
                btn.Click += async (s2, _) =>
                {
                    if (s2 is Button { Tag: string hexValue }) await CopyAsync(hexValue);
                };
                row.Children.Add(btn);
            }
            HarmonyHost.Children.Add(row);
        }

        AddRow("邻近色", ("-30°", -30), ("+30°", 30));
        AddRow("互补色", ("+180°", 180));
        AddRow("分裂互补", ("+150°", 150), ("+210°", 210));
        AddRow("三角配色", ("+120°", 120), ("+240°", 240));
        AddRow("四角配色", ("+90°", 90), ("+180°", 180), ("+270°", 270));
    }

    /// <summary>相对亮度，决定色块上的文字用黑还是白。</summary>
    private static double Luminance(int r, int g, int b)
        => (0.299 * r + 0.587 * g + 0.114 * b) / 255.0;

    private static int? ParseInt(string? s)
        => int.TryParse((s ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static double? ParseDouble(string? s)
        => double.TryParse((s ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    private async System.Threading.Tasks.Task CopyAsync(string text)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top?.Clipboard is { } clip)
        {
            await clip.SetTextAsync(text);
            Toast.Text = $"已复制：{text}";
        }
    }
}
