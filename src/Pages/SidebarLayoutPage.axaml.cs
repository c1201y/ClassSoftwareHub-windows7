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
/// 「侧边布局」：搭积木那样拼侧边栏。
/// 左 = 模块库（卡片），右 = 按真实侧边栏比例画的预览条。
/// 加点：把卡片拖进右边 / 点一下卡片（放到末尾）；排序：在右边拖；移除：拖出右边松手，或格子上的 ×。
/// 拖动是**自己画的**（Pointer 捕获 + 浮在上面的替身卡片），所以卡片会跟着指针走、
/// 预览里的模块会实时"让开位置"，松手才落位。结果存在 AppSettings.SidebarModuleIds，改完立刻生效。
///
/// ⚠️ 触摸和鼠标在这里是**两套启动规则**（这是必须的，别为了"统一"改回去）：
///    · 鼠标 = 按下即拖。鼠标没有"上下滑页面"这个手势，按下就是想拖东西。
///    · 触摸 = 先按住 400ms 再拖。手指落在卡片上时，人可能只是想滚页面；
///      如果我们一按下就抢走指针，页面就再也滚不动了（只能在空白处滑）—— 群里反馈过这个。
///      位移超过 12px 更是直接判定为"想滚"，把手势原封不动还给 ScrollViewer。
///
/// ⚠️ 移植说明（WinUI → Avalonia）：
///    · Page → <see cref="PageBase"/>；FrameworkElement → Avalonia 的 Control。
///    · WinUI 的 DispatcherQueueTimer → Avalonia 的 DispatcherTimer。
///    · WinUI 的 Storyboard/DoubleAnimation 在 Avalonia 没有 → 全部并进本页自己的
///      补间引擎（SlideTween，见「位移补间」一节）：尺寸、透明度、垫片高度都走它，
///      语义与原版一致（EaseOut cubic、时长不变）。
///    · 指针捕获：src.CapturePointer(e.Pointer) → e.Pointer.Capture(src)；
///      ReleasePointerCapture → Capture(null)；PointerDeviceType → e.Pointer.Type。
///    · ScrollViewer.ChangeView / VerticalOffset → Avalonia 只有 Offset（Vector），直接赋值。
///    · 主题：ActualTheme/ElementTheme → ActualThemeVariant/ThemeVariant。
/// </summary>
public sealed partial class SidebarLayoutPage : PageBase
{
    /// <summary>指针挪过这么多像素才算"在拖"，否则当点击。</summary>
    private const double DragSlop = 4;

    /// <summary>让位开的那条缝 = 格子高 56 + 间距 3。</summary>
    private const double GapDip = 59;

    /// <summary>触摸按下后，按住这么久才可能进入拖动模式。太短会误吞滚动，太长会觉得"点了没反应"。</summary>
    private const int TouchHoldMs = 400;

    /// <summary>闸门期间手指挪过这么多像素，就认定是"想滚页面"，直接放弃拖动。</summary>
    private const double TouchSlop = 12;

    /// <summary>
    /// 接管前额外要求：最近这么多毫秒内手指是**静止**的。
    /// ⚠️ 这条不是"手感微调"，是正确性所需：让 ScrollViewer 松手（WinUI 的 CancelDirectManipulations）
    ///    是在 DirectManipulation 线程上做的，落地要几十毫秒。如果手指在那一瞬间正好在滑，
    ///    DM 会先一步把这个触点判成"开始平移"，我们的捕获当场被抢走 —— 拖拽还是断。
    ///    所以等手指真的定住了再接管：定住期间那几十毫秒足够它松手落地。
    ///    （Avalonia 没有 DirectManipulation 这一套，但"等定住"仍能显著减少误判，保留。）
    /// </summary>
    private const int TouchStillMs = 150;

    /// <summary>"手指还在动"的判定容差：位移比之前多出这么多像素才算动了（忽略触摸自身的抖动）。</summary>
    private const double StillSlop = 3;

    /// <summary>
    /// 「等定住」的兜底上限：按够这么久就不再等了。
    /// 指尖慢慢漂移时"定住"可能永远不成立，但慢速漂移也抢不过我们 —— 几十毫秒里挪不到 1px。
    /// </summary>
    private const int TouchHoldMaxMs = 900;

    /// <summary>闸门检查的节拍。</summary>
    private const int GateTickMs = 60;

    /// <summary>ghost 收缩 / 展开的时长（卡片尺寸 ↔ 预览格子尺寸）。</summary>
    private const int MorphMs = 150;

    /// <summary>↑/↓ 交换动画的时长。</summary>
    private const int SwapMs = 210;

    /// <summary>让位（行跟着空档挪）的时长。跟空档的上下出现同一档，看着才是"一起动"。</summary>
    private const int SlotMs = 145;

    /// <summary>预览格子的尺寸，和真侧边栏一致。</summary>
    private const double TileW = 96;
    private const double TileH = 56;

    /// <summary>落位后"收势"的时长（装饰退场 + 「轻落一下」的收缩一起走完）。</summary>
    private const int SettleMs = 190;

    /// <summary>「轻落一下」那一下的最低点（时间进度 0~1）。</summary>
    private const double DipAt = 0.38;

    /// <summary>「轻落一下」的收缩幅度；1 = 不缩。</summary>
    private const double DipScale = 0.972;

    /// <summary>当前拼好的模块 id，顺序 = 侧边栏上从上到下。</summary>
    private readonly List<string> _ids = new();

    /// <summary>预览条里的模块格子（顺序同上）。⚠️ 拖动过程中**这个列表不变** ——
    /// 让位不靠真实布局，靠每行的 TranslateY，所以顺序一乱就对不上了。</summary>
    private readonly List<Control> _tiles = new();

    private string? _dragId;                // 正被按住的模块
    private bool _dragFromPreview;          // 是从预览里拖的，还是从库里拖的
    private bool _dragging;                 // 已越过阈值，真在拖了
    private IPointer? _heldPointer;         // 本轮按下的指针（原版记 PointerId，Avalonia 直接留引用比对）
    private Point _pressInRoot;
    private Control? _pressSource;
    private Border? _ghost;                 // 跟着指针跑的那张卡
    private Border? _hole;                  // 浮层里画的那个"空档"提示框
    private Border? _pad;                   // 末尾的垫片：空档打开时它长一格高，预览条跟着变长
    private Control? _hiddenRow;            // 从预览里拿起来后暂时收起来的那一行
    private int _holeSlot = -1;             // 空档开在第几个可见位置（-1 = 合上）
    private int _dragSrcIndex = -1;         // 拿起来的那一行在 _tiles 里的下标（-1 = 从模块库拖的）
    private double _rowsTop;                // 第一行在 PreviewPanel 里的 Y（按下那一刻量的）
    private bool _swapping;                 // ↑/↓ 的滑动动画正在进行（这段时间别再点）
    private bool _footerSync;               // 正在把设置刷进底排的那六个开关（此时 Toggled 是"回声"，别当用户拨的）
    // ⛔⛔ 2026-10-22 上游：**默认 true**。XAML 解析控件时就会触发 ValueChanged / Toggled，
    //    那时候 LoadAsync 还没置 true，等于完全裸奔 —— 存的就是"空档默认值"（45% 就是这么来的）。
    private bool _toolSync = true;          // 同上，但针对「常用工具」与「截图」那几张卡（开关 / 下拉的"回声"）

    /// <summary>
    /// 「展开面板高度」滑块的落盘防抖（2026-10-18 上游；2026-10-22 移植）。拖动一次会连着触发几十次 ValueChanged，
    /// 每次写一遍 settings.json 太浪费 —— 停手 350ms 再写。
    /// 必须挂字段：局部变量会被 GC 回收，timer 就再也不 tick 了。
    /// ⚠️ 移植说明：Avalonia 的 DispatcherTimer 没有 IsRepeating，单发靠 Tick 里 Stop()。
    /// </summary>
    private DispatcherTimer? _heightSaveTimer;
    private bool _edgeRebuild;              // 「贴在哪条边」下拉正在按模式重建选项（期间忽略 SelectionChanged）
    private bool _flying;                   // 落位后的"收势"正在进行（这段时间别让新的拖动插进来）

    /// <summary>落位收缩幅度：1 = 平滑收势，<see cref="DipScale"/> = 轻落一下（「动画方案」卡切）。</summary>
    private double _dropDip = DipScale;
    private double _pageScrollOffset;       // 拖起来之前的滚动位置（拖的时候要把整页滚动锁掉）
    private double _maxMove;                // 按下之后指针走过的最大直线距离（用来看"这是想滚还是想拖"）

    // ── 触摸闸门 ──────────────────────────────────────────────────────────

    private bool _isTouch;                  // 这一轮按下是不是手指
    private bool _armed;                    // 指针已被我们接管（真能拖了）
    private bool _ending;                   // 正在自己收尾（此时 CaptureLost 是预期内的，别当"被打断"）
    private bool _latchScroll;              // 被意外打断后，滚动锁一直扣到手指抬起为止（别让页面顺着手跳）
    private DispatcherTimer? _holdTimer;    // 留住指针，闸门到点时才去 Capture
    private DateTime _downAt;               // 按下的时刻
    private DateTime _lastMoveAt;           // 手指最后一次"真的动了"的时刻（闸门靠它判断"定住没有"）

    // ── ghost 的形状（拖动时会从"库卡片"大小平滑变成"预览格子"大小）────────

    private double _srcW, _srcH;            // 按下时源元素的实际尺寸
    private Point _grabRatio;               // 抓点在源元素内的相对位置（0~1），换尺寸时按它保持跟手
    private Point _pointerInLayer;          // 最近一次指针位置（DragLayer 坐标）
    private Control? _ghostCard;            // ghost 里"库卡片"那一层
    private Control? _ghostTile;            // ghost 里"预览格子"那一层（两层交叉淡入淡出）
    private bool _ghostTileMode;            // ghost 现在是不是格子形态
    private bool _ghostFrameHooked;         // 是否已订阅每帧回调

    public SidebarLayoutPage()
    {
        InitializeComponent();
        LoadFromSettings();

        // ⚠️ 挂在根上、并且 handledEventsToo: true —— 触摸闸门要判断"手指到底动没动"，
        //    而那时我们**还没捕获指针**，卡片自己的 PointerMoved 在手指滑出去之后就收不到了。
        //    根节点覆盖整页，能稳稳接住这个事件。
        WorkspaceRoot.AddHandler(InputElement.PointerMovedEvent, OnRootPointerMoved, RoutingStrategies.Bubble, true);

        // 被意外打断时滚动锁会一直扣着（见 EndDrag），在根上接"手指抬起 / 下一次按下"来放锁。
        // 同样要 handledEventsToo：抬手那一刻事件落点不一定是卡片。
        WorkspaceRoot.AddHandler(InputElement.PointerReleasedEvent, OnRootPointerReleased, RoutingStrategies.Bubble, true);
        WorkspaceRoot.AddHandler(InputElement.PointerPressedEvent, OnRootPointerPressed, RoutingStrategies.Bubble, true);

        // ⚠️ 别在构造函数里就画：那会儿页面还没挂到窗口的主题树上，主题还是 Default，
        //    颜色会按"系统主题"画（= 你深色系统 → 画成深色，看着像没做浅色适配）。
        //    等挂上去（Loaded）再画，主题已经确定；以后主题一变（ActualThemeVariantChanged）也重画。
        Loaded += (_, _) =>
        {
            Services.ThemeBrush.Probe(this, "SidebarLayoutPage.Loaded");
            InitToolSettings();
            Refresh();
        };
        ActualThemeVariantChanged += (_, _) => Refresh();
    }

    // ── 数据 ──────────────────────────────────────────────────────────────

    private void LoadFromSettings()
    {
        _ids.Clear();
        foreach (var id in App.Settings.Current.SidebarModuleIds ?? Array.Empty<string>())
        {
            // 认不出来的 id（老设置里存了已删除的模块）丢掉；重复的也丢掉
            if (SidebarModules.Find(id) is not null && !_ids.Contains(id)) _ids.Add(id);
        }
    }

    private void Save()
    {
        App.Settings.Current.SidebarModuleIds = _ids.ToArray();
        App.Settings.Save();
        ToolSidebarWindow.ApplyModules();      // 真侧边栏立刻跟着变
    }

    private void Refresh()
    {
        BuildLibrary();
        BuildPreview();

        if (SidebarButton is not null)
            SidebarButton.Content = ToolSidebarWindow.IsSidebarVisible ? "隐藏侧边栏" : "显示侧边栏";

        SyncFooterToggles();
        SyncToolSettings();
    }

    /// <summary>
    /// 「常用工具」那四张卡进页面时的**一次性**初始化（2026-10-01 从设置页搬来的那四项）：
    /// 先修掉设置里的非法值，再按模式把「贴在哪条边」的选项建出来。
    /// ⚠️ 只在 Loaded 跑：下拉重建会引发 SelectionChanged，页面还没挂上主题树时跑这串纯属浪费。
    /// </summary>
    private void InitToolSettings()
    {
        var s = App.Settings.Current;

        // 贴靠模式只认左右两条边（贴靠 = 左右模式）。
        // 老设置里若留着 top/bottom，这里归到右边 —— 想贴上下边需切到自由模式。
        if (s.SidebarEdge is not ("left" or "both" or "right"))
        {
            s.SidebarEdge = "right";
            App.Settings.Save();
        }

        // 自由模式：左 / 右 / 上 / 下四条边
        if (s.SidebarFreeEdge is not ("left" or "right" or "top" or "bottom"))
        {
            s.SidebarFreeEdge = "right";
            App.Settings.Save();
        }

        if (s.SidebarTopMostMode is not ("startup" or "change" or "fast"))
        {
            s.SidebarTopMostMode = "change";
            App.Settings.Save();
        }

        // 「侧边栏样式」两套外观：认不出的值一律归到经典那套（老存档 / 手改坏的 settings.json）。
        // ⚠️ 跟上面两条同一个路子：进页面先修值再同步给下拉，免得下拉停在一个没有对应项的索引上。
        if (s.SidebarPanelStyle is not ("classic" or "grid"))
        {
            s.SidebarPanelStyle = "classic";
            App.Settings.Save();
        }
        if (s.SidebarCollapsedStyle is not ("grip" or "line"))
        {
            s.SidebarCollapsedStyle = "grip";
            App.Settings.Save();
        }

        // 「收起条长度」：0 = 按样式默认；非 0 必须落在可调范围内（老存档 / 手改坏的值一律夹回去）。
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

    /// <summary>
    /// 把「常用工具」与「截图」那几张卡的值从设置刷过来。
    /// ⚠️ 跟 <see cref="SyncFooterToggles"/> 同一个道理：赋值会触发 Toggled / SelectionChanged，
    ///    全程压着 <c>_toolSync</c> 挡住那声"回声"，否则每次进这一页都会白写一遍设置。
    /// ⚠️ 只刷值，**不重建**「贴在哪条边」的选项 —— 那玩意儿重建一次下拉会闪一下，
    ///    只在进页面（<see cref="InitToolSettings"/>）和切换放置模式时做。
    /// </summary>
    private void SyncToolSettings()
    {
        var s = App.Settings.Current;

        _toolSync = true;
        try
        {
            if (PaletteTopSwitch is not null) PaletteTopSwitch.IsChecked = s.PaletteOnTop;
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

            // 「动画方案」：拖放卡片的落位收尾用哪种（两种都保留，交给用户选）
            _dropDip = DropDipScale(s.SidebarDropAnim);
            if (DropAnimCombo is not null)
            {
                var index = _dropDip < 0.999 ? 1 : 0;
                if (DropAnimCombo.SelectedIndex != index) DropAnimCombo.SelectedIndex = index;
            }

            // 「侧边栏样式」：展开 / 收起各留两套外观（2026-10-11）
            // ⚠️ 认不出的一律回退到第一项（classic / grip），跟侧边栏那边的兜底口径一致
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

            // 大小样式（2026-10-18 自上游 1.2.0 移植）：收起态 / 展开态各一套
            if (DensityCombo is not null)
            {
                var index = s.SidebarDensity == "compact" ? 1 : 0;
                if (DensityCombo.SelectedIndex != index) DensityCombo.SelectedIndex = index;
            }
            if (ExpandedDensityCombo is not null)
            {
                var index = s.SidebarExpandedDensity switch
                {
                    "same" => 0,
                    "compact" => 2,
                    _ => 1,   // standard
                };
                if (ExpandedDensityCombo.SelectedIndex != index) ExpandedDensityCombo.SelectedIndex = index;
            }

            // 「收起条长度」滑杆：0 = 当前样式的默认值（抓手 110 / 细竖线 220）
            RefreshCollapsedLengthUi();

            // 「展开面板高度」（2026-10-18 上游；2026-10-22 移植）：滑块存的是整数百分比，存档里是 0.45~0.95 的小数。
            // ⚠️ 老存档没这个键 ⇒ 反序列化后是字段默认 0.75，这里不必特判。
            if (HeightRatioSlider is not null)
            {
                var raw = s.SidebarHeightRatio;
                if (double.IsNaN(raw) || raw <= 0) raw = ToolSidebarWindow.DefaultHeightRatio;
                var percent = Math.Clamp((int)Math.Round(raw * 100), 45, 95);
                if (Math.Abs(HeightRatioSlider.Value - percent) > 0.01) HeightRatioSlider.Value = percent;
                if (HeightRatioText is not null) HeightRatioText.Text = percent + "%";
            }

            // 「自适应高度」：开 = 按内容伸缩、比例当上限；关 = 锁死那个比例
            if (HeightAutoSwitch is not null) HeightAutoSwitch.IsChecked = s.SidebarHeightAuto;

            // 「网格图标大小」：格子边长（dip）。老存档没有这一项 ⇒ 0，按默认 60 显示。
            // 格子正方形 ⇒ 宽高同一个值，见 ToolSidebarWindow.GridCellDip。
            // 新加的两块 UI：列数回填 + 快捷按钮勾选
            if (GridColsBox is not null)
            {
                var cols = Math.Clamp(s.SidebarGridColumns, 2, 6);
                if (Math.Abs((double)(GridColsBox.Value ?? 4m) - cols) > 0.01) GridColsBox.Value = cols;
            }
            BuildQuickChoices();
            BuildFooterButtons();
        _quickUiReady = true;

            if (GridCellSizeSlider is not null)
            {
                var cell = s.SidebarGridCellSize <= 0
                    ? 60
                    : Math.Clamp(s.SidebarGridCellSize, 48, 96);
                if (Math.Abs(GridCellSizeSlider.Value - cell) > 0.01) GridCellSizeSlider.Value = cell;
                if (GridCellSizeText is not null) GridCellSizeText.Text = cell + " dip";
            }

            // 「收起时离屏幕边缘」（2026-10-11 上游；2026-10-22 移植）
            if (SidebarGapCombo is not null)
            {
                var index = GapIndex(s.SidebarCollapsedGap);
                if (SidebarGapCombo.SelectedIndex != index) SidebarGapCombo.SelectedIndex = index;
            }

            // 「关机方式」：侧边栏「关机」按钮走滑动关机还是立即关机（2026-10-18 上游；2026-10-22 移植）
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

                var index = Data.AutoShutdownConfig.NormalizeMethod(App.Settings.Current.ShutdownMode)
                            == Data.ShutdownMethods.Shutdown ? 1 : 0;
                if (ShutdownModeCombo.SelectedIndex != index) ShutdownModeCombo.SelectedIndex = index;
            }

            // 「截图」那两张卡（2026-10-01 从设置页搬来，同一套"回声"处理）
            if (ShotAutoSaveSwitch is not null) ShotAutoSaveSwitch.IsChecked = s.ShotAutoSave;
            if (ShotDirText is not null) RefreshShotDir();
        }
        finally { _toolSync = false; }
    }

    /// <summary>
    /// 把设置里的"底下那排按钮哪几颗被关了"刷进六个开关。
    /// ⚠️ 赋值会触发 IsCheckedChanged，全程压着 <c>_footerSync</c> 挡住那声"回声"，否则每次进这一页都会
    ///    白写一遍设置、还顺手重建一遍真侧边栏（页面还没挂到窗口上时更没必要）。
    /// </summary>
    private void SyncFooterToggles()
    {
        var hidden = App.Settings.Current.SidebarFooterHidden ?? Array.Empty<string>();

        _footerSync = true;
        try
        {
            // 设置里记的是"关掉的"，所以这里取反 = 开关的"显示"
        }
        finally { _footerSync = false; }
    }

    private void AddToEnd(string id)
    {
        if (_ids.Contains(id)) return;
        _ids.Add(id);
        Save();
        Refresh();
    }

    // ── 主题取色 ──────────────────────────────────────────────────────────

    /// <summary>
    /// 拿主题色刷子（键名 -> Avalonia 主题刷子键）。
    /// ⚠️ 原版注释（保留）：以前第一句是 `Application.Current.Resources.TryGetValue` —— 那个查的是
    ///    **应用级**主题（跟系统走），浅色界面 + 深色系统时拿到的还是深色那套，于是这一页
    ///    "没做浅色适配"。现在一律走 ThemeBrush（它按**这棵树**的主题取色）。
    /// </summary>
    private Brush Br(string shortName)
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

        return Services.ThemeBrush.Get(this, key);
    }

    // ⚠️ 移植删除：原版有两个未再使用的 WinUI 专用辅助 ——
    //    · ResourceDictionaries()（遍历 Application.Resources 合并字典，WinUI 才有这套结构）；
    //    · AccentColor()（WinRT UISettings 取系统强调色）。
    //    两者在本文件里没有任何调用点，移植时一并去掉（见交付总结）。

    // ── 左：模块库 ────────────────────────────────────────────────────────

    private void BuildLibrary()
    {
        LibraryPanel.Children.Clear();

        // 2026-11-29：卡片按"列宽"限死 —— 之前 star 列被卡片内容撑破，右列跑到窗口外，
        // 把右侧「侧边栏预览」顶出去了（用户反馈的"布局乱了"就是这个）。
        var avail = LibraryPanel.Bounds.Width > 50 ? LibraryPanel.Bounds.Width : Math.Max(320, Bounds.Width - 300);
        var cols = 1;   // 2026-11-29：先固定单列 —— 两列时右列会压到「侧边栏预览」上，单列最稳
        var gap = 10.0;
        var perCol = Math.Max(200, (avail - (cols - 1) * gap) / cols);

        Grid? row = null;
        var col = 0;
        foreach (var m in SidebarModules.All)
        {
            if (col == 0)
            {
                row = new Grid();
                for (var c = 0; c < cols; c++)
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                LibraryPanel.Children.Add(row);
            }

            var card = BuildLibraryCard(m, _ids.Contains(m.Id));
            card.MaxWidth = perCol;
            if (col > 0) card.Margin = new Thickness(gap, 0, 0, 0);
            Grid.SetColumn(card, col);
            row!.Children.Add(card);
            col++;
            if (col >= cols) col = 0;
        }

        ClassSoftwareHub.Desktop.Core.AppLog.Info("sidebar",
            $"布局量尺｜页面={Bounds.Width:F0}｜模块库={avail:F0}｜列数={cols}｜单卡上限={perCol:F0}｜预览={(PreviewStrip?.Bounds.Width ?? 0):F0}");
    }

    /// <summary>库里的卡片。可用的能拖能点；已经在侧边栏里的变灰、只做展示。</summary>
    private Border BuildLibraryCard(SidebarModule m, bool used)
    {
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = m.Name,
            FontSize = 14.5,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Br("ModText")
        });
        text.Children.Add(new TextBlock
        {
            Text = used ? "已在侧边栏中" : m.Hint,
            FontSize = 11.5,
            Opacity = 0.65,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Br("ModTextDim")
        });

        // ⚠️ 原版 ColumnSpacing=12 → 中间列文本与右侧徽标各带 12 的左边距
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.Children.Add(new FontIcon
        {
            Glyph = m.Glyph,
            FontSize = 20,
            VerticalAlignment = VerticalAlignment.Center
        });
        text.Margin = new Thickness(12, 0, 0, 0);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var badge = new FontIcon
        {
            Glyph = used ? "\uE73E" : "\uE710",        // 已加 = 对勾 / 未加 = 加号
            FontSize = 13,
            Opacity = used ? 0.55 : 0.8,
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(badge, 2);
        grid.Children.Add(badge);

        var card = new Border
        {
            Height = 72,
            Padding = new Thickness(14, 0, 14, 0),
            Background = Br("ModCardBg"),
            BorderBrush = Br("ModCardStroke"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Tag = m.Id,
            Opacity = used ? 0.5 : 1,
            Child = grid
        };
        ToolTip.SetTip(card, used ? $"{m.Name}（已在侧边栏中）" : $"{m.Name}：单击加入侧边栏，亦可拖入右侧");

        if (used) return card;                          // 已经在了：只展示，不加不拖

        card.PointerEntered += (_, _) => card.BorderBrush = Br("ModAccent");
        card.PointerExited += (_, _) => card.BorderBrush = Br("ModCardStroke");
        card.PointerPressed += (s, e) => BeginPress(s, e, m.Id, false);
        card.PointerMoved += OnPointerMoved;
        card.PointerReleased += OnPointerReleased;
        card.PointerCaptureLost += (_, _) => CancelDrag();
        // 触点被系统收走（触摸被别的手势接管、窗口失焦、设备状态变化…）：Avalonia 没有单独的
        // PointerCanceled 事件，这些情况统一走 PointerCaptureLost 收尾，否则 ghost 会一直挂在屏幕上。
        return card;
    }

    // ── 右：侧边栏预览 ────────────────────────────────────────────────────

    private void BuildPreview()
    {
        PreviewPanel.Children.Clear();
        HoleLayer.Children.Clear();
        _tiles.Clear();
        _hole = null;
        _tweens.Clear();        // 旧行要整个换掉，挂在它们身上的补间一并作废

        // 顶部那条"常用工具"标题（照侧边栏的样子来）
        PreviewPanel.Children.Add(new TextBlock
        {
            Text = "常用工具",
            FontSize = 10,
            Opacity = 0.55,
            Width = 96,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 2)
        });

        foreach (var id in _ids)
        {
            if (SidebarModules.Find(id) is { } m) PreviewPanel.Children.Add(BuildRow(m));
        }

        if (_ids.Count == 0)
        {
            PreviewPanel.Children.Add(new TextBlock
            {
                Text = "将左侧\n卡片拖入此处",
                FontSize = 10.5,
                Opacity = 0.5,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Width = 96,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(4, 10, 4, 10)
            });
        }

        // 末尾垫片：默认 0 高、全透明，只在空档打开时长到一格高。
        // 它负责让预览条跟着变长 —— 不然行滑下去的部分会伸出边框外面（预览条是 Auto 高，得有人把它撑开）。
        _pad = new Border
        {
            Width = TileW,
            Height = 0,
            Opacity = 0,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        PreviewPanel.Children.Add(_pad);

        // 让位状态归零（重建之后每行都是新对象，本来就没有偏移）
        _holeSlot = -1;
        _hiddenRow = null;
        _dragSrcIndex = -1;

        // 注：侧边栏自带的「收起 / 位置复原 / 隐藏」在这里**不画**（不能拼不能删，画出来只会挤位置）。
    }

    /// <summary>
    /// 预览里的一行：左边是模块格子（照侧边栏的样子），右边三个独立按钮（上移 / 下移 / 移除）。
    /// 按钮做得大（38×38）且常显 —— 之前挤在格子里 20×17，触屏根本点不准。
    ///
    /// ⚠️ 让位（空档挪位置时其它行退开）**不靠真实布局**，靠每行自己的偏移补间 ——
    ///    靠布局的话，空档每跨过一行，那一行会被瞬间顶走一格（2026-09-29 复现：用户说的"截屏自己突变到上面去了"）。
    ///    而偏移之所以用 Margin、不用 RenderTransform，见 <see cref="RowShift"/> 上面那段（整格位移会整片不重画）。
    /// </summary>
    private Control BuildRow(SidebarModule m)
    {
        var index = _ids.IndexOf(m.Id);
        var tile = BuildTile(m);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            // ⚠️ 原版 ColumnSpacing=8 → 按钮组自带 8 的左边距
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        actions.Children.Add(ActionButton("\uE70E", "上移一位", m.Id, MoveUp_Click, index > 0));
        actions.Children.Add(ActionButton("\uE70D", "下移一位", m.Id, MoveDown_Click, index < _ids.Count - 1));
        actions.Children.Add(ActionButton("\uE711", "从侧边栏移除", m.Id, Remove_Click, true));

        var row = new Grid { Height = TileH };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(tile);
        Grid.SetColumn(actions, 1);
        row.Children.Add(actions);

        _tiles.Add(row);
        return row;
    }

    /// <summary>右边那几个按钮：38×38，常显，悬停给个底色（触屏没有悬停也能用）。</summary>
    private Button ActionButton(string glyph, string tip, string id, EventHandler<RoutedEventArgs> onClick, bool enabled)
    {
        var b = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 15 },
            Width = 38,
            Height = 38,
            MinWidth = 0,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            Tag = id,
            IsEnabled = enabled,
            Opacity = enabled ? 0.85 : 0.28
        };
        ToolTip.SetTip(b, tip);
        b.PointerEntered += (_, _) => { if (enabled) b.Background = Br("ModHoverBg"); };
        b.PointerExited += (_, _) => b.Background = new SolidColorBrush(Colors.Transparent);
        b.Click += onClick;
        return b;
    }

    /// <summary>预览里的一个模块格子：图标 + 短名，跟真侧边栏一个模样。</summary>
    private Border BuildTile(SidebarModule m)
    {
        var content = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(new FontIcon
        {
            Glyph = m.Glyph,
            FontSize = 19,
            HorizontalAlignment = HorizontalAlignment.Center
        });
        content.Children.Add(new TextBlock
        {
            Text = m.ShortName,
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = Br("ModText")
        });

        var tile = new Border
        {
            Width = TileW,
            Height = TileH,
            CornerRadius = new CornerRadius(6),
            Background = Br("ModCardBg"),
            BorderBrush = Br("ModCardStroke"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4, 0, 4, 0),
            Tag = m.Id,
            Child = content
        };
        ToolTip.SetTip(tile, $"{m.Name}：拖动可调整顺序，拖至别处松手即移除");

        tile.PointerEntered += (_, _) =>
        {
            tile.Background = Br("ModHoverBg");
            tile.BorderBrush = Br("ModAccent");
        };
        tile.PointerExited += (_, _) =>
        {
            tile.Background = Br("ModCardBg");
            tile.BorderBrush = Br("ModCardStroke");
        };
        tile.PointerPressed += (s, e) => BeginPress(s, e, m.Id, true);
        tile.PointerMoved += OnPointerMoved;
        tile.PointerReleased += OnPointerReleased;
        tile.PointerCaptureLost += (_, _) => CancelDrag();

        return tile;
    }

    // ── 自己画的拖拽：按下 → 跟手 → 让位 → 松手落位 ────────────────────────

    private void BeginPress(object? sender, PointerPressedEventArgs e, string id, bool fromPreview)
    {
        if (InsideButton(e.Source)) return;             // 小按钮的点击自己处理，别抢
        if (sender is not Control src) return;
        if (_swapping) return;                          // ↑/↓ 正在滑动，等它落位
        if (_flying) return;                            // 落位"收势"还没走完，等它（免得替身卡撞车/残留）

        Log($"按下 {id} 来源={(fromPreview ? "预览" : "模块库")} 行数={_tiles.Count} 设备={e.Pointer.Type}");

        _dragId = id;
        _dragFromPreview = fromPreview;
        _dragging = false;
        _armed = false;
        _holeSlot = -1;
        _hiddenRow = null;
        _dragSrcIndex = fromPreview ? _ids.IndexOf(id) : -1;
        _pressSource = src;
        _heldPointer = e.Pointer;
        _pressInRoot = e.GetPosition(WorkspaceRoot);
        _maxMove = 0;

        // 按下这一刻的滚动位置。拖动结束时一律回到这里 —— 拖一下不该把页面留在别处。
        // ⚠️ 必须在**按下**时记，不能等接管时再记：触摸可能先微微飘了几像素（没到阈值），
        //    那时 ScrollViewer 已经把页面挪走一点了，等接管再记就等于"认下"了这个偏移。
        _pageScrollOffset = PageScroll.Offset.Y;

        var inSrc = e.GetPosition(src);

        // 替身一开始就跟源元素一样大 —— 这样"抠起来"的那一下和卡片严丝合缝，不会错位
        _srcW = src.Bounds.Width;
        _srcH = src.Bounds.Height;
        _grabRatio = new Point(
            _srcW > 1 ? Math.Clamp(inSrc.X / _srcW, 0, 1) : 0.5,
            _srcH > 1 ? Math.Clamp(inSrc.Y / _srcH, 0, 1) : 0.5);

        MeasureRowsTop();

        _isTouch = e.Pointer.Type == PointerType.Touch;

        if (_isTouch)
        {
            // ⚠️ 触摸**先不抢指针**。手指落在卡片上时，人很可能只是想上下滚页面；
            //    这时候抢走指针 + 把滚动锁掉，整页就再也滚不动了（只能在空白处滑）—— 群里反馈过。
            //    先按住、并确认手指定住了，才判定为"想拖卡片"；没定住就撒手，手势原样留给 ScrollViewer。
            HintPress(true);
            _downAt = DateTime.UtcNow;
            _lastMoveAt = _downAt;
            ArmHoldTimer();
            return;
        }

        // 鼠标 / 笔：没有"上下滑页面"这回事，按下就算想拖，保持原来的即时手感
        _armed = true;
        LockScroll();
        e.Pointer.Capture(src);
        e.Handled = true;                              // 别让外层的滚动条抢走
    }

    /// <summary>
    /// 触摸闸门（每 60ms 检查一次）：按够久 + 手指定住，两个条件都满足才接管指针开始拖。
    /// 条件不满足就继续等；手指滑走了（超过 TouchSlop）直接放弃，把手势让给页面滚动。
    /// ⚠️ 这里拿的是**缓存的 Pointer**，并且捕获包在 try 里 ——
    ///    手指在这个瞬间抬起时 Capture 会抛/失败，忽略即可（随后 PointerReleased 会收尾）。
    /// </summary>
    private void OnHoldTick(object? sender, EventArgs e)
    {
        var timer = (DispatcherTimer)sender!;
        if (_dragId is null || _pressSource is null || _armed || _heldPointer is null)
        {
            timer.Stop();
            return;
        }

        if (_maxMove > TouchSlop)
        {
            Log($"触摸闸门：手指已移动 {_maxMove:F0}px -> 判定为滚动，放弃拖 {_dragId}");
            timer.Stop();
            CancelPress();
            return;
        }

        var now = DateTime.UtcNow;
        if ((now - _downAt).TotalMilliseconds < TouchHoldMs) return;              // 按得还不够久

        var still = (now - _lastMoveAt).TotalMilliseconds >= TouchStillMs;
        if (!still && (now - _downAt).TotalMilliseconds < TouchHoldMaxMs) return; // 手指还在动，再等等

        timer.Stop();
        _armed = true;
        LockScroll();

        // ⚠️⚠️ 原版还要调 CancelDirectManipulations() 让 WinUI 的 ScrollViewer 当场松开触点
        //     （DirectManipulation 会反手抢走我们的捕获）。Avalonia 没有 DirectManipulation
        //     这一套，指针一旦被捕获、移动事件就只发给我们，所以这一步在移植版里不存在。
        try { _heldPointer.Capture(_pressSource); } catch { }
        Log($"触摸闸门到点 -> 接管 {_dragId}");
    }

    /// <summary>
    /// 根节点上的指针移动：闸门期间只统计"手指走了多远、是不是已经定住"。
    /// ⚠️ 挂在根上（handledEventsToo）是因为闸门期间我们**还没捕获指针**，
    ///    卡片自己的 PointerMoved 在手指滑出去之后就收不到了。
    /// </summary>
    private void OnRootPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragId is null || !ReferenceEquals(e.Pointer, _heldPointer)) return;
        if (_armed) return;                             // 已接管：后面交给卡片自己的 PointerMoved

        var p = e.GetPosition(WorkspaceRoot);
        var d = Math.Abs(p.X - _pressInRoot.X) + Math.Abs(p.Y - _pressInRoot.Y);
        if (d > _maxMove + StillSlop)                   // 真的动了（忽略触摸抖动）→ 重置"定住"计时
        {
            _maxMove = d;
            _lastMoveAt = DateTime.UtcNow;
        }

        if (_isTouch && _maxMove > TouchSlop) CancelPress();   // 手指滑走了 = 想滚页面，不抢
    }

    /// <summary>放弃这次按下（触摸闸门里判定成滚动、或指针提前抬起）：全部状态复位，不动数据、不碰滚动设置。</summary>
    private void CancelPress()
    {
        _holdTimer?.Stop();
        HintPress(false);
        _dragId = null;
        _dragging = false;
        _armed = false;
        _pressSource = null;
        _heldPointer = null;
        _holeSlot = -1;
        _dragSrcIndex = -1;
        _maxMove = 0;
    }

    /// <summary>按下时的轻反馈：卡片暗一点点，让触摸用户知道"已经按住了"，再等半秒就能拖。</summary>
    private void HintPress(bool on)
    {
        if (_pressSource is null) return;
        _pressSource.Opacity = on ? 0.75 : 1;
    }

    private void ArmHoldTimer()
    {
        _holdTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(GateTickMs) };
        _holdTimer.Tick -= OnHoldTick;                 // 每次重挂，别叠订阅
        _holdTimer.Tick += OnHoldTick;
        _holdTimer.Start();                            // 每 60ms 看一眼"够久了没、手指定住没有"
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragId is null || !ReferenceEquals(e.Pointer, _heldPointer)) return;
        if (!_armed) return;                            // 触摸还没过闸门，等它（这期间页面该滚还能滚）

        var inRoot = e.GetPosition(WorkspaceRoot);
        if (!_dragging)
        {
            if (Math.Abs(inRoot.X - _pressInRoot.X) + Math.Abs(inRoot.Y - _pressInRoot.Y) < DragSlop) return;

            _dragging = true;
            if (_dragFromPreview) HideSourceRow();       // 预览里拿起来的：这一行先收掉，别和跟手替身"变成两个"
            else if (_pressSource is not null) _pressSource.Opacity = 0.45;   // 库里拖出来的：原位只留个淡影
            ShowGhost();
        }

        e.Handled = true;
        _pointerInLayer = e.GetPosition(DragLayer);
        PlaceGhost();                                   // 尺寸动画可能还没跑完，位置交给每帧回调兜住

        var inStrip = e.GetPosition(PreviewStrip);
        var inside = inStrip.X >= 0 && inStrip.Y >= 0
                     && inStrip.X <= PreviewStrip.Bounds.Width && inStrip.Y <= PreviewStrip.Bounds.Height;

        UpdateHole(inside ? SlotFromPointer(e.GetPosition(PreviewPanel).Y) : -1);

        // 进了预览条就收缩成"预览格子"的样子，离开再变回卡片大小 —— 拖到哪儿就是哪儿的样子
        if (!_dragFromPreview) MorphGhost(inside);

        // 从预览里往外拖：提示"松手就移除"
        RemoveHint.IsVisible = !inside && _dragFromPreview;
    }

    /// <summary>
    /// 从预览里把某一行拿起来：这一行自己先收起来（高度归零 + 全透明），屏幕上只留跟手的那张替身。
    /// ⚠️ 用 Height / Opacity 而**不是**折叠（IsVisible=false）—— 折叠会连带丢掉指针捕获
    ///    （捕获点就在这行里面的格子上），拖动当场就断。
    /// ⚠️ 紧接着把各行的让位偏移**不带动画**地设一遍：这行高度归零后，它后面的行在布局上会立刻往上爬一格，
    ///    而空档正好开在它原来的位置、那些行要留在原地 —— 两者抵消。所以拿起来这一下，屏幕上除了
    ///    "多了一张跟着手走的卡"，别的什么都不该动。
    /// </summary>
    private void HideSourceRow()
    {
        if (_dragSrcIndex < 0 || _dragSrcIndex >= _tiles.Count) return;

        _hiddenRow = _tiles[_dragSrcIndex];
        _hiddenRow.Opacity = 0;
        _hiddenRow.Height = 0;

        // 空档就落在它自己原来的位置（行下标 == 可见位置：可见位置只在"排在它后面"的行上才会减一）
        _holeSlot = _dragSrcIndex;
        ApplyRowOffsets(animate: false);
        AnimatePad();
        ShowHole();
    }

    /// <summary>把"拿起来"的那一行放回去（收尾兜底；正常路径随后会整页重建）。</summary>
    private void RestoreHiddenRow()
    {
        if (_hiddenRow is not null)
        {
            _hiddenRow.Height = TileH;
            _hiddenRow.Opacity = 1;
            _hiddenRow = null;
        }
        foreach (var t in _tiles)
        {
            CancelTween(t);
            SetRowShift(t, 0);
        }
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragId is null || !ReferenceEquals(e.Pointer, _heldPointer)) return;

        if (!_armed)
        {
            // 触摸：还没过闸门就抬手了 —— 那是"点了一下"，库里卡片就加进侧边栏
            var tapId = _dragId;
            var tapFromPreview = _dragFromPreview;
            CancelPress();
            if (!tapFromPreview) AddToEnd(tapId);
            return;
        }

        var id = _dragId;
        var fromPreview = _dragFromPreview;
        var dragged = _dragging;

        var inStrip = e.GetPosition(PreviewStrip);
        var inside = inStrip.X >= 0 && inStrip.Y >= 0
                     && inStrip.X <= PreviewStrip.Bounds.Width && inStrip.Y <= PreviewStrip.Bounds.Height;

        // ⚠️ 这一步必须在 EndDrag 之前算：_dragSrcIndex / _rowsTop 都是拖动期间的状态，收尾时会清掉。
        var index = inside
            ? InsertIndexFromSlot(SlotFromPointer(e.GetPosition(PreviewPanel).Y))
            : -1;

        // ⚠️ 拖动过（场上有替身卡）时：先**留着替身** —— 落位收势（SettleGhost）走完才撤它。
        //    不这么做的话，"提起来"的三样装饰（蓝描边 / 投影 / Opacity 0.95）会在收尾那一帧
        //    同时蒸发、底下的卡同时由灰变亮 —— 突变观感不好。
        //    照上游的三步走：① 目标形态先就位 → ② 装饰退场 → ③ 最后才撤替身。
        var keepGhost = dragged && _ghost is not null;

        // ⚠️ 释放捕获会**同步**触发 PointerCaptureLost → 我们的处理器会去 CancelDrag()，
        //    那里面又 Refresh() 重建列表 —— 等于在收尾到一半时把列表换掉，后面的 MoveTo 踩在新建的对象上。
        //    用 _ending 把这段圈起来：自己收尾的时候，CaptureLost 不参与。
        //    （原版 ReleasePointerCapture → Avalonia 的 Pointer.Capture(null)。）
        _ending = true;
        try { e.Pointer.Capture(null); } catch { }
        _ending = false;
        EndDrag(keepGhost: keepGhost);

        // ① 目标形态先就位（此刻替身还完整盖在上面，看不出底下换了什么）
        if (!dragged)
        {
            HideGhost();
            if (!fromPreview) AddToEnd(id);             // 没拖动 = 点了一下 → 加到末尾
            return;
        }

        if (inside && index >= 0)
        {
            MoveTo(id, index);
        }
        else if (fromPreview)
        {
            _ids.Remove(id);                            // 拖出预览 = 移除
            Save();
            Refresh();
        }
        else
        {
            Refresh();                                  // 从库里拖到空处：当没干（顺手把视觉复原）
        }

        // ② ③ 才让"提起来"的装饰退场，走完再撤替身（撤的时候两者已经长得一模一样）
        if (keepGhost) SettleGhost(HideGhost);
        else HideGhost();
    }

    /// <summary>拖到一半被系统打断（触点被抢、窗口失焦…）：收拾干净，不动数据。</summary>
    private void CancelDrag()
    {
        if (_dragId is null || _ending) return;
        Log($"拖动被打断（{_dragId}）—— 滚动锁扣到手指抬起");
        var midDrag = _dragging;
        EndDrag(keepScrollLocked: midDrag);
        if (midDrag) _latchScroll = true;
        Refresh();
    }

    private void EndDrag(bool keepScrollLocked = false, bool keepGhost = false)
    {
        _holdTimer?.Stop();
        HintPress(false);
        if (!keepGhost) HideGhost();                    // keepGhost：留着替身做"落位收势"（见 SettleGhost）
        HideHole();
        RestoreHiddenRow();
        RemoveHint.IsVisible = false;
        if (_pressSource is not null) _pressSource.Opacity = 1;

        if (_armed)
        {
            if (keepScrollLocked)
            {
                // ⚠️ 这时候**不能**放心把页面交给外层滚动：Avalonia 没有 WinUI 那套
                //    DirectManipulation 攒位移的问题，但"拖完顺手跳一下"同样不该有 ——
                //    所以只把页面钉回按下时的位置，锁留着，等手指抬起再放。
                RestorePageScrollOffset();
            }
            else
            {
                UnlockScroll();
            }
        }

        _dragId = null;
        _dragging = false;
        _armed = false;
        _pressSource = null;
        _heldPointer = null;
        _holeSlot = -1;
        _dragSrcIndex = -1;
        _maxMove = 0;
    }

    /// <summary>把空档合上（收尾兜底；正常路径随后整页重建）。</summary>
    private void HideHole()
    {
        _holeSlot = -1;
        if (_hole is not null) FadeElement(_hole, 0, 90);
        AnimatePad();
    }

    /// <summary>
    /// 拖的时候把整页滚动锁掉：不然触摸拖拽会被外层 ScrollViewer 当"滚动"处理，整页跟着跑。
    /// ⚠️ Avalonia 没有 WinUI 的 ScrollMode.Disabled / DirectManipulation ——
    ///    指针被我们捕获之后，移动事件就不再发给 ScrollViewer，等效于"滚动锁"。
    ///    所以这里什么都不用改，只保留方法（语义锚点：调用点不变）。
    /// </summary>
    private void LockScroll()
    {
    }

    /// <summary>
    /// 把页面滚动位置钉回"按下时"记录的位置。
    /// ⛔ 只写有限值：NaN/Infinity 写进 ScrollViewer.Offset 会让 Avalonia 的 CoerceOffset
    ///    与双向绑定互相触发、直接把栈跑爆（2026-10-18 崩溃 0xc00000fd）。这里顺手挡一道。
    /// </summary>
    private void RestorePageScrollOffset()
    {
        var x = PageScroll.Offset.X;
        if (!double.IsFinite(x)) x = 0;
        var y = _pageScrollOffset;
        if (!double.IsFinite(y)) y = 0;
        PageScroll.Offset = new Vector(x, y);
    }
    private void UnlockScroll()
    {
        _latchScroll = false;
        RestorePageScrollOffset();
    }

    private void OnRootPointerReleased(object? sender, PointerReleasedEventArgs e) => ReleaseScrollLatch();

    private void OnRootPointerPressed(object? sender, PointerPressedEventArgs e) => ReleaseScrollLatch();

    /// <summary>把"扣住的滚动锁"放开（手指抬起、或又开始了一次新操作）。</summary>
    private void ReleaseScrollLatch()
    {
        if (!_latchScroll) return;
        Log("手指抬起 -> 放开滚动锁");
        UnlockScroll();
    }

    // ── 跟手的那张"替身卡片" ──────────────────────────────────────────────
    //
    // 它有两层内容（库卡片样式 / 预览格子样式）叠在一起，靠透明度交叉切换：
    // 从库里拖出来时是卡片大小、卡片样子；拖进预览条就一边缩小一边换成格子样子。
    // 位置**不是**在移动事件里算的 —— 尺寸是动画在改，移动事件频率又和尺寸动画无关，
    // 两边各算各的就会差一帧、看起来就是"错位"。统一放到每帧回调里算，永远对齐。

    private void ShowGhost()
    {
        if (_dragId is null || SidebarModules.Find(_dragId) is not { } m) return;

        // 从预览里拖出来：本来就是格子体积；从库里拖：先用卡片的真实体积
        _ghostTileMode = _dragFromPreview;
        var w = _ghostTileMode ? TileW : (_srcW > 1 ? _srcW : TileW);
        var h = _ghostTileMode ? TileH : (_srcH > 1 ? _srcH : TileH);

        _ghostCard = GhostCardContent(m);
        _ghostTile = GhostTileContent(m);
        _ghostCard.Opacity = _ghostTileMode ? 0 : 1;
        _ghostTile.Opacity = _ghostTileMode ? 1 : 0;

        var layers = new Grid();
        layers.Children.Add(_ghostCard);
        layers.Children.Add(_ghostTile);

        var ghost = new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(8),
            Background = Br("ModCardBg"),
            BorderBrush = Br("ModAccent"),
            BorderThickness = new Thickness(1.5),
            Opacity = 0.95,
            Child = layers,
            // ⚠️ 原版是 ThemeShadow + Translation(0,0,32)（WinUI 合成器的 3D 投影）；
            //    Avalonia 用 BoxShadow 还原同一观感（向上浮起的投影）。
            BoxShadow = new BoxShadows(new BoxShadow { OffsetY = 8, Blur = 24, Color = Color.FromArgb(60, 0, 0, 0) }),
        };

        _ghost = ghost;
        DragLayer.Children.Add(ghost);
        HookGhostFrame();
        PlaceGhost();
    }

    /// <summary>ghost 里的"库卡片"层（横排：图标 + 名称 / 说明）。</summary>
    private Control GhostCardContent(SidebarModule m)
    {
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = m.Name,
            FontSize = 14.5,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Br("ModText")
        });
        text.Children.Add(new TextBlock
        {
            Text = m.Hint,
            FontSize = 11.5,
            Opacity = 0.65,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Br("ModTextDim")
        });

        // ⚠️ 原版 ColumnSpacing=12 → 文本列自带 12 的左边距
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        grid.Children.Add(new FontIcon
        {
            Glyph = m.Glyph,
            FontSize = 20,
            VerticalAlignment = VerticalAlignment.Center
        });
        text.Margin = new Thickness(12, 0, 0, 0);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        return grid;
    }

    /// <summary>ghost 里的"预览格子"层（竖排：图标 + 短名，跟真侧边栏一个模样）。</summary>
    private Control GhostTileContent(SidebarModule m)
    {
        var content = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        content.Children.Add(new FontIcon
        {
            Glyph = m.Glyph,
            FontSize = 19,
            HorizontalAlignment = HorizontalAlignment.Center
        });
        content.Children.Add(new TextBlock
        {
            Text = m.ShortName,
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = Br("ModText")
        });
        return content;
    }

    /// <summary>
    /// 把 ghost 在「库卡片尺寸」和「预览格子尺寸」之间平滑过渡（进/出预览条时切）。
    /// ⚠️ 原版是 Storyboard + DoubleAnimation（依赖动画）；Avalonia 没有 Storyboard，
    ///    尺寸/透明度动画统一并进本页自己的补间引擎（时长、缓动照搬）。
    /// </summary>
    private void MorphGhost(bool toTile)
    {
        if (_ghost is null || _ghostTileMode == toTile) return;
        _ghostTileMode = toTile;

        var fromW = _ghost.Width;
        var fromH = _ghost.Height;
        var toW = toTile ? TileW : (_srcW > 1 ? _srcW : TileW);
        var toH = toTile ? TileH : (_srcH > 1 ? _srcH : TileH);

        Tween01(_ghost, MorphMs, easeInOut: false, p =>
        {
            if (_ghost is null) return;
            _ghost.Width = fromW + (toW - fromW) * p;
            _ghost.Height = fromH + (toH - fromH) * p;
        });

        if (_ghostCard is not null) FadeElement(_ghostCard, toTile ? 0 : 1, MorphMs / 2);
        if (_ghostTile is not null) FadeElement(_ghostTile, toTile ? 1 : 0, MorphMs / 2);
    }

    private void HookGhostFrame()
    {
        if (_ghostFrameHooked) return;
        // ⚠️ 原版挂 CompositionTarget.Rendering（WinUI 合成器的每帧回调）；
        //    Avalonia 里等价的公开入口不稳定，用 15ms 的 DispatcherTimer 兜住（≈60fps，与补间同款）。
        _ghostFrameTick ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
        _ghostFrameTick.Tick -= OnGhostFrame;
        _ghostFrameTick.Tick += OnGhostFrame;
        _ghostFrameTick.Start();
        _ghostFrameHooked = true;
    }

    private void UnhookGhostFrame()
    {
        if (!_ghostFrameHooked) return;
        _ghostFrameTick?.Stop();
        _ghostFrameHooked = false;
    }

    /// <summary>
    /// 每帧把 ghost 摆到"指针减去抓点比例"的位置。
    /// ⚠️ 用 Bounds（布局后的真值），不是 Width —— 后者是动画的目标值，
    ///    在 150ms 的收缩过程里读它，位置会和看得见的尺寸对不上，又变成错位。
    ///    （原版读 ActualWidth / ActualHeight；Avalonia 的对应物是 Bounds.Width / Bounds.Height。）
    /// </summary>
    private void OnGhostFrame(object? sender, EventArgs e) => PlaceGhost();

    private void PlaceGhost()
    {
        if (_ghost is null) return;
        var w = _ghost.Bounds.Width > 0.5 ? _ghost.Bounds.Width : _ghost.Width;
        var h = _ghost.Bounds.Height > 0.5 ? _ghost.Bounds.Height : _ghost.Height;
        Canvas.SetLeft(_ghost, _pointerInLayer.X - _grabRatio.X * w);
        Canvas.SetTop(_ghost, _pointerInLayer.Y - _grabRatio.Y * h);
    }

    private void HideGhost()
    {
        UnhookGhostFrame();
        if (_ghost is null) return;
        DragLayer.Children.Remove(_ghost);
        _ghost = null;
        _ghostCard = null;
        _ghostTile = null;
    }

    /// <summary>
    /// 落位后的"收势"：把提起来的那几样装饰退场（透明度补满 + 可选的"轻落一下"收缩），
    /// 走完才把替身撤掉。
    ///
    /// 为什么要有这一步：落位若是一帧里 <c>HideGhost()</c> + <c>Refresh()</c>
    /// 直接交接 —— "提起来"的三样标记（蓝描边 1.5px、投影、Opacity 0.95）在**一帧之内**同时蒸发，
    /// 底下的卡同时由灰变亮，就是那下突变。拆成"先就位、再收势、最后撤替身"三步才干净。
    ///
    /// ⚠️「轻落一下」（「动画方案」选了它才有）：替身先轻微下沉再缓出复位。
    ///    选了「平滑收势」时 <see cref="_dropDip"/> 就是 1.0，整段跳过 —— 别起一个原地不动的动画白占资源。
    /// ⚠️ 上游这段走 Composition 的关键帧动画（Scale.X/Y 上挂着 PopGhost 的动画，基础值会被盖住）；
    ///    本仓库的替身没有 Composition 那层浮起动画，直接用 RenderTransform 缩放即可，观感一致。
    /// ⚠️ 纯装饰：一律 try/catch —— 坏了顶多收势不好看，绝不能影响交接。
    /// </summary>
    private void SettleGhost(Action done)
    {
        if (_ghost is not { } g) { done(); return; }

        UnhookGhostFrame();                 // 别再让它每帧跟着指针摆 —— 就定在松手那一格收势
        _flying = true;                     // 收势期间挡住新的按下（见 BeginPress）

        var fromOpacity = g.Opacity;

        StartTween(g, t =>
        {
            try
            {
                g.Opacity = fromOpacity + (1.0 - fromOpacity) * t;

                // 「轻落一下」：0 → 最低点（压下去）→ 缓出复位（尾巴长）
                if (_dropDip < 0.999)
                {
                    var scale = t < DipAt
                        ? 1.0 + (_dropDip - 1.0) * (t / DipAt)
                        : _dropDip + (1.0 - _dropDip) * EaseOutCubic((t - DipAt) / (1 - DipAt));
                    g.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
                    g.RenderTransform = new ScaleTransform(scale, scale);
                }
            }
            catch { /* 纯装饰 */ }
        }, 0, 1, SettleMs, easeInOut: false, done: () =>
        {
            _flying = false;                // ⚠️ 闸门等替身真的收掉再解
            done();
        });
    }

    // ── 让位：行不动位，靠每行自己的偏移；空档画在浮层上 ──────────────────────
    //
    // 两套坐标，别混：
    //   · 「行下标 k」= _tiles / _ids 里的下标 —— 整个拖动过程中**始终不变**（只有落位时才改 _ids）
    //   · 「可见位置 v」= 把被拿起来的那一行摘掉之后重新数的位置
    // 某一行的让位偏移 = 空档在它上面（v >= 空档位置）就往下退一格，否则不动。
    //
    // ⚠️ 为什么不把空档做成 StackPanel 里的一个元素（老做法）：那样空档每跨过一行，那一行是被**布局**
    //    瞬间顶走的，没有中间过程 —— 用户看到的就是"截屏自己突变到上面去了"。

    /// <summary>可见行的个数（被拿起来的那一行不算）。</summary>
    private int VisibleCount => _tiles.Count - (_dragSrcIndex >= 0 ? 1 : 0);

    /// <summary>行下标 → 可见位置。</summary>
    private int VisibleIndex(int k) => _dragSrcIndex >= 0 && k > _dragSrcIndex ? k - 1 : k;

    /// <summary>这一行该偏移多少：正数 = 往下退。</summary>
    /// <remarks>
    /// 被拿起来那一行的高度已经归零，所以**布局自己就把它后面的行往上收了一格**，
    /// 这里只需要再加"空档造成的下退"。别再补一次"往上" —— 那会和布局的收拢重复掉落。
    /// </remarks>
    private double RowOffset(int k) =>
        _holeSlot >= 0 && VisibleIndex(k) >= _holeSlot ? GapDip : 0;

    /// <summary>把所有行挪到当前让位状态该在的位置。animate=false 用于"刚拿起来"那一下（必须瞬时就位）。</summary>
    private void ApplyRowOffsets(bool animate)
    {
        for (var k = 0; k < _tiles.Count; k++)
        {
            if (k == _dragSrcIndex) continue;           // 被拿起来那行正跟手，不参与让位
            SlideRow(_tiles[k], RowOffset(k), animate);
        }
    }

    /// <summary>
    /// 指针落在第几个可见位置（0 = 第一行上面，VisibleCount = 最后一行下面）。
    /// 行高固定 56、行距 3，所以直接按格子推 —— 不去量每行的实际位置：量出来的位置带着它自己的让位偏移，
    /// 那正是老写法"落点忽上忽下"的来源。
    /// </summary>
    private int SlotFromPointer(double yInPanel)
    {
        for (var v = 0; v < VisibleCount; v++)
        {
            if (yInPanel < _rowsTop + v * GapDip + TileH / 2) return v;
        }
        return VisibleCount;
    }

    /// <summary>可见位置 → 插回 _ids 的下标（被拿起来的那一行自己占着一个下标，要跳过去）。</summary>
    private int InsertIndexFromSlot(int slot) =>
        slot + (_dragSrcIndex >= 0 && slot >= _dragSrcIndex ? 1 : 0);

    /// <summary>量第一行在 PreviewPanel 里的 Y —— 空档画在哪儿、指针落在第几格，都靠它。</summary>
    private void MeasureRowsTop()
    {
        _rowsTop = 0;
        if (PreviewPanel.Children.Count <= 1) return;
        if (PreviewPanel.Children[1] is not Control first) return;
        // ⚠️ Avalonia 的 TransformToVisual 返回可空 Matrix?（两元素不同树时为 null）：
        //    用它把原点变换过去取 Y。
        _rowsTop = first.TransformToVisual(PreviewPanel)?.Transform(new Point(0, 0)).Y ?? 0;
    }

    /// <summary>
    /// 空档挪到第 slot 个可见位置（-1 = 合上，例如指针拖出了预览条）。
    /// ⚠️ 传进来的必须是**可见位置**，别直接塞行下标。
    /// </summary>
    private void UpdateHole(int slot)
    {
        if (slot == _holeSlot) return;
        _holeSlot = slot;
        Log($"空档 -> {slot}（可见 {VisibleCount} 行 / 整体 {_tiles.Count} 行）");

        ApplyRowOffsets(animate: true);
        AnimatePad();
        ShowHole();
    }

    /// <summary>空档提示框：跟行一样大小，画在浮层上（在行的下面一层）。</summary>
    private void ShowHole()
    {
        if (_holeSlot < 0)
        {
            if (_hole is not null) FadeElement(_hole, 0, 110);
            return;
        }

        if (_hole is null)
        {
            _hole = new Border
            {
                Width = TileW,
                Height = TileH,
                CornerRadius = new CornerRadius(6),
                Background = Br("ModHoverBg"),
                BorderBrush = Br("ModAccent"),
                BorderThickness = new Thickness(1),
                Opacity = 0
            };
            HoleLayer.Children.Add(_hole);
        }

        // 位置是**瞬时**换的：空档换格时，被跨过的那一行正好滑过来把它盖住、再露出来，
        // 看着就是"缝被填上、又在下一格重新裂开"。给空档自己也做滑动，反而会和行的动画对不齐。
        Canvas.SetLeft(_hole, 0);
        Canvas.SetTop(_hole, _rowsTop + _holeSlot * GapDip);
        FadeElement(_hole, 1, 110);
    }

    /// <summary>末尾垫片：空档打开时补一格高度（预览条跟着变长），合上时收回去。</summary>
    private void AnimatePad()
    {
        if (_pad is not { } pad) return;
        var to = _holeSlot >= 0 ? GapDip : 0;
        if (Math.Abs(pad.Height - to) < 0.5) return;
        var from = pad.Height;
        Tween01(pad, SlotMs, easeInOut: false, p => pad.Height = from + (to - from) * p);
    }

    // ── 位移补间：自己按帧插值（别改回 TranslateTransform） ─────────────────
    //
    // 为什么行位移没法用动画、只能这样一帧一帧算：**见下面 <see cref="RowShift"/> 的注释** ——
    // 真正的自变量是"位移有没有到达自身高度"，到达了就整片不重画。
    // 所以行位移只能改 Margin，而 Margin 是布局属性，没有对应的 Animation 类型，只能自己插值。
    //
    // ⚠️ 别重走这两次误判（2026-09-29 各浪费一轮）：
    //    ① 以为"漏了 EnableDependentAnimation"；② 以为"照抄 MainWindow.PlaySheetAnimation 的写法就行"。
    //    两次的依赖属性值都在逐帧正常变化，屏幕却一动不动。
    // （移植版里尺寸 / 透明度动画也统一走这套补间 —— Avalonia 没有 Storyboard，见 MorphGhost 的注释。）

    private sealed class SlideTween
    {
        public object Key = null!;              // 补间的归属（通常是控件本身）；同 key 的新补间顶掉旧的
        public Action<double> Apply = _ => { };
        public double From;
        public double To;
        public int Ms;
        public long StartMs;
        public bool EaseInOut;
        public Action? Done;
    }

    private static readonly List<SlideTween> _tweens = new();
    private static DispatcherTimer? _tweenTick;
    private static DispatcherTimer? _ghostFrameTick;

    /// <summary>
    /// 读 / 写一行的让位偏移。
    ///
    /// ⚠️⚠️ **偏移走 Margin，不走 RenderTransform**（2026-09-29 实测，这条是整件事的根）：
    ///    只要用 <c>TranslateTransform.Y</c> 把一行挪到"整个离开它自己那一格"（我们的让位恰好就是挪一格 = 59 = 行高 + 间距），
    ///    在 WinUI 3 上这行就**整片不再重画** —— 依赖属性的值是对的（TransformToVisual 读出来分毫不差），
    ///    但屏幕上一片空白。用户看到的就是「一旦我下滑，剩下的组件全部划消失了」。
    ///    对照实验（同一帧、同一数值 30）：走 RenderTransform 但没离开格子的两行**画得出来**；
    ///    整格离开的两行**完全看不到**。改成 Margin 就正常 —— 它是布局属性，走的是和 Height 同一条必然重画的路径。
    ///    负的 Bottom 刚好把 Top 顶掉，所以这一行总占高不变、后面的行不会被顶走。
    ///    （Avalonia 的布局也是 Margin 驱动，同一招照搬。）
    /// </summary>
    private static double RowShift(Control row) => row.Margin.Top;

    private static void SetRowShift(Control row, double v)
    {
        row.Margin = new Thickness(0, v, 0, -v);
    }

    /// <summary>把行挪到目标偏移。animate=false 直接落值（用于"刚拿起来"那一下）。</summary>
    private void SlideRow(Control row, double to, bool animate)
    {
        if (!animate)
        {
            CancelTween(row);
            SetRowShift(row, to);
            return;
        }

        var from = RowShift(row);
        if (Math.Abs(from - to) < 0.5) return;

        StartTween(row, v => SetRowShift(row, v), from, to, SlotMs, easeInOut: false, done: null);
    }

    /// <summary>0→1 的归一化补间（尺寸 / 透明度 / 垫片高度都用它）。</summary>
    private static void Tween01(object key, int ms, bool easeInOut, Action<double> apply) =>
        StartTween(key, apply, 0, 1, ms, easeInOut, null);

    /// <summary>起一个补间。同一 key 上已有的补间被顶掉（后发制人）。</summary>
    private static void StartTween(object key, Action<double> apply, double from, double to, int ms,
                                   bool easeInOut, Action? done)
    {
        CancelTween(key);
        _tweens.Add(new SlideTween
        {
            Key = key,
            Apply = apply,
            From = from,
            To = to,
            Ms = ms,
            StartMs = Environment.TickCount64,
            EaseInOut = easeInOut,
            Done = done
        });
        EnsureTweenTick();
    }

    private static void CancelTween(object key)
    {
        for (var i = _tweens.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(_tweens[i].Key, key)) _tweens.RemoveAt(i);
        }
    }

    private static void EnsureTweenTick()
    {
        if (_tweenTick is null)
        {
            _tweenTick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
            _tweenTick.Tick += (_, _) => StepTweens();
        }
        if (!_tweenTick.IsEnabled) _tweenTick.Start();
    }

    private static void StepTweens()
    {
        for (var i = _tweens.Count - 1; i >= 0; i--)
        {
            var tw = _tweens[i];
            var p = tw.Ms <= 0 ? 1 : Math.Min(1, (Environment.TickCount64 - tw.StartMs) / (double)tw.Ms);
            var e = tw.EaseInOut ? EaseInOutCubic(p) : EaseOutCubic(p);
            tw.Apply(tw.From + (tw.To - tw.From) * e);

            if (p >= 1)
            {
                _tweens.RemoveAt(i);
                tw.Done?.Invoke();      // ⚠️ 放在移除之后：回调里可能 Refresh()（整列表换掉）
            }
        }
        if (_tweens.Count == 0) _tweenTick?.Stop();
    }

    private static double EaseOutCubic(double p) => 1 - Math.Pow(1 - p, 3);

    private static double EaseInOutCubic(double p) =>
        p < 0.5 ? 4 * p * p * p : 1 - Math.Pow(-2 * p + 2, 3) / 2;

    /// <summary>
    /// 透明度淡入淡出（原版 Storyboard + FillBehavior.Stop 的等价物）：
    /// 先把基准值写成目标值，再用补间从旧值滑过去，动画结束正好落在基准值上。
    /// </summary>
    private static void FadeElement(Control el, double to, int ms)
    {
        if (Math.Abs(el.Opacity - to) < 0.01) return;
        var from = el.Opacity;
        el.Opacity = to;                                // 基准值 = 目标值：动画跑完自动交还给它
        Tween01(el, ms, easeInOut: false, p => el.Opacity = from + (to - from) * p);
    }

    /// <summary>指针是不是按在某个可点控件上（那些小按钮要自己处理点击，别被拖拽抢走）。
    /// ⚠️ Avalonia 11 没有 WinUI 的 ButtonBase 基类可用，这里枚举预览里实际会用到的可点控件。</summary>
    private static bool InsideButton(object? src)
    {
        var d = src as Visual;
        while (d is not null)
        {
            // 原版判 ButtonBase；Avalonia 里等价覆盖：Button（操作按钮）+ ToggleSwitch（底部五颗开关）
            if (d is Button or ToggleSwitch) return true;
            d = d.GetVisualParent();
        }
        return false;
    }

    /// <summary>拖拽过程的流水账（出问题看 %LOCALAPPDATA%\ClassSoftwareHub\layout.log）。</summary>
    private void Log(string text)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClassSoftwareHub");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "layout.log"),
                $"[{DateTime.Now:HH:mm:ss.fff}] {text}{Environment.NewLine}");
        }
        catch
        {
            // 日志写不进去就算了
        }
    }

    private void MoveTo(string id, int index)
    {
        var from = _ids.IndexOf(id);
        if (from >= 0)
        {
            if (from < index) index--;                  // 先摘后插，位置要减一
            _ids.RemoveAt(from);
        }

        index = Math.Clamp(index, 0, _ids.Count);
        _ids.Insert(index, id);
        Save();
        Refresh();
    }

    // ── 格子上的小操作 ───────────────────────────────────────────────────

    private void Remove_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string id) return;
        if (_ids.Remove(id)) { Save(); Refresh(); }
    }

    private void MoveUp_Click(object? sender, RoutedEventArgs e) => Move(sender, -1);

    private void MoveDown_Click(object? sender, RoutedEventArgs e) => Move(sender, +1);

    private void Move(object? sender, int delta)
    {
        if (sender is not Button b || b.Tag is not string id) return;
        var i = _ids.IndexOf(id);
        if (i < 0) return;
        var j = i + delta;
        if (j < 0 || j >= _ids.Count) return;

        AnimateSwap(i, j);
    }

    /// <summary>
    /// ↑ / ↓ 点一下：两行**同时反向滑一格**，滑完再落盘重建。
    ///
    /// ⚠️ 只做滑动 —— **不压透明度、不缩小**（老写法在中间把被点的那行压到 0.72、缩到 0.94）。
    ///    两行是朝相反方向滑开的（一个 +59、一个 −59），中途根本不会重合，
    ///    那两个原本用来"区分两张卡"的动作没有意义，反而让被点的那行在中点那一刻看着快没了
    ///    —— 用户 2026-09-29 反馈的"缩小了一下，移到一半就消失了"就是它。
    /// ⚠️ 被点的那行抬到上层（ZIndex）：万一真和谁重叠，也该是"手上这张"在上面。
    /// </summary>
    private void AnimateSwap(int i, int j)
    {
        if (_swapping) return;
        if (i == j || i < 0 || j < 0 || i >= _tiles.Count || j >= _tiles.Count) return;
        if (_dragId is not null || _holeSlot >= 0) return;      // 正在拖的时候别叠交换动画

        var mover = _tiles[i];          // 用户点的那一行
        var other = _tiles[j];
        var dy = (j - i) * GapDip;      // 相邻两行 = 59

        SlideRow(mover, 0, animate: false);     // 起点归零，同时把可能还挂着的补间收掉
        SlideRow(other, 0, animate: false);
        mover.ZIndex = 1;
        _swapping = true;

        var left = 2;
        void Finish()
        {
            if (--left > 0) return;
            (_ids[i], _ids[j]) = (_ids[j], _ids[i]);
            Refresh();          // 先重建：新行没有偏移，静态位置就是动画终点，看不出接缝
            mover.ZIndex = 0;
            _swapping = false;
            Save();
        }

        StartTween(mover, v => SetRowShift(mover, v), 0, dy, SwapMs, easeInOut: true, done: Finish);
        StartTween(other, v => SetRowShift(other, v), 0, -dy, SwapMs, easeInOut: true, done: Finish);
    }

    private void ResetDefault_Click(object? sender, RoutedEventArgs e)
    {
        _ids.Clear();
        _ids.AddRange(SidebarModules.DefaultIds);
        Save();
        Refresh();
    }

    private void ToggleSidebar_Click(object? sender, RoutedEventArgs e)
    {
        if (ToolSidebarWindow.IsSidebarVisible) ToolSidebarWindow.HideSidebar();
        else ToolSidebarWindow.ShowSidebar();
        Refresh();
    }

    /// <summary>
    /// 侧边栏底部那排按钮里**某一颗**的显示开关（收起 / 常驻 / 位置复原 / 隐藏 / 打开应用，五颗各自一个）。
    /// 落设置后立刻让真侧边栏重排 —— 竖条的高矮、横条（贴上/下边）的宽窄都跟着**可见颗数**变
    /// （见 <c>ToolSidebarWindow.PlannedSize</c>）。
    /// ⚠️ 原版 ToggleSwitch.IsOn → Avalonia 的 ToggleSwitch.IsChecked（bool?）。
    /// </summary>

    // ── 常用工具 / 侧边栏开关 ─────────────────────────────────────────────
    // 2026-10-07 从「设置 → 常用工具」整块搬来（上游 2026-10-01 的改动：浮窗置顶 / 屏幕边缘侧边栏 /
    // 放置模式 / 贴哪条边）。逻辑原样保留，只把"加载中"的守卫从设置页的 _loading 换成这一页的 _toolSync。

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

        // 右下角那颗按钮跟这个开关说的是同一件事（都看 SidebarEnabled），跟着换字
        if (SidebarButton is not null)
            SidebarButton.Content = ToolSidebarWindow.IsSidebarVisible ? "隐藏侧边栏" : "显示侧边栏";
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
    /// 按钮文案在**建按钮时**就写进去了，所以这里只能重建侧边栏（ApplySetting）让新文案生效。
    /// </summary>
    private void LongLabelSwitch_Toggled(object? sender, RoutedEventArgs e)
    {
        if (_toolSync) return;
        App.Settings.Current.SidebarLongLabels = LongLabelSwitch.IsChecked == true;
        App.Settings.Save();
        ToolSidebarWindow.ApplySetting();
    }

    // ── 侧边栏放置模式 / 贴在哪条边 ───────────────────────────────────────
    // 这两项本质是"多个互斥选项里选一个"，跟「颜色模式」「更新通道」同类，
    // 一律做成下拉；不做成一排单选按钮（会把 Header 和控件挤到卡片两端，中间空出一大片）。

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

    // ── 动画方案（2026-10-01：两种落位收尾都挺好，留给用户自己挑） ──────────

    /// <summary>「动画方案」的取值 → 落位收缩幅度。认不出的值一律当「轻落一下」。</summary>
    private static double DropDipScale(string? style) => style == "plain" ? 1.0 : DipScale;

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

    // ── 侧边栏样式（2026-10-11：展开 / 收起各留两套外观）───────────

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

    // ── 大小样式（2026-10-18 自上游 1.2.0 移植） ──────────────────────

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

    // ── 收起条长度（2026-10-17 用户要求"再加个长短调整功能"）────────────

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

    // ── 展开面板高度 / 自适应高度（2026-10-18 上游；2026-10-22 移植） ──────────────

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

    // ── 收起时离屏幕边缘（2026-10-11 上游；2026-10-22 移植） ──────────────────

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

    // ── 关机方式 ──────────────────────

    /// <summary>「侧边布局 → 关机方式」切换：手动关机（滑动关机）／直接关机。</summary>
    private void ShutdownMode_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_toolSync) return;
        if (ShutdownModeCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string mode) return;

        App.Settings.Current.ShutdownMode = mode;
        App.Settings.Save();
    }

    // ── 截图（2026-10-07 整组从「设置」页搬来，逻辑原样） ────────────────
    // 守卫从设置页那套 _loading 换成 _toolSync：这页的"回声"闸门就这一个。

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

    // ── 网格列数 / 布局切换 / 快捷按钮（2026-11-29）────────────────────

    private static readonly (string Id, string Name)[] QuickActions =
    {
        ("fold", "收起"), ("pin", "常驻"), ("hide", "隐藏"), ("openapp", "打开应用"),
        ("shutdown", "关机"), ("lock", "锁定"), ("restart", "重启"),
    };

    /// <summary>候选 = 固定动作 + 侧栏里的所有模块（2026-11-29：用户要能加任意组件）。</summary>
    private static IEnumerable<(string Id, string Name)> QuickCandidates()
    {
        foreach (var a in QuickActions) yield return a;
        foreach (var m in Data.SidebarModules.All)
            yield return (m.Id, Data.SidebarModule.LabelOf(m));
    }

    private bool _quickUiReady;

    private void GridCols_ValueChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (!_quickUiReady || GridColsBox is null) return;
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
    /// 快捷入口改成"点开弹窗选"（2026-11-29）：这里只刷新一句摘要。
    /// </summary>
    private void OnPageSizeChanged(object? sender, SizeChangedEventArgs e) => BuildLibrary();


    // ── 「侧边栏底部按钮」改成所有组件都能加（2026-11-29）──────────────
    // 数据源和快捷行是同一份 SidebarQuickButtons：这里勾上就等于加到快捷行，取消就移出。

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
                    Background = Br("ModCardBg"),
                    BorderBrush = Br("ModCardStroke"),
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
        App.Settings.Current.SidebarQuickButtons = string.Join(",", ordered);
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
                        card.Background = on ? Br("ModCardBg") : Brushes.Transparent;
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
                App.Settings.Current.SidebarQuickButtons = string.Join(",", ordered);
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
            Background = on ? Br("ModCardBg") : Brushes.Transparent,
            BorderBrush = Br("ModCardStroke"),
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
        App.Settings.Current.SidebarQuickButtons = string.Join(",", ordered);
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

    private static (string Glyph, string Name, string Id) QuickButtonSpecForPreview(string id)
        => id switch
        {
            "fold" => ("‹", "收起", id),
            "pin" => ("⊕", "常驻", id),
            "hide" => ("⊘", "隐藏", id),
            "openapp" => ("⌂", "打开应用", id),
            "shutdown" => ("⏻", "关机", id),
            "lock" => ("🔒", "锁定", id),
            "restart" => ("↻", "重启", id),
            _ => ("·", "", id),
        };

}
