using System;
using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Services.Updating;

/// <summary>
/// 「升级后首次打开主界面自动弹更新日志」的判定与落账（自上游 App.xaml.cs 的 2026-12-13 逻辑抽出，
/// 2026-12-18 为 Win7 移植提供 helper，免得 App / MainWindow 各写一份判断）。
///
/// <para>
/// 规则（与上游逐条一致）：
/// · 全新安装（本来就没有 settings.json）→ 不弹，只把当前版本记成「已看过」；
/// · OOBE 未走完 → 不弹，同上；
/// · 老用户升级：<c>LastChangelogVersion</c> 与 <c>ShellConfig.ShellVersion</c> 不同 → 待弹，
///   等主界面真正显示（普通启动的 Activate 之后，或静默更新后从托盘唤回时）再由
///   <c>MainWindow.FlushPendingChangelogNow()</c> 弹出；
/// · 弹过（或决定不弹）之后写回当前版本号，下次启动就不再弹。
/// </para>
/// <para>
/// ⛔ 这里只做判断与写存档，不碰界面：窗口由 <c>Views.ChangelogWindow.Show()</c> 负责。
/// </para>
/// </summary>
public static class ChangelogGate
{
    /// <summary>这次启动要不要把「待弹更新日志」置位（= 老用户、向导未走完、且版本号对不上）。</summary>
    public static bool ShouldShow(bool hadSettingsFile, bool oobePending)
    {
        if (!hadSettingsFile || oobePending) return false;

        try
        {
            return !string.Equals(
                App.Settings.Current.LastChangelogVersion,
                ShellConfig.ShellVersion,
                StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>记下「当前版本号的更新日志已经看过」；写盘失败不抛（下次再弹一次而已）。</summary>
    public static void MarkSeenCurrent()
    {
        try
        {
            if (string.Equals(App.Settings.Current.LastChangelogVersion, ShellConfig.ShellVersion, StringComparison.Ordinal))
                return;

            App.Settings.Current.LastChangelogVersion = ShellConfig.ShellVersion;
            App.Settings.Save();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("changelog", "记录已看过的更新日志版本", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 首次安装 / OOBE 场景：不弹，但把当前版本号写回去（免得新装用户第一趟就被当成"升级"）。
    /// </summary>
    public static void MarkSeenForFreshInstall()
    {
        MarkSeenCurrent();
    }
}
