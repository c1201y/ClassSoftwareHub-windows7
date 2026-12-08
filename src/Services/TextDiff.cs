using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// 逐行文本对比（2026-12-06，从「文本对比」页抽出，便于自检回归）。
/// 算法与网页版 tools/TextDiffTool.vue 一致：标准 LCS 动态规划 + 回溯。
/// </summary>
public static class TextDiff
{
    public enum RowKind { Equal, Add, Del }

    public sealed class Row
    {
        public RowKind Kind { get; init; }
        public int? LeftNo { get; init; }
        public int? RightNo { get; init; }
        public string Text { get; init; } = "";
    }

    public sealed class Result
    {
        public List<Row> Rows { get; init; } = new();
        public int Add { get; init; }
        public int Del { get; init; }
        public int Same { get; init; }
        public bool TooBig { get; init; }
    }

    /// <summary>LCS 表上限（与网页版一致）：超出不算，避免大文本卡死。</summary>
    public const long MaxCells = 4_000_000;
    public const int MaxLines = 10_000;

    /// <summary>按行切分；末尾换行不额外算一行（与网页版一致）。</summary>
    public static List<string> SplitLines(string? text)
    {
        if (string.IsNullOrEmpty(text)) return new List<string>();
        var lines = new List<string>(text!.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'));
        if (lines.Count > 0 && lines[^1].Length == 0 && text.EndsWith("\n", StringComparison.Ordinal))
            lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    private static string Normalize(string line, bool ignoreSpace, bool ignoreCase)
    {
        var v = line;
        if (ignoreSpace) v = Regex.Replace(v, @"\s+", " ").Trim();
        if (ignoreCase) v = v.ToLowerInvariant();
        return v;
    }

    public static Result Compare(string? left, string? right, bool ignoreCase = false, bool ignoreSpace = false)
    {
        var a = SplitLines(left);
        var b = SplitLines(right);
        var result = new Result();
        if (a.Count == 0 && b.Count == 0) return result;

        if (a.Count > MaxLines || b.Count > MaxLines || (long)a.Count * b.Count > MaxCells)
            return new Result { TooBig = true };

        var an = new List<string>(a.Count);
        foreach (var x in a) an.Add(Normalize(x, ignoreSpace, ignoreCase));
        var bn = new List<string>(b.Count);
        foreach (var x in b) bn.Add(Normalize(x, ignoreSpace, ignoreCase));

        int n = a.Count, m = b.Count, width = m + 1;
        var table = new uint[(n + 1) * width];
        for (int i = n - 1; i >= 0; i--)
            for (int j = m - 1; j >= 0; j--)
                table[i * width + j] = an[i] == bn[j]
                    ? table[(i + 1) * width + j + 1] + 1
                    : Math.Max(table[(i + 1) * width + j], table[i * width + j + 1]);

        int add = 0, del = 0, same = 0;
        int i2 = 0, j2 = 0;
        var rows = result.Rows;
        while (i2 < n && j2 < m)
        {
            if (an[i2] == bn[j2])
            {
                rows.Add(new Row { Kind = RowKind.Equal, LeftNo = i2 + 1, RightNo = j2 + 1, Text = a[i2] });
                same++; i2++; j2++;
            }
            else if (table[(i2 + 1) * width + j2] >= table[i2 * width + j2 + 1])
            {
                rows.Add(new Row { Kind = RowKind.Del, LeftNo = i2 + 1, Text = a[i2] });
                del++; i2++;
            }
            else
            {
                rows.Add(new Row { Kind = RowKind.Add, RightNo = j2 + 1, Text = b[j2] });
                add++; j2++;
            }
        }
        while (i2 < n) { rows.Add(new Row { Kind = RowKind.Del, LeftNo = i2 + 1, Text = a[i2] }); del++; i2++; }
        while (j2 < m) { rows.Add(new Row { Kind = RowKind.Add, RightNo = j2 + 1, Text = b[j2] }); add++; j2++; }

        return new Result { Rows = rows, Add = add, Del = del, Same = same };
    }

    /// <summary>导出成统一 diff 风格的纯文本（+ / - / 空格前缀）。</summary>
    public static string ToPlainText(Result result)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var row in result.Rows)
        {
            sb.Append(row.Kind switch
            {
                RowKind.Add => "+ ",
                RowKind.Del => "- ",
                _ => "  ",
            }).Append(row.Text).Append('\n');
        }
        return sb.ToString().TrimEnd('\n');
    }
}
