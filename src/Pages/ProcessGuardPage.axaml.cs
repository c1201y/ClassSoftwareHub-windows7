using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.Views;
using FluentAvalonia.UI.Controls;
using FA = FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// 「程序专杀」页（tag = <c>procguard</c>；自上游 dv1.2.5-insider1.1 对齐重做，WinUI → Avalonia）。
///
/// 主从式：左列表（<see cref="ProcessGuardRule"/>）+ 右详情（设置行语言 views:SettingsCard）。
/// 登记（添程序 / 编辑时间点 / 删除确认 / 检测）一律走弹窗，卡片里只放固定内容。
///
/// 与「白板专杀」是**两个独立功能**（不合并）：
/// 白板专杀盯死白板5 家族，本页盯用户在页面上自行指定的任意进程。
/// 逻辑全在 <see cref="ProcessGuard"/>（扫进程 / 判窗口 / 结束 / 定时），这里只管界面。
///
/// ⚠️ 移植说明（WinUI → Avalonia）：
///   · 原版 ContentDialog 的 XamlRoot → FA 的 <c>ShowAsync(TopLevel)</c>；FA 2.4.1 没有
///     RequestedTheme / CornerRadius 属性，弹层跟应用主题走（与本仓库其它弹窗一致）。
///   · 原版 ToggleSwitch.Toggled → IsCheckedChanged；IsOn → IsChecked。
///   · 原版 ComboBox.Header → 上方单独的 TextBlock 标签；TextBox.PlaceholderText → Watermark。
///   · 原版 ListView → ListBox（SelectionChanged 语义相同）。
///   · 原版 TimePicker 在 FA 2.4.1 没有 → 时 / 分两个 ComboBox 直选；
///     存储值仍走 <see cref="ProcessGuardConfig.IsValidTime"/> 同口径校验（HH:mm）。
///   · 原版 Grid 的 RowSpacing / ColumnSpacing → 子元素 Margin。
///   · 原版 AutomationProperties（Microsoft.UI.Xaml.Automation）→ Avalonia.Automation。
///   · 主题画刷改走 Services.ThemeBrush.Get（原版本页里自己写了一个查表函数）。
/// </summary>
public sealed partial class ProcessGuardPage : PageBase
{
    private ProcessGuardConfig _cfg = new();

    /// <summary>当前选中（右侧正显示其详情）的程序；与 ListBox.SelectedItem 同步。</summary>
    private ProcessGuardRule? _selected;

    /// <summary>重建列表 / 程序化恢复选中时，挡住 SelectionChanged 的重复渲染。</summary>
    private bool _suppressSelection;

    /// <summary>
    /// ⚠️ 构造期给 ToggleSwitch 设初值会**触发 IsCheckedChanged**（原版是 Toggled），
    ///    那一刻 _cfg 还没铺好，回写就把存档冲成默认值了。所以铺完初值再放行（跟白板专杀页同一个套路）。
    /// </summary>
    private bool _ready;

    /// <summary>同一时刻只允许一个 ContentDialog，第二个会抛异常 —— 弹着的时候直接忽略。</summary>
    private bool _dialogOpen;

    public ProcessGuardPage()
    {
        InitializeComponent();

        _cfg = ProcessGuardConfig.Load();
        EnableSwitch.IsChecked = _cfg.Enabled;              // ⚠️ 别写进 XAML

        RefreshPrograms();
        UpdateHint();
        RenderDetail(null);

        _ready = true;
    }

    // ── 弹窗宿主（FA 没有 XamlRoot，收 TopLevel） ─────────────

    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        if (_dialogOpen) return ContentDialogResult.None;
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return ContentDialogResult.None;

        _dialogOpen = true;
        try
        {
            return await dialog.ShowAsync(top);
        }
        catch (Exception ex)
        {
            // ⚠️ 弹窗解析不到宿主 / 已有别的 ContentDialog 在显示时会抛；别让页面崩
            Core.AppLog.Catch("procguard", "显示弹窗", ex);
            return ContentDialogResult.None;
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    // ── 全局开关 ──────────────────────────────────────────────

    private void EnableSwitch_Toggled(object? sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _cfg.Enabled = EnableSwitch.IsChecked == true;
        _cfg.Save();
        UpdateHint();
    }

    private void UpdateHint()
    {
        var armed = _cfg.Rules.Count(r => r.Enabled);
        var withTime = _cfg.Rules.Count(r => r.Enabled && r.Times.Count > 0);

        SwitchHint.Text = _cfg.Enabled
            ? (withTime == 0
                ? "已开启，但还没有可执行的时间点 —— 为程序添加时间点后才会自动结束。"
                : $"已开启：{withTime} 个程序已设时间点，将在每天到达对应时间点时检查。本程序未运行时不会生效。")
            : (armed > 0
                ? "已关闭。开启后，到达各程序设定的时间点将自动结束其后台进程。"
                : "已关闭。添加程序并设定时间点后，可在此开启自动执行。");
    }

    // ── 程序列表 ─────────────────────────────────────────────

    private void RefreshPrograms()
    {
        _suppressSelection = true;
        ProgramsList.ItemsSource = null;
        ProgramsList.ItemsSource = _cfg.Rules;
        _suppressSelection = false;

        if (_selected is not null && _cfg.Rules.Contains(_selected))
        {
            _suppressSelection = true;
            ProgramsList.SelectedItem = _selected;
            _suppressSelection = false;

            // 程序化恢复选中时 SelectionChanged 被挡住 —— 这里补渲染详情，
            // 否则「添加程序」后左侧高亮已选中、右侧却还是空态（2026-12-13 修）。
            RenderDetail(_selected);
        }
        else
        {
            _selected = null;
            RenderDetail(null);
        }
    }

    private void ProgramsList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelection) return;
        RenderDetail(ProgramsList.SelectedItem as ProcessGuardRule);
    }

    // ── 右侧详情（统一为设置行） ─────────────────────────────

    private void RenderDetail(ProcessGuardRule? rule)
    {
        _selected = rule;
        DetailHost.Children.Clear();

        var has = rule is not null;
        DetailEmpty.IsVisible = !has;
        DetailHost.IsVisible = has;
        if (rule is null) return;

        // 二级标题：进程名。放在 32 高的容器里居中，与左栏「程序列表」栏头同一条重心线。
        var head = new Grid { MinHeight = 32, Margin = new Thickness(0, 0, 0, 8) };
        head.Children.Add(new TextBlock
        {
            Text = rule.ProcessName,
            FontSize = 18,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        });
        DetailHost.Children.Add(head);

        // 启用此程序
        var enable = new ToggleSwitch { IsChecked = rule.Enabled, OnContent = "", OffContent = "", MinWidth = 0 };
        enable.IsCheckedChanged += (_, _) =>
        {
            rule.Enabled = enable.IsChecked == true;
            _cfg.Save();
            RefreshPrograms();
            UpdateHint();
        };
        DetailHost.Children.Add(new SettingsCard { Header = "启用此程序", Content = enable });

        // 结束时间点（编辑走弹窗）
        var edit = new Button { Content = "编辑", FontSize = 12, Padding = new Thickness(12, 4, 12, 4) };
        edit.Click += (_, _) => _ = EditTimesAsync(rule);
        DetailHost.Children.Add(new SettingsCard
        {
            Header = "结束时间点",
            Description = SecondaryText(rule.Times.Count == 0 ? "尚未设定" : string.Join("、", rule.Times)),
            Content = edit
        });

        // 存在可见窗口时（本地既有「SkipWhenRunning」安全闸，保留）
        var skip = new ToggleSwitch
        {
            IsChecked = rule.SkipWhenRunning,
            OnContent = "跳过",
            OffContent = "强制结束",
            MinWidth = 0
        };
        skip.IsCheckedChanged += (_, _) =>
        {
            rule.SkipWhenRunning = skip.IsChecked == true;
            _cfg.Save();
        };
        DetailHost.Children.Add(new SettingsCard
        {
            Header = "存在可见窗口时",
            Description = SecondaryText("跳过则等下一个时间点，强制结束则立即结束。"),
            Content = skip
        });

        // 删除此程序（危险操作：危险色 + 二次确认）
        var del = new Button
        {
            Content = "删除此程序",
            FontSize = 12,
            Padding = new Thickness(12, 4, 12, 4),
            Foreground = ThemeBrush.Get(this, "SystemFillColorCriticalBrush")
        };
        del.Click += (_, _) => _ = DeleteRuleAsync(rule);
        DetailHost.Children.Add(new SettingsCard
        {
            Header = "删除此程序",
            Description = SecondaryText("移除该程序的时间点等配置。"),
            Content = del
        });
    }

    private TextBlock SecondaryText(string text) => new()
    {
        Text = text,
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        Foreground = ThemeBrush.Get(this, "TextFillColorSecondaryBrush")
    };

    /// <summary>该规则最后一个已设时间点，用作下拉初值；一条都没有时退回 17:30。</summary>
    private static TimeSpan LastPickedTime(ProcessGuardRule rule)
    {
        if (rule.Times.Count > 0
            && TimeSpan.TryParseExact(rule.Times[^1], @"hh\:mm", null, out var t))
        {
            return t;
        }
        return new TimeSpan(17, 30, 0);
    }

    // ── 时间点编辑弹窗 ───────────────────────────────────────

    private async Task EditTimesAsync(ProcessGuardRule rule)
    {
        // 改动即时写入并保存，所以底部只给一个「关闭」：
        // 原先「完成 / 取消」双按钮会误导 —— 「完成」看着像提交、点下去其实什么都没加，
        // 「取消」也回滚不了已经加进去的时间点（2026-12-13 Nick 反馈）。
        var dialog = new ContentDialog
        {
            Title = "结束时间点",
            CloseButtonText = "关闭",
            DefaultButton = FA.ContentDialogButton.Close,
        };

        var chipsHost = new StackPanel { Spacing = 4 };

        void RefreshChips()
        {
            chipsHost.Children.Clear();

            // 加小标题：原先第一行直接是「17:30」，看不出这堆是什么
            chipsHost.Children.Add(new TextBlock
            {
                Text = "已设时间点",
                FontSize = 12,
                Margin = new Thickness(0, 0, 0, 2),
                Foreground = ThemeBrush.Get(this, "TextFillColorSecondaryBrush")
            });

            if (rule.Times.Count == 0)
            {
                chipsHost.Children.Add(new TextBlock
                {
                    Text = "尚未设定。",
                    FontSize = 13,
                    Foreground = ThemeBrush.Get(this, "TextFillColorTertiaryBrush")
                });
                return;
            }

            foreach (var t in rule.Times.ToArray())
            {
                // Grid ColumnSpacing=8 → 后两列各加 8 左 Margin
                var row = new Grid { MinHeight = 32 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                row.Children.Add(new TextBlock
                {
                    Text = t,
                    FontSize = 14,
                    MinWidth = 56,
                    VerticalAlignment = VerticalAlignment.Center
                });

                var rm = new Button
                {
                    Content = "移除",
                    FontSize = 12,
                    Padding = new Thickness(10, 3, 10, 3),
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(rm, 2);
                Avalonia.Automation.AutomationProperties.SetName(rm, $"移除时间点 {t}");
                rm.Click += (_, _) =>
                {
                    rule.Times.Remove(t);
                    _cfg.Save();
                    RefreshChips();
                    RefreshPrograms();
                    UpdateHint();
                };
                row.Children.Add(rm);
                chipsHost.Children.Add(row);
            }
        }
        RefreshChips();

        // 时 / 分下拉 + 唯一的动作按钮（FA 2.4.1 没有 TimePicker）
        var hh = new ComboBox { Width = 92, VerticalAlignment = VerticalAlignment.Center };
        for (var i = 0; i < 24; i++) hh.Items.Add(i.ToString("D2"));
        var mm = new ComboBox { Width = 92, VerticalAlignment = VerticalAlignment.Center };
        for (var i = 0; i < 60; i += 5) mm.Items.Add(i.ToString("D2"));

        var init = LastPickedTime(rule);
        hh.SelectedIndex = Math.Clamp(init.Hours, 0, 23);
        mm.SelectedIndex = Math.Clamp(init.Minutes / 5, 0, 11);

        var add = new Button
        {
            Content = "添加时间点",
            FontSize = 12,
            Padding = new Thickness(14, 5, 14, 5),
            VerticalAlignment = VerticalAlignment.Center
        };
        add.Classes.Add("accent");
        add.Click += (_, _) =>
        {
            var h = hh.SelectedItem as string ?? "00";
            var m = mm.SelectedItem as string ?? "00";
            var hhmm = h + ":" + m;
            if (!ProcessGuardConfig.IsValidTime(hhmm)) return;
            if (rule.Times.Contains(hhmm)) return;
            rule.Times.Add(hhmm);
            rule.Times.Sort(StringComparer.Ordinal);
            _cfg.Save();
            RefreshChips();
            RefreshPrograms();
            UpdateHint();
        };

        var pickRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        pickRow.Children.Add(hh);
        pickRow.Children.Add(new TextBlock
        {
            Text = "：",
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center
        });
        pickRow.Children.Add(mm);
        pickRow.Children.Add(add);

        var root = new StackPanel { Spacing = 12, MinWidth = 340 };
        root.Children.Add(chipsHost);
        root.Children.Add(new Border
        {
            Height = 1,
            Background = ThemeBrush.Get(this, "DividerStrokeColorDefaultBrush"),
            Margin = new Thickness(0, 2, 0, 2)
        });
        root.Children.Add(pickRow);
        dialog.Content = new ScrollViewer
        {
            MaxHeight = 340,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = root
        };

        await ShowDialogAsync(dialog);

        // 关闭后刷新详情里的「结束时间点」摘要
        if (ReferenceEquals(_selected, rule)) RenderDetail(rule);
    }

    // ── 删除确认弹窗 ─────────────────────────────────────────

    private async Task DeleteRuleAsync(ProcessGuardRule rule)
    {
        var dialog = new ContentDialog
        {
            Title = "删除此程序",
            Content = $"删除后，{rule.ProcessName} 的结束时间点等配置将一并移除。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = FA.ContentDialogButton.Close,
        };

        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;

        _cfg.Rules.Remove(rule);
        _cfg.Save();
        _selected = null;
        RefreshPrograms();
        UpdateHint();
        RenderDetail(null);
    }

    // ── 添加程序 ─────────────────────────────────────────────

    private async void AddProgram_Click(object? sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = "添加程序",
            PrimaryButtonText = "添加",
            CloseButtonText = "取消",
            DefaultButton = FA.ContentDialogButton.Primary,
        };

        var root = new StackPanel { Spacing = 12 };

        // 从运行中的程序选择（已过滤系统与服务）
        root.Children.Add(new TextBlock
        {
            Text = "从运行中的程序选择",
            FontSize = 12,
            Foreground = ThemeBrush.Get(this, "TextFillColorSecondaryBrush")
        });
        var combo = new ComboBox
        {
            PlaceholderText = "（已过滤系统与服务）",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        foreach (var c in ProcessGuard.ScanCandidates())
            combo.Items.Add(new ComboBoxItem { Content = c.Display, Tag = c.Name });
        root.Children.Add(combo);

        // 手动输入
        root.Children.Add(new TextBlock
        {
            Text = "或手动输入进程名",
            FontSize = 12,
            Foreground = ThemeBrush.Get(this, "TextFillColorSecondaryBrush")
        });
        var nameBox = new TextBox { Watermark = "例如 chrome" };
        root.Children.Add(nameBox);

        // 复用已有配置
        root.Children.Add(new TextBlock
        {
            Text = "复用已有配置（可选）",
            FontSize = 12,
            Foreground = ThemeBrush.Get(this, "TextFillColorSecondaryBrush")
        });
        var reuse = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        reuse.Items.Add(new ComboBoxItem { Content = "不复制", Tag = "" });
        foreach (var r in _cfg.Rules)
            reuse.Items.Add(new ComboBoxItem { Content = r.ProcessName, Tag = r.ProcessName });
        reuse.SelectedIndex = 0;
        root.Children.Add(reuse);

        var errorText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeBrush.Get(this, "SystemFillColorCriticalBrush"),
            IsVisible = false
        };
        root.Children.Add(errorText);

        dialog.Content = root;

        // 在对话框内校验，不合法就留窗并提示（不往页面卡片里塞结果）
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var name = ProcessGuardConfig.NormalizeName(nameBox.Text);
            if (name.Length == 0 && combo.SelectedItem is ComboBoxItem ci && ci.Tag is string t)
                name = ProcessGuardConfig.NormalizeName(t);

            if (name.Length == 0)
            {
                args.Cancel = true;
                errorText.Text = "请输入或选择一个进程名。";
                errorText.IsVisible = true;
                return;
            }

            if (_cfg.Rules.Exists(r => string.Equals(
                    ProcessGuardConfig.NormalizeName(r.ProcessName), name, StringComparison.OrdinalIgnoreCase)))
            {
                args.Cancel = true;
                errorText.Text = $"{name} 已在列表中。";
                errorText.IsVisible = true;
                return;
            }

            var rule = new ProcessGuardRule { ProcessName = name };

            if (reuse.SelectedItem is ComboBoxItem rc && rc.Tag is string tpl && tpl.Length > 0)
            {
                var src = _cfg.Rules.FirstOrDefault(r => string.Equals(
                    ProcessGuardConfig.NormalizeName(r.ProcessName), tpl, StringComparison.OrdinalIgnoreCase));
                if (src is not null)
                {
                    rule.SkipWhenRunning = src.SkipWhenRunning;
                    rule.Enabled = src.Enabled;
                    rule.Times = new List<string>(src.Times);
                }
            }

            _cfg.Rules.Add(rule);
            _cfg.Save();
            _selected = rule;
            RefreshPrograms();
            UpdateHint();
        };

        await ShowDialogAsync(dialog);
    }

    // ── 当前命中程序（弹窗） ─────────────────────────────────

    private async void ShowHits_Click(object? sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = "当前命中程序",
            PrimaryButtonText = "仅检测",
            SecondaryButtonText = "立即结束",
            CloseButtonText = "关闭",
            DefaultButton = FA.ContentDialogButton.Close,
        };

        var listHost = new StackPanel { Spacing = 2 };
        var resultText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.85
        };

        var host = new StackPanel { Spacing = 8 };
        host.Children.Add(new ScrollViewer
        {
            MaxHeight = 320,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = listHost
        });
        host.Children.Add(resultText);
        dialog.Content = host;

        void RefreshHits()
        {
            listHost.Children.Clear();
            var list = ProcessGuard.ScanAll(_cfg);
            if (list.Count == 0)
            {
                listHost.Children.Add(SecondaryText("当前未检测到列表中的进程。"));
                return;
            }

            foreach (var p in list)
            {
                listHost.Children.Add(new TextBlock
                {
                    Text = $"{p.Name}（PID {p.Pid}）—— " + (p.HasWindow
                        ? "存在可见窗口，正在使用 → 将跳过"
                        : "无可见窗口，后台驻留 → 将结束"),
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap
                });
            }
        }

        RefreshHits();

        dialog.PrimaryButtonClick += (_, args) =>
        {
            args.Cancel = true;                 // 不关窗，就地刷新结果
            var r = ProcessGuard.RunOnce(_cfg, dryRun: true);
            RefreshHits();
            resultText.Text = Format(r, "仅检测");
        };
        dialog.SecondaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            var r = ProcessGuard.RunOnce(_cfg, dryRun: false);
            ProcessGuard.Log($"手动结束：{r.Summary}"
                + (r.KilledNames.Count > 0 ? " 结束=" + string.Join("、", r.KilledNames) : "")
                + (r.Errors.Count > 0 ? " 失败=" + string.Join("；", r.Errors) : ""));
            RefreshHits();
            resultText.Text = Format(r, "立即结束");
        };

        await ShowDialogAsync(dialog);
    }

    private static string Format(ProcessGuard.GuardResult r, string title)
    {
        var sb = new StringBuilder();
        sb.Append(title).Append("：").Append(r.Summary);

        if (r.KilledNames.Count > 0)
            sb.Append('\n').Append(r.DryRun ? "可结束的进程：" : "已结束的进程：").Append(string.Join("、", r.KilledNames));
        if (r.SkippedNames.Count > 0)
            sb.Append('\n').Append("因存在可见窗口而跳过的：").Append(string.Join("、", r.SkippedNames));
        if (r.Errors.Count > 0)
            sb.Append('\n').Append("结束失败：").Append(string.Join("；", r.Errors));

        return sb.ToString();
    }
}
