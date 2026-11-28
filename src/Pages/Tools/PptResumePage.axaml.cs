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

            // 2026-11-28：页面本身保持透明（露出背景图/亚克力），
            // 卡片交给面板内部那两块（左课件库列表、右详情）——
            // 和「桌面留言」那种"照片 + 若干白色卡片"一致。
            _scope = new ThemeVariantScope { Child = _panel, RequestedThemeVariant = Avalonia.Application.Current?.RequestedThemeVariant ?? ActualThemeVariant };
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