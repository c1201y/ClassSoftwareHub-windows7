using System;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Interactivity;
using ClassSoftwareHub.Desktop.Platform;

namespace ClassSoftwareHub.Desktop.Pages.Tools;

/// <summary>
/// 正则测试（对齐网页版 tools/RegexTool.vue，2026-12-05 移植）。
/// 纯本地 .NET Regex：实时匹配、分组、替换预览。标志位映射到 RegexOptions。
/// ⚠️ .NET 与 JS 正则方言有差异（命名组、后顾、u/y 标志），这里取 .NET 原生语义；
///    常见用法（\d+、捕获组、$1 替换）两边一致，够课堂用。
/// </summary>
public sealed partial class RegexToolPage : PageBase
{
    private const int MatchLimit = 1000;   // 与网页版 MATCH_LIMIT 一致，防大文本卡死

    public RegexToolPage() => InitializeComponent();

    private RegexOptions CurrentOptions()
    {
        var o = RegexOptions.None;
        if (FlgI.IsChecked == true) o |= RegexOptions.IgnoreCase;
        if (FlgM.IsChecked == true) o |= RegexOptions.Multiline;
        if (FlgS.IsChecked == true) o |= RegexOptions.Singleline;
        return o;
    }

    private void Any_Changed(object? sender, RoutedEventArgs e) => Reanalyze();

    private void Reanalyze()
    {
        var pattern = PatternBox.Text ?? "";
        var text = TextBox_.Text ?? "";
        MatchList.Text = "";
        MatchCount.Text = "";
        ReplOut.Text = "";
        PatternStatus.Text = "";

        if (pattern.Length == 0) return;

        Regex rx;
        try { rx = new Regex(pattern, CurrentOptions()); }
        catch (Exception ex)
        {
            PatternStatus.Text = "表达式有误：" + ex.Message;
            PatternStatus.Foreground = Avalonia.Media.Brushes.Red;
            return;
        }
        PatternStatus.Text = "✓ 表达式有效";
        PatternStatus.Foreground = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.FromRgb(0x0F, 0x7B, 0x0F));

        // 匹配列表：全局用 Matches，否则只取第一个
        var sb = new StringBuilder();
        int n = 0;
        if (FlgG.IsChecked == true)
        {
            foreach (Match m in rx.Matches(text))
            {
                if (n >= MatchLimit) break;
                n++;
                sb.Append($"#{n}  @ {m.Index}  「{(m.Length == 0 ? "(零宽匹配)" : m.Value)}」");
                for (int g = 1; g < m.Groups.Count; g++)
                    sb.Append($"   ${g}={m.Groups[g].Value}");
                foreach (string name in rx.GetGroupNames())
                {
                    if (int.TryParse(name, out _)) continue; // 跳过编号组，只列命名组
                    var gv = m.Groups[name];
                    if (gv.Success) sb.Append($"   <{name}>={gv.Value}");
                }
                sb.Append('\n');
                if (m.Length == 0) { /* 零宽匹配手动前移，避免死循环（Matches 内部已处理，这里保险） */ }
            }
        }
        else
        {
            var m = rx.Match(text);
            if (m.Success)
            {
                n = 1;
                sb.Append($"#1  @ {m.Index}  「{(m.Length == 0 ? "(零宽匹配)" : m.Value)}」");
                for (int g = 1; g < m.Groups.Count; g++)
                    sb.Append($"   ${g}={m.Groups[g].Value}");
                sb.Append('\n');
            }
        }
        MatchCount.Text = $"共 {n} 处匹配";
        MatchList.Text = n == 0 ? "（无匹配）" : sb.ToString();

        // 替换预览
        try { ReplOut.Text = rx.Replace(text, ReplBox.Text ?? ""); }
        catch { ReplOut.Text = ""; }
    }

    private async void CopyRepl_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(ReplOut.Text)) return;
        var top = TopLevel.GetTopLevel(this);
        if (top?.Clipboard is { } clip) { await clip.SetTextAsync(ReplOut.Text); Toast.Text = "已复制替换结果。"; }
    }
}
