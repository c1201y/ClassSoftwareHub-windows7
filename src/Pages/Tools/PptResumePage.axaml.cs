using Avalonia.Controls;
using Avalonia.Styling;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.SlideSync.Ui;

namespace ClassSoftwareHub.Desktop.Pages.Tools;

/// <summary>课件续页的导航落点：控制面板直接嵌在这一页里。</summary>
public sealed partial class PptResumePage : PageBase
{
    private ControlPanel? _panel;
    private ThemeVariantScope? _scope;

    public PptResumePage()
    {
        InitializeComponent();
    }

    public override void OnNavigatedTo(object? parameter)
    {
        if (_panel is not null) return;

        _panel = PptResumeService.Current.CreatePanel();
        if (_panel is not null)
        {
            // 底色交给主界面：和「桌面留言」等页面一样露出背景图/亚克力，只保留卡片本身。
            _panel.SetEmbedded(true);

            // 2026-11-28：以前是"整块半透明白底"，跟别处"照片 + 白色卡片"不是一个观感。
            // 现在面板本身透明，外面套一张圆角卡片，四周留 8px 让照片从缝里露出来。
            var card = new Border
            {
                Child = _panel,
                Margin = new Avalonia.Thickness(8, 4, 8, 8),
                CornerRadius = new Avalonia.CornerRadius(8),
                ClipToBounds = true,
                // 用接近实心的白（深色档接近实心深灰）：面板内部那几块容器本身是半透明的，
                // 底下要是还透出照片，整页就发灰、字发飘。别的页面卡片也是这个观感。
                Background = ActualThemeVariant == ThemeVariant.Dark
                    ? new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.FromArgb(0xF2, 0x1E, 0x1E, 0x1E))
                    : new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.FromArgb(0xF7, 0xFF, 0xFF, 0xFF)),
            };

            // ⚠️ ThemeVariantScope 不带变体时，里面的 DynamicResource 解析不到主题字典。
            _scope = new ThemeVariantScope { Child = card, RequestedThemeVariant = ActualThemeVariant };
            Content = _scope;
            Core.AppLog.Step("ppt-resume", "控制面板已嵌入课件续页页面");
        }
    }

    public override void OnNavigatedFrom()
    {
        if (_panel is null) return;
        PptResumeService.Current.ReleasePanel(_panel);
        _panel = null;
        _scope = null;
        Content = null;
    }
}