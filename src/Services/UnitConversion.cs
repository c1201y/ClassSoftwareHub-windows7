using System;
using System.Collections.Generic;
using System.Globalization;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// 单位换算表与换算逻辑（2026-12-06，从「单位换算」页抽出，便于自检回归）。
/// 口径与网页版 tools/UnitConvertTool.vue 一致：每个单位以「1 单位 = 多少基准单位」定义；
/// 温度带偏移量，单独写。
/// </summary>
public static class UnitConversion
{
    public sealed class Unit
    {
        public string Id { get; init; } = "";
        public Func<double, double> To { get; init; } = v => v;    // 本单位 → 基准
        public Func<double, double> From { get; init; } = v => v;  // 基准 → 本单位
    }

    public sealed class Category
    {
        public string Id { get; init; } = "";
        public string Label { get; init; } = "";
        public IReadOnlyList<Unit> Units { get; init; } = Array.Empty<Unit>();
    }

    private static Unit Linear(string id, double factor) => new()
    {
        Id = id,
        To = v => v * factor,
        From = v => v / factor,
    };

    public static readonly IReadOnlyList<Category> Categories = new List<Category>
    {
        new() { Id = "length", Label = "长度", Units = new List<Unit> {
            Linear("m", 1), Linear("km", 1000), Linear("cm", 0.01), Linear("mm", 0.001),
            Linear("mi", 1609.344), Linear("yd", 0.9144), Linear("ft", 0.3048),
            Linear("in", 0.0254), Linear("nmi", 1852) } },
        new() { Id = "mass", Label = "质量", Units = new List<Unit> {
            Linear("kg", 1), Linear("g", 0.001), Linear("mg", 0.000001), Linear("t", 1000),
            Linear("lb", 0.45359237), Linear("oz", 0.028349523125) } },
        new() { Id = "area", Label = "面积", Units = new List<Unit> {
            Linear("m²", 1), Linear("km²", 1e6), Linear("cm²", 1e-4), Linear("ha", 1e4),
            Linear("acre", 4046.8564224), Linear("ft²", 0.09290304), Linear("in²", 0.00064516) } },
        new() { Id = "volume", Label = "体积", Units = new List<Unit> {
            Linear("L", 1), Linear("mL", 0.001), Linear("m³", 1000), Linear("cm³", 0.001),
            Linear("gal", 3.785411784), Linear("qt", 0.946352946), Linear("fl oz", 0.0295735295625) } },
        new() { Id = "temperature", Label = "温度", Units = new List<Unit> {
            new() { Id = "°C", To = v => v + 273.15, From = v => v - 273.15 },
            new() { Id = "°F", To = v => (v + 459.67) * (5.0 / 9.0), From = v => v * (9.0 / 5.0) - 459.67 },
            new() { Id = "K", To = v => v, From = v => v } } },
        new() { Id = "time", Label = "时间", Units = new List<Unit> {
            Linear("s", 1), Linear("ms", 0.001), Linear("min", 60), Linear("h", 3600),
            Linear("d", 86400), Linear("wk", 604800) } },
        new() { Id = "speed", Label = "速度", Units = new List<Unit> {
            Linear("m/s", 1), Linear("km/h", 1.0 / 3.6), Linear("mph", 0.44704), Linear("kn", 0.5144444444) } },
        new() { Id = "storage", Label = "存储", Units = new List<Unit> {
            Linear("B", 1), Linear("KB", 1024), Linear("MB", 1024.0 * 1024),
            Linear("GB", 1024.0 * 1024 * 1024), Linear("TB", Math.Pow(1024, 4)), Linear("bit", 0.125) } },
        new() { Id = "rate", Label = "速率", Units = new List<Unit> {
            Linear("bps", 1), Linear("Kbps", 1e3), Linear("Mbps", 1e6), Linear("Gbps", 1e9),
            Linear("KB/s", 8e3), Linear("MB/s", 8e6), Linear("GB/s", 8e9) } },
        new() { Id = "energy", Label = "能量", Units = new List<Unit> {
            Linear("J", 1), Linear("kJ", 1e3), Linear("MJ", 1e6), Linear("cal", 4.184),
            Linear("kcal", 4184), Linear("kWh", 3.6e6), Linear("eV", 1.602176634e-19) } },
        new() { Id = "pressure", Label = "压强", Units = new List<Unit> {
            Linear("Pa", 1), Linear("kPa", 1e3), Linear("MPa", 1e6), Linear("bar", 1e5),
            Linear("atm", 101325), Linear("mmHg", 133.322387415), Linear("psi", 6894.757293168) } },
    };

    /// <summary>按 id 取类别；找不到返回第一个。</summary>
    public static Category CategoryOf(string? id)
    {
        foreach (var c in Categories)
            if (string.Equals(c.Id, id, StringComparison.Ordinal)) return c;
        return Categories[0];
    }

    /// <summary>在两个单位之间换算。</summary>
    public static double Convert(double value, Unit from, Unit to)
        => to.From(from.To(value));

    /// <summary>
    /// 输入清洗与解析，与网页版一致：去掉逗号 / 空格 / 下划线。失败返回 NaN。
    /// </summary>
    public static double ParseInput(string? raw)
    {
        var s = (raw ?? "").Replace(",", "").Replace(" ", "").Replace("_", "");
        if (s.Length == 0) return double.NaN;
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN;
    }

    /// <summary>与网页版 fmt 一致：0 直接给 0；过小/过大用科学计数；否则最多 10 位有效数字。</summary>
    public static string Format(double value)
    {
        if (!double.IsFinite(value)) return "—";
        if (value == 0) return "0";
        var abs = Math.Abs(value);
        if (abs >= 1e15 || abs < 1e-9) return value.ToString("E6", CultureInfo.InvariantCulture);
        var rounded = double.Parse(value.ToString("G10", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        return rounded.ToString("0.##########", CultureInfo.InvariantCulture);
    }
}
