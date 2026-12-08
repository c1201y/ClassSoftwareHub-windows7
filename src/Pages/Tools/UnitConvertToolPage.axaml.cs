using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Pages.Tools;

/// <summary>
/// 单位换算（对齐网页版 tools/UnitConvertTool.vue，2026-12-06 移植）。
/// 换算表与格式化在 <see cref="UnitConversion"/>（可被自检回归），本页只管交互与呈现。
/// </summary>
public sealed partial class UnitConvertToolPage : PageBase
{
    private bool _ready;

    public UnitConvertToolPage()
    {
        InitializeComponent();
        CatBox.ItemsSource = UnitConversion.Categories.Select(c => c.Label).ToList();
        CatBox.SelectedIndex = 0;
        // BuildUi 里设 SelectedIndex 时 _ready 还是 false，Cat_Changed 会直接返回，
        // 单位下拉因此没被填充 —— 这里显式补一次，再把 _ready 打开。
        FillUnits();
        _ready = true;
        Recalc();
    }

    private UnitConversion.Category Cat
        => UnitConversion.CategoryOf(UnitConversion.Categories[CatBox.SelectedIndex >= 0 ? CatBox.SelectedIndex : 0].Id);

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

    private void Recalc()
    {
        RowsHost.Children.Clear();
        var (from, to) = (FromBox.SelectedIndex, ToBox.SelectedIndex);
        if (from < 0 || to < 0 || from >= Cat.Units.Count || to >= Cat.Units.Count) return;

        var value = UnitConversion.ParseInput(ValueBox.Text);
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

        ResultText.Text = $"{UnitConversion.Format(result)} {toUnit.Id}";
        FormulaText.Text = $"{ValueBox.Text?.Trim()} {fromUnit.Id} = {UnitConversion.Format(result)} {toUnit.Id}";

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
                Text = UnitConversion.Format(v),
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
            var copyVal = UnitConversion.Format(v);
            btn.Click += async (_, _) => await CopyAsync($"{copyVal} {unitId}");
            RowsHost.Children.Add(btn);
        }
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
