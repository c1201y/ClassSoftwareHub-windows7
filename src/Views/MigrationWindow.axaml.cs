using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// 设置迁移窗口（自上游 dv1.2.3-insider1.1 移植）。
///
/// <para>
/// 换机器 / 重装系统时把设置带走。导入前**先列出即将发生的改动**并在导入前自动备份现有设置
/// —— 这条是上游特意加的，免得上一个不合适的迁移包把现有机器的配置冲掉。
/// </para>
///
/// <para>
/// 逻辑全在 <see cref="ConfigMigration"/>：本窗只负责选文件、展示 diff、确认后才应用。
/// ⛔ 不要在窗里直接改 <c>App.Settings.Current</c>，一律走 <c>ConfigMigration.MergeIntoCurrent</c>。
/// </para>
/// </summary>
public sealed partial class MigrationWindow : Window
{
    private static MigrationWindow? _instance;

    /// <summary>待应用的导入结果；null = 还没有导入过。</summary>
    private AppSettings? _pending;

    public MigrationWindow()
    {
        InitializeComponent();
    }

    public static new void Show()
    {
        try
        {
            _instance ??= new MigrationWindow();
            _instance.ShowWindowCore();
            _instance.Activate();
        }
        catch (Exception ex)
        {
            AppLog.Exception("migration", ex, "打开设置迁移窗口");
        }
    }

    private void ShowWindowCore() => base.Show();

    // ── 导出 ─────────────────────────────────────────────────────────────

    private async void Export_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;

            var json = ConfigMigration.Export(App.Settings.Current);

            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出设置",
                SuggestedFileName = "csh-settings-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"),
                DefaultExtension = "json",
                FileTypeChoices = new List<FilePickerFileType>
                {
                    new FilePickerFileType("设置迁移包") { Patterns = new[] { "*.json" } },
                },
            });

            if (file is null) return;

            await using (var stream = await file.OpenWriteAsync())
            await using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                await writer.WriteAsync(json);

            StatusText.Text = "已导出：" + file.Path.LocalPath;
        }
        catch (Exception ex)
        {
            StatusText.Text = "导出失败：" + ex.Message;
            AppLog.Exception("migration", ex, "导出设置");
        }
    }

    // ── 导入：先看 diff，不立刻应用 ───────────────────────────────────────

    private async void Import_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;

            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择设置迁移包",
                AllowMultiple = false,
                FileTypeFilter = new List<FilePickerFileType>
                {
                    new FilePickerFileType("设置迁移包") { Patterns = new[] { "*.json" } },
                },
            });

            if (files.Count == 0) return;

            var path = files[0].Path.LocalPath;
            var json = await File.ReadAllTextAsync(path);

            _pending = ConfigMigration.Import(json);

            ShowPreview(ConfigMigration.Preview(_pending), ConfigMigration.PathWarnings(_pending));
            ApplyButton.IsEnabled = true;
            StatusText.Text = "已读取迁移包，确认无误后点「应用导入的设置」。";
        }
        catch (FormatException ex)
        {
            _pending = null;
            ApplyButton.IsEnabled = false;
            StatusText.Text = "这个文件不是有效的迁移包：" + ex.Message;
        }
        catch (Exception ex)
        {
            _pending = null;
            ApplyButton.IsEnabled = false;
            StatusText.Text = "读取失败：" + ex.Message;
            AppLog.Exception("migration", ex, "导入设置");
        }
    }

    /// <summary>把改动列表铺出来；空列表 = 没有需要改的。</summary>
    private void ShowPreview(IReadOnlyList<string> diff, IReadOnlyList<string> warnings)
    {
        DiffPanel.Children.Clear();

        if (diff.Count == 0 && warnings.Count == 0)
        {
            DiffPanel.Children.Add(MakeLine("迁移包与当前设置一致，没有需要改动的地方。", 0.6));
            return;
        }

        foreach (var line in diff)
            DiffPanel.Children.Add(MakeLine("· " + line, 1.0));

        if (warnings.Count == 0) return;

        DiffPanel.Children.Add(new TextBlock
        {
            Text = "需要注意",
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(0, 10, 0, 2),
            Foreground = ThemeBrush.Get(null, "SystemFillColorCautionBrush"),
        });

        foreach (var warn in warnings)
            DiffPanel.Children.Add(MakeLine("· " + warn, 0.85));
    }

    private static TextBlock MakeLine(string text, double opacity) => new()
    {
        Text = text,
        FontSize = 12,
        Opacity = opacity,
        TextWrapping = TextWrapping.Wrap,
        Foreground = ThemeBrush.Get(null, "TextFillColorPrimaryBrush"),
    };

    // ── 应用 ─────────────────────────────────────────────────────────────

    private void Apply_Click(object? sender, RoutedEventArgs e)
    {
        if (_pending is null) return;

        try
        {
            // 先备份，再应用：这一步是上游特意加的，别挪到后面
            var backup = ConfigMigration.BackupCurrent();

            ConfigMigration.MergeIntoCurrent(_pending);
            App.Settings.Save();

            StatusText.Text = $"已应用。原设置已备份到：{backup}";
            _pending = null;
            ApplyButton.IsEnabled = false;

            // 主题 / 侧边栏这类改动要立刻生效
            App.MainWindow?.ReloadSettingsAfterMigration();

            AppLog.Step("migration", "设置迁移已应用（原设置已备份）");
        }
        catch (Exception ex)
        {
            StatusText.Text = "应用失败：" + ex.Message;
            AppLog.Exception("migration", ex, "应用设置迁移");
        }
    }
}
