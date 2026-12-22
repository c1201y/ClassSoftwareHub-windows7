using ClassSoftwareHub.Desktop.Views;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// 侧边栏「隐藏」时，把由它/托盘拉起、仍停留在桌面上的附属小窗一并收起。
/// 只影响显示状态，不退出程序；下次从托盘打开对应工具时仍可继续用。
/// </summary>
public static class FloatingWindowCoordinator
{
    public static void HideDetachedWindows()
    {
        Try(() => ToolPaletteWindow.HidePalette());
        Try(() => FileSearchWindow.HideWindow());
        Try(() => QuickLookupWindow.HideWindow());
        Try(() => HashCheckWindow.HideWindow());
        Try(() => ImageColorWindow.HideWindow());
        Try(() => SubjectToolsWindow.HideWindow());
        Try(() => PptMenuWindow.HideMenu());
        Try(() => TrayMenuWindow.DismissOpen());
        // 课件续页悬浮卡（贴着侧边栏的那一栏）也跟着收起 —— 侧边栏隐藏时它没有锚点了。
        Try(() => PptResumeService.Current.HideCardForSidebar());
    }

    private static void Try(Action action)
    {
        try { action(); }
        catch (Exception ex) { Core.AppLog.Catch("floating", "收起附属悬浮窗", ex, Core.LogLevel.Debug); }
    }
}