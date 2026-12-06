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
/// 「应用扩展」：侧边栏底部按钮与网格快捷行（2026-12-05 按 Win10 版拆页）。
/// 数据源都是 <c>AppSettings.SidebarQuickButtons</c>：这里勾上就等于加到快捷行，取消就移出。
/// </summary>
public sealed partial class SidebarAppsPage : PageBase
{
    /// <summary>快捷按钮 UI 已就绪（闸门）。</summary>
    private bool _quickChoicesReady;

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
            _quickChoicesReady = true;
        };
    }

}
