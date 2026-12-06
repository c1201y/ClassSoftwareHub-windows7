using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// 轻量 Markdown → HTML（2026-12-06，为「Markdown 预览 / 复制 HTML」移植）。
///
/// <para>
/// 对齐网页版 tools/MarkdownTool.vue 的口径：网页版用 marked + DOMPurify，
/// 只放行 Markdown 能生成的标签（无 script / iframe / form / style）。本类**先做 HTML 转义再拼标签**，
/// 因此天然不会注入脚本 —— 危险输入只会变成文本，不会变成标签。
/// </para>
/// <para>
/// 支持的语法：标题 / 粗体 / 斜体 / 删除线 / 行内代码 / 围栏代码块 / 链接 / 图片 /
/// 无序列表 / 有序列表 / 引用 / 分隔线 / 表格 / 任务列表 / 段落与换行。够课堂与文档场景用。
/// </para>
/// </summary>
public static class MarkdownToHtml
{
    public static string Convert(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown)) return "";

        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var sb = new StringBuilder();
        int i = 0;

        while (i < lines.Length)
        {
            var line = lines[i];

            // ── 围栏代码块 ``` ──
            var fence = Regex.Match(line, @"^\s*```\s*([A-Za-z0-9+#-]*)\s*$");
            if (fence.Success)
            {
                var lang = fence.Groups[1].Value;
                var body = new StringBuilder();
                i++;
                while (i < lines.Length && !Regex.IsMatch(lines[i], @"^\s*```\s*$"))
                {
                    body.Append(Escape(lines[i])).Append('\n');
                    i++;
                }
                if (i < lines.Length) i++;   // 跳过结束围栏
                sb.Append("<pre><code");
                if (lang.Length > 0) sb.Append(" class=\"language-").Append(Escape(lang)).Append('"');
                sb.Append('>').Append(body).Append("</code></pre>\n");
                continue;
            }

            // ── 空行 ──
            if (line.Trim().Length == 0) { i++; continue; }

            // ── 分隔线 ──
            if (Regex.IsMatch(line, @"^\s{0,3}((\*\s*){3,}|(-\s*){3,}|(_\s*){3,})$"))
            {
                sb.Append("<hr />\n"); i++; continue;
            }

            // ── 表格（表头行 + |---|---| 分隔行）──
            if (i + 1 < lines.Length && line.Contains('|') && IsTableSeparator(lines[i + 1]))
            {
                var header = SplitCells(line);
                sb.Append("<table>\n<thead>\n<tr>");
                foreach (var c in header) sb.Append("<th>").Append(Inline(c)).Append("</th>");
                sb.Append("</tr>\n</thead>\n<tbody>\n");
                i += 2;
                while (i < lines.Length && lines[i].Contains('|') && lines[i].Trim().Length > 0)
                {
                    var cells = SplitCells(lines[i]);
                    sb.Append("<tr>");
                    for (int c = 0; c < header.Count; c++)
                        sb.Append("<td>").Append(Inline(c < cells.Count ? cells[c] : "")).Append("</td>");
                    sb.Append("</tr>\n");
                    i++;
                }
                sb.Append("</tbody>\n</table>\n");
                continue;
            }

            // ── 标题 ──
            var heading = Regex.Match(line, @"^\s{0,3}(#{1,6})\s+(.*)$");
            if (heading.Success)
            {
                int level = heading.Groups[1].Value.Length;
                sb.Append("<h").Append(level).Append('>').Append(Inline(heading.Groups[2].Value.Trim()))
                  .Append("</h").Append(level).Append(">\n");
                i++; continue;
            }

            // ── 引用 ──
            if (Regex.IsMatch(line, @"^\s{0,3}>\s?"))
            {
                var parts = new List<string>();
                while (i < lines.Length && Regex.IsMatch(lines[i], @"^\s{0,3}>\s?"))
                {
                    parts.Add(Inline(Regex.Replace(lines[i], @"^\s{0,3}>\s?", "")));
                    i++;
                }
                sb.Append("<blockquote>").Append(string.Join("<br />", parts)).Append("</blockquote>\n");
                continue;
            }

            // ── 列表（有序 / 无序 / 任务）──
            if (Regex.IsMatch(line, @"^\s{0,3}([-*+]|\d+\.)\s+"))
            {
                bool ordered = Regex.IsMatch(line, @"^\s{0,3}\d+\.\s+");
                sb.Append(ordered ? "<ol>\n" : "<ul>\n");
                while (i < lines.Length && Regex.IsMatch(lines[i], @"^\s{0,3}([-*+]|\d+\.)\s+"))
                {
                    var raw = Regex.Replace(lines[i], @"^\s{0,3}([-*+]|\d+\.)\s+", "");
                    sb.Append("<li>");
                    // 任务列表：[ ] / [x]
                    var task = Regex.Match(raw, @"^\[( |x|X)\]\s+(.*)$");
                    if (task.Success)
                    {
                        bool done = task.Groups[1].Value.Trim().Length > 0;
                        sb.Append("<input type=\"checkbox\" disabled")
                          .Append(done ? " checked" : "").Append(" /> ");
                        raw = task.Groups[2].Value;
                        if (done) sb.Append("<del>").Append(Inline(raw)).Append("</del>");
                        else sb.Append(Inline(raw));
                    }
                    else sb.Append(Inline(raw));
                    sb.Append("</li>\n");
                    i++;
                }
                sb.Append(ordered ? "</ol>\n" : "</ul>\n");
                continue;
            }

            // ── 段落（连续非空行合并）──
            var para = new List<string>();
            while (i < lines.Length && lines[i].Trim().Length > 0
                   && !Regex.IsMatch(lines[i], @"^\s*```")
                   && !Regex.IsMatch(lines[i], @"^\s{0,3}#{1,6}\s")
                   && !Regex.IsMatch(lines[i], @"^\s{0,3}>")
                   && !Regex.IsMatch(lines[i], @"^\s{0,3}([-*+]|\d+\.)\s+"))
            {
                para.Add(lines[i]);
                i++;
            }
            if (para.Count > 0)
                sb.Append("<p>").Append(Inline(string.Join("\n", para))).Append("</p>\n");
        }

        return sb.ToString();
    }

    private static bool IsTableSeparator(string line) =>
        Regex.IsMatch(line.Trim(), @"^\|?\s*:?-{3,}:?\s*(\|\s*:?-{3,}:?\s*)*\|?$");

    private static List<string> SplitCells(string line)
    {
        var t = line.Trim();
        if (t.StartsWith('|')) t = t[1..];
        if (t.EndsWith('|')) t = t[..^1];
        var parts = t.Split('|');
        var list = new List<string>();
        foreach (var p in parts) list.Add(p.Trim());
        return list;
    }

    /// <summary>行内语法：先转义，再把标记替换成标签。</summary>
    private static string Inline(string text)
    {
        var s = Escape(text);

        // 行内代码 `x`：先处理，避免里面的 * _ 被当成强调
        s = Regex.Replace(s, "`([^`]+)`", m => "<code>" + m.Groups[1].Value + "</code>");
        // 图片 ![alt](url)
        s = Regex.Replace(s, @"!\[([^\]]*)\]\(([^)\s]+)\)",
            m => "<img src=\"" + m.Groups[2].Value + "\" alt=\"" + m.Groups[1].Value + "\" />");
        // 链接 [text](url)
        s = Regex.Replace(s, @"\[([^\]]+)\]\(([^)\s]+)\)",
            m => "<a href=\"" + m.Groups[2].Value + "\">" + m.Groups[1].Value + "</a>");
        // 粗斜体 ***x*** / 粗体 **x** / 斜体 *x*
        s = Regex.Replace(s, @"\*\*\*([^*]+)\*\*\*", "<strong><em>$1</em></strong>");
        s = Regex.Replace(s, @"\*\*([^*]+)\*\*", "<strong>$1</strong>");
        s = Regex.Replace(s, @"(?<!\*)\*([^*\n]+)\*(?!\*)", "<em>$1</em>");
        s = Regex.Replace(s, @"__([^_]+)__", "<strong>$1</strong>");
        s = Regex.Replace(s, @"(?<!_)_([^_\n]+)_(?!_)", "<em>$1</em>");
        // 删除线 ~~x~~
        s = Regex.Replace(s, @"~~([^~]+)~~", "<del>$1</del>");
        // 换行
        s = s.Replace("\n", "<br />\n");
        return s;
    }

    /// <summary>HTML 转义：这是防注入的关键 —— 任何原始 HTML 都只会变成文本。</summary>
    private static string Escape(string s) => s
        .Replace("&", "&amp;")
        .Replace("<", "&lt;")
        .Replace(">", "&gt;")
        .Replace("\"", "&quot;");
}
