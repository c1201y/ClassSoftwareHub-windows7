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
using Avalonia.Platform.Storage;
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
/// 「应用扩展」：侧边栏底部按钮与网格快捷行（2026-12-05 按 Win10 版拆页）。
/// 数据源都是 <c>AppSettings.SidebarQuickButtons</c>：这里勾上就等于加到快捷行，取消就移出。
/// </summary>
public sealed partial class SidebarAppsPage : PageBase
{
    private void BuildFooterButtons()
    {
        try
        {
            if (FooterButtonsHost is null) return;
            FooterButtonsHost.Children.Clear();

            var set = (App.Settings.Current.SidebarQuickButtons ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim().ToLowerInvariant())
                .ToHashSet();

            foreach (var (id, name) in QuickCandidates())
            {
                var mod = Data.SidebarModules.Find(id);
                var glyph = mod?.Glyph ?? QuickGlyphFor(id);
                var hint = mod?.Hint ?? "侧边栏固定动作";
                var on = set.Contains(id);

                var icon = new FontIcon { Glyph = glyph, FontSize = 18, VerticalAlignment = VerticalAlignment.Center };
                var title = new TextBlock { Text = name, FontSize = 14, FontWeight = FontWeight.SemiBold };
                var desc = new TextBlock { Text = hint, FontSize = 11.5, Opacity = 0.65, TextTrimming = TextTrimming.CharacterEllipsis };
                var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
                text.Children.Add(title);
                text.Children.Add(desc);

                var sw = new ToggleSwitch { Tag = id, IsChecked = on, OnContent = "显示", OffContent = "隐藏", MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
                sw.IsCheckedChanged += (sender, e) =>
                {
                    if (sender is not ToggleSwitch t || t.Tag is not string tid) return;
                    SetQuickMember(tid, t.IsChecked == true);
                };

                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
                grid.Children.Add(icon);
                Grid.SetColumn(text, 1);
                grid.Children.Add(text);
                Grid.SetColumn(sw, 2);
                grid.Children.Add(sw);

                FooterButtonsHost.Children.Add(new Border
                {
                    Padding = new Thickness(16, 10, 16, 10),
                    CornerRadius = new CornerRadius(8),
                    Background = Views.SidebarBrush.Get(this, "ModCardBg"),
                    BorderBrush = Views.SidebarBrush.Get(this, "ModCardStroke"),
                    BorderThickness = new Thickness(1),
                    Child = grid,
                });
            }
        }
        catch (Exception ex)
        {
            ClassSoftwareHub.Desktop.Core.AppLog.Catch("sidebar", "生成底部按钮列表", ex, Core.LogLevel.Debug);
        }
    }
    /// <summary>把某个 id 加入/移出快捷行（写设置 + 刷侧栏 + 刷列表）。</summary>
    private void SetQuickMember(string id, bool on)
    {
        var set = (App.Settings.Current.SidebarQuickButtons ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim().ToLowerInvariant()).ToList();

        if (on) { if (!set.Contains(id)) set.Add(id); }
        else set.Remove(id);

        var ordered = QuickCandidates().Select(c => c.Id).Where(set.Contains).ToList();
        App.Settings.Current.SidebarQuickButtons = string.Join(",", ordered.Distinct());
        App.Settings.Save();
        try { Views.ToolSidebarWindow.ApplySetting(); } catch { }
        BuildQuickChoices();
    }
    private void BuildQuickChoices()
    {
        try
        {
            if (QuickSummaryText is null) return;
            var ids = (App.Settings.Current.SidebarQuickButtons ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).ToList();
            if (ids.Count == 0)
            {
                QuickSummaryText.Text = "当前不显示快捷按钮。点「选择要显示的按钮…」挑几个。";
                return;
            }

            var names = ids.Select(id =>
            {
                var m2 = Data.SidebarModules.Find(id);
                return m2 is not null ? Data.SidebarModule.LabelOf(m2) : QuickNameOf(id);
            });
            QuickSummaryText.Text = $"当前显示 {ids.Count} 个：" + string.Join("、", names);
        }
        catch { }
    }
    private static string QuickNameOf(string id)
        => id switch
        {
            "fold" => "收起", "pin" => "常驻", "hide" => "隐藏", "openapp" => "打开应用",
            "shutdown" => "关机", "lock" => "锁定", "restart" => "重启", _ => id,
        };
    /// <summary>弹出选择窗：所有组件平铺成卡片，点一下选中/取消，点确定落盘。</summary>
    private async void QuickPick_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var picked = new HashSet<string>((App.Settings.Current.SidebarQuickButtons ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim().ToLowerInvariant()));

            var list = new StackPanel { Spacing = 8, Margin = new Thickness(18, 12, 18, 12) };
            var all = QuickCandidates().ToList();
            for (var i = 0; i < all.Count; i += 2)
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*") };
                for (var c = 0; c < 2 && i + c < all.Count; c++)
                {
                    var (id, name) = all[i + c];
                    var mod = Data.SidebarModules.Find(id);
                    var glyph = mod?.Glyph ?? QuickGlyphFor(id);
                    var hint = mod?.Hint ?? "侧栏固定动作";
                    var card = BuildChoiceCard(id, name, hint, glyph, picked.Contains(id));
                    card.PointerPressed += (_, ev) =>
                    {
                        if (picked.Contains(id)) picked.Remove(id); else picked.Add(id);
                        var on = picked.Contains(id);
                        card.Background = on ? Views.SidebarBrush.Get(this, "ModCardBg") : Brushes.Transparent;
                        if (card.Child is Grid g0 && g0.Children.Count > 2 && g0.Children[2] is FontIcon badge)
                        {
                            badge.Glyph = on ? "\uE73E" : "\uE710";
                            badge.Opacity = on ? 0.9 : 0.6;
                        }
                        ev.Handled = true;
                    };
                    Grid.SetColumn(card, c);
                    card.Margin = c == 0 ? new Thickness(0, 0, 6, 0) : new Thickness(6, 0, 0, 0);
                    row.Children.Add(card);
                }
                list.Children.Add(row);
            }

            var win = new Window
            {
                Title = "选择快捷按钮",
                Width = 620,
                Height = 560,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            };

            var ok = new Button { Content = "确定", Padding = new Thickness(18, 6, 18, 6) };
            var cancel = new Button { Content = "取消", Padding = new Thickness(18, 6, 18, 6), Margin = new Thickness(8, 0, 0, 0) };
            var bar = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(18, 0, 18, 14),
                Spacing = 8,
                Children = { cancel, ok },
            };
            var scroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var root = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(bar, Dock.Bottom);
            root.Children.Add(bar);
            root.Children.Add(scroll);
            win.Content = root;

            cancel.Click += (_, __) => win.Close();
            ok.Click += (_, __) =>
            {
                var ordered = QuickCandidates().Select(c => c.Id).Where(picked.Contains).ToList();
                App.Settings.Current.SidebarQuickButtons = string.Join(",", ordered.Distinct());
                App.Settings.Save();
                try { Views.ToolSidebarWindow.ApplySetting(); } catch { }
                win.Close();
            };

            var owner = TopLevel.GetTopLevel(this) as Window;
            if (owner is not null) await win.ShowDialog(owner); else win.Show();
            BuildQuickChoices();
        }
        catch (Exception ex)
        {
            ClassSoftwareHub.Desktop.Core.AppLog.Catch("sidebar", "打开快捷按钮选择", ex, Core.LogLevel.Debug);
        }
    }
    /// <summary>一张"可选卡片"：外观与模块库卡片一致，右侧显示 对勾/加号。</summary>
    private Border BuildChoiceCard(string id, string name, string hint, string glyph, bool on)
    {
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = name,
            FontSize = 14.5,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        text.Children.Add(new TextBlock
        {
            Text = hint,
            FontSize = 11.5,
            Opacity = 0.65,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        grid.Children.Add(new FontIcon { Glyph = glyph, FontSize = 20, VerticalAlignment = VerticalAlignment.Center });
        text.Margin = new Thickness(12, 0, 0, 0);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var badge = new FontIcon
        {
            Glyph = on ? "\uE73E" : "\uE710",
            FontSize = 13,
            Opacity = on ? 0.9 : 0.6,
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(badge, 2);
        grid.Children.Add(badge);

        var card = new Border
        {
            Height = 66,
            Padding = new Thickness(14, 0, 14, 0),
            Background = on ? Views.SidebarBrush.Get(this, "ModCardBg") : Brushes.Transparent,
            BorderBrush = Views.SidebarBrush.Get(this, "ModCardStroke"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Tag = id,
            Child = grid,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        card.PointerPressed += (_, e) => { ToggleQuick(id); e.Handled = true; };
        return card;
    }
    private void ToggleQuick(string id)
    {
        var set = (App.Settings.Current.SidebarQuickButtons ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim().ToLowerInvariant())
            .ToList();

        if (set.Contains(id)) set.Remove(id); else set.Add(id);

        var ordered = QuickCandidates().Select(c => c.Id).Where(set.Contains).ToList();
        App.Settings.Current.SidebarQuickButtons = string.Join(",", ordered.Distinct());
        App.Settings.Save();
        try { Views.ToolSidebarWindow.ApplySetting(); } catch { }
        BuildQuickChoices();
    }
    private static string QuickGlyphFor(string id)
        => id switch
        {
            "fold" => "\uE76B",
            "pin" => "\uE718",
            "hide" => "\uED1A",
            "openapp" => "\uE80F",
            "shutdown" => "\uE7E8",
            "lock" => "\uE72E",
            "restart" => "\uE72C",
            _ => "\uE10C",
        };
    /// <summary>候选 = 固定动作 + 侧栏里的所有模块（2026-11-29：用户要能加任意组件）。</summary>
    private static IEnumerable<(string Id, string Name)> QuickCandidates()
    {
        foreach (var a in QuickActions) yield return a;
        foreach (var m in Data.SidebarModules.All)
            yield return (m.Id, Data.SidebarModule.LabelOf(m));
    }

    /// <summary>快捷行里的固定动作（2026-11-29）。</summary>
    private static readonly (string Id, string Name)[] QuickActions =
    {
        ("fold", "收起"), ("pin", "常驻"), ("hide", "隐藏"), ("openapp", "打开应用"),
        ("shutdown", "关机"), ("lock", "锁定"), ("restart", "重启"),
    };

    public SidebarAppsPage()
    {
        InitializeComponent();

        Loaded += (_, _) =>
        {
            Core.AppLog.Info("ui", "侧边布局子页｜应用扩展 已加载");
            BuildFooterButtons();
            BuildQuickChoices();

            // 快捷应用列表（自上游 insider1.1 移植）
            RefreshPinnedApps();
        };
    }

    // ══════════ 快捷应用（自上游 dv1.2.3-insider1.1「应用直接添加」移植）══════════

    /// <summary>
    /// 把已固定的快捷应用铺成列表：真实图标 + 名称 + 参数 + 编辑 / 移除。
    /// ⚠️ 图标走 <see cref="AppIconService.Get"/>（shell 取图标，带缓存），
    ///    ⛔ 别用 StorageFile.GetThumbnailAsync：开始菜单的 .lnk 基本取不到。
    /// </summary>
    private void RefreshPinnedApps()
    {
        if (PinnedAppsPanel is null) return;

        try
        {
            PinnedAppsPanel.Children.Clear();
            PinnedAppLauncher.EnsureIds();

            var apps = App.Settings.Current.PinnedApps;
            if (apps is null || apps.Count == 0)
            {
                PinnedAppsPanel.Children.Add(new TextBlock
                {
                    Text = "还没有快捷应用。用下面的按钮添加。",
                    FontSize = 12,
                    Opacity = 0.6,
                    Margin = new Thickness(2, 4),
                });
                return;
            }

            foreach (var app in apps)
            {
                var card = new SettingsCard
                {
                    Header = PinnedAppLauncher.DisplayName(app),
                    Description = string.IsNullOrWhiteSpace(app.Arguments) ? app.Path : app.Arguments,
                    Margin = new Thickness(0, 0, 0, 4),
                };

                var icon = AppIconService.Get(app.Path);
                if (icon is not null)
                    card.HeaderIcon = new Image { Source = icon, Width = 20, Height = 20, Stretch = Stretch.Uniform };
                else
                    card.HeaderIcon = new FontIcon { Glyph = "\uE8A5" };

                ToolTip.SetTip(card, app.Path);

                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                var open = new Button { Content = "打开", Tag = app.Id };
                open.Click += OpenPinned_Click;
                var edit = new Button { Content = "编辑", Tag = app.Id };
                edit.Click += EditPinned_Click;
                var remove = new Button { Content = "移除", Tag = app.Id };
                remove.Click += RemovePinned_Click;
                actions.Children.Add(open);
                actions.Children.Add(edit);
                actions.Children.Add(remove);

                // 全局热键录入（2026-12-19 补：服务层 HotkeyService 已接线逐应用注册，这里补上界面入口）。
                // 格式与 HotkeyCombo.TryParse 一致（如 Ctrl+Alt+5）；留空保存 = 取消该应用的全局热键。
                // ⚠️ 保存后走 App.MainWindow.ApplyHotkeys() 重新注册全部组合键（与设置页同一入口）。
                var hotkeyBox = new TextBox
                {
                    Width = 150,
                    MinHeight = 30,
                    Watermark = "全局热键，如 Ctrl+Alt+5",
                    Text = App.Settings.Current.SidebarAppHotkeys is { } map && map.TryGetValue(app.Id, out var hk) ? hk : "",
                    Tag = app.Id,
                };
                ToolTip.SetTip(hotkeyBox, "全局热键（需在「设置 → 全局快捷键」打开总开关）。留空保存即清除。");
                var saveHotkey = new Button { Content = "保存热键", Tag = (app.Id, hotkeyBox) };
                saveHotkey.Click += SavePinnedHotkey_Click;
                hotkeyBox.KeyDown += (_, e2) =>
                {
                    if (e2.Key != Key.Enter) return;
                    e2.Handled = true;
                    SavePinnedHotkey(app.Id, hotkeyBox);
                };
                var hotkeyRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 6, 0, 0) };
                hotkeyRow.Children.Add(new TextBlock
                {
                    Text = "全局热键",
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                    Opacity = 0.75,
                });
                hotkeyRow.Children.Add(hotkeyBox);
                hotkeyRow.Children.Add(saveHotkey);

                var body = new StackPanel();
                body.Children.Add(actions);
                body.Children.Add(hotkeyRow);
                card.Content = body;

                PinnedAppsPanel.Children.Add(card);
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "刷新快捷应用列表", ex);
        }
    }

    private async void AddPinnedApp_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            PinnedStatusText.Text = "正在扫描本机应用…";

            var scanned = await System.Threading.Tasks.Task.Run(InstalledAppScanner.Scan);
            var existing = App.Settings.Current.PinnedApps.Select(a => a.Path).ToList();

            var chosen = await AppPickerWindow.ShowAsync(TopLevel.GetTopLevel(this) as Window, scanned, existing);
            if (chosen is null) { PinnedStatusText.Text = ""; return; }

            var chosenPaths = chosen.Select(c => c.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);

            var removed = 0;
            foreach (var app in App.Settings.Current.PinnedApps.ToList())
                if (!chosenPaths.Contains(app.Path) && PinnedAppLauncher.RemoveById(app.Id)) removed++;

            var added = 0;
            foreach (var item in chosen)
                if (AddPinnedPath(item.Path, item.Name)) added++;

            AfterPinnedChanged();
            PinnedStatusText.Text = (added, removed) switch
            {
                (> 0, > 0) => $"已添加 {added} 个、移除 {removed} 个。",
                (> 0, 0) => added == 1 ? "已添加 1 个应用。" : $"已添加 {added} 个应用。",
                _ => removed > 0 ? $"已移除 {removed} 个。" : "没有变化。",
            };
        }
        catch (Exception ex)
        {
            PinnedStatusText.Text = "添加失败：" + ex.Message;
            Core.AppLog.Exception("sidebar", ex, "添加快捷应用");
        }
    }

    private async void AddPinnedShortcut_Click(object? sender, RoutedEventArgs e)
        => await PickAndAddPinnedAsync("选择快捷方式", new List<FilePickerFileType>
        {
            new FilePickerFileType("快捷方式") { Patterns = new[] { "*.lnk" } },
        });

    private async void AddPinnedFile_Click(object? sender, RoutedEventArgs e)
        => await PickAndAddPinnedAsync("选择文件", null);

    private async System.Threading.Tasks.Task PickAndAddPinnedAsync(string title, List<FilePickerFileType>? filters)
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;

            // ⚠️ Win7 走 FilePickerCompat 兜底（Avalonia 选择器在「库」里选文件会静默失败）
            var r = await FilePickerCompat.PickFilesAsync(top, title, allowMultiple: false, filters);
            if (r.Error is not null) { PinnedStatusText.Text = "添加失败：" + r.Error; return; }
            if (r.Files.Count == 0) return;

            if (!AddPinnedPath(r.Files[0], null))
            {
                PinnedStatusText.Text = "这个程序已经在快捷应用里了。";
                return;
            }

            AfterPinnedChanged();
            PinnedStatusText.Text = "已添加：" + Path.GetFileName(r.Files[0]);
        }
        catch (Exception ex)
        {
            PinnedStatusText.Text = "添加失败：" + ex.Message;
        }
    }

    private static bool AddPinnedPath(string path, string? name)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;

        var apps = App.Settings.Current.PinnedApps;
        if (apps.Any(a => string.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase))) return false;

        apps.Add(new PinnedApp
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(path) : name!,
            Path = path,
        });
        return true;
    }

    private void AfterPinnedChanged()
    {
        App.Settings.Save();

        // pinned-apps 模块已存在（自上游 dv1.2.4-insider1.4 移植补齐了 SidebarModuleKinds.Pinned）：
        // 首次添加应用时自动把 "pinned-apps" 插进侧边栏清单（照上游 Pages/SidebarAppsPage 的写法，
        // 摆在最前面），此后再增删只重建侧边栏；清理悬空 id 的顾虑不再成立。
        var ids = (App.Settings.Current.SidebarModuleIds ?? Array.Empty<string>()).ToList();
        if (ids.Count > 0 && !ids.Contains("pinned-apps"))
        {
            ids.Insert(0, "pinned-apps");
            App.Settings.Current.SidebarModuleIds = ids.ToArray();
            App.Settings.Save();
        }

        ToolSidebarWindow.ApplyModules();
        RefreshPinnedApps();
    }

    /// <summary>
    /// 快捷应用卡片的「保存热键」：写入 <c>AppSettings.SidebarAppHotkeys</c>（应用 Id → 组合键文本），
    /// 然后让主窗口按设置重新注册全部组合键（<see cref="MainWindow.ApplyHotkeys"/>）。
    /// 格式校验复用 <see cref="HotkeyService"/> 的 <see cref="HotkeyCombo.TryParse"/>，
    /// 留空 = 清除该应用的全局热键；非法格式不落盘，只在状态行提示。
    /// </summary>
    private void SavePinnedHotkey_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not ValueTuple<string, TextBox> tag) return;
        SavePinnedHotkey(tag.Item1, tag.Item2);
    }

    private void SavePinnedHotkey(string appId, TextBox box)
    {
        try
        {
            var app = App.Settings.Current.PinnedApps.FirstOrDefault(a => a.Id == appId);
            if (app is null) return;

            var text = (box.Text ?? "").Trim();
            var map = App.Settings.Current.SidebarAppHotkeys ??= new Dictionary<string, string>();

            if (text.Length == 0)
            {
                map.Remove(appId);
                App.Settings.Save();
                App.MainWindow?.ApplyHotkeys();
                PinnedStatusText.Text = $"已清除「{PinnedAppLauncher.DisplayName(app)}」的全局热键。";
                return;
            }

            if (!HotkeyCombo.TryParse(text, out _, out var error))
            {
                PinnedStatusText.Text = "热键格式无效：" + (error ?? "请写成 Ctrl+Alt+5 这种形式");
                return;
            }

            // 同一组合键被别的应用占用：直接拒绝（注册层也会报冲突，这里先给出更明确的提示）
            foreach (var (otherId, other) in map)
            {
                if (otherId == appId || string.IsNullOrWhiteSpace(other)) continue;
                if (!HotkeyCombo.TryParse(other, out var otherCombo, out _)) continue;
                HotkeyCombo.TryParse(text, out var mine, out _);
                if (otherCombo.Modifiers == mine.Modifiers && otherCombo.VirtualKey == mine.VirtualKey)
                {
                    PinnedStatusText.Text = "该热键已被另一个快捷应用占用。";
                    return;
                }
            }

            map[appId] = text;
            App.Settings.Save();
            App.MainWindow?.ApplyHotkeys();

            var conflicts = App.MainWindow?.HotkeyConflicts;
            PinnedStatusText.Text = conflicts is { Count: > 0 }
                ? "热键已保存，但未生效：" + string.Join("；", conflicts)
                : $"已保存「{PinnedAppLauncher.DisplayName(app)}」的全局热键：{text}" +
                  (App.Settings.Current.HotkeysEnabled ? "" : "（全局快捷键总开关已关闭，开启后生效）");
        }
        catch (Exception ex)
        {
            PinnedStatusText.Text = "保存热键失败：" + ex.Message;
            Core.AppLog.Catch("sidebar", "保存快捷应用热键", ex);
        }
    }

    /// <summary>卡片上的「打开」：直接启动这条快捷应用，失败原因显示在状态行。</summary>
    private void OpenPinned_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string id) return;

        var app = App.Settings.Current.PinnedApps.FirstOrDefault(a => a.Id == id);
        if (app is null) return;

        try
        {
            if (PinnedAppLauncher.Launch(app) is { } error)
                PinnedStatusText.Text = error;
            else
                PinnedStatusText.Text = "已启动：" + PinnedAppLauncher.DisplayName(app);
        }
        catch (Exception ex)
        {
            PinnedStatusText.Text = "启动失败：" + ex.Message;
            Core.AppLog.Catch("sidebar", "打开快捷应用", ex);
        }
    }

    private async void EditPinned_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string id) return;

        var app = App.Settings.Current.PinnedApps.FirstOrDefault(a => a.Id == id);
        if (app is null) return;

        var nameBox = new TextBox
        {
            Text = PinnedAppLauncher.DisplayName(app),
            Watermark = "显示名称",
            MaxLength = 60,
        };
        var argsBox = new TextBox
        {
            Text = app.Arguments ?? "",
            Watermark = "启动参数（例如 /min）",
            MaxLength = 400,
        };
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(nameBox);
        content.Children.Add(argsBox);

        var dialog = new ContentDialog
        {
            Title = "编辑快捷应用",
            Content = content,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };

        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        }
        catch (Exception ex)
        {
            PinnedStatusText.Text = "打开编辑窗口失败：" + ex.Message;
            return;
        }

        var name = nameBox.Text?.Trim() ?? "";
        app.Name = string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(app.Path) : name;
        app.Arguments = argsBox.Text?.Trim() ?? "";
        App.Settings.Save();
        ToolSidebarWindow.ApplyModules();
        RefreshPinnedApps();
        PinnedStatusText.Text = "已保存：" + PinnedAppLauncher.DisplayName(app);
    }

    private void RemovePinned_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string id) return;
        if (!PinnedAppLauncher.RemoveById(id)) return;

        ToolSidebarWindow.ApplyModules();
        RefreshPinnedApps();
        PinnedStatusText.Text = "已移除。";
    }
}