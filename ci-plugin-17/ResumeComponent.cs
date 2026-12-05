using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;

namespace ClassSoftwareHub.CiWidget;

/// <summary>
/// ClassIsland **1.7（WPF）** 版的「课件续页」组件。
///
/// 造型和 2.x 版一致：左边强调竖条 + 大页码，右边科目 + 「共 N 页 · 课次时间 · 放映中/等待放映」。
/// 数据只来自 ClassSoftwareHub 的本机接口（<see cref="CshClient"/>）。
/// </summary>
[ComponentInfo("8f3c1d52-6a4e-4b71-9c2d-5e0a7b41c983", "课件续页",
    "\uE8A5", "显示 ClassSoftwareHub 里的课件页码、剩余时间与放映状态。")]
public class ResumeComponent : ComponentBase
{
    private readonly Border _root = new();
    private readonly Border _accent = new() { Width = 3, CornerRadius = new CornerRadius(2) };
    private readonly TextBlock _pageNo = new();
    private readonly TextBlock _subject = new();
    private readonly TextBlock _meta = new();

    private readonly CshClient _csh = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(900) };

    private Color _accentColor = Color.FromRgb(0x00, 0x67, 0xC0);

    public ResumeComponent()
    {
        _pageNo.FontSize = 16;
        _pageNo.FontWeight = FontWeights.Bold;
        _pageNo.VerticalAlignment = VerticalAlignment.Center;
        _pageNo.MinWidth = 18;
        _pageNo.TextAlignment = TextAlignment.Center;

        _subject.FontSize = 12;
        _subject.FontWeight = FontWeights.SemiBold;
        _subject.TextTrimming = TextTrimming.CharacterEllipsis;

        _meta.FontSize = 10.5;
        _meta.Opacity = 0.62;
        _meta.TextTrimming = TextTrimming.CharacterEllipsis;

        var text = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
        };
        text.Children.Add(_subject);
        text.Children.Add(_meta);

        var left = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _pageNo.Margin = new Thickness(5, 0, 0, 0);
        left.Children.Add(_accent);
        left.Children.Add(_pageNo);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(left, 0);
        Grid.SetColumn(text, 1);
        grid.Children.Add(left);
        grid.Children.Add(text);

        _root.Padding = new Thickness(2, 0, 2, 0);
        _root.CornerRadius = new CornerRadius(0);
        _root.Background = Brushes.Transparent;
        _root.BorderThickness = new Thickness(0);
        _root.Child = grid;
        Content = _root;

        _pageNo.Text = "–";
        _subject.Text = "课件续页";
        _meta.Text = "CSH 未运行";

        ApplyTheme();
        Loaded += (_, _) => { ApplyTheme(); _timer.Start(); Refresh(); };
        Unloaded += (_, _) => _timer.Stop();
        _timer.Tick += (_, _) => Refresh();
    }

    private void ApplyTheme()
    {
        var dark = IsDark();
        var fg = dark ? Colors.White : Color.FromRgb(0x1A, 0x1A, 0x1A);
        _subject.Foreground = new SolidColorBrush(fg);
        _meta.Foreground = new SolidColorBrush(fg);
        _pageNo.Foreground = new SolidColorBrush(_accentColor);
        _accent.Background = new SolidColorBrush(_accentColor);
    }

    /// <summary>1.7 里没有统一的主题枚举可读，直接看父级背景亮度猜深浅。</summary>
    private bool IsDark()
    {
        try
        {
            if (Application.Current?.MainWindow?.Background is SolidColorBrush b)
                return (b.Color.R + b.Color.G + b.Color.B) / 3 < 128;
        }
        catch { }
        return false;
    }

    private void Refresh()
    {
        try
        {
            var s = _csh.GetStatus();

            if (!s.Ok)
            {
                _pageNo.Text = "–";
                _subject.Text = "课件续页";
                _meta.Text = "CSH 未运行";
                return;
            }

            if (!string.IsNullOrWhiteSpace(s.Accent) && TryParseColor(s.Accent, out var c))
            {
                _accentColor = c;
                ApplyTheme();
            }

            _pageNo.Text = s.Total > 0 ? s.Slide.ToString() : "–";
            _subject.Text = s.Title;

            var parts = new System.Collections.Generic.List<string>();
            if (s.Total > 0) parts.Add($"共 {s.Total} 页");
            if (!string.IsNullOrEmpty(s.Time)) parts.Add(s.Time);
            parts.Add(s.Playing ? "放映中" : "等待放映");
            _meta.Text = string.Join(" · ", parts);
        }
        catch { }
    }

    private static bool TryParseColor(string hex, out Color color)
    {
        color = Colors.Transparent;
        try
        {
            var v = hex.TrimStart('#');
            if (v.Length == 6)
            {
                color = Color.FromRgb(
                    Convert.ToByte(v.Substring(0, 2), 16),
                    Convert.ToByte(v.Substring(2, 2), 16),
                    Convert.ToByte(v.Substring(4, 2), 16));
                return true;
            }
        }
        catch { }
        return false;
    }
}
