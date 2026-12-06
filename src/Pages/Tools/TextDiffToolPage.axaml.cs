using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Interactivity;
using Avalonia.Media;
using ClassSoftwareHub.Desktop.Platform;

namespace ClassSoftwareHub.Desktop.Pages.Tools;

/// <summary>
/// 文本对比（对齐网页版 tools/TextDiffTool.vue，2026-12-05 移植）。
/// 逐行 LCS 动态规划，标出增/删/同；可忽略大小写与空白。纯本地。
/// 上限与网页版一致（400 万格 / 1 万行），超限不计算，避免大文本卡死界面。
/// </summary>
public sealed partial class TextDiffToolPage : PageBase
{
    private const long MaxCells = 4_000_000;
    private const int MaxLines = 10_000;

    private readonly List<string> _plainRows = new();   // 纯文本行（给复制用）

    public TextDiffToolPage() => InitializeComponent();

    private void Any_Changed(object? sender, RoutedEventArgs e) => Diff();

    private static List<string> SplitLines(string t)
    {
        if (t.Length == 0) return new List<string>();
        var lines = t.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();
        // 与网页版一致：末尾换行不额外算一行
        if (lines.Count > 0 && lines[^1].Length == 0 && t.EndsWith("\n")) lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    private string Normalize(string line)
    {
        var v = line;
        if (IgnoreSpace.IsChecked == true) v = Regex.Replace(v, @"\s+", " ").Trim();
        if (IgnoreCase.IsChecked == true) v = v.ToLowerInvariant();
        return v;
    }

    private void Diff()
    {
        _plainRows.Clear();
        DiffBody.Inlines.Clear();
        Stats.IsVisible = false;
        EmptyHint.IsVisible = true;
        CopyBtn.IsEnabled = false;

        var a = SplitLines(LeftBox.Text ?? "");
        var b = SplitLines(RightBox.Text ?? "");
        if (a.Count == 0 && b.Count == 0) return;

        if (a.Count > MaxLines || b.Count > MaxLines || (long)a.Count * b.Count > MaxCells)
        {
            EmptyHint.Text = "文本过大，已停止计算（上限 1 万行 / 400 万格）。";
            EmptyHint.IsVisible = true;
            return;
        }

        var an = new List<string>(a.Count); foreach (var x in a) an.Add(Normalize(x));
        var bn = new List<string>(b.Count); foreach (var x in b) bn.Add(Normalize(x));
        int n = a.Count, m = b.Count, width = m + 1;
        var table = new uint[(n + 1) * width];
        for (int i = n - 1; i >= 0; i--)
            for (int j = m - 1; j >= 0; j--)
                table[i * width + j] = an[i] == bn[j]
                    ? table[(i + 1) * width + j + 1] + 1
                    : Math.Max(table[(i + 1) * width + j], table[i * width + j + 1]);

        int add = 0, del = 0, same = 0;
        int i2 = 0, j2 = 0;
        while (i2 < n && j2 < m)
        {
            if (an[i2] == bn[j2])
            {
                AddRow("  ", a[i2], Brushes.Gray); same++; i2++; j2++;
            }
            else if (table[(i2 + 1) * width + j2] >= table[i2 * width + j2 + 1])
            {
                AddRow("- ", a[i2], new SolidColorBrush(Color.FromRgb(0xC4, 0x2B, 0x1C))); del++; i2++;
            }
            else
            {
                AddRow("+ ", b[j2], new SolidColorBrush(Color.FromRgb(0x0F, 0x7B, 0x0F))); add++; j2++;
            }
        }
        while (i2 < n) { AddRow("- ", a[i2], new SolidColorBrush(Color.FromRgb(0xC4, 0x2B, 0x1C))); del++; i2++; }
        while (j2 < m) { AddRow("+ ", b[j2], new SolidColorBrush(Color.FromRgb(0x0F, 0x7B, 0x0F))); add++; j2++; }

        EmptyHint.IsVisible = false;
        Stats.IsVisible = true;
        StatAdd.Text = $"新增 {add}";
        StatDel.Text = $"删除 {del}";
        StatSame.Text = $"相同 {same}";
        CopyBtn.IsEnabled = _plainRows.Count > 0;
    }

    private void AddRow(string mark, string text, IBrush color)
    {
        DiffBody.Inlines.Add(new Run(mark + text) { Foreground = color });
        DiffBody.Inlines.Add(new Run("\n"));
        _plainRows.Add(mark + text);
    }

    private async void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (_plainRows.Count == 0) return;
        var top = TopLevel.GetTopLevel(this);
        if (top?.Clipboard is { } clip)
        {
            await clip.SetTextAsync(string.Join("\n", _plainRows));
            Toast.Text = "已复制差异。";
        }
    }
}
