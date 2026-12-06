using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using ClassSoftwareHub.Desktop.Platform;

namespace ClassSoftwareHub.Desktop.Pages.Tools;

/// <summary>
/// 单位换算（对齐网页版 tools/UnitConvertTool.vue，2026-12-06 移植）。
/// 所有单位以「1 单位 = 多少基准单位」定义；温度带偏移量单独写。纯本地换算。
/// </summary>
public sealed partial class UnitConvertToolPage : PageBase
{
    private sealed class Unit
    {
        public string Id = "";
        public Func<double, double> To = v => v;    // 本单位 → 基准
        public Func<double, double> From = v => v;  // 基准 → 本单位
    }

    private sealed class Category
    {
        public string Id = "";
        public string Label = "";
        public List<Unit> Units = new();
    }

    private static Unit Linear(string id, double factor) => new()
    {
        Id = id,
        To = v => v * factor,
        From = v => v / factor,
    };

    private static readonly List<Category> Cats = new()
    {
        new() { Id = "length", Label = "长度", Units = new() {
            Linear("m", 1), Linear("km", 1000), Linear("cm", 0.01), Linear("mm", 0.001),
            Linear("mi", 1609.344), Linear("yd", 0.9144), Linear("ft", 0.3048),
            Linear("in", 0.0254), Linear("nmi", 1852) } },
        new() { Id = "mass", Label = "质量", Units = new() {
            Linear("kg", 1), Linear("g", 0.001), Linear("mg", 0.000001), Linear("t", 1000),
            Linear("lb", 0.45359237), Linear("oz", 0.028349523125) } },
        new() { Id = "area", Label = "面积", Units = new() {
            Linear("m²", 1), Linear("km²", 1e6), Linear("cm²", 1e-4), Linear("ha", 1e4),
            Linear("acre", 4046.8564224), Linear("ft²", 0.09290304), Linear("in²", 0.00064516) } },
        new() { Id = "volume", Label = "体积", Units = new() {
            Linear("L", 1), Linear("mL", 0.001), Linear("m³", 1000), Linear("cm³", 0.001),
            Linear("gal", 3.785411784), Linear("qt", 0.946352946), Linear("fl oz", 0.0295735295625) } },
        new() { Id = "temperature", Label = "温度", Units = new() {
            new() { Id = "°C", To = v => v + 273.15, From = v => v - 273.15 },
            new() { Id = "°F", To = v => (v + 459.67) * (5.0 / 9.0), From = v => v * (9.0 / 5.0) - 459.67 },
            new() { Id = "K", To = v => v, From = v => v } } },
        new() { Id = "time", Label = "时间", Units = new() {
            Linear("s", 1), Linear("ms", 0.001), Linear("min", 60), Linear("h", 3600),
            Linear("d", 86400), Linear("wk", 604800) } },
        new() { Id = "speed", Label = "速度", Units = new() {
            Linear("m/s", 1), Linear("km/h", 1.0 / 3.6), Linear("mph", 0.44704), Linear("kn", 0.5144444444) } },
        new() { Id = "storage", Label = "存储", Units = new() {
            Linear("B", 1), Linear("KB", 1024), Linear("MB", 1024.0 * 1024),
            Linear("GB", 1024.0 * 1024 * 1024), Linear("TB", Math.Pow(1024, 4)), Linear("bit", 0.125) } },
        new() { Id = "rate", Label = "速率", Units = new() {
            Linear("bps", 1), Linear("Kbps", 1e3), Linear("Mbps", 1e6), Linear("Gbps", 1e9),
            Linear("KB/s", 8e3), Linear("MB/s", 8e6), Linear("GB/s", 8e9) } },
        new() { Id = "energy", Label = "能量", Units = new() {
            Linear("J", 1), Linear("kJ", 1e3), Linear("MJ", 1e6), Linear("cal", 4.184),
            Linear("kcal", 4184), Linear("kWh", 3.6e6), Linear("eV", 1.602176634e-19) } },
        new() { Id = "pressure", Label = "压强", Units = new() {
            Linear("Pa", 1), Linear("kPa", 1e3), Linear("MPa", 1e6), Linear("bar", 1e5),
            Linear("atm", 101325), Linear("mmHg", 133.322387415), Linear("psi", 6894.757293168) } },
    };

    private bool _ready;

    public UnitConvertToolPage()
    {
        InitializeComponent();
        BuildUi();
        // BuildUi 里设 SelectedIndex 时 _ready 还是 false，Cat_Changed 会直接返回，
        // 单位下拉因此没被填充 —— 这里显式补一次，再把 _ready 打开。
        FillUnits();
        _ready = true;
        Recalc();
    }

    private Category Cat => Cats[CatBox.SelectedIndex >= 0 ? CatBox.SelectedIndex : 0];

    private void BuildUi()
    {
        CatBox.ItemsSource = Cats.Select(c => c.Label).ToList();
        CatBox.SelectedIndex = 0;
    }

    private void FillUnits()
    {
        var items = Cat.Units.Select(u => u.Id).ToList();
        FromBox.ItemsSource = items;
        ToBox.ItemsSource = items;
        FromBox.SelectedIndex = 0;
        ToBox.SelectedIndex = items.Count > 1 ? 1 : 0;
    }

    private void Cat_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        FillUnits();
        Recalc();
    }

    private void Unit_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        Recalc();
    }

    private void Value_Changed(object? sender, TextChangedEventArgs e)
    {
        if (!_ready) return;
        Recalc();
    }

    private void Swap_Click(object sender, RoutedEventArgs e)
    {
        var a = FromBox.SelectedIndex;
        var b = ToBox.SelectedIndex;
        FromBox.SelectedIndex = b;
        ToBox.SelectedIndex = a;
        Recalc();
    }

    /// <summary>输入清洗与解析，与网页版一致：去掉逗号 / 空格 / 下划线。</summary>
    private static double ParseValue(string? raw)
    {
        var s = (raw ?? "").Replace(",", "").Replace(" ", "").Replace("_", "");
        if (s.Length == 0) return double.NaN;
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN;
    }

    private void Recalc()
    {
        RowsHost.Children.Clear();
        var (from, to) = (FromBox.SelectedIndex, ToBox.SelectedIndex);
        if (from < 0 || to < 0 || from >= Cat.Units.Count || to >= Cat.Units.Count) return;

        var value = ParseValue(ValueBox.Text);
        if (double.IsNaN(value))
        {
            ResultText.Text = "—";
            FormulaText.Text = "请输入有效数字。";
            return;
        }

        var fromUnit = Cat.Units[from];
        var toUnit = Cat.Units[to];
        var baseValue = fromUnit.To(value);
        var result = toUnit.From(baseValue);

        ResultText.Text = $"{Fmt(result)} {toUnit.Id}";
        FormulaText.Text = $"{ValueBox.Text?.Trim()} {fromUnit.Id} = {Fmt(result)} {toUnit.Id}";

        // 全部单位一览（单击复制）
        foreach (var u in Cat.Units)
        {
            var v = u.From(baseValue);
            var btn = new Button
            {
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(8, 5, 8, 5),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("64,*") };
            var name = new TextBlock { Text = u.Id, FontSize = 12, Opacity = 0.65, VerticalAlignment = VerticalAlignment.Center };
            var val = new TextBlock
            {
                Text = Fmt(v),
                FontFamily = new FontFamily("Consolas"),
                FontSize = 13,
                TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(val, 1);
            row.Children.Add(name);
            row.Children.Add(val);
            btn.Content = row;
            var unitId = u.Id;
            var copyVal = Fmt(v);
            btn.Click += async (_, _) => await CopyAsync($"{copyVal} {unitId}");
            RowsHost.Children.Add(btn);
        }
    }

    /// <summary>与网页版 fmt 一致：0 直接给 0；过小/过大用科学计数；否则最多 12 位小数。</summary>
    private static string Fmt(double value)
    {
        if (!double.IsFinite(value)) return "—";
        if (value == 0) return "0";
        var abs = Math.Abs(value);
        if (abs >= 1e15 || abs < 1e-9) return value.ToString("E6", CultureInfo.InvariantCulture);
        var rounded = double.Parse(value.ToString("G10", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        return rounded.ToString("0.##########", CultureInfo.InvariantCulture);
    }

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
