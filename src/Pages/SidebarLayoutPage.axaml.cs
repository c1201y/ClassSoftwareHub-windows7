using Avalonia.Controls;
using Avalonia.Interactivity;
using ClassSoftwareHub.Desktop.Platform;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// 「侧边布局」的分类入口（2026-12-05，对齐 Win10 版 ClassSoftwareHub-Desktop 的做法）。
/// 四类各是一页，这里只负责跳转；返回由外壳左上角的导航按钮处理。
/// ⛔ 别在这页里塞设置项 —— 拆页的目的就是把一长条卡片摊开，塞回来等于白拆。
/// </summary>
public sealed partial class SidebarLayoutPage : PageBase
{
    public SidebarLayoutPage()
    {
        InitializeComponent();
        Core.AppLog.Info("ui", "侧边布局｜分类入口 已加载");

        // 整卡可点（SettingsCard 自带 Click，仅在 IsClickEnabled 为真时触发）
        CardLibrary.Click += (_, _) => Go("sidebar-library");
        CardApps.Click += (_, _) => Go("sidebar-apps");
        CardLook.Click += (_, _) => Go("sidebar-look");
        CardTools.Click += (_, _) => Go("sidebar-tools");
    }

    private static void Go(string tag) => App.MainWindow?.Shell.NavigateTo(tag);
}
