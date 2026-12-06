using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using ClassSoftwareHub.Desktop.Platform;
using SkiaSharp;

namespace ClassSoftwareHub.Desktop.Pages.Tools;

/// <summary>
/// 图片格式转换（对齐网页版 tools/ImageConvertTool.vue，2026-12-06 移植）。
/// 批量把图片转成 JPG / PNG / WebP；可调质量、限制最长边、为透明图铺底色。
/// 解码/缩放/编码全走 SkiaSharp（Win7 可用，Avalonia 自带）。
/// </summary>
public sealed partial class ImageConvertToolPage : PageBase
{
    private const int MaxFiles = 40;

    private sealed class Item
    {
        public string Path = "";
        public string Name = "";
        public byte[] Source = Array.Empty<byte>();
        public byte[]? Output;      // 转换结果
        public string OutName = "";
        public string Status = "待转换";
        public string Detail = "";
        public TextBlock? StatusText;
    }

    private readonly List<Item> _items = new();
    private bool _ready;

    public ImageConvertToolPage()
    {
        InitializeComponent();
        FormatBox.SelectedIndex = 0;
        // 构造时把质量标签、最长边可编辑状态、底色预览先按当前选项刷一遍，
        // 否则首屏显示的是 XAML 里的静态文字，与选项初始值可能对不上。
        _ready = true;
        RefreshOptions();
    }

    private string SelectedFormat => FormatBox.SelectedIndex switch
    {
        1 => "png",
        2 => "webp",
        _ => "jpg",
    };

    private void Opt_Changed(object? sender, RoutedEventArgs e) => RefreshOptions();
    private void Quality_Changed(object? sender, RangeBaseValueChangedEventArgs e) => RefreshOptions();

    private void RefreshOptions()
    {
        // ⚠️ XAML 里 Slider.Value="85" 会在 InitializeComponent 期间就触发 ValueChanged，
        //    那时排在它后面的 BgPreview 等控件还没赋值 —— 不挡一下会 NRE（页面直接加载失败）。
        if (!_ready) return;

        var fmt = SelectedFormat;
        QualityLabel.Text = $"质量 {QualitySlider.Value:0}%";
        QualitySlider.IsEnabled = fmt != "png";
        MaxSideBox.IsEnabled = KeepSize.IsChecked != true;

        // 背景色预览
        try
        {
            var c = SKColor.Parse(BgBox.Text ?? "#ffffff");
            BgPreview.Background = new SolidColorBrush(Color.FromArgb(255, c.Red, c.Green, c.Blue));
        }
        catch { BgPreview.Background = Brushes.White; }
    }

    // ── 选图 ──────────────────────────────────────────────────
    private async void Pick_Click(object sender, RoutedEventArgs e)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider is not { } sp) return;

        var files = await sp.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择图片",
            AllowMultiple = true,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("图片") { Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.bmp", "*.gif", "*.webp" } },
            },
        });

        foreach (var f in files)
        {
            if (_items.Count >= MaxFiles) { Toast.Text = $"最多 {MaxFiles} 张，多余的已忽略。"; break; }
            var path = f.TryGetLocalPath();
            if (string.IsNullOrEmpty(path)) continue;
            try
            {
                var bytes = await File.ReadAllBytesAsync(path);
                _items.Add(new Item { Path = path, Name = System.IO.Path.GetFileName(path), Source = bytes });
            }
            catch (Exception ex)
            {
                Toast.Text = $"读取失败：{System.IO.Path.GetFileName(path)}（{ex.Message}）";
            }
        }
        RebuildList();
    }

    private void RebuildList()
    {
        ListHost.Children.Clear();
        foreach (var it in _items)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
            var name = new TextBlock { Text = it.Name, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            var detail = new TextBlock { Text = it.Detail, FontSize = 11.5, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center, Margin = new Avalonia.Thickness(0, 0, 12, 0) };
            Grid.SetColumn(detail, 1);
            it.StatusText = new TextBlock { Text = it.Status, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Width = 150, TextAlignment = TextAlignment.Right };
            Grid.SetColumn(it.StatusText, 2);
            row.Children.Add(name);
            row.Children.Add(detail);
            row.Children.Add(it.StatusText);
            row.Margin = new Avalonia.Thickness(0, 3, 0, 3);
            ListHost.Children.Add(row);
        }
        if (_items.Count == 0)
            ListHost.Children.Add(new TextBlock { Text = "还没有选择图片。点右上角「选择图片…」。", FontSize = 12, Opacity = 0.6 });
    }

    // ── 转换 ──────────────────────────────────────────────────
    private async void Convert_Click(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0) { Toast.Text = "先选择图片。"; return; }

        var fmt = SelectedFormat;
        var quality = (int)Math.Round(QualitySlider.Value);
        var keepSize = KeepSize.IsChecked == true;
        var maxSide = int.TryParse(MaxSideBox.Text, out var m) ? m : 1920;
        SKColor bg;
        try { bg = SKColor.Parse(BgBox.Text ?? "#ffffff"); }
        catch { bg = SKColors.White; }

        int ok = 0, fail = 0;
        foreach (var it in _items)
        {
            it.Status = "转换中…"; it.StatusText!.Text = it.Status;
            await Task.Yield();   // 让 UI 先刷出"转换中…"

            try
            {
                var (bytes, w, h) = await Task.Run(() => ConvertOne(it.Source, fmt, quality, keepSize, maxSide, bg));
                it.Output = bytes;
                it.OutName = System.IO.Path.GetFileNameWithoutExtension(it.Name) + "." + ExtOf(fmt);
                it.Status = "已转换";
                it.Detail = $"{w}×{h} · {SizeText(bytes.Length)}";
                ok++;
            }
            catch (Exception ex)
            {
                it.Status = "失败"; it.Detail = ex.Message;
                fail++;
            }
            it.StatusText!.Text = it.Status;
        }

        RebuildList();
        Toast.Text = fail == 0
            ? $"完成：{ok} 张。选择保存位置即可导出。"
            : $"完成：成功 {ok} 张，失败 {fail} 张。";

        if (ok > 0) await SaveAllAsync();
    }

    private async Task SaveAllAsync()
    {
        var done = _items.Where(i => i.Output is not null).ToList();
        if (done.Count == 0) return;

        var top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider is not { } sp) return;

        // 单张：直接问文件名；多张：选文件夹
        if (done.Count == 1)
        {
            var file = await sp.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "保存转换结果",
                SuggestedFileName = done[0].OutName,
            });
            if (file is null) return;
            var path = file.TryGetLocalPath();
            if (string.IsNullOrEmpty(path)) return;
            await File.WriteAllBytesAsync(path, done[0].Output!);
            Toast.Text = "已保存。" + System.IO.Path.GetFileName(path);
            return;
        }

        var folders = await sp.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "选择保存文件夹", AllowMultiple = false });
        var dir = folders.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrEmpty(dir)) return;

        int saved = 0;
        foreach (var it in done)
        {
            var target = System.IO.Path.Combine(dir, it.OutName);
            // 重名加序号，不覆盖
            if (File.Exists(target))
            {
                var b = System.IO.Path.GetFileNameWithoutExtension(it.OutName);
                var e = System.IO.Path.GetExtension(it.OutName);
                int n = 1;
                while (File.Exists(target)) target = System.IO.Path.Combine(dir, $"{b} ({n++}){e}");
            }
            await File.WriteAllBytesAsync(target, it.Output!);
            saved++;
        }
        Toast.Text = $"已保存 {saved} 张到：{dir}";
    }

    private static (byte[] Bytes, int W, int H) ConvertOne(byte[] src, string fmt, int quality, bool keepSize, int maxSide, SKColor bg)
    {
        using var origin = SKBitmap.Decode(src) ?? throw new InvalidOperationException("无法解码");
        int ow = origin.Width, oh = origin.Height;
        double ratio = keepSize ? 1 : Math.Min(1, Math.Max(64, maxSide) / (double)Math.Max(ow, oh));
        int tw = Math.Max(1, (int)Math.Round(ow * ratio));
        int th = Math.Max(1, (int)Math.Round(oh * ratio));

        using var target = new SKBitmap(new SKImageInfo(tw, th, SKImageInfo.PlatformColorType, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(target))
        {
            // 非 PNG 先把透明处铺成背景色（与网页版一致：PNG 不做填充，保留透明）
            if (fmt != "png") canvas.Clear(bg);
            using var paint = new SKPaint { FilterQuality = SKFilterQuality.High, IsAntialias = true };
            canvas.DrawBitmap(origin, new SKRect(0, 0, tw, th), paint);
        }

        var encFmt = fmt switch
        {
            "png" => SKEncodedImageFormat.Png,
            "webp" => SKEncodedImageFormat.Webp,
            _ => SKEncodedImageFormat.Jpeg,
        };
        using var image = SKImage.FromBitmap(target);
        using var data = image.Encode(encFmt, fmt == "png" ? 100 : Math.Clamp(quality, 1, 100));
        if (data is null) throw new InvalidOperationException("编码失败（该格式可能不支持）");
        return (data.ToArray(), tw, th);
    }

    private static string ExtOf(string fmt) => fmt switch { "png" => "png", "webp" => "webp", _ => "jpg" };

    private static string SizeText(long bytes) => bytes < 1024
        ? bytes + " B"
        : bytes < 1024 * 1024 ? (bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KB"
        : (bytes / 1048576.0).ToString("0.00", CultureInfo.InvariantCulture) + " MB";
}
