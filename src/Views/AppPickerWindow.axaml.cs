using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>应用选择列表里的一行。图标后补，勾选双向绑定，所以要实现属性通知。</summary>
public sealed class ScannedAppItem : INotifyPropertyChanged
{
    private Bitmap? _icon;
    private bool _iconLoaded;
    private bool _isSelected;

    public ScannedAppItem(string name, string path, bool selected = false)
    {
        Name = name;
        Path = path;
        _isSelected = selected;
    }

    public string Name { get; }

    public string Path { get; }

    /// <summary>这一行有没有被勾上。搜索过滤只换列表项，对象本身带着状态，所以勾选不会丢。</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public Bitmap? Icon
    {
        get => _icon;
        private set
        {
            _icon = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Icon)));
        }
    }

    /// <summary>取一次就记住，重复出现在可视区域时不重复读图标。</summary>
    public void EnsureIcon()
    {
        if (_iconLoaded) return;
        _iconLoaded = true;

        try { Icon = AppIconService.Get(Path); }
        catch (Exception ex) { AppLog.Catch("picker", "读取应用图标", ex, Core.LogLevel.Debug); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// 从扫描结果里挑选应用（自上游 dv1.2.3-insider1.1 移植）。
///
/// <para>
/// 单列列表、系统勾选框、行高与悬停全部交给 <see cref="ListBox"/>（照上游 2026-11-28 的重做）。
/// 已经在侧边栏里的应用进来就是勾上的，再点一次取消即可。
/// </para>
///
/// <para>
/// ⚠️ 上游是 <c>ContentDialog</c>；Avalonia 的 ContentDialog 在「长列表 + 三颗按钮」时会挤掉按钮区
/// （上游自己也记过这个坑），这里改成独立窗口，布局可控。
/// </para>
/// </summary>
public sealed partial class AppPickerWindow : Window
{
    private readonly List<ScannedAppItem> _all;

    /// <summary>用户确认后的结果；取消 / 关窗则保持 null。</summary>
    public IReadOnlyList<ScannedApp>? Result { get; private set; }

    /// <summary>用户点了「浏览其他文件」要自己挑程序时的路径（由调用方处理选择器）。</summary>
    public bool WantsBrowse { get; private set; }

    /// <summary>设计器与框架需要无参构造。</summary>
    public AppPickerWindow() : this(Array.Empty<ScannedApp>(), null) { }

    public AppPickerWindow(IReadOnlyList<ScannedApp> apps, IReadOnlyCollection<string>? preselectedPaths = null)
    {
        InitializeComponent();

        var picked = new HashSet<string>(preselectedPaths ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);

        _all = apps.Select(a => new ScannedAppItem(a.Name, a.Path, picked.Contains(a.Path))).ToList();

        AppList.ItemsSource = _all;
        AppList.ItemTemplate = new FuncDataTemplate<ScannedAppItem>((item, _) => BuildRow(item), supportsRecycling: true);

        foreach (var item in _all)
            item.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ScannedAppItem.IsSelected)) UpdatePrimary();
            };

        UpdatePrimary();

        // 图标靠 shell 取，先在后台备好，行滚到眼前时只差一次贴图。
        _ = Task.Run(() =>
        {
            foreach (var item in _all) AppIconService.Prewarm(item.Path);
        });

        Opened += (_, _) => SearchBox.Focus();
    }

    /// <summary>
    /// 一行：32 像素图标 + 名称 + 行尾原生勾选框。
    /// ⚠️ 行在代码里建而不是写 ItemTemplate + 编译期绑定 —— 本工程未启用编译期绑定（见 PORTING.md 4.3）。
    /// </summary>
    private static Control BuildRow(ScannedAppItem item)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            Margin = new Thickness(0, 4),
        };

        // 图标位：先用通用字形占位，图标取到后覆盖上去
        var iconHost = new Panel { Width = 32, Height = 32, VerticalAlignment = VerticalAlignment.Center };

        var glyph = new FluentAvalonia.UI.Controls.FontIcon
        {
            Glyph = "\uE71D",
            FontSize = 16,
            Opacity = 0.4,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        iconHost.Children.Add(glyph);

        if (item.Icon is { } bmp)
        {
            iconHost.Children.Add(new Image
            {
                Source = bmp,
                Width = 32,
                Height = 32,
                Stretch = Stretch.Uniform,
            });
        }

        Grid.SetColumn(iconHost, 0);
        grid.Children.Add(iconHost);

        var name = new TextBlock
        {
            Text = item.Name,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(12, 0, 0, 0),
            Foreground = ThemeBrush.Get(null, "TextFillColorPrimaryBrush"),
        };
        Grid.SetColumn(name, 1);
        grid.Children.Add(name);

        var check = new CheckBox
        {
            MinWidth = 0,
            IsChecked = item.IsSelected,
            VerticalAlignment = VerticalAlignment.Center,
        };
        check.IsCheckedChanged += (_, _) => item.IsSelected = check.IsChecked == true;
        Grid.SetColumn(check, 2);
        grid.Children.Add(check);

        // 整行可点：点哪儿都切换勾选（与上游 IsItemClickEnabled 同一手感）
        grid.PointerPressed += (_, e) =>
        {
            if (e.Source is CheckBox) return;      // 勾选框自己处理
            check.IsChecked = !(check.IsChecked == true);
            e.Handled = true;
        };

        return grid;
    }

    /// <summary>用户勾选的应用。</summary>
    public IReadOnlyList<ScannedApp> Selected =>
        _all.Where(i => i.IsSelected)
            .Select(i => new ScannedApp(i.Name, i.Path))
            .ToList();

    private void SearchBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        var query = (SearchBox.Text ?? "").Trim();

        var matched = query.Length == 0
            ? _all
            : _all.Where(i => i.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToList();

        AppList.ItemsSource = matched;
        UpdatePrimary();
    }

    private void AppList_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (AppList.SelectedItem is not ScannedAppItem item) return;

        item.IsSelected = !item.IsSelected;
        e.Handled = true;
    }

    private void UpdatePrimary()
    {
        // 已经是「管理」语义：勾上就加，取消勾选就移除，所以按钮固定叫「确定」。
        ConfirmButton.IsEnabled = _all.Count > 0;

        var visible = (AppList.ItemsSource as ICollection<ScannedAppItem>)?.Count ?? _all.Count;
        HintText.Text = _all.Count == 0
            ? "没有扫描到应用。可以用「浏览其他文件」直接挑选程序。"
            : visible == _all.Count
                ? $"共 {_all.Count} 个应用。已添加的保持勾选，取消勾选即移除。"
                : $"匹配 {visible} 个，共 {_all.Count} 个。已添加的保持勾选。";
    }

    private void Confirm_Click(object? sender, RoutedEventArgs e)
    {
        Result = Selected;
        Close();
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e)
    {
        Result = null;
        Close();
    }

    private void Browse_Click(object? sender, RoutedEventArgs e)
    {
        WantsBrowse = true;
        Result = null;
        Close();
    }

    /// <summary>
    /// 弹窗并等结果。返回用户勾选的应用；取消 / 直接关窗返回 <c>null</c>。
    /// <paramref name="owner"/> 用来居中与跟随主题。
    /// </summary>
    public static async Task<IReadOnlyList<ScannedApp>?> ShowAsync(
        Window? owner, IReadOnlyList<ScannedApp> apps, IReadOnlyCollection<string>? preselected = null)
    {
        var window = new AppPickerWindow(apps, preselected);

        try
        {
            if (owner is not null) await window.ShowDialog(owner);
            else window.Show();
        }
        catch (Exception ex)
        {
            AppLog.Exception("picker", ex, "打开应用选择器");
            return null;
        }

        return window.Result;
    }
}
