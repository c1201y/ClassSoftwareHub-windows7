using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Interactivity;
using Avalonia.Media;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Pages.Tools;

/// <summary>
/// 文本对比（对齐网页版 tools/TextDiffTool.vue，2026-12-05 移植）。
/// LCS 算法在 <see cref="TextDiff"/>（可被自检回归），本页只负责着色与呈现。
/// </summary>
public sealed partial class TextDiffToolPage : PageBase
{
    private static readonly IBrush AddBrush = new SolidColorBrush(Color.FromRgb(0x0F, 0x7B, 0x0F));
    private static readonly IBrush DelBrush = new SolidColorBrush(Color.FromRgb(0xC4, 0x2B, 0x1C));
    private static readonly IBrush SameBrush = Brushes.Gray;

    public TextDiffToolPage() => InitializeComponent();

    private void Any_Changed(object? sender, RoutedEventArgs e) => Diff();

    private void Diff()
    {
        DiffBody.Inlines.Clear();
        Stats.IsVisible = false;
        CopyBtn.IsEnabled = false;
        EmptyHint.Text = "两侧都输入文本后显示差异。";
        EmptyHint.IsVisible = true;

        var result = TextDiff.Compare(
            LeftBox.Text, RightBox.Text,
            ignoreCase: IgnoreCase.IsChecked == true,
            ignoreSpace: IgnoreSpace.IsChecked == true);

        if (result.TooBig)
        {
            EmptyHint.Text = "文本过大，已停止计算（上限 1 万行 / 400 万格）。";
            return;
        }
        if (result.Rows.Count == 0) return;

        foreach (var row in result.Rows)
        {
            var (mark, brush) = row.Kind switch
            {
                TextDiff.RowKind.Add => ("+ ", AddBrush),
                TextDiff.RowKind.Del => ("- ", DelBrush),
                _ => ("  ", SameBrush),
            };
            DiffBody.Inlines.Add(new Run(mark + row.Text) { Foreground = brush });
            DiffBody.Inlines.Add(new Run("\n"));
        }

        EmptyHint.IsVisible = false;
        Stats.IsVisible = true;
        StatAdd.Text = $"新增 {result.Add}";
        StatDel.Text = $"删除 {result.Del}";
        StatSame.Text = $"相同 {result.Same}";
        CopyBtn.IsEnabled = result.Rows.Count > 0;
    }

    private async void Copy_Click(object sender, RoutedEventArgs e)
    {
        var result = TextDiff.Compare(
            LeftBox.Text, RightBox.Text,
            ignoreCase: IgnoreCase.IsChecked == true,
            ignoreSpace: IgnoreSpace.IsChecked == true);
        if (result.Rows.Count == 0) return;

        var top = TopLevel.GetTopLevel(this);
        if (top?.Clipboard is { } clip)
        {
            await clip.SetTextAsync(TextDiff.ToPlainText(result));
            Toast.Text = "已复制差异。";
        }
    }
}
