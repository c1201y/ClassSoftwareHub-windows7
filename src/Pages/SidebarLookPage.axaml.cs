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
/// 「个性化选项」：侧边栏的位置、尺寸、外观与动画（2026-12-05 按 Win10 版拆页）。
/// 拆页前这些卡片都和模块库挤在 <c>SidebarLayoutPage</c> 一页里，用户反馈"太长、找不到东西"。
/// 现在四类各一页：模块库 / 应用扩展 / 个性化选项 / 工具设置，本页只管"长什么样、放哪儿"。
/// </summary>
public sealed partial class SidebarLookPage : PageBase
{
    /// <summary>「轻落一下」的收缩幅度；1 = 不缩。</summary>
    private const double DipScale = 0.972;

    /// <summary>当前落位收缩幅度（由「动画方案」决定；只在下一次落位时被读一次）。</summary>
    private double _dropDip = DipScale;

    /// <summary>「加载中」闸门：赋值会触发 Toggled / SelectionChanged，这里挡住那声"回声"。</summary>
    private bool _toolSync = true;

    /// <summary>「贴在哪条边」下拉正在按模式重建选项（期间忽略 SelectionChanged）。</summary>
    private bool _edgeRebuild;

    /// <summary>「展开面板高度」防抖落盘。</summary>
    private DispatcherTimer? _heightSaveTimer;

    /// <summary>网格列数的"回声"闸门（_gridColsReady 的孪生，暂时保留名字以对齐原实现）。</summary>
    private bool _gridColsReady;

    private void PaletteTopSwitch_Toggled(object? sender, RoutedEventArgs e)
    {
        if (_toolSync) return;
        App.MainWindow?.SetPaletteOnTop(PaletteTopSwitch.IsChecked == true);
    }
    private void SidebarSwitch_Toggled(object? sender, RoutedEventArgs e)
    {
        if (_toolSync) return;
        App.Settings.Current.SidebarEnabled = SidebarSwitch.IsChecked == true;
        App.Settings.Save();
        ToolSidebarWindow.ApplySetting();

        // 右下角那颗按钮画在「侧边布局」页上，这里不碰它（它自己会在 Loaded 时同步文案）
    }
    /// <summary>
    /// 按钮文案在**建按钮时**就写进去了，所以这里只能重建侧边栏（ApplySetting）让新文案生效。
    /// </summary>
    private void SidebarTopMost_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_toolSync) return;
        if (SidebarTopMostCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string mode) return;
        App.Settings.Current.SidebarTopMostMode = mode;
        App.Settings.Save();
        ToolSidebarWindow.ApplyTopmostSetting();
    }
    /// <summary>
    /// 置顶守卫的档位（2026-12-06 上游 dv1.2.3-insider1.5 移植）。四档存在设置里，
    /// 切换后立即生效，不用重启。见 <see cref="TopmostGuard.Apply"/>。
    /// </summary>
    private void GuardModeCombo_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_toolSync) return;
        if (GuardModeCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string mode) return;

        App.Settings.Current.TopmostGuardMode = TopmostGuardModes.Normalize(mode);
        App.Settings.Save();
        TopmostGuard.Apply(App.Settings.Current.TopmostGuardMode);
    }
    /// <summary>
    /// 按钮文案在**建按钮时**就写进去了，所以这里只能重建侧边栏（ApplySetting）让新文案生效。
    /// </summary>
    private void LongLabelSwitch_Toggled(object? sender, RoutedEventArgs e)
    {
        if (_toolSync) return;
        App.Settings.Current.SidebarLongLabels = LongLabelSwitch.IsChecked == true;
        App.Settings.Save();
        ToolSidebarWindow.ApplySetting();
    }
    /// <summary>
    /// 按当前放置模式重建「贴在哪条边」的选项：
    /// 贴靠 = 左 / 左右两边 / 右；自由 = 左 / 右 / 上 / 下。
    /// ⚠️ 重建期间必须挡住 SelectionChanged —— Items.Clear() 会把 SelectedIndex 打成 -1，
    ///    不然会把设置误写成空值。
    /// </summary>
    private void RebuildEdgeCombo()
    {
        var s = App.Settings.Current;
        var free = s.SidebarMode == "free";

        _edgeRebuild = true;
        try
        {
            SidebarEdgeCombo.Items.Clear();
            if (free)
            {
                AddEdgeItem("左边", "left");
                AddEdgeItem("右边", "right");
                AddEdgeItem("上边", "top");
                AddEdgeItem("下边", "bottom");
                SelectEdge(s.SidebarFreeEdge);
            }
            else
            {
                AddEdgeItem("左边", "left");
                AddEdgeItem("左右两边", "both");
                AddEdgeItem("右边", "right");
                SelectEdge(s.SidebarEdge);
            }
        }
        finally
        {
            _edgeRebuild = false;
        }
    }
    private void AddEdgeItem(string text, string tag) =>
        SidebarEdgeCombo.Items.Add(new ComboBoxItem { Content = text, Tag = tag });
    private void SelectEdge(string tag)
    {
        foreach (var item in SidebarEdgeCombo.Items)
        {
            if (item is ComboBoxItem it && it.Tag as string == tag)
            {
                SidebarEdgeCombo.SelectedItem = it;
                return;
            }
        }
        if (SidebarEdgeCombo.Items.Count > 0) SidebarEdgeCombo.SelectedIndex = 0;
    }
    /// <summary>说明文案随模式切换，免得对着下拉不知道是两条边还是四条边。</summary>
    private void UpdateSidebarHints()
    {
        var free = App.Settings.Current.SidebarMode == "free";

        ModeHint.Text = free
            ? "侧边栏可吸附屏幕任意一条边；贴上边或下边时呈横条。"
            : "侧边栏只吸附屏幕左右两条边，可选左右同时显示。";

        EdgeHint.Text = free
            ? "四条边均可吸附；贴上边或下边时侧边栏为横条。拖动收起状态的抓手也可改边。"
            : "选「左右两边」时两侧同时显示，上下位置保持一致，拖动其中一条另一条同步移动。拖动收起状态的抓手也可改边。";
    }
    private void SidebarMode_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_toolSync) return;
        if (SidebarModeCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string mode) return;

        App.Settings.Current.SidebarMode = mode;
        App.Settings.Save();

        // 模式变了 → 可选的边也变了，下拉要整个换一套
        RebuildEdgeCombo();
        UpdateSidebarHints();

        if (App.Settings.Current.SidebarEnabled) ToolSidebarWindow.ApplySetting();
    }
    private void SidebarEdge_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_toolSync || _edgeRebuild) return;
        if (SidebarEdgeCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string edge) return;

        var s = App.Settings.Current;
        if (s.SidebarMode == "free") s.SidebarFreeEdge = edge;
        else s.SidebarEdge = edge;
        App.Settings.Save();

        if (s.SidebarEnabled) ToolSidebarWindow.ApplySetting();
    }
    /// <summary>
    /// 「快捷应用的位置」：工具左侧（left）/ 工具上方（top）—— 对应
    /// <see cref="AppSettings.SidebarPinnedPosition"/>（自上游 dv1.2.5 移植）。
    /// ⚠️ 直接改设置并重建侧边栏（<see cref="ToolSidebarWindow.ApplyModules"/>：重建磁贴 +
    ///    重切行列归属 + 重新量尺寸），否则已展开的那条要收起再展开才变。
    /// </summary>
    private void SidebarPinnedPosition_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_toolSync) return;
        if (SidebarPinnedPositionCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;

        var value = tag == "top" ? "top" : "left";
        if (string.Equals(App.Settings.Current.SidebarPinnedPosition, value, StringComparison.Ordinal)) return;

        App.Settings.Current.SidebarPinnedPosition = value;
        App.Settings.Save();

        if (App.Settings.Current.SidebarEnabled) ToolSidebarWindow.ApplyModules();
    }
    /// <summary>
    /// 「动画方案 → 落位收尾」切换。
    /// ⚠️ 立即生效、**不需要重建任何东西**：<see cref="_dropDip"/> 只在下一次 <see cref="SettleGhost"/> 里被读一次。
    /// </summary>
    private void DropAnim_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_toolSync) return;
        if (DropAnimCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string style) return;

        App.Settings.Current.SidebarDropAnim = style;
        App.Settings.Save();

        _dropDip = DropDipScale(style);
    }
    /// <summary>「动画方案」的取值 → 落位收缩幅度。认不出的值一律当「轻落一下」。</summary>
    private static double DropDipScale(string? style) => style == "plain" ? 1.0 : DipScale;
    /// <summary>
    /// 「展开样式」切换：经典工具列表 / 图标网格。
    /// ⚠️ 立即生效，走 <see cref="ToolSidebarWindow.ApplyStyle"/>（一条边一个实例，全都要重排）——
    ///    不能只改设置就完事，不然正在展开的那条会按老样式显示，得收起再展开才变。
    /// </summary>
    private void PanelStyle_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_toolSync) return;
        if (PanelStyleCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string style) return;

        App.Settings.Current.SidebarPanelStyle = style;
        App.Settings.Save();

        if (App.Settings.Current.SidebarEnabled) ToolSidebarWindow.ApplyStyle();
    }
    /// <summary>
    /// 「收起样式」切换：圆角抓手 / 细竖线。
    /// ⚠️ 换的是**窗口尺寸**（grip 20×110 / 紧凑 12×72 → line 6×220，长度还可调），所以必须整套 ApplySize + MoveToEdge，
    ///    同样走 <see cref="ToolSidebarWindow.ApplyStyle"/>。
    /// </summary>
    private void CollapsedStyle_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_toolSync) return;
        if (CollapsedStyleCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string style) return;

        App.Settings.Current.SidebarCollapsedStyle = style;
        App.Settings.Save();

        // 换样式之后"默认长度"也跟着变（0 = 默认时要显示新样式的默认值）
        RefreshCollapsedLengthUi();

        if (App.Settings.Current.SidebarEnabled) ToolSidebarWindow.ApplyStyle();
    }
    /// <summary>「侧边栏大小样式」：只决定收起态（那条小抓手）。</summary>
    private void Density_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_toolSync) return;
        if (DensityCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string density) return;

        App.Settings.Current.SidebarDensity = density;
        App.Settings.Save();

        if (App.Settings.Current.SidebarEnabled) ToolSidebarWindow.ApplyStyle();
    }
    /// <summary>「展开后的大小样式」：same = 跟随收起态；标准 / 紧凑 = 固定。</summary>
    private void ExpandedDensity_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_toolSync) return;
        if (ExpandedDensityCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string density) return;

        App.Settings.Current.SidebarExpandedDensity = density;
        App.Settings.Save();

        if (App.Settings.Current.SidebarEnabled) ToolSidebarWindow.ApplyStyle();
    }
    /// <summary>
    /// 收起条长度滑杆的显示值：
    /// 设置里 <c>SidebarCollapsedLength</c> ≤ 0 = 用**当前收起样式**自带的默认（抓手 110 / 细竖线 220），
    /// 文本显示"默认（110）"；否则显示钉死的值 + " dip"。
    /// ⚠️ 只刷 UI，不写设置 —— 由 <see cref="SyncToolSettings"/> 在 <c>_toolSync</c> 闸门下调用。
    /// </summary>
    private void RefreshCollapsedLengthUi()
    {
        if (CollapsedLengthSlider is null) return;

        var s = App.Settings.Current;
        var line = s.SidebarCollapsedStyle == "line";
        var isDefault = s.SidebarCollapsedLength <= 0;
        var value = isDefault
            ? ToolSidebarWindow.DefaultCollapsedLengthDip(line)
            : Math.Clamp(s.SidebarCollapsedLength,
                ToolSidebarWindow.MinCollapsedLengthDip, ToolSidebarWindow.MaxCollapsedLengthDip);

        var sliderValue = Math.Clamp(value, CollapsedLengthSlider.Minimum, CollapsedLengthSlider.Maximum);
        // ⚠️ 改 Value 会触发 ValueChanged —— 那会把"默认"误写成钉死的值（用户只是换了个收起样式而已）。
        //    全程压着 _toolSync 闸门；调用方本来就在闸门里的场合原样还回去。
        var prevSync = _toolSync;
        _toolSync = true;
        try
        {
            if (Math.Abs(CollapsedLengthSlider.Value - sliderValue) > 0.01) CollapsedLengthSlider.Value = sliderValue;
        }
        finally { _toolSync = prevSync; }

        if (CollapsedLengthText is not null)
            CollapsedLengthText.Text = isDefault ? $"默认（{value}）" : $"{value} dip";
        if (CollapsedLengthResetButton is not null) CollapsedLengthResetButton.IsEnabled = !isDefault;
    }
    /// <summary>
    /// 拖了「收起条长度」滑杆：写设置 + 让所有侧边栏实例立刻按新长度重排。
    /// ⚠️ 走轻量的 <see cref="ToolSidebarWindow.ApplyCollapsedLength"/>（不重建模块按钮）——
    ///    滑杆拖动会连发很多次 ValueChanged，重建按钮那套太重。
    /// </summary>
    private void CollapsedLength_Changed(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_toolSync) return;
        if (CollapsedLengthSlider is null) return;

        var v = (int)Math.Round(CollapsedLengthSlider.Value);
        App.Settings.Current.SidebarCollapsedLength = v;
        App.Settings.Save();

        if (CollapsedLengthText is not null) CollapsedLengthText.Text = $"{v} dip";
        if (CollapsedLengthResetButton is not null) CollapsedLengthResetButton.IsEnabled = true;

        if (App.Settings.Current.SidebarEnabled) ToolSidebarWindow.ApplyCollapsedLength();
    }
    /// <summary>「默认」：清掉钉死的长度，回到当前收起样式自带的值（抓手 110 / 细竖线 220）。</summary>
    private void CollapsedLengthReset_Click(object? sender, RoutedEventArgs e)
    {
        App.Settings.Current.SidebarCollapsedLength = 0;
        App.Settings.Save();

        RefreshCollapsedLengthUi();
        if (App.Settings.Current.SidebarEnabled) ToolSidebarWindow.ApplyCollapsedLength();
    }
    /// <summary>
    /// 「展开面板高度」滑块：把高度比例开放给用户调节。
    /// 值域 45%～95%（占工作区高度），默认 75%，步长 5%。
    ///
    /// ⚠️ 拖动是**连续触发**的：每一下都走 <c>ApplyHeightRatio()</c> 那条轻路（重新量尺寸 + 贴边），
    ///    ⛔ 别用 <c>ApplySetting()</c> —— 那是整条重建（拆按钮、重排），拖动时会一路闪。
    /// ⚠️ 落盘用防抖（停手 350ms 才写），见 <see cref="_heightSaveTimer"/>。
    /// ⚠️ 只有**展开着**的边条能立刻看出变化；收起态那条抓手跟这个值无关。
    /// </summary>
    private void HeightRatio_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_toolSync) return;

        // XAML 已经把范围限在 45~95，这里再夹一道并吸到 5 的整数倍 ——
        // 触摸拖动 / 键盘微调都可能停在非整档上，存档里留个 62.37 没意义
        var percent = Math.Clamp(
            (int)Math.Round(e.NewValue / 5.0, MidpointRounding.AwayFromZero) * 5, 45, 95);

        App.Settings.Current.SidebarHeightRatio = percent / 100.0;
        if (HeightRatioText is not null) HeightRatioText.Text = percent + "%";

        if (App.Settings.Current.SidebarEnabled) ToolSidebarWindow.ApplyHeightRatio();

        // 防抖落盘：Avalonia 的 DispatcherTimer 天生重复触发、没有 IsRepeating ⇒ Tick 里自己 Stop()
        _heightSaveTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _heightSaveTimer.Stop();
        _heightSaveTimer.Tick -= HeightSaveTimer_Tick;
        _heightSaveTimer.Tick += HeightSaveTimer_Tick;
        _heightSaveTimer.Start();
    }
    private void HeightSaveTimer_Tick(object? sender, EventArgs e)
    {
        _heightSaveTimer?.Stop();
        try { App.Settings.Save(); } catch { }
    }
    /// <summary>
    /// 「自适应高度」开关：开 = 面板高度随模块数量伸缩，上面的比例只当上限；
    /// 关 = 高度锁死为那个比例，模块少时下方留白。
    ///
    /// ⚠️ 改完必须**重新量一遍尺寸**（<see cref="ToolSidebarWindow.ApplyHeightRatio"/>）——
    ///    这个开关不改变面板里的元素，只改变"量高度时算不算内容"，光刷设置界面上的字没用。
    /// </summary>
    private void HeightAuto_Toggled(object? sender, RoutedEventArgs e)
    {
        if (_toolSync) return;

        App.Settings.Current.SidebarHeightAuto = HeightAutoSwitch.IsChecked == true;
        App.Settings.Save();

        if (App.Settings.Current.SidebarEnabled) ToolSidebarWindow.ApplyHeightRatio();
    }
    /// <summary>
    /// 「网格图标大小」滑块：图标网格样式下每颗格子的边长（dip）。
    ///
    /// <para>
    /// 格子是正方形，宽高共用这一个值，面板宽高由它乘列数 / 行数推出来 ——
    /// 所以「调整面板大小」在这里只需要一根滑杆（用户 2026-11-04 的要求：只调一边就够了）。
    /// </para>
    ///
    /// <para>
    /// ⚠️ 拖动连续触发：走 <c>ApplyGridCellSize()</c> 那条轻路（就地改格子尺寸 + 重新量面板），
    ///    ⛔ 别用 <c>ApplyStyle()</c> / <c>ApplySetting()</c> —— 那是重建格子，拖动时会一路闪，
    ///    还会断掉按住型模块（放大镜）的指针捕获。
    /// ⚠️ 落盘与「展开面板高度」共用 350ms 防抖（<see cref="_heightSaveTimer"/>）。
    /// </summary>
    private void GridCellSize_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_toolSync) return;

        // XAML 已把范围限在 48~96，这里再夹一道并吸到 4 的整数倍（触摸拖动可能停在非整档上）
        var cell = Math.Clamp(
            (int)Math.Round(e.NewValue / 4.0, MidpointRounding.AwayFromZero) * 4, 48, 96);

        App.Settings.Current.SidebarGridCellSize = cell;
        if (GridCellSizeText is not null) GridCellSizeText.Text = cell + " dip";

        if (App.Settings.Current.SidebarEnabled) ToolSidebarWindow.ApplyGridCellSize();

        _heightSaveTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _heightSaveTimer.Stop();
        _heightSaveTimer.Tick -= HeightSaveTimer_Tick;
        _heightSaveTimer.Tick += HeightSaveTimer_Tick;
        _heightSaveTimer.Start();
    }
    private void GridCols_ValueChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (!_gridColsReady || GridColsBox is null) return;
        var v = (int)Math.Clamp((double)(GridColsBox.Value ?? 4m), 2, 6);
        App.Settings.Current.SidebarGridColumns = v;
        App.Settings.Save();
        try { Views.ToolSidebarWindow.ApplySetting(); } catch { }
    }
    private void TogglePanelStyle_Click(object? sender, RoutedEventArgs e)
    {
        var s2 = App.Settings.Current;
        s2.SidebarPanelStyle = string.Equals(s2.SidebarPanelStyle, "grid", StringComparison.OrdinalIgnoreCase) ? "classic" : "grid";
        App.Settings.Save();
        try { Views.ToolSidebarWindow.ApplySetting(); } catch { }
        ClassSoftwareHub.Desktop.Core.AppLog.Info("sidebar", "布局切换｜样式=" + s2.SidebarPanelStyle);
    }
    /// <summary>
    /// 侧边栏**收起**时那条小抓手离屏幕边缘多远（0 = 紧贴）。
    ///
    /// ⚠️ 它只影响收起态的落位 ⇒ 调 <c>ApplyCollapsedGap()</c> 重新贴一次就够，
    ///    ⛔ 别用 <c>ApplySetting()</c> —— 那是重建（要拆按钮、重排、重新显示），为挪几像素不值当。
    /// ⚠️ 展开着的边条调完看不出变化（面板恒贴边缘），收起后才看得出来。
    /// </summary>
    private void SidebarGap_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_toolSync) return;
        if (SidebarGapCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;

        App.Settings.Current.SidebarCollapsedGap = int.TryParse(tag, out var v) ? v : 6;
        App.Settings.Save();

        if (App.Settings.Current.SidebarEnabled) ToolSidebarWindow.ApplyCollapsedGap();
    }
    /// <summary>「收起时离屏幕边缘」的存档值 → 下拉第几项；认不出的值落到默认那档（6）。</summary>
    private static int GapIndex(int gap) => gap switch
    {
        0 => 0,
        2 => 1,
        4 => 2,
        6 => 3,
        10 => 4,
        16 => 5,
        _ => 3,
    };

    public SidebarLookPage()
    {
        InitializeComponent();

        Loaded += (_, _) =>
        {
            Services.ThemeBrush.Probe(this, "SidebarLookPage.Loaded");
            Core.AppLog.Info("ui", "侧边布局子页｜个性化选项 已加载");
            InitLook();
            SyncLook();
        };
    }

    /// <summary>进页面先修掉设置里的非法值（老存档 / 手改坏的 settings.json），再建选项。</summary>
    private void InitLook()
    {
        var s = App.Settings.Current;

        if (s.SidebarEdge is not ("left" or "both" or "right")) { s.SidebarEdge = "right"; App.Settings.Save(); }
        if (s.SidebarFreeEdge is not ("left" or "right" or "top" or "bottom")) { s.SidebarFreeEdge = "right"; App.Settings.Save(); }
        if (s.SidebarTopMostMode is not ("startup" or "change" or "fast")) { s.SidebarTopMostMode = "change"; App.Settings.Save(); }
        if (s.SidebarPanelStyle is not ("classic" or "grid")) { s.SidebarPanelStyle = "classic"; App.Settings.Save(); }
        if (s.SidebarCollapsedStyle is not ("grip" or "line")) { s.SidebarCollapsedStyle = "grip"; App.Settings.Save(); }
        if (s.SidebarPinnedPosition is not ("left" or "top")) { s.SidebarPinnedPosition = "left"; App.Settings.Save(); }

        var collapsedLen = s.SidebarCollapsedLength;
        if (collapsedLen != 0
            && (collapsedLen < ToolSidebarWindow.MinCollapsedLengthDip
                || collapsedLen > ToolSidebarWindow.MaxCollapsedLengthDip))
        {
            s.SidebarCollapsedLength = Math.Clamp(collapsedLen,
                ToolSidebarWindow.MinCollapsedLengthDip, ToolSidebarWindow.MaxCollapsedLengthDip);
            App.Settings.Save();
        }

        RebuildEdgeCombo();
        UpdateSidebarHints();
    }

    /// <summary>把设置刷进各控件（全程压着 _toolSync 挡回声）。</summary>
    private void SyncLook()
    {
        var s = App.Settings.Current;
        _toolSync = true;
        try
        {
            if (PaletteTopSwitch is not null) PaletteTopSwitch.IsChecked = s.PaletteOnTop;

            // 置顶守卫档位（2026-12-06 上游移植）：存档里认不出的值由 TopmostGuardModes.Normalize 兜底成「不启用」。
            if (GuardModeCombo is not null)
            {
                var guardIndex = TopmostGuardModes.Normalize(s.TopmostGuardMode) switch
                {
                    TopmostGuardModes.ZOrder => 1,
                    TopmostGuardModes.Foreground => 2,
                    TopmostGuardModes.Timer => 3,
                    _ => 0,
                };
                if (GuardModeCombo.SelectedIndex != guardIndex) GuardModeCombo.SelectedIndex = guardIndex;
            }

            if (SidebarSwitch is not null) SidebarSwitch.IsChecked = s.SidebarEnabled;
            if (SidebarTopMostCombo is not null)
            {
                var index = s.SidebarTopMostMode switch { "startup" => 0, "fast" => 2, _ => 1 };
                if (SidebarTopMostCombo.SelectedIndex != index) SidebarTopMostCombo.SelectedIndex = index;
            }
            if (LongLabelSwitch is not null) LongLabelSwitch.IsChecked = s.SidebarLongLabels;
            if (SidebarModeCombo is not null)
            {
                var index = s.SidebarMode == "free" ? 1 : 0;
                if (SidebarModeCombo.SelectedIndex != index) SidebarModeCombo.SelectedIndex = index;
            }
            if (SidebarPinnedPositionCombo is not null)
            {
                var index = string.Equals(s.SidebarPinnedPosition, "top", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                if (SidebarPinnedPositionCombo.SelectedIndex != index) SidebarPinnedPositionCombo.SelectedIndex = index;
            }
            if (DropAnimCombo is not null)
            {
                var index = s.SidebarDropAnim == "dip" ? 1 : 0;
                if (DropAnimCombo.SelectedIndex != index) DropAnimCombo.SelectedIndex = index;
            }
            if (PanelStyleCombo is not null)
            {
                var index = s.SidebarPanelStyle == "grid" ? 1 : 0;
                if (PanelStyleCombo.SelectedIndex != index) PanelStyleCombo.SelectedIndex = index;
            }
            if (CollapsedStyleCombo is not null)
            {
                var index = s.SidebarCollapsedStyle == "line" ? 1 : 0;
                if (CollapsedStyleCombo.SelectedIndex != index) CollapsedStyleCombo.SelectedIndex = index;
            }
            if (DensityCombo is not null)
            {
                var index = s.SidebarDensity == "compact" ? 1 : 0;
                if (DensityCombo.SelectedIndex != index) DensityCombo.SelectedIndex = index;
            }
            if (ExpandedDensityCombo is not null)
            {
                var index = s.SidebarExpandedDensity switch { "same" => 0, "compact" => 2, _ => 1 };
                if (ExpandedDensityCombo.SelectedIndex != index) ExpandedDensityCombo.SelectedIndex = index;
            }

            RefreshCollapsedLengthUi();

            if (HeightRatioSlider is not null)
            {
                var raw = s.SidebarHeightRatio;
                if (double.IsNaN(raw) || raw <= 0) raw = ToolSidebarWindow.DefaultHeightRatio;
                var percent = Math.Clamp((int)Math.Round(raw * 100), 45, 95);
                if (Math.Abs(HeightRatioSlider.Value - percent) > 0.01) HeightRatioSlider.Value = percent;
                if (HeightRatioText is not null) HeightRatioText.Text = percent + "%";
            }

            if (HeightAutoSwitch is not null) HeightAutoSwitch.IsChecked = s.SidebarHeightAuto;

            if (GridCellSizeSlider is not null)
            {
                var cell = s.SidebarGridCellSize <= 0 ? 60 : Math.Clamp(s.SidebarGridCellSize, 48, 96);
                if (Math.Abs(GridCellSizeSlider.Value - cell) > 0.01) GridCellSizeSlider.Value = cell;
                if (GridCellSizeText is not null) GridCellSizeText.Text = cell + " dip";
            }

            if (GridColsBox is not null)
            {
                var cols = Math.Clamp(s.SidebarGridColumns, 2, 6);
                if (Math.Abs((double)(GridColsBox.Value ?? 4m) - cols) > 0.01) GridColsBox.Value = cols;
            }
            _gridColsReady = true;

            if (SidebarGapCombo is not null)
            {
                var index = GapIndex(s.SidebarCollapsedGap);
                if (SidebarGapCombo.SelectedIndex != index) SidebarGapCombo.SelectedIndex = index;
            }
        }
        finally { _toolSync = false; }
    }

}
