using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.Views;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// 「侧边栏工具设置」：截图与关机方式（2026-12-05 按 Win10 版拆页）。
/// 这两项都是"侧边栏里的动作怎么执行"，跟外观无关，所以单独一页。
/// </summary>
public sealed partial class SidebarToolsPage : PageBase
{
    /// <summary>「加载中」闸门：赋值会触发 Toggled / SelectionChanged，这里挡住那声"回声"。</summary>
    private bool _toolSync = true;

    /// <summary>「侧边布局 → 关机方式」切换：手动关机（滑动关机）／直接关机。</summary>
    private void ShutdownMode_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_toolSync) return;
        if (ShutdownModeCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string mode) return;

        App.Settings.Current.ShutdownMode = mode;
        App.Settings.Save();
    }
    private void ShotAutoSave_Toggled(object? sender, RoutedEventArgs e)
    {
        if (_toolSync) return;
        App.Settings.Current.ShotAutoSave = ShotAutoSaveSwitch.IsChecked == true;
        App.Settings.Save();
        RefreshShotDir();
    }
    /// <summary>把当前保存位置显示出来（没设 = 桌面）。</summary>
    private void RefreshShotDir()
    {
        var dir = Services.ShotSaver.DirSetting();
        var custom = !string.IsNullOrWhiteSpace(App.Settings.Current.ShotSaveDir);
        ShotDirText.Text = custom ? dir : $"{dir}（默认：桌面，没改过）";
        ShotDirText.Opacity = ShotAutoSaveSwitch.IsChecked == true ? 0.7 : 0.4;
    }
    private async void ShotDir_Change_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            // ⚠️ 原版 WinRT FolderPicker + InitializeWithWindow；Avalonia 走 StorageProvider。
            // ⚠️ Win7 走 FilePickerCompat 兜底（Avalonia 选择器在「库」里选位置会静默失败）。
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;

            var r = await FilePickerCompat.PickFolderAsync(top, "选择截图保存目录");
            if (r.Error is not null) { Core.AppLog.Warn("ui", $"选择截图目录｜结果=被拒绝｜原因={r.Error}"); return; }
            if (r.Files.Count == 0) return;

            App.Settings.Current.ShotSaveDir = r.Files[0];
            App.Settings.Save();
            RefreshShotDir();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("ui", "选择截图目录", ex);
        }
    }
    private void ShotDir_Open_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var dir = Services.ShotSaver.Dir();
            Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("ui", "打开截图目录", ex);
        }
    }
    private void ShotDir_Reset_Click(object? sender, RoutedEventArgs e)
    {
        App.Settings.Current.ShotSaveDir = "";                // 空 = 桌面
        App.Settings.Save();
        RefreshShotDir();
    }

    public SidebarToolsPage()
    {
        InitializeComponent();

        Loaded += (_, _) =>
        {
            Core.AppLog.Info("ui", "侧边布局子页｜工具设置 已加载");
            SyncTools();
        };
    }

    private void SyncTools()
    {
        var s = App.Settings.Current;
        _toolSync = true;
        try
        {
            if (ShutdownModeCombo is not null)
            {
                // Win7 没有 SlideToShutDown.exe：把「滑动关机」置灰，并如实选中「直接关机」
                if (!Data.AutoShutdownConfig.SlideToShutDownAvailable
                    && ShutdownModeCombo.Items.Count > 1
                    && ShutdownModeCombo.Items[0] is ComboBoxItem slideItem)
                {
                    slideItem.IsEnabled = false;
                    slideItem.Content = "手动关机（本系统不支持）";
                }

                var index = Data.AutoShutdownConfig.NormalizeMethod(s.ShutdownMode)
                            == Data.ShutdownMethods.Shutdown ? 1 : 0;
                if (ShutdownModeCombo.SelectedIndex != index) ShutdownModeCombo.SelectedIndex = index;
            }

            if (ShotAutoSaveSwitch is not null) ShotAutoSaveSwitch.IsChecked = s.ShotAutoSave;
            if (ShotDirText is not null) RefreshShotDir();
        }
        finally { _toolSync = false; }
    }

}
