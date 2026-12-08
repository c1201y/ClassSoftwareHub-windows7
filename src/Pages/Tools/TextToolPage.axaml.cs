using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Interactivity;
using ClassSoftwareHub.Desktop.Platform;

namespace ClassSoftwareHub.Desktop.Pages.Tools;

/// <summary>
/// 文本处理（对齐网页版 tools/TextTool.vue，2026-12-05 移植）。
/// 纯本地：字数统计 + 行操作（去重 / 去空行 / 裁剪 / 倒序 / 排序）+ 大小写 + 中英标点互转 + 折叠空格。
/// </summary>
public sealed partial class TextToolPage : PageBase
{
    public TextToolPage() => InitializeComponent();

    // ── 统计（与网页版 stats 一致）──────────────────────────────
    private void Input_TextChanged(object? sender, TextChangedEventArgs e)
    {
        var t = InputBox.Text ?? "";
        // 字符数按"字素/码点"数，与网页版 [...t].length 对齐（代理对算一个）
        int chars = t.EnumerateRunes().Count();
        int noSpace = Regex.Replace(t, @"\s", "").EnumerateRunes().Count();
        int cjk = Regex.Matches(t, "[一-龥]").Count;
        int words = Regex.Matches(t, "[A-Za-z0-9_'’-]+").Count;
        int lines = t.Length == 0 ? 0 : t.Split('\n').Length;
        Stats.Text = $"字符 {chars}｜非空白 {noSpace}｜汉字 {cjk}｜词 {words}｜行 {lines}";
    }

    // 每个操作：读输入 → 变换 → 写输出（与网页版 apply(fn) 一致）
    private void Apply(Func<string, string> fn) => OutputBox.Text = fn(InputBox.Text ?? "");

    private static string[] Lines(string t) => t.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    private void Dedupe_Click(object sender, RoutedEventArgs e)
        => Apply(t => string.Join("\n", Lines(t).Distinct()));
    private void RemoveEmpty_Click(object sender, RoutedEventArgs e)
        => Apply(t => string.Join("\n", Lines(t).Where(l => l.Trim().Length > 0)));
    private void TrimLines_Click(object sender, RoutedEventArgs e)
        => Apply(t => string.Join("\n", Lines(t).Select(l => l.Trim())));
    private void Reverse_Click(object sender, RoutedEventArgs e)
        => Apply(t => string.Join("\n", Lines(t).Reverse()));
    private void Sort_Click(object sender, RoutedEventArgs e)
        => Apply(t => string.Join("\n", Lines(t).OrderBy(l => l, StringComparer.Ordinal)));

    private void Upper_Click(object sender, RoutedEventArgs e) => Apply(t => t.ToUpperInvariant());
    private void Lower_Click(object sender, RoutedEventArgs e) => Apply(t => t.ToLowerInvariant());

    private void Collapse_Click(object sender, RoutedEventArgs e) => Apply(t => Regex.Replace(t, "[ \t]+", " "));
    private void TrimAll_Click(object sender, RoutedEventArgs e) => Apply(t => t.Trim());

    // ── 中英标点互转（映射表与网页版 CN_EN / EN_CN 一致）────────
    private static readonly Dictionary<char, char> CnToEn = new()
    {
        ['，'] = ',', ['。'] = '.', ['；'] = ';', ['：'] = ':', ['！'] = '!', ['？'] = '?',
        ['（'] = '(', ['）'] = ')', ['【'] = '[', ['】'] = ']', ['《'] = '<', ['》'] = '>',
        ['“'] = '"', ['”'] = '"', ['‘'] = '\'', ['’'] = '\'', ['、'] = ',', ['～'] = '~',
        ['·'] = '.', ['—'] = '-', ['…'] = '.',
    };
    private static readonly Dictionary<char, char> EnToCn = new()
    {
        [','] = '，', ['.'] = '。', [';'] = '；', [':'] = '：', ['!'] = '！', ['?'] = '？',
        ['('] = '（', [')'] = '）', ['['] = '【', [']'] = '】', ['<'] = '《', ['>'] = '》',
    };

    private void CnToEn_Click(object sender, RoutedEventArgs e)
        => Apply(t => new string(t.Select(c => CnToEn.TryGetValue(c, out var r) ? r : c).ToArray()));
    private void EnToCn_Click(object sender, RoutedEventArgs e)
        => Apply(t => new string(t.Select(c => EnToCn.TryGetValue(c, out var r) ? r : c).ToArray()));

    // ── 输出操作 ──────────────────────────────────────────────
    private async void CopyOut_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(OutputBox.Text)) return;
        var top = TopLevel.GetTopLevel(this);
        if (top?.Clipboard is { } clip) { await clip.SetTextAsync(OutputBox.Text); Toast.Text = "已复制结果。"; }
    }

    private void UseOutput_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(OutputBox.Text)) return;
        InputBox.Text = OutputBox.Text;
        OutputBox.Text = "";
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        InputBox.Text = "";
        OutputBox.Text = "";
        Stats.Text = "";
    }
}
