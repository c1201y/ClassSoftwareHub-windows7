using Avalonia.Controls;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// 侧边布局各页共用的主题取色助手（2026-12-05 拆页时从 <c>SidebarLayoutPage</c> 提出来）。
///
/// <para>
/// 原来拆页后「模块库」与「应用扩展」各抄了一份 <c>Br(string)</c>（同一个 switch、同样 6 个键），
/// 两份迟早会漂移 —— 比如以后加一个 "ModWarn" 键，改了 A 忘了 B，两页颜色就不一样了。
/// 这里只保留一份实现。
/// </para>
///
/// <para>
/// ⛔ 键名是**本工程资源键的短名**，不是 Avalonia 资源键；要加新颜色请改这里的 switch，
///    别在页面里另写一份。返回的都是动态主题刷子（跟当前主题走，不跟系统走）。
/// </para>
/// </summary>
internal static class SidebarBrush
{
    /// <summary>按短名取主题刷子。认不出的短名退回主文字色（与拆分前行为一致）。</summary>
    public static Avalonia.Media.IBrush Get(Control owner, string shortName)
    {
        var key = shortName switch
        {
            "ModCardBg" => "CardBackgroundFillColorDefaultBrush",
            "ModCardStroke" => "CardStrokeColorDefaultBrush",
            "ModHoverBg" => "SubtleFillColorSecondaryBrush",
            "ModAccent" => "AccentFillColorDefaultBrush",
            "ModTextDim" => "TextFillColorSecondaryBrush",
            _ => "TextFillColorPrimaryBrush",
        };

        return Services.ThemeBrush.Get(owner, key);
    }
}
