using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Pages.Tools;

/// <summary>
/// Markdown 编辑 + 实时预览（对齐网页版 tools/MarkdownTool.vue，2026-12-06 移植）。
/// 预览走 Win7 自带的 <see cref="MarkdownText"/> 原生控件渲染（不依赖 WebView2），
/// 「复制 HTML」走 <see cref="MarkdownToHtml"/>（先转义再拼标签，不会注入）。
/// </summary>
public sealed partial class MarkdownToolPage : PageBase
{
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(180) };

    private const string Sample = @"# 标题一

这是一段**粗体**、*斜体*、~~删除线~~和 `行内代码` 的示例。

## 列表

- 第一项
- 第二项
  - 嵌套项

1. 有序一
2. 有序二

## 任务

- [x] 已完成
- [ ] 未完成

## 代码

```csharp
Console.WriteLine(""Hello, Markdown"");
```

## 表格

| 名称 | 数量 |
|---|---|
| 粉笔 | 2 |
| 板擦 | 1 |

> 引用：这是一段引用文字。

[链接](https://classsoftwarehub.cn)

---
";

    public MarkdownToolPage()
    {
        InitializeComponent();
        _debounce.Tick += (_, _) => { _debounce.Stop(); Render(); };
        Editor.Text = Sample;
        Render();
    }

    private void Editor_TextChanged(object? sender, TextChangedEventArgs e)
    {
        // 输入频繁，防抖 180ms，避免每键重排预览
        _debounce.Stop();
        _debounce.Start();
    }

    private void Render()
    {
        try
        {
            var text = Editor.Text ?? "";
            var fg = this.FindResource("TextFillColorPrimaryBrush") as Avalonia.Media.Brush;
            MarkdownText.Apply(PreviewHost, text, fg, 14, 24);
            // 排障/自测用：预览到底生成了几个控件（UIA 读不到 StackPanel 里的文字，靠这条判断有没有渲染）
            AppLog.Debug("markdown", $"预览已渲染｜控件数={PreviewHost.Children.Count}｜字符数={text.Length}");
        }
        catch (Exception ex)
        {
            AppLog.Catch("markdown", "渲染预览", ex, LogLevel.Debug);
        }
    }

    private void Sample_Click(object sender, RoutedEventArgs e)
    {
        Editor.Text = Sample;
        Render();
    }

    private async void CopySource_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(Editor.Text)) return;
        var top = TopLevel.GetTopLevel(this);
        if (top?.Clipboard is { } clip)
        {
            await clip.SetTextAsync(Editor.Text!);
            Toast.Text = "已复制 Markdown 原文。";
        }
    }

    private async void CopyHtml_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var html = MarkdownToHtml.Convert(Editor.Text);
            if (html.Length == 0) return;
            var top = TopLevel.GetTopLevel(this);
            if (top?.Clipboard is { } clip)
            {
                await clip.SetTextAsync(html);
                Toast.Text = $"已复制 HTML（{html.Length} 字符）。";
            }
        }
        catch (Exception ex)
        {
            AppLog.Catch("markdown", "生成 HTML", ex, LogLevel.Debug);
            Toast.Text = "生成 HTML 失败。";
        }
    }
}
