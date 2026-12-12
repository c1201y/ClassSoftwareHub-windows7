using System;
using System.Text.Json;
using System.Text.RegularExpressions;
using Markdig;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// Markdown 预览渲染（自上游 dv1.2.3-insider1.4 移植，2026-12-06）：
/// Markdig 把正文解析成 HTML，塞进一个固定的网页外壳。
///
/// <para>
/// 与 <see cref="Core.MarkdownExport"/> 的分工：那边是导出（A4、白底、可打印）；
/// 这里是屏幕上的实时预览（跟随深浅色、透明底、去掉 A4 边距）。解析统一交给 Markdig，
/// ⛔ 不要在这里再手写行扫描。
/// </para>
///
/// <para>
/// ⛔ 外壳只导航一次，之后只换 <c>#content</c> 的 innerHTML。
/// 每次 <c>NavigateToString</c> 都会白屏闪一下、滚动位置也丢。
/// </para>
/// </summary>
public static class MarkdownPreview
{
    /// <summary>相对图片/链接映射到的虚拟主机；窗口初始化时把文档所在目录映射到它。</summary>
    public const string HostName = "csh.markdown";

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        // ⛔⛔ 必须关掉内联 HTML 透传。预览是塞进 WebView2 的 innerHTML 里执行的，
        //     而 Markdig 默认**原样保留** HTML 片段。教师在教室里打开的是下载来的课件/
        //     笔记 .md（不是自己写的东西），里面一句
        //       <img src=x onerror="fetch('https://csh.markdown/...')">
        //     就能在预览里跑 JS；配合下面把文档目录映射成可读虚拟主机，
        //     页面能把整个「文档」目录读走。innerHTML 挡得住 <script>，但挡不住 onerror
        //     这类事件属性，所以源头必须禁掉 HTML，不能靠下游过滤。
        .DisableHtml()
        .Build();

    /// <summary>正文 → HTML 片段。相对 src/href 改写成虚拟主机地址，否则网页侧取不到本地图。</summary>
    public static string BuildBody(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return "";

        var html = Markdown.ToHtml(markdown, Pipeline);

        // 只动相对路径：http(s) / data: / # 锚点 / mailto 原样保留。
        return Regex.Replace(
            html,
            "(src|href)=\"(?!https?:|data:|#|mailto:|javascript:)([^\"]+)\"",
            m => $"{m.Groups[1].Value}=\"https://{HostName}/{m.Groups[2].Value}\"",
            RegexOptions.IgnoreCase);
    }

    /// <summary>预览外壳。只导航一次，主题用 <c>data-theme</c> 切。⚠️ net6/C#10 无原始字符串，逐段拼接。</summary>
    public static string ShellHtml(bool dark)
    {
        var theme = dark ? "dark" : "light";
        return string.Concat(
"<!doctype html>",
$"\n<html lang=\"zh-CN\" data-theme=\"{theme}\">",
"\n<head>",
"\n<meta charset=\"utf-8\">",
"\n<style>",
"\n  :root {",
"\n    --fg: #1a1a1a; --muted: #5a5a5a; --line: #e2e2e2; --code-bg: #f4f4f4;",
"\n    --th: #f6f6f6; --accent: #0b62c4; --sel: rgba(0,120,212,.22);",
"\n  }",
"\n  :root[data-theme=dark] {",
"\n    --fg: #e8e8e8; --muted: #a6a6a6; --line: #3a3a3a; --code-bg: #2b2b2b;",
"\n    --th: #2e2e2e; --accent: #6cb4ff; --sel: rgba(108,180,255,.28);",
"\n  }",
"\n  * { box-sizing: border-box; }",
"\n  html, body { margin: 0; padding: 0; background: transparent; }",
"\n  body {",
"\n    padding: 20px 32px 44px;",
"\n    color: var(--fg);",
"\n    font-family: \"Microsoft YaHei UI\", \"Microsoft YaHei\", sans-serif;",
"\n    font-size: 15px; line-height: 1.78;",
"\n    -webkit-font-smoothing: antialiased;",
"\n    overflow-wrap: break-word;",
"\n  }",
"\n  h1,h2,h3,h4,h5,h6 { font-weight: 600; line-height: 1.36; margin: 1.4em 0 .55em; }",
"\n  h1 { font-size: 27px; margin-top: 0; }",
"\n  h2 { font-size: 21px; }",
"\n  h3 { font-size: 18px; }",
"\n  h4 { font-size: 16px; }",
"\n  p { margin: .68em 0; }",
"\n  a { color: var(--accent); text-decoration: none; }",
"\n  a:hover { text-decoration: underline; }",
"\n  code {",
"\n    font-family: Consolas, \"Courier New\", monospace;",
"\n    font-size: .88em; background: var(--code-bg); padding: 1px 5px; border-radius: 3px;",
"\n  }",
"\n  pre {",
"\n    background: var(--code-bg); border: 1px solid var(--line); border-radius: 8px;",
"\n    padding: 12px 14px; overflow-x: auto; line-height: 1.6;",
"\n  }",
"\n  pre code { background: none; padding: 0; font-size: 13px; }",
"\n  blockquote {",
"\n    margin: .9em 0; padding: 2px 0 2px 14px;",
"\n    border-left: 3px solid var(--accent); color: var(--muted);",
"\n  }",
"\n  blockquote p { margin: .3em 0; }",
"\n  ul, ol { padding-left: 1.6em; margin: .6em 0; }",
"\n  li { margin: .25em 0; }",
"\n  li.task-list-item { list-style: none; margin-left: -1.35em; }",
"\n  li.task-list-item input { margin-right: .45em; vertical-align: middle; }",
"\n  table { border-collapse: collapse; margin: 1em 0; display: block; max-width: 100%; overflow-x: auto; }",
"\n  th, td { border: 1px solid var(--line); padding: 6px 12px; text-align: left; vertical-align: top; }",
"\n  th { background: var(--th); font-weight: 600; }",
"\n  img { max-width: 100%; height: auto; border-radius: 6px; }",
"\n  hr { border: none; border-top: 1px solid var(--line); margin: 1.6em 0; }",
"\n  del { color: var(--muted); }",
"\n  .footnotes { margin-top: 2em; font-size: .92em; color: var(--muted); }",
"\n  ::selection { background: var(--sel); }",
"\n</style>",
"\n</head>",
"\n<body><div id=\"content\"></div></body>",
"\n</html>");
    }

    /// <summary>换正文的那句脚本：保留滚动位置，顺带切主题。</summary>
    public static string UpdateScript(string bodyHtml, bool dark)
    {
        // JSON 序列化同时解决引号、换行、反斜杠的转义，比手拼安全。
        var json = JsonSerializer.Serialize(bodyHtml);
        var theme = dark ? "dark" : "light";

        return "(function(){var c=document.getElementById('content');if(!c)return;" +
               "var y=window.scrollY;" +
               $"c.innerHTML={json};" +
               $"document.documentElement.dataset.theme='{theme}';" +
               "window.scrollTo(0,y);})();";
    }
}
