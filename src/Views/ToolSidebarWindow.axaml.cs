using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Rendering;
using Avalonia.Styling;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// 屏幕边缘侧边栏：贴在屏幕的某一条边上（上下左右都能放）。
/// 全屏放 PPT / 视频时够不到任务栏，从边上点一下就能用工具。
///   · 收起 = **两套样式**：grip 圆角抓手（20×110，紧凑 12×72）｜ line 细竖线（窗口缩成 6×220 的圆角细线）。
///     都是"点一下展开"，按住可自由拖动，松手后吸附到最近的屏幕边缘（见 <see cref="Strip_PointerMoved"/>）。
///   · 展开 = **两套样式**：classic 工具竖排列表 + 底排五颗（原版）｜
///     grid 图标网格（4 列一页 + 分页点）+ 快捷设置行。见 <see cref="SyncStyleViews"/>。
/// 位置（贴哪条边）会记在设置里；沿边位置同样记忆（松手落盘、启动恢复，见 <see cref="_liveRatio"/>）；
/// 「位置复原」= 回到右边的居中位置。
/// 置顶、不进任务栏、无标题栏、不能缩放/最大化/最小化。
///
/// **左右两边可以同时显示**（设置里选「左右两边」= <c>SidebarEdge</c> 为 "both"）。
/// 所以它不再是个单例 —— 见 <see cref="_pool"/>：一条边一个实例，设置里的 "both" 会被拆成 left + right 两条。
/// 两条在拖动过程中靠内存里的 <see cref="_liveRatio"/> 保持上下位置一致；拖任意一条时对面实时跟随（<see cref="FollowPartner"/>）。
/// 上边 / 下边**只有单条**。
///
/// 两种模式（<c>SidebarMode</c>）——
///   · <c>dock</c> 贴靠模式：**只贴左右两条边**（可选「左右两边」同时显示两条），沿边位置拖动时内存联动
///     （<see cref="_liveRatio"/>）；上/下边**不归它管**。
///   · <c>free</c> 自由模式：**四条边都能吸**（左/右/上/下），贴哪条边存 <c>SidebarFreeEdge</c>，
///     贴上/下边时是横条。它**不是**"浮在屏幕中间不吸边"—— 侧边栏永远吸在某条边上。
/// 两种模式走的是**同一套**实例池与吸附逻辑（<see cref="_pool"/> / <see cref="SyncInstances"/>），
/// 差别只在"允许哪几条边"（见 <see cref="DesiredEdges"/>）与"松手时把边存进哪个设置"（<see cref="DockToNearestEdge"/>）。
///
/// 用法：<c>ToolSidebarWindow.ShowSidebar()</c> / <c>HideSidebar()</c> / <c>ApplySetting()</c>。
///
/// ⚠️ 移植说明（WinUI → Avalonia）：
///   · AppWindow（Move/Resize/MoveAndResize/Position/Size，全是物理像素）→ 统一改走 Win32
///     <c>SetWindowPos / GetWindowRect</c>（无边框窗口外框 = 客户区，坐标语义与原版完全一致），
///     封成本类底部的 <c>MoveWin / ResizeWin / MoveResizeWin / WinPos / WinSizePx</c>；
///   · DisplayArea.Primary.WorkArea → Avalonia <c>Screens.Primary.WorkingArea</c>（同为物理像素）；
///   · DispatcherQueueTimer → Avalonia <see cref="DispatcherTimer"/>；
///   · ElementCompositionPreview 的透明度动画 → 普通 Opacity + 按帧计时器（见 SetPanelOpacity /
///     FadePanelOpacity 的移植注释）；
///   · 原生 Flyout → Avalonia <see cref="Flyout"/>（ShouldConstrainToRootBounds 在 Avalonia 没有
///     对应属性，Flyout 默认就不裁在宿主窗口里）；
///   · UISettings 取系统强调色 → Avalonia PlatformSettings.PlatformColorValues（取不到给兜底色）。
/// </summary>
public sealed partial class ToolSidebarWindow : Window
{
    // 收起时那条的厚度（竖条=宽，横条=高）—— 圆角抓手（grip）样式。
    // 与上游原版一致的尺寸口径：标准档 20×110、紧凑档 12×72，内芯 5×48 / 4×34（见 ApplyCollapsedGrip），
    //   收起态**不画 1px 描边**（见 FinishCollapse / Expand，上游同款）。
    //   注意：8dip 扁条属于**细竖线**样式，
    //   细竖线有自己的 LineThicknessDip（6×220），两套不要混用同一个值。
    private const int CollapsedThicknessDip = 20;
    private const int CollapsedCompactThicknessDip = 12;
    /// <summary>圆角抓手（grip）样式收起时的长度（竖条=高）。用户可在「侧边布局 → 收起条长度」里改，见 <see cref="CollapsedLenDip"/>。</summary>
    private const int CollapsedLengthDip = 110;
    private const int CollapsedCompactLengthDip = 72;
    // Win32 ShowWindow 的 nCmdShow 值（与 FlyoutChrome / ToolPaletteWindow 同一套私有常量；
    // Platform.NativeMethods 只收 int 参数，不在业务代码里另写 DllImport）
    private const int SW_SHOW = 5;
    private const int SW_HIDE = 0;
    private const int PanelThicknessDip = 92;       // 展开后的厚度（竖着放时=宽）
    /// <summary>
    /// <b>已不参与高度计算</b>（上游已改为按内容实测，见 <c>ExpandedHeight</c>）。
    /// 留着只是因为下面那段说明还在解释老算法为什么"模块少还空一大块"。
    /// </summary>
    private const int PanelLengthDip = 450;         // 展开后的长度（竖着放时=高）—— 旧算法的下限
    private const int PanelThicknessFlatDip = 112;  // 上/下边时：两行（工具一行、按钮一行）的高度
    private const int PanelLengthFlatDip = 470;     // 上/下边时：展开面板长度的**下限**（真实宽度按内容算，见 PlannedSize）
    /// <summary>贴上/下边时，快捷应用独立行（工具与底排之间）额外占的高度（dip）。</summary>
    private const int FlatPinnedRowHeightDip = 56;

    /// <summary>展开面板高度占比的允许区间（「侧边布局」页那根滑块的上下限）。</summary>
    public const double MinHeightRatio = 0.45;
    public const double MaxHeightRatio = 0.95;
    /// <summary>没调过时的默认占比。</summary>
    public const double DefaultHeightRatio = 0.75;

    /// <summary>
    /// 单列（竖着一条）时，展开面板最多能占工作区高度的几成。
    ///
    /// 该值是用户可调项（0.45～0.95，默认 0.75，见「侧边布局 → 展开面板高度」），
    /// 不要改回 const。
    /// 存档字段 <c>AppSettings.SidebarHeightRatio</c>。
    ///
    /// 它**只是封顶，不是"给个固定高度"**：面板高度仍由 <c>ExpandedHeight</c> 按内容 Measure 实测，
    ///    模块少的时候该多矮就多矮。超出的部分交给工具区滚动：
    ///    <c>ApplyScrollLimit</c> 里的 <c>ToolsScroll.MaxHeight</c> 就是拿这个上限算出来的。
    /// </summary>
    private static double SingleColumnMaxHeightRatio
    {
        get
        {
            try
            {
                var v = App.Settings.Current.SidebarHeightRatio;
                // 存档里可能是 0（老档没这个键）、NaN、或者被人手改成离谱值 —— 一律夹回来
                if (double.IsNaN(v) || v <= 0) return DefaultHeightRatio;
                return Math.Clamp(v, MinHeightRatio, MaxHeightRatio);
            }
            catch
            {
                return DefaultHeightRatio;
            }
        }
    }

    /// <summary>
    /// 展开面板高度是否**跟随内容**（用户可调开关）。
    /// · true = 自适应：高度按里面模块实测，<see cref="SingleColumnMaxHeightRatio"/> 只当上限；
    /// · false = 锁定：高度就是「占比 × 工作区高度」，模块少时下面留白。
    /// 存档字段 <c>AppSettings.SidebarHeightAuto</c>，默认 true（= 保持"按内容实测"的行为）。
    /// </summary>
    private static bool HeightAuto
    {
        get
        {
            try { return App.Settings.Current.SidebarHeightAuto; }
            catch { return true; }
        }
    }

    /// <summary>
    /// 展开时面板的淡入时长（毫秒）—— 跟滑入同时进行，滑到一半内容已经全实。
    /// 面板从屏幕外滑入（见 <see cref="ExpandInPlace"/>），不做原地淡入。
    /// </summary>
    private const double ExpandFadeMs = 140;

    /// <summary>
    /// 展开滑入时长（毫秒）。220 ≈ 一眼看得出来在动、又不至于让人等 —— 触摸屏上这个速度也不拖沓。
    /// </summary>
    private const double ExpandSlideMs = 220;

    /// <summary>滑入每帧间隔（毫秒）。15ms ≈ 66fps，SetWindowPos 只改坐标，代价很低。</summary>
    private const int SlideFrameMs = 15;

    /// <summary>收起时"原地淡出"的时长（毫秒）—— 只在没有窗口可滑的兜底路径上用。</summary>
    private const double CollapseFadeMs = 110;

    /// <summary>
    /// 收起滑出时长（毫秒）。比展开（<see cref="ExpandSlideMs"/>）略短：收起要利落，
    /// 拖太久面板会一直糊在画面边上。
    /// </summary>
    private const double CollapseSlideMs = 200;

    /// <summary>
    /// 底部按钮那一排在竖条里的高度增量 —— 以原五颗全显为基数的经验值。
    /// 注意它**不是**按钮的真实高度：面板高度基数
    /// <see cref="PanelLengthDip"/>（450）里本来就已经含了标题和一段留白，这 94 只是把底排"补齐"。
    /// 底排为**逐颗开关**后，这里必须按**可见颗数**摊算（见 <see cref="FooterDipFor"/>），
    ///    不能写成 <c>n × 44</c> 这种"真实高度" —— 会跟 450 的基数重复计算，面板凭空长一截。
    /// </summary>
    private const int FooterBaseDip = 94;

    /// <summary>底排可见 <paramref name="visible"/> 颗时，竖条高度里的增量（0 颗 = 完全不留）。</summary>
    private static int FooterDipFor(int visible) =>
        visible <= 0 ? 0 : (int)Math.Round(FooterBaseDip * visible / 5.0);

    /// <summary>
    /// 上/下边（横条）下**只有工具那一行**时的高度（= 底排一颗都不显示）。
    /// 两行版是 <see cref="PanelThicknessFlatDip"/>（112）；底排一颗都没有时只剩一行，
    /// 面板上下的 padding（5+6）+ 外框（2）+ 工具按钮的行高（图标 20 + 间距 3 + 文字 11 ≈ 54）
    /// ≈ 67，给几像素余量取 72。不跟着缩的话底下会空出一大块；反过来给小了会把按钮裁掉。
    /// </summary>
    private const int PanelThicknessFlatBareDip = 72;

    // 上/下边（横条）时底排按钮的排版参数。
    // 横条宽度必须容得下**底排这一整排**（见 PlannedSize），不然最后一颗会被面板裁掉。
    private const int FooterFlatButtonWidthDip = 104;   // 底排每个按钮的最小宽度
    private const int FooterFlatSpacingDip = 8;         // 底排按钮之间的间距
    private const int FlatRowPadDip = 24;               // 横条里每一行的左右内边距 + 余量

    // ── 展开样式的第二套：图标网格（grid）───────────────────────
    // 尺寸全部按 dip 写，算式在 GridPanelDip() 里，改这里就整块跟着变。
    // 格子边长是**用户可调**的一项（SidebarGridCellSize）：格子是正方形，
    //   宽高共用同一个数，面板宽高由它乘列数 / 行数推出来（见 GridCellDip）。
    private const int GridCellDefaultDip = 60;          // 格子边长的默认值（与老版本观感一致）
    private const int GridCellMinDip = 48;              // 能缩到多小（再小图标与两字短名挤不下）
    private const int GridCellMaxDip = 96;              // 能放到多大（再大贴上下边时 8 列会超屏）
    private const int GridGapDip = 6;                   // 格子之间的缝
    private const int GridPadDip = 8;                   // 面板四周内边距（= GridPanel 的 Margin）
    private const int GridHeaderDip = 26;               // 顶条（标题 + 四颗小图标键）的高度
    private const int GridSectionGapDip = 6;            // 顶条 / 网格 / 分页点 / 快捷设置行 之间的间距
    private const int GridDotsDip = 28;                 // 分页行高度（◀ ● ● ● ▶ 一行；触摸靶需足够大）
    private const int GridQuickDip = 56;                // 快捷设置行的高度
    private const int GridColsSide = 4;                 // 贴左右边时一页几列
    private const int GridRowsSide = 2;                 // 贴左右边时一页几行
    private const int GridColsFlat = 8;                 // 贴上下边时一页几列（横条宽，一行铺开）
    private const int GridRowsFlat = 1;                 // 贴上下边时一页几行

    // 翻页过渡：当前页淡出 → 换内容 → 新页淡入（见 GoToPage / FadeGridTo）。
    // 只动 Opacity：教室里那批老机器滚不动逐帧位移，透明度是最廉价的一种。
    private const double GridFadeOutMs = 70;
    private const double GridFadeInMs = 100;

    // ── 收起样式的第二套：细竖线（line）─────────────────────────
    // 窗口厚度不能给到太细：RoundedCorners 的圆角半径固定 8dip，
    //    窗口比 16 还窄的话 GDI 区域裁剪会把两端裁成尖的（椭圆比矩形宽）。
    //    现取 6dip（药丸形）。窗口本身就是那条线，悬停反馈走 LineHover 整条亮。
    private const int LineThicknessDip = 6;             // 竖线样式：窗口厚度（竖条=宽，横条=高）
    private const int LineLengthDip = 220;              // 竖线样式：窗口长度（竖条=高）的默认值（可被「收起条长度」覆盖）

    /// <summary>
    /// 收起条长度（dip）—— 用户可调（「侧边布局 → 收起条长度」）。
    /// 设置里 <c>SidebarCollapsedLength</c> ≤ 0 = 用样式自带默认（抓手 <see cref="CollapsedLengthDip"/> /
    /// 细竖线 <see cref="LineLengthDip"/>）；&gt; 0 = 用户钉死的值（两个样式共用，越界值在
    /// <see cref="MinCollapsedLengthDip"/>~<see cref="MaxCollapsedLengthDip"/> 之间夹住）。
    /// </summary>
    private static double CollapsedLenDip(int styleDefault)
    {
        var v = App.Settings.Current.SidebarCollapsedLength;
        if (v <= 0) return styleDefault;
        return Math.Clamp(v, MinCollapsedLengthDip, MaxCollapsedLengthDip);
    }

    /// <summary>收起条长度可调范围（dip）。60 太短会点不着、400 已经比展开面板还长，都不合适。</summary>
    public const int MinCollapsedLengthDip = 60;
    public const int MaxCollapsedLengthDip = 400;

    // ── 大小样式（标准 / 紧凑）────────────
    //
    // 上游有两档：
    //   · SidebarDensity（收起态）：standard = 现在这套；compact = 细条 + 小图标小字，
    //     但**按钮点击区域不跟着缩到底**（细条上的键必须点得中）。
    //   · SidebarExpandedDensity（展开态）：same（默认）= 跟随收起态；标准 / 紧凑 = 固定。
    // 本移植版的收起条尺寸已有自己的一套（8dip 粗条 / 6dip 细线 + 长度可调），
    // 所以"紧凑"落地为**图标与文字缩放 + 面板厚度收窄**，点按区域仍保留原尺寸。

    /// <summary>收起态是不是紧凑（认不出的值一律当 standard）。</summary>
    public static bool CompactCollapsed =>
        string.Equals(App.Settings.Current.SidebarDensity, "compact", StringComparison.OrdinalIgnoreCase);

    /// <summary>展开态是不是紧凑。<c>same</c> = 跟随收起态。</summary>
    public static bool CompactBody =>
        (App.Settings.Current.SidebarExpandedDensity ?? "same").ToLowerInvariant() switch
        {
            "compact" => true,
            "standard" => false,
            _ => CompactCollapsed,   // same / 认不出的值
        };

    /// <summary>紧凑态下工具图标/文字的缩放（1 = 标准）。</summary>
    public const double CompactScale = 0.82;

    /// <summary>紧凑态下面板厚度收窄多少 dip（竖条=宽）。</summary>
    public const int CompactPanelShrinkDip = 16;

    /// <summary>
    /// 展开面板的厚度（dip）：标准 92，紧凑档再收 <see cref="CompactPanelShrinkDip"/>。
    /// 只改**厚度**、不改长度与按钮最小高度 —— 收窄是为了少占地方，不是为了把键变小。
    /// </summary>
    private static int ExpandedThicknessDip =>
        Math.Max(60, PanelThicknessDip - (CompactBody ? CompactPanelShrinkDip : 0));

    /// <summary>
    /// 某套收起样式**自带**的长度默认值（dip）——「侧边布局」页显示"默认（110）"用。
    /// 设置里 <c>SidebarCollapsedLength</c> 为 0 时实际就是它。
    /// </summary>
    public static int DefaultCollapsedLengthDip(bool line) => line ? LineLengthDip : GripDefaultLengthDip;

    /// <summary>收起条拖动判定阈值（dip）。小于它仍按点击展开。</summary>
    private const double DragThresholdDip = 4;

    /// <summary>收起条悬停提示；拖动期间临时拿掉，免得提示气泡跟着窗口跑。</summary>
    private const string CollapsedTip = "点一下展开，按住可拖动换边";

    /// <summary>
    /// 按边缓存的窗口实例（键 = left | right | top | bottom）。
    ///
    /// 竖直状态要能**左右同时**显示侧边栏，所以从"单例"改成了"一条边一个实例"。
    /// 建过的实例留着复用 —— 切边只是显隐，不反复建窗。当前该显示哪几条见 <see cref="SyncInstances"/>。
    /// 设置里的 "both" 在这儿会被拆成 left + right 两个实例，每个实例的边存 <see cref="_edge"/>（不读设置）。
    /// 换边 / 换模式都只是改这个字典里"该显示哪几条" —— 同一条路（<see cref="SyncInstances"/>）。
    /// </summary>
    private static readonly Dictionary<string, ToolSidebarWindow> _pool = new();
    private static DispatcherTimer? _topmostWatch;

    /// <summary>底排可见按钮签名的上一次值（只有变化时才写一条日志，避免重排时刷屏）。</summary>
    private static string _lastFooterSignature = "";
    private static IntPtr _lastTopmostForeground;

    /// <summary>这条实例贴的边：left | right | top | bottom。**实例级** —— 设置里那个 "both" 是拆出来的两条，不是它的值。</summary>
    private readonly string _edge;

    private bool _expanded;

    /// <summary>
    /// 沿边位置比例（0~1，-1 = 居中）。
    /// 内存里的实时值，拖动期间必须无条件更新（只更新双边模式会导致单边永远居中）。
    /// 存档那份在 <see cref="SettingsStore.SidebarPosRatio"/>：松手时写（<see cref="DockToNearestEdge"/>）、
    /// 启动/重建时读（<see cref="SyncInstances"/>）。
    /// </summary>
    private double _liveRatio = -1;

    private int _collapseEpoch;                            // 收起滑出/抓手淡入的批次号：展开、再次收起都能把它作废

    /// <summary>
    /// 正在走「面板淡出 → 变身竖线」这条路。
    /// 失焦（Deactivated）和进程内按下钩子常常接连触发两次 <see cref="Collapse"/>：
    /// 第二次会落到「没展开 → 直接 FinishCollapse」分支，把 110ms 淡出整个跳掉 ——
    /// 面板瞬间缩成线、竖线又落在另一个位置，表现为位置跳变。
    /// 因此淡出期间重复的收起请求一律忽略，交给在跑的那一次收尾。
    /// </summary>
    private bool _collapsing;

    private bool _shownOnce;
    private bool _visible;

    /// <summary>圆角（Win11 走 DWM，Win7/10 走窗口区域裁剪）。挂在 Resized 上跟着尺寸重算。</summary>
    private RoundedCorners? _corners;

    private readonly DispatcherTimer _idle;

    /// <summary>
    /// 「点别处就收起」的看守计时器。
    ///
    /// 为什么不能只靠 <c>Deactivated</c>：侧边栏是 Topmost 工具窗口，点别处时常常收不到可靠的失焦通知
    /// （或收到时 <see cref="SuppressAutoCollapse"/> 正立着），于是"没钉住"的展开面板会一直摊着。
    /// 这里每 150ms 看一眼前台窗口：只要不是自己、也不是自己的弹层（Flyout/Popup 都是
    /// 本进程里 owner 指向本窗口的子窗口）就收起。点主界面、点桌面、点别的程序都算"别处"。
    /// 钉住（常驻）/ 按住不放 / 有弹层挂着时一律不动，跟 <see cref="_idle"/> 的规矩一致。
    /// </summary>
    private DispatcherTimer? _outsideWatch;

    /// <summary>面板透明度过渡用的按帧计时器（展开淡入 / 收起淡出共用，一次只有一个）。</summary>
    private DispatcherTimer? _fadeTimer;

    /// <summary>展开滑入用的按帧计时器（只挪位置）。收起 / 隐藏 / 重排一律先 <see cref="StopSlide"/>。</summary>
    private DispatcherTimer? _slideTimer;

    /// <summary>滑入批次号：作废已经排上的那一拍（窗口被别的路挪过之后，计时器不能再把它拖回去）。</summary>
    private int _slideEpoch;

    /// <summary>最近一次滑入的目标落点：收起打断滑入时用来把面板先摆正（见 <see cref="Collapse"/>）。</summary>
    private PixelPoint _slideTarget;

    /// <summary><see cref="_slideTarget"/> 是否有效（没滑过就没有目标）。</summary>
    private bool _hasSlideTarget;

    /// <summary>展开面板里的工具按钮（按「侧边布局」的模块清单动态生成，见 BuildToolButtons）。</summary>
    private readonly List<Button> _toolButtons = new();

    // ── 快捷应用（自上游 dv1.2.4-insider1.4「Pinned 模块」移植）────────────

    /// <summary>
    /// 是否真的有一栏快捷应用要显示：pinned-apps 模块还在「侧边布局」清单里、
    /// 且至少添加过一个应用（与上游 ToolSidebarWindow.HasPinnedApps 同口径）。
    /// </summary>
    private static bool HasPinnedApps
    {
        get
        {
            var settings = App.Settings.Current;
            if ((settings.PinnedApps?.Count ?? 0) == 0) return false;

            return (settings.SidebarModuleIds ?? Array.Empty<string>())
                .Any(id => SidebarModules.Find(id)?.Kind == SidebarModuleKinds.Pinned);
        }
    }

    /// <summary>
    /// 按 <c>AppSettings.SidebarModuleIds</c> 取出 Pinned 模块（本地约定：一个就够）与对应的应用清单。
    /// 应用在这时补 Id（<see cref="PinnedAppLauncher.EnsureIds"/>，幂等）—— 磁贴的 Tag 靠它认。
    /// </summary>
    private static (SidebarModule? Module, List<PinnedApp> Apps) TakePinned()
    {
        var settings = App.Settings.Current;
        SidebarModule? module = null;
        foreach (var id in settings.SidebarModuleIds ?? Array.Empty<string>())
        {
            if (SidebarModules.Find(id)?.Kind == SidebarModuleKinds.Pinned) { module = SidebarModules.Find(id); break; }
        }

        if (module is null) return (null, new List<PinnedApp>());

        PinnedAppLauncher.EnsureIds();
        return (module, settings.PinnedApps ?? new List<PinnedApp>());
    }

    /// <summary>
    /// 「展开样式 = 图标网格」那一套的格子（模块 + 固定补的「主页 / 设置」两颗）。
    /// 只建一次、之后靠 <see cref="RenderGridPage"/> 搬进搬出 <c>ToolGrid</c> 翻页 ——
    ///    重建 Button 会让悬停动画、按住型（放大镜）的手势捕获全部断掉。
    /// </summary>
    private readonly List<Control> _gridCells = new();

    /// <summary>网格当前在第几页（0 起）。模块清单变少时会被 <see cref="RenderGridPage"/> 归零。</summary>
    private int _gridPage;

    /// <summary>网格翻页过渡用的按帧计时器（淡出 / 淡入共用，一次只有一个）。</summary>
    private DispatcherTimer? _gridFadeTimer;

    /// <summary>翻页过渡的批次号：新的翻页请求 / 取消会作废上一次还没跑完的那一段。</summary>
    private int _gridFadeEpoch;

    /// <summary>过渡收尾时要换到哪一页（-1 = 没有待换的页）。淡出期间连点只改这里，不重启动画。</summary>
    private int _gridFadeTarget = -1;

    /// <summary>过渡是不是正处在"淡出"这一段：只有这一段才适合把连点合并掉。</summary>
    private bool _gridFadingOut;

    /// <summary>收起条现在算不算"悬停中"（鼠标 / 手指搭在上面）。两套收起样式都用它换色。</summary>
    private bool _hover;

    /// <summary>
    /// 悬停的**两个来源**：直接搭在竖线上（Avalonia 指针事件）｜ 搭在隐形热区上（原生窗口，见 <see cref="_hitPad"/>）。
    /// 取"或"再统一刷 —— 从热区挪到竖线上时两边会先后收到进入/离开，直接各写 <see cref="_hover"/>
    /// 会让线闪一下。
    /// </summary>
    private bool _hoverStrip, _hoverPad;

    /// <summary>
    /// 收起条的**隐形点击/滑动热区**。线太细（8dip）+ 离屏幕边还留 5dip，
    /// 鼠标/手指"差一点点"就点空。做法见 <see cref="SidebarHitPad"/>：一扇 alpha=1 的原生分层窗口，
    /// 盖住「竖线 + 到屏幕边的空隙 + 内侧一条带」—— 看不见，但能接住点击和滑动。
    /// </summary>
    private SidebarHitPad? _hitPad;

    /// <summary>收起条按下时的屏幕坐标与窗口原点；拖动必须用屏幕坐标，窗口内坐标会随窗口移动而失真。</summary>
    private PixelPoint _pressScreen;
    private PixelPoint _dragAnchorScreen;
    private PixelPoint _dragStartWin;
    private bool _dragging;

    /// <summary>当前那个"要先问一句"的原生 Flyout（一次只有一个）。</summary>
    private Flyout? _confirmFlyout;

    /// <summary>「安全选项」菜单的 Flyout（一次只有一个）。</summary>
    private Flyout? _securityFlyout;
    private Flyout? _pptFlyout;                 // 「PPT 触控」二级菜单（自上游 dv1.2.1 移植）

    /// <summary>「收起」键的那个图标（内容会按贴边重建，所以要留住当前这个实例才好换箭头方向）。</summary>
    private FontIcon? _foldIcon;

    /// <summary>「常驻」键的图标（同上，钉住/松开要换样子）。</summary>
    private FontIcon? _pinIcon;

    /// <summary>网格面板顶条上那两颗的图标（跟 <see cref="_foldIcon"/> / <see cref="_pinIcon"/> 同步换样子）。</summary>
    private FontIcon? _gridFoldIcon;
    private FontIcon? _gridPinIcon;

    /// <summary>
    /// 暂时压住"自动收起"（按住型动作、以及"还有话要问用户"的确认面板期间）。
    ///
    /// 该状态必须**自己会过期**：若为普通 bool，一旦设了 true 而对面又没回来清（比如面板没弹出来、
    /// 用户没响应），侧边栏就**永远不再自动收起**。
    /// 现在本质是"压到某个时间点为止"，最长 `SuppressMaxSeconds`，到点自己恢复。
    /// </summary>
    public static bool SuppressAutoCollapse
    {
        get => DateTime.Now < _suppressUntil;
        set => _suppressUntil = value ? DateTime.Now.AddSeconds(SuppressMaxSeconds) : DateTime.MinValue;
    }

    private static DateTime _suppressUntil = DateTime.MinValue;

    /// <summary>压住自动收起的最长时间（秒）。确认面板活 10 秒，这里给够余量。</summary>
    private const int SuppressMaxSeconds = 15;

    /// <summary>
    /// 侧边栏当前在屏幕上的矩形（给"挨着它弹浮窗 / 弹提示"用）；还没建/拿不到就返回 null。
    ///
    /// **优先"刚被点出浮窗的那一条"**（见 <see cref="AnchorInstance"/>），
    ///    不是"一律优先右边那条"。左右两边同时显示时要贴着被点的那条弹，否则浮窗会跑到对面去。
    /// </summary>
    public static PixelRect? CurrentRect
    {
        get
        {
            var w = AnchorInstance();
            if (w is null) return null;
            try
            {
                var pos = w.WinPos();
                var size = w.WinSizePx();
                return new PixelRect(pos.X, pos.Y, size.Width, size.Height);
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// 挑一条"可见的"实例当锚点。
    ///
    /// **优先"刚被点出浮窗的那一条"**：只认右边那条时，侧边栏在左边（或「左右两边」时点左边）
    ///    弹出的浮窗会跑到屏幕右侧。哪条被点就跟哪条，上下边（自由模式）同理。
    /// </summary>
    private static ToolSidebarWindow? AnchorInstance()
    {
        if (_flyoutAnchor is { _visible: true }) return _flyoutAnchor;
        if (_pool.TryGetValue("right", out var r) && r._visible) return r;
        foreach (var w in _pool.Values) if (w._visible) return w;
        return null;
    }

    /// <summary>最近一次点出浮窗的那条边条（音量 / 亮度模块所在的那一条）。</summary>
    private static ToolSidebarWindow? _flyoutAnchor;

    /// <summary>把某条边条记为浮窗锚点 —— 在"点音量 / 点亮度"的那一刻调用。</summary>
    private static void SetFlyoutAnchor(ToolSidebarWindow window) => _flyoutAnchor = window;

    /// <summary>
    /// 浮窗该贴在屏幕哪条边（左/右/上/下）—— 跟着**被点击的那条边条**走。
    /// 一条边条都没有时返回 null，由调用方退回"读设置"。
    /// </summary>
    public static string? AnchorEdge => AnchorInstance()?._edge;

    /// <summary>
    /// 侧边栏**当前实际**贴的那条边（音量浮窗按它决定往哪边排）。
    ///
    /// 绝不能用 <c>App.Settings.Current.SidebarEdge</c> 代替：那是**停靠模式**的设置，
    ///    **自由模式**下它可能还是老值（`SidebarFreeEdge` 才是真身），用户还能把边条拖到任意一边。
    ///    读错方向时浮窗会被摆到边条的**另一侧**（等于屏幕外），又被 ClampToWork 夹回屏幕边缘，
    ///    正好压在边条（乃至合成器）身上，表现为"三个窗叠一起"。
    /// 移植说明：逻辑照搬上游（本仓库自由模式的真身在 SidebarFreeEdge / 实例 _edge）。
    /// </summary>
    public static string CurrentEdge
    {
        get
        {
            try
            {
                var inst = AnchorInstance();
                if (inst is not null) return inst._edge;

                // 没有可见实例：按设置推一个（音量浮窗一直挂右边，双双模式也取右）
                var want = DesiredEdges();
                return want.Contains("right") ? "right" : want[0];
            }
            catch
            {
                return "right";
            }
        }
    }

    // 单击展开，移动超过阈值后拖动；松手吸附到最近边缘并保存沿边比例。
    private bool _pressed;

    private ToolSidebarWindow(string edge)
    {
        _edge = edge;
        InitializeComponent();

        // 展开后没人动 → 自己收回去（触屏没地方"点空白处收起"）
        _idle = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _idle.Tick += (_, _) => { if (_expanded && !App.Settings.Current.SidebarPinned && !SuppressAutoCollapse) Collapse(); };

        Configure();

        Core.AppLog.Info("window", $"窗口已创建｜窗口=工具侧边栏｜贴边={_edge}");
        Closed += (_, _) =>
        {
            Core.AppLog.Info("window", $"窗口已关闭｜窗口=工具侧边栏｜贴边={_edge}");
            try { _hitPad?.Dispose(); } catch { }
            _hitPad = null;
        };
    }

    // ── 对外入口 ─────────────────────────────────────────────

    /// <summary>显示侧边栏（托盘菜单等入口调用；并同步打开设置中的开关）。</summary>
    public static void ShowSidebar()
    {
        if (!App.Settings.Current.SidebarEnabled)
        {
            App.Settings.Current.SidebarEnabled = true;
            App.Settings.Save();
        }
        foreach (var w in SyncInstances()) w.Present();
        ApplyTopmostSetting();
    }

    /// <summary>隐藏：连同侧边栏里点开的附属悬浮窗一起收起；启用状态不变，下次启动仍会自动打开。</summary>
    public static void HideSidebar()
    {
        Services.FloatingWindowCoordinator.HideDetachedWindows();
        HideSidebarOnly();
    }

    private static void HideSidebarOnly()
    {
        foreach (var w in _pool.Values) w.HideSelf();
        _topmostWatch?.Stop();
    }

    /// <summary>
    /// 把当前可见的侧边栏展开 —— 给课件续页悬浮卡当锚点用（卡片要贴着**展开后的**边条面板，
    /// 而不是贴着收起的小抓手）。已经展开的实例 Expand() 是幂等的；侧边栏整条藏起来了就什么都不做
    /// （此时卡片会退回贴屏幕边，见 SidebarResumePanel.AnchorFor）。
    /// 展开期间由 VolumeFlyoutGroup.HoldSidebar() 持续压住自动收起，直到卡片隐藏。
    /// </summary>
    public static void ExpandForCard()
    {
        foreach (var w in _pool.Values)
        {
            try { if (w._visible) w.Expand(); }
            catch (Exception ex) { Core.AppLog.Catch("sidebar", "为课件续页卡展开侧边栏", ex, Core.LogLevel.Debug); }
        }
    }

    /// <summary>
    /// 退出应用时把实例池里的窗口**真正关掉**（平时只是显隐，从不销毁）。
    /// 为什么必须有：desktop.Shutdown() 会漏窗口 ——
    ///    托盘「退出」后侧边栏常常是唯一活下来的那个窗口，把消息循环撑住、进程退不掉。
    /// </summary>
    public static void CloseForExit()
    {
        foreach (var w in _pool.Values.ToList())
        {
            try { w.Close(); } catch { }
        }
        _pool.Clear();
        _topmostWatch?.Stop();
        _topmostWatch = null;
        Core.AppLog.Info("window", "窗口关闭请求｜窗口=工具侧边栏｜触发=程序化 Close");
    }

    /// <summary>
    /// 按设置把实例集合对齐到"该有哪几条边"：该显示的建出来/显示，不该显示的藏起来。
    /// 返回**本次该显示的那些实例**（顺序：左 → 右；单条就是一个）。
    /// </summary>
    /// <param name="ratioEdge">
    /// 需要在显示之前就把沿边比例准备好的那条边（换边时用）。
    /// 先按旧比例 Present 再挪走会露出中间态（出现位置突变），所以要在实例
    /// "建出来 / 从池里取出来"的瞬间就写好吃到的比例。
    /// </param>
    /// <param name="ratio">与 <paramref name="ratioEdge"/> 配套的比例值。</param>
    private static List<ToolSidebarWindow> SyncInstances(string? ratioEdge = null, double ratio = -1)
    {
        var want = DesiredEdges();

        foreach (var kv in _pool)
            if (!want.Contains(kv.Key)) kv.Value.HideSelf();

        var list = new List<ToolSidebarWindow>();
        foreach (var e in want)
        {
            if (!_pool.TryGetValue(e, out var w))
            {
                w = new ToolSidebarWindow(e);
                _pool[e] = w;
            }

            // 新建的和复用的都要覆盖 —— 复用那条带着它上次的比例，正是"跳一下"的另一个来源
            if (ratioEdge == e && ratio >= 0)
                w._liveRatio = ratio;

            list.Add(w);
        }

        // 调用方没给比例（启动 / 重建 / 从侧边布局页回来）→ 用存档里那份。
        // 双边模式下两边共用同一个比例（存档里只有一份，拖动时本来就靠 _liveRatio 互相同步）。
        if (ratioEdge is null && App.Settings.Current.SidebarPosRatio >= 0)
        {
            foreach (var w in list) w._liveRatio = App.Settings.Current.SidebarPosRatio;
        }

        return list;
    }

    /// <summary>
    /// 设置说该有哪几条边。
    ///   · 贴靠模式（<c>dock</c>）：**只有左右两条边** —— <c>both</c> 拆成 left + right。
    ///   · 自由模式（<c>free</c>）：用户选的那**一条边**，左/右/上/下都行（<see cref="FreeEdgeSetting"/>），
    ///     贴上/下边时是横条（<see cref="IsFlat"/>）。自由模式**不提供「左右两边」**。
    /// </summary>
    private static List<string> DesiredEdges()
    {
        if (IsFreeMode) return new List<string> { FreeEdgeSetting };

        return App.Settings.Current.SidebarEdge switch
        {
            "left" => new List<string> { "left" },
            "both" => new List<string> { "left", "right" },
            // 贴靠模式只认左右。老设置里如果留着 top/bottom（那时贴靠也能贴上下边），这里一律归到右边 ——
            //    想贴上下边得切到自由模式。
            _ => new List<string> { "right" },
        };
    }

    /// <summary>自由模式贴的那条边（设置值认不出就退回 right）。</summary>
    private static string FreeEdgeSetting => App.Settings.Current.SidebarFreeEdge switch
    {
        "left" or "top" or "bottom" => App.Settings.Current.SidebarFreeEdge,
        _ => "right",
    };

    /// <summary>
    /// 音量浮窗（主音量 + 合成器）**全部收干净了**叫一声：边条这时候也该跟着收回去。
    ///
    /// 为什么必须有它：点「音量」时我们压住了自动收起（不然浮窗一抢焦点边条就缩），
    /// 那份压制一旦放开，边条自己的"失焦收起"**早就在被压制时错过了**，
    /// 结果就是"浮窗收了两键也缩了、边条却赖着不动"。所以在这儿显式叫它收。
    /// 钉了常驻（SidebarPinned）的不收 —— 用户明确要它留着。
    /// </summary>
    public static void CollapseAfterPopupsClosed()
    {
        foreach (var w in _pool.Values)
        {
            try
            {
                if (!w._visible || !w._expanded) continue;
                if (App.Settings.Current.SidebarPinned) continue;
                w.Collapse();
            }
            catch { }
        }
    }

    /// <summary>
    /// 「截屏」专用的收起：把边条收成那条细把手（**不是隐藏**），免得它被照进截图里。
    /// 边条展开着的时候才需要收；已经收着就啥也不做。
    /// </summary>
    public static void CollapseForCapture()
    {
        foreach (var w in _pool.Values)
        {
            try
            {
                if (!w._expanded) continue;
                w.Collapse(animate: false);               // 截图前必须当帧收干净，不然把淡出中的边条也照进去
            }
            catch { }
        }
    }

    public static bool IsSidebarVisible
    {
        get
        {
            foreach (var w in _pool.Values) if (w._visible) return true;
            return false;
        }
    }

    /// <summary>设置里的开关/边选项变了：开就显示、关就藏起来；边变了重新贴过去。</summary>
    /// <param name="ratioEdge">换边时：需要在建/取实例瞬间就吃到的沿边比例的那条边。</param>
    /// <param name="ratio">与 <paramref name="ratioEdge"/> 配套的比例值。</param>

    /// <summary>设置改完之后统一刷一遍：样式视图（含快捷行）+ 底排可见性 + 尺寸。</summary>
    private void RefreshAfterSettings()
    {
        try
        {
            SyncStyleViews();
            // ⚠️ 2026-12-06：底排逐颗显隐是在 ApplyEdgeLayout 里做的，以前这里不调它 ——
            //    于是设置页改了「底部按钮」开关后，已展开的侧边栏不会跟着变。
            ApplyEdgeLayout();
            ApplySize();
            MoveToEdge();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "刷新设置后的视图", ex, Core.LogLevel.Debug);
        }
    }

    public static void ApplySetting(string? ratioEdge = null, double ratio = -1)
    {
        if (!App.Settings.Current.SidebarEnabled) { HideSidebarOnly(); return; }
        foreach (var w in SyncInstances(ratioEdge, ratio))
        {
            w.Present();
            w.SnapToSetting();
            w.RefreshAfterSettings();
        }
        ApplyTopmostSetting();
    }

    /// <summary>
    /// 应用「悬浮窗置顶方式」：
    ///
    /// <para>
    /// <b>2026-12-06 重做</b>（用户反馈「置顶挡不住崩铁这类全屏游戏」）。原来三档的含义与缺陷：
    /// </para>
    /// <list type="bullet">
    ///   <item><c>startup</c> = 只置顶一次 —— 任何程序抢了层级就永久失效；</item>
    ///   <item><c>change</c> = 前台窗口变化时补 —— ⛔ <b>真 bug</b>：只在 <c>foreground != last</c> 时才补。
    ///     全屏游戏抢走顶层之后，前台一直是那个游戏、不再变化，于是**永远不补**，
    ///     表现为「一开始在上面，进游戏就没了、退出游戏也不回来」；</item>
    ///   <item><c>fast</c> = 每 50ms 硬补 —— 能盖住窗口化的游戏，但常态轮询白耗 CPU。</item>
    /// </list>
    ///
    /// <para>
    /// 现在改为：<b>定期校验「我还在不在顶层」</b>，不在就补 —— 不再依赖前台是否变化。
    /// 校验间隔 400ms（比原 fast 的 50ms 省得多，又足够快），只在侧边栏可见时才跑。
    /// 另加一个「全屏前台」判定：检测到前台是全屏窗口时改用更短的 200ms，
    /// 因为游戏更容易抢层。
    /// </para>
    ///
    /// <para>
    /// ⚠️ <b>技术边界</b>：真·独占全屏（DirectX 独占模式，游戏里画面设置选「全屏」）时，
    /// 系统把显示器交给该进程直接输出，**任何**普通窗口都盖不上去 —— 这是 OS 的设计，
    /// 不是本程序能绕过的。要能盖住，游戏需设为「无边框窗口 / 窗口化全屏」。
    /// 本改动保证：无边框窗口化时能稳定盖住，且被抢层后会自动补回来。
    /// </para>
    /// </summary>
    public static void ApplyTopmostSetting()
    {
        _topmostWatch?.Stop();
        if (_topmostWatch is null)
        {
            _topmostWatch = new DispatcherTimer();
            _topmostWatch.Tick += (_, _) => TopmostWatchTick();
        }
        // 统一 400ms 校验一次；发现前台是全屏窗口时在 Tick 里临时缩短（见 TopmostWatchTick）
        _topmostWatch.Interval = TimeSpan.FromMilliseconds(400);
        _lastTopmostForeground = NativeMethods.GetForegroundWindow();

        if (_pool.Values.Any(w => w._visible)) _topmostWatch.Start();
        BringToFront();
    }

    /// <summary>
    /// 校验并补回顶层。
    ///
    /// <para>
    /// 与旧实现的区别：不再「前台没变就直接 return」。改成**每次都检查自己还在不在顶层**，
    /// 不在就补 —— 这样游戏抢层后即使前台一直不变（一直是那个游戏），也能补回来。
    /// </para>
    /// <para>
    /// 例外：<c>startup</c> 模式仍然遵守"只置顶一次"的语义（用户明确选了这一档）。
    /// 「常用工具」浮窗的置顶由它自己的 <c>Topmost</c> 属性负责，不在这里处理。
    /// </para>
    /// </summary>
    private static void TopmostWatchTick()
    {
        try
        {
            var mode = App.Settings.Current.SidebarTopMostMode;
            if (mode == "startup") return;                  // 这一档就是"别一直补"

            var foreground = NativeMethods.GetForegroundWindow();

            // 前台换成了全屏窗口（多半是全屏游戏 / 播放器）→ 缩短校验间隔，抢层更凶。
            // 「加急」档（fast）不论前台是什么都按 120ms 跑 —— 用户选它就是明确表示"宁可多耗点也要压住"。
            var fullscreen = IsForegroundFullscreen(foreground);
            var wantInterval = mode == "fast" ? 120 : (fullscreen ? 200 : 400);
            if (_topmostWatch is { } t && Math.Abs(t.Interval.TotalMilliseconds - wantInterval) > 1)
                t.Interval = TimeSpan.FromMilliseconds(wantInterval);

            _lastTopmostForeground = foreground;

            // 只看「可见的」实例；藏在托盘时不必抢层级
            var anyVisible = false;
            foreach (var w in _pool.Values)
            {
                if (!w._visible) continue;
                anyVisible = true;
                var hwnd = w.Hwnd();
                if (hwnd == IntPtr.Zero) continue;

                // 已经在顶层且没被压下去 → 什么都不做（避免无意义的 SetWindowPos 引发重绘）
                if (IsTopmostAndOnTop(hwnd)) continue;
                NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            }

            // 「常用工具」浮窗也一起守（用户开了置顶时）。它跟侧边栏是两个独立窗口，
            // 全屏游戏抢层同样会把它压下去，光靠 Avalonia 的 Topmost 属性不会自己补回来。
            var paletteHwnd = ToolPaletteWindow.VisibleTopmostHwnd;
            if (paletteHwnd != IntPtr.Zero)
            {
                anyVisible = true;
                if (!IsTopmostAndOnTop(paletteHwnd))
                    NativeMethods.SetWindowPos(paletteHwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                        NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            }

            // 一个可见的都没有 → 停表，别空转
            if (!anyVisible) _topmostWatch?.Stop();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "顶层校验", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 该窗口是否「已经在置顶层，且没有被**外部**窗口压住」。
    ///
    /// <para>
    /// 判据：带 <c>WS_EX_TOPMOST</c>，并且沿 Z 序往前找不到「不属于本进程、又不是置顶」的窗口。
    /// </para>
    /// <para>
    /// ⚠️ 为什么不能只看 <c>GetWindow(GW_HWNDPREV) == 0</c>：本程序自己就有多个置顶窗口
    /// （侧边栏 + <c>SidebarHitPad</c> 命中垫 + 常用工具浮窗），它们互为前后，
    /// 那样判会永远判成"被压住"，于是每次轮询都白做一次 <c>SetWindowPos</c> ——
    /// 既费 CPU 又可能让命中垫和侧边栏的相对顺序反复抖动。所以要跳过自家窗口。
    /// </para>
    /// </summary>
    private static bool IsTopmostAndOnTop(IntPtr hwnd)
    {
        try
        {
            var exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            if ((exStyle & NativeMethods.WS_EX_TOPMOST) == 0) return false;   // 压根没置顶，直接该补

            var selfPid = (uint)Environment.ProcessId;
            var cur = NativeMethods.GetWindow(hwnd, NativeMethods.GW_HWNDPREV);
            var guard = 0;
            while (cur != IntPtr.Zero && guard++ < 64)
            {
                NativeMethods.GetWindowThreadProcessId(cur, out var pid);
                if (pid != selfPid)
                {
                    // 遇到第一个外部窗口：它也是置顶的，才说明我们被合理排队在后面；
                    // 它不是置顶的 → 我们在它上面，层级正常。
                    var otherEx = NativeMethods.GetWindowLongPtr(cur, NativeMethods.GWL_EXSTYLE).ToInt64();
                    return (otherEx & NativeMethods.WS_EX_TOPMOST) != 0;
                }
                cur = NativeMethods.GetWindow(cur, NativeMethods.GW_HWNDPREV);
            }
            return true;      // 走到头都没碰到外部窗口 → 我们就在最前
        }
        catch
        {
            return false;      // 判不出来就当作"没在顶层"，补一次总比不补好
        }
    }

    /// <summary>
    /// 前台窗口是不是"铺满整个屏幕"的窗口（全屏游戏 / 全屏播放器）。
    ///
    /// <para>
    /// 判据：其矩形覆盖所在显示器的完整区域，且不是桌面/任务栏这类系统窗口。
    /// 只用于调节校验频率，判错也不致命（最坏是频率不合适）。
    /// </para>
    /// </summary>
    private static bool IsForegroundFullscreen(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            if (!NativeMethods.GetWindowRect(hwnd, out var r)) return false;
            var screenW = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXSCREEN);
            var screenH = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYSCREEN);
            if (screenW <= 0 || screenH <= 0) return false;
            // 允许 2px 误差（部分全屏窗口会略微外扩）
            return r.Left <= 2 && r.Top <= 2
                && r.Right >= screenW - 2 && r.Bottom >= screenH - 2;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 「常用工具」浮窗的置顶开关变了 → 让校验循环重新决定要不要跑。
    ///
    /// <para>
    /// 之前校验表只在侧边栏可见时才启动；现在浮窗开了置顶也需要它守，
    /// 所以浮窗那边改完要来这里提一句，否则表可能停着、浮窗被压下去没人补。
    /// </para>
    /// </summary>
    public static void NotifyPaletteTopmostChanged()
    {
        try
        {
            var needed = _pool.Values.Any(w => w._visible) || ToolPaletteWindow.VisibleTopmostHwnd != IntPtr.Zero;
            if (!needed) { _topmostWatch?.Stop(); return; }

            if (_topmostWatch is null) ApplyTopmostSetting();
            else if (!_topmostWatch.IsEnabled) _topmostWatch.Start();

            BringToFront();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "同步浮窗置顶", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>把当前可见的侧边栏抬到最前；仅改层级、不激活、不挪位置。</summary>
    public static void BringToFront()
    {
        foreach (var w in _pool.Values)
        {
            if (!w._visible) continue;
            var hwnd = w.Hwnd();
            if (hwnd == IntPtr.Zero) continue;
            NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
    }

    private void SnapToSetting()
    {
        StopSlide();                                      // 尺寸/位置要重算：滑入半路就先停，别两条路一起挪窗口
        ApplyEdgeLayout();
        ApplySize();
        MoveToEdge();
    }

    /// <summary>
    /// 「收起时离屏幕边缘」改了：只要**重新落位**，不用重建按钮 ——
    /// 按钮的行列结构一点没变，走 <see cref="ApplySetting"/> 那条重建的路反而会把边条当前状态打断。
    ///
    /// 展开态不吃这个值（展开面板跟屏幕边的间距固定是 <see cref="ExpandedGapDip"/>），
    ///    所以展开着的边条调完看不出变化，收起后才看得出来。
    /// </summary>
    public static void ApplyCollapsedGap()
    {
        foreach (var w in _pool.Values)
        {
            try { w.SnapToSetting(); }
            catch { }
        }
    }

    /// <summary>
    /// 「展开面板高度」占比改了：重新量一遍尺寸再贴边，**不重建按钮**。
    ///
    /// 走 <c>SnapToSetting</c> 那条轻路（= 算布局 + 改尺寸 + 重新贴边），不要用
    ///    <c>ApplySetting</c> —— 那是整条重建（拆按钮、重排、重新显示），只为改个高度不值当，
    ///    而且滑块是**拖动时连续触发**的，重建会一路闪。
    /// 只有展开着的实例才看得出变化；收起态的抓手尺寸与这个值无关。
    /// </summary>
    public static void ApplyHeightRatio()
    {
        foreach (var w in _pool.Values)
        {
            try
            {
                if (!w._expanded) continue;
                w.SnapToSetting();
            }
            catch { }
        }
    }

    // ── 窗口本身 ─────────────────────────────────────────────

    /// <summary>这条实例贴的边：left | right | top | bottom。实例级 —— 别改回"读设置"，那样两条实例会贴到同一条边上去。</summary>
    private string Edge => _edge;

    /// <summary>横条（贴上/下边）还是竖条（贴左/右边）。</summary>
    private bool IsFlat => _edge is "top" or "bottom";

    /// <summary>
    /// 「展开样式」选的是图标网格（第二套）。认不出的值一律当 classic（老存档/手改坏的设置不许崩）。
    /// </summary>
    private static bool UseGridStyle => App.Settings.Current.SidebarPanelStyle == "grid";

    /// <summary>「收起样式」选的是细竖线（第二套）。认不出的值一律当 grip。</summary>
    private static bool UseLineCollapsed => App.Settings.Current.SidebarCollapsedStyle == "line";

    // ── 网格面板的排版参数（都由上面那几个常量算出来）──────────

    /// <summary>
    /// 每颗格子的边长（dip）—— 宽高**同一个值**，因为格子是正方形（图标在上、短名在下）。
    ///
    /// <para>
    /// 「调整大小」只需要这一个数：面板宽 = 列数 × 它，面板高 = 行数 × 它 + 固定条，
    /// 所以设置页只放了一根「网格图标大小」滑杆，不用分别调宽高。
    /// </para>
    ///
    /// <para>
    /// ⚠️ 存档里的值一律夹到 <see cref="GridCellMinDip"/>~<see cref="GridCellMaxDip"/>：
    /// 手改存档、或以后调小上限，都不该让面板算出负数或撑破屏幕。
    /// </para>
    /// </summary>
    private static int GridCellDip
    {
        get
        {
            var v = App.Settings.Current.SidebarGridCellSize;
            if (v <= 0) v = GridCellDefaultDip;           // 老存档没有这一项 → 0，用默认值
            return Math.Clamp(v, GridCellMinDip, GridCellMaxDip);
        }
    }

    /// <summary>一页几列：贴左右边 4 列、贴上下边 8 列（横条宽，一行铺开才不浪费）。</summary>
    private int GridCols => IsFlat ? GridColsFlat : Math.Clamp(App.Settings.Current.SidebarGridColumns, 2, 6);

    /// <summary>一页几行。</summary>
    private int GridRows => IsFlat ? GridRowsFlat : GridRowsSide;

    /// <summary>一共几页（向上取整）。一页放得下就是 1 —— 分页点这时**不显示**。</summary>
    private int GridPages
    {
        get
        {
            var per = GridCols * GridRows;
            if (per <= 0) return 1;
            var n = Math.Max(1, _gridCells.Count);
            return (n + per - 1) / per;
        }
    }

    /// <summary>
    /// 网格面板该多大（dip）。
    /// 宽度按"一页能铺开的列数"算死，**不随模块数变** —— 模块多了只加页，面板不会越撑越宽
    ///    （参考图里那个面板也是固定宽度 + 分页点）。高度只在"放得下两页"时多 16 给分页点。
    /// </summary>
    private (double W, double H) GridPanelDip()
    {
        var cols = GridCols;
        var rows = GridRows;
        var cell = GridCellDip;

        var w = cols * cell + (cols - 1) * GridGapDip + GridPadDip * 2;
        var h = GridPadDip * 2
                + GridHeaderDip + GridSectionGapDip
                + rows * cell + (rows - 1) * GridGapDip + GridSectionGapDip
                + (GridPages > 1 ? GridDotsDip + GridSectionGapDip : 0)
                + GridQuickDip;

        return (w, h);
    }

    // ── 收起态的 dip 尺寸（CollapsedSize 的 dip 版；圆角按它算）──

    /// <summary>圆角抓手样式自带的默认长度：标准档 110、紧凑档 72（上游同口径）。</summary>
    private static int GripDefaultLengthDip =>
        CompactCollapsed ? CollapsedCompactLengthDip : CollapsedLengthDip;

    /// <summary>圆角抓手样式自带的厚度：标准 20、紧凑 12（上游同口径）。</summary>
    private static int GripThicknessDip =>
        CompactCollapsed ? CollapsedCompactThicknessDip : CollapsedThicknessDip;

    /// <summary>收起态窗口宽度（dip）。</summary>
    private double CollapsedDipW => IsFlat
        ? (UseLineCollapsed ? CollapsedLenDip(LineLengthDip) : CollapsedLenDip(GripDefaultLengthDip))
        : (UseLineCollapsed ? LineThicknessDip : GripThicknessDip);

    /// <summary>收起态窗口高度（dip）。</summary>
    private double CollapsedDipH => IsFlat
        ? (UseLineCollapsed ? LineThicknessDip : GripThicknessDip)
        : (UseLineCollapsed ? CollapsedLenDip(LineLengthDip) : CollapsedLenDip(GripDefaultLengthDip));

    /// <summary>设置里选的是自由模式（能吸四条边）。认不出的值一律当贴靠模式。</summary>
    private static bool IsFreeMode => App.Settings.Current.SidebarMode == "free";

    /// <summary>左右两条同时显示（贴靠模式里选的 "both"）。拖动时靠它决定"锁竖直、不换边"以及要不要带对面一起动。</summary>
    private static bool IsDual => !IsFreeMode && App.Settings.Current.SidebarEdge == "both";

    /// <summary>对面那条实例（双边模式下用来做位置联动）；自由模式、单边模式都是 null。</summary>
    private ToolSidebarWindow? Partner()
    {
        if (!IsDual) return null;
        var other = _edge == "left" ? "right" : "left";
        return _pool.TryGetValue(other, out var w) ? w : null;
    }

    private void Configure()
    {
        try
        {
            Title = "工具侧边栏";
            ShowInTaskbar = false;          // 不进任务栏、不进 Alt+Tab（SystemDecorations=None 已去掉标题栏/边框）
            Topmost = false;                // 置顶层由 ApplyTopmostSetting 按用户选的三种策略管理
            CanResize = false;

            // 退出追踪：上游原版挂在 AppWindow.Closing 上；本仓库无 AppWindow，挂 Avalonia 窗口的 Closing。
            Closing += (_, _) => Core.AppLog.Info("window", $"窗口关闭请求｜窗口=工具侧边栏｜贴边={_edge}");

            // 亚克力底（模糊背后的画面）；机器不支持的话会自动退回纯色，不会崩。
            // 材质要等窗口真显示出来再上（Present 里走 Backdrop.Apply），构造期拿不到 HWND。
            // Apply 必须排在 ApplyPanelBrush **前面**：面板底色是按 ActualThemeVariant 取的，
            //    先取色后设主题的话，取到的是还没传播的默认浅色（白面板），而文字/图标资源
            //    却按深色渲染 → 白底白字。
            ThemeCompat.Apply(Root, external: true);                        // 桌面悬浮件：跟「外部组件外观」（分体关着时跟主界面）
            ApplyPanelBrush();
            BuildToolButtons();                             // 按「侧边布局」的模块清单生成工具按钮
            BuildGridButtons();                             // 同一份清单，给「展开样式 = 图标网格」那套用
            SyncStyleViews();                               // 两套展开样式 / 两套收起样式先摆好

            // 触屏滑动翻页：按在格子上也能滑出去。
            // 必须 handledEventsToo=true：格子的 PointerReleased 会被 Button 标 handled。
            // 挂在 **Root** 上而不是 ToolGrid 上：Win7 触屏上格子的指针捕获可能中途丢，
            //    丢了以后事件按命中目标冒泡，手指滑到格缝/分页行时就到不了 ToolGrid 了。
            //    按下的位置另做一次"必须落在网格里"的判定（见 ToolGrid_PointerPressed）。
            Root.AddHandler(InputElement.PointerPressedEvent,
                new EventHandler<PointerPressedEventArgs>(ToolGrid_PointerPressed),
                RoutingStrategies.Bubble, true);
            Root.AddHandler(InputElement.PointerMovedEvent,
                new EventHandler<PointerEventArgs>(ToolGrid_PointerMoved),
                RoutingStrategies.Bubble, true);
            Root.AddHandler(InputElement.PointerReleasedEvent,
                new EventHandler<PointerReleasedEventArgs>(ToolGrid_PointerReleasedTunnel),
                RoutingStrategies.Tunnel, true);
            Root.AddHandler(InputElement.PointerReleasedEvent,
                new EventHandler<PointerReleasedEventArgs>(ToolGrid_PointerReleased),
                RoutingStrategies.Bubble, true);
            Root.PointerMoved += (_, _) => Touch();
            Root.PointerPressed += (_, _) => Touch();

            Deactivated += (_, _) =>
            {
                // 常驻时：失焦也不收（鼠标点去别处、切到别的窗口都保持展开）
                if (_expanded && !_pressed && !App.Settings.Current.SidebarPinned && !SuppressAutoCollapse)
                    Collapse();
            };

            // 换显示器 / 改分辨率 / 改缩放：窗口尺寸 Avalonia 会按 DIP 自己跟，
            // 但贴边位置和那个**独立原生窗口**做的隐形热区是拿 Scale() 换算物理像素的，
            // 不会自己跟 —— 不重算就会停在旧位置/旧大小。
            ScalingChanged += (_, _) => OnScalingChanged();
            Root.ActualThemeVariantChanged += (_, _) =>
            {
                ApplyPanelBrush();
                UpdatePinVisual();                         // 常驻块的图标颜色也跟主题（钉住=主题色，松开=默认前景）
                // 收起条的悬停色、网格分页点的圆点色都是**按当时的深浅色算出来写死**的，
                // 换主题不会自己跟着变 —— 这里重刷一遍（分页点只在真的显示着网格面板时才重建）。
                _hover = false;
                UpdateCollapsedLook();
                if (UseGridStyle && GridPanel.IsVisible) RenderGridPageNow();
                // 窗口那圈边的颜色也是跟着深浅色走的，换主题得重画一次
                try
                {
                    WindowChrome.RemoveBorder(Backdrop.TryGetHwnd(this), rounded: true,
                                              dark: Root.ActualThemeVariant == ThemeVariant.Dark);
                }
                catch { }
            };

            ApplyEdgeLayout();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "初始化工具侧栏", ex, Core.LogLevel.Debug);
        }
    }

    private void Present()
    {
        try
        {
            ApplyEdgeLayout();
            ApplySize();

            var hwnd = Backdrop.TryGetHwnd(this);

            if (!_shownOnce)
            {
                _shownOnce = true;
                // 显示前先把窗口底色定成成品色 —— 否则 Show() 那一帧是"不透明的默认白"，
                // 每次弹出都白闪一下。
                PrimeOpaqueBackdrop();
                Show();

                // Configure 里那次主题/取色发生在窗口还没显示时 —— RequestedThemeVariant 刚设上，
                //    ActualThemeVariant 未必传播到位，面板可能按默认浅色画成白的，而文字/图标资源
                //    却按深色渲染（白底白字）。现在窗口已进视觉树，重设主题会真正触发
                //    ActualThemeVariantChanged → 整套配色（面板、钉住图标、窗口边）跟着重刷；
                //    再 Dispatcher 补一拍，兜住"变体传播要等一轮布局"的情况。
                ThemeCompat.Apply(Root, external: true);
                ApplyPanelBrush();
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    ThemeCompat.Apply(Root, external: true);
                    ApplyPanelBrush();
                    PrimeOpaqueBackdrop();
                }, Avalonia.Threading.DispatcherPriority.Loaded);
            }
            else
            {
                // 之前被「隐藏」或收起过 → 得显式再显示出来，否则窗口一直藏着
                PrimeOpaqueBackdrop();      // 每次重新显形都要，不然同样会白闪
                NativeMethods.ShowWindow(hwnd, SW_SHOW);
                NativeMethods.SetForegroundWindow(hwnd);
            }

            _visible = true;
            Collapse(animate: false);                      // 每次出现都从收起状态开始（不挡画面）

            BringToFront();

            MoveToEdge();
            // 外观要等窗口真显示出来之后再收尾（构造期改窗口样式会让窗口显示不出来）
            WindowChrome.RemoveBorder(hwnd, rounded: true, dark: Root.ActualThemeVariant == ThemeVariant.Dark);
            // 别让任务管理器把侧边栏单列成一条「应用」（ShowInTaskbar=false 只管任务栏/Alt+Tab）
            WindowChrome.MarkToolWindow(hwnd);
            // 亚克力底（Win7 → Aero 毛玻璃 → 纯色兜底），也是显示之后才能上。
            // alphaCorners: Win10 上 GPU 渲染同样带 WS_EX_NOREDIRECTIONBITMAP，DWM 无视
            //    SetWindowRgn —— 这和 Win11 是同一个坑，圆角一律改由内容 alpha 抠。
            BackdropTheme.Apply(this, null, "acrylic", alphaCorners: true);

            // 圆角：Win8+（DWM 合成 → 内容 alpha 抠角）不再走区域裁剪 ——
            //    SetWindowRgn 本来就被 DWM 无视，而它挂在 Resized 上会在展开/收起改尺寸的那一帧
            //    白做一次全窗重设/重画，动画起步会顿一下。只在 Win7 / 无 DWM 时保留区域裁剪。
            if (!BackdropTheme.SupportsAlphaCorners)
            {
                try { _corners ??= RoundedCorners.Attach(this, RoundedCorners.DefaultCornerRadiusDip, force: true); } catch { }
                _corners?.Refresh();
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "显示工具侧栏", ex, Core.LogLevel.Debug);
        }
    }

    private void HideSelf()
    {
        if (!_visible) return;
        _visible = false;
        StopSlide();                                      // 已隐藏，停止滑入计时器对窗口的移动
        HideHitPad();                                     // 整条都藏了，热区更不能留着挡点击

        // 音量浮窗（主音量 + 合成器）跟着一起收
        VolumeFlyoutGroup.CloseAll();

        try { NativeMethods.ShowWindow(Backdrop.TryGetHwnd(this), SW_HIDE); } catch { }
    }

    /// <summary>亚克力上面再压一层很淡的色：深色主题压深、浅色主题压白，保证字看得清。
    /// 色值跟 FlyoutChrome.ApplyMaterial 逐字一致，改就一起改。</summary>
    private void ApplyPanelBrush()
    {
        // 全不透明强制色，与 FlyoutChrome.ApplyMaterial 逐字一致：
        //    深色黑面板 #202020、浅色白面板 #FCFCFC；毛玻璃再灰也透不上来。
        var dark = Root.ActualThemeVariant == ThemeVariant.Dark;
        Panel.Background = new SolidColorBrush(dark
            ? Color.FromRgb(0x20, 0x20, 0x20)
            : Color.FromRgb(0xFC, 0xFC, 0xFC));
    }

    /// <summary>
    /// 每次显形**之前**把窗口自己的底色定成成品色。
    ///
    /// <para>
    /// <c>Show()</c> / <c>ShowWindow(SW_SHOW)</c> 只是让 Win32 窗口可见，
    /// 视效树的第一帧要等下一轮渲染 —— 中间那一帧窗口是**不透明但空白**的，
    /// 系统给的默认底色是**白的**。侧边栏弹出/收起非常频繁，所以这个白闪特别显眼。
    /// 显形前把底色设成成品色，闪的就变成"成品色 → 成品色"，看不出来了。
    /// </para>
    ///
    /// <para>
    /// 只在**没有模糊支持**的环境做（<see cref="OsInfo.SupportsAcrylicBlur"/> 为假）：
    ///    能透视时窗口本来就能透出桌面、不会白闪，这时设成不透明反而会盖掉亚克力。
    /// 色值跟 <see cref="Views.FlyoutChrome"/> 里那套**逐字一致**，改就一起改。
    /// </para>
    /// </summary>
    private void PrimeOpaqueBackdrop()
    {
        if (OsInfo.SupportsAcrylicBlur) return;

        try
        {
            var dark = Root.ActualThemeVariant == ThemeVariant.Dark;
            Background = new SolidColorBrush(dark
                ? Color.FromRgb(0x20, 0x20, 0x20)
                : Color.FromRgb(0xF3, 0xF3, 0xF3));
        }
        catch
        {
            // 设不上就算了：顶多还是白闪一下，不影响功能
        }
    }

    // ── 展开 / 收起 / 隐藏 ───────────────────────────────────

    private void Expand()
    {
        // 已处于展开态时不重复展开 —— 重复执行会把面板移回屏幕外重新滑入，表现为位置跳变
        if (_expanded) return;

        HideHitPad();                                     // 隐形热区跟收起条一起退场，别挡屏幕
        _collapseEpoch++;                                 // 取消可能还在跑的"收起淡出"
        _collapsing = false;
        _expanded = true;
        CollapsedView.IsVisible = false;
        ExpandedView.IsVisible = true;
        Panel.BorderThickness = new Thickness(1);          // 展开是卡片：恢复 1px 描边（收起态不画，见 FinishCollapse）
        ApplyScrollLimit();                               // 先把滚动范围算好，再按它算展开尺寸
        ApplyCornerRadius();                              // 竖线样式下窗口马上要变宽，圆角得先回到 8

        ExpandInPlace();
        Touch();
        StartOutsideWatch();                              // 没钉住时：点别处要收起（见字段注释）
    }

    /// <summary>
    /// 展开发：窗口按展开尺寸摆到**屏幕外**，再整块**向屏幕里滑入**。
    ///
    /// <para>
    /// 动的是**面板本身**：收起条在滑动开始前就已经藏掉（<c>CollapsedView.IsVisible = false</c>），
    /// 屏幕上从边缘滑进来的只有展开面板，那条竖线不会再跟着飞。
    /// </para>
    ///
    /// <para>
    /// 尺寸和屏幕外起点**一次**设下去，滑动期间窗口尺寸不变 —— 每帧只挪坐标，
    ///    内容不会重排、字不会抖。
    /// 内容透明度 0 → 1 跟滑入同时跑：第一帧面板还没排版完时不会露出半成品。
    /// </para>
    /// </summary>
    private void ExpandInPlace()
    {
        SetPanelOpacity(0f);
        CancelGridFade();                                 // 上次翻页可能停在半透明：展开前先把网格归 1

        PixelPoint target, start;
        int width, height;
        try
        {
            var size = PlannedSize();
            width = size.Width;
            height = size.Height;
            target = EdgePosition(width, height);         // _expanded 已为 true → 含展开态的 5dip 间距（不含收起空隙）
            start = OffScreenPosition(target, width, height);

            MoveResizeWin(start, width, height);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "展开落位", ex, Core.LogLevel.Debug);
            FadePanelOpacity(1, ExpandFadeMs);            // 兜底：至少把内容放出来
            return;
        }

        Log($"侧栏展开｜起点={start.X},{start.Y}｜终点={target.X},{target.Y}｜尺寸={width}x{height}｜帧间隔={SlideFrameMs}ms");
        SlideWindow(start, target);
        FadePanelOpacity(1, ExpandFadeMs);
    }

    private void Collapse(bool animate = true)
    {
        _idle.Stop();
        StopOutsideWatch();                               // 收起来就不用再看前台窗口了
        CancelGridFade();                                 // 翻页过渡就地作废，别把半透明的网格留到下次展开

        // animate=false 用在"要立刻消失"的场合（截图前、刚出现时），那种必须当帧就收干净。
        if (!_expanded || !ExpandedView.IsVisible || !animate)
        {
            // 收起动画在跑：这一次是重复请求（Deactivated + 进程内按下钩子最常撞在一起）。
            // 既不重复收、也**不能 StopSlide** —— 把滑出掐掉就没人来收尾了，
            // 面板会永远停在地板上（_collapsing 一直为真，后面所有收起请求都被吞掉）。
            if (_collapsing) return;

            StopSlide();
            _expanded = false;
            FinishCollapse(anchor: animate);              // 用户触发的收起要锚在面板当前位置；"刚出现/截图"那条不动位置
            return;
        }

        // 展开滑入还没走完就收起：先把它摆到展开落点再收。
        // 拿滑动中途的位置当锚点会算出偏小的沿边比例（贴上下边时尤其明显），竖线就落到面板角上。
        if (_slideTimer is not null && _hasSlideTarget) MoveWin(Hwnd(), _slideTarget);
        StopSlide();

        _expanded = false;                                // 先立旗：避免收起期间再次触发自动收起
        _collapsing = true;
        var epoch = ++_collapseEpoch;

        // 收起 = 整个窗口往贴着的那条边**滑出去**（跟展开滑入同一条路，方向相反），
        // 滑到屏幕外再真收：这样"面板变成竖线"那一下发生在屏幕外，用户看不到，
        // 抓手随后淡入接上。没有窗口可滑（句柄还没就绪）时才退回原地淡出。
        if (SlideOutToEdge(() =>
            {
                if (epoch != _collapseEpoch) return;      // 又被展开/再次收起打断了
                _collapsing = false;
                if (_expanded) { FadePanelOpacity(1, ExpandFadeMs); return; }
                FinishCollapse(fadeIn: true, anchor: true);
            }))
            return;

        FadePanelOpacity(0, CollapseFadeMs, () =>
        {
            if (epoch != _collapseEpoch) return;
            _collapsing = false;
            if (_expanded) { FadePanelOpacity(1, ExpandFadeMs); return; }
            FinishCollapse(fadeIn: true, anchor: true);
        });
    }


    /// <summary>
    /// 真收：换回抓手 + 落位。中途用户又展开了就别收（_expanded 已被置回 true）。
    /// </summary>
    /// <param name="fadeIn">
    /// true = 竖线淡入（走收起动画那条路用它：面板刚滑出屏幕，小条淡入比"啪一下出现"自然）。
    /// false = 当帧就位（截图前、窗口刚出现时那种要立刻收干净的场合，不能有任何可见动画）。
    /// </param>
    /// <param name="anchor">
    /// true = 竖线钉在当前面板的**沿边中心**（收起时原地变身）；
    /// false = 按比例重新算（窗口刚出现、截图等场合，面板不一定还在原位，拿它当锚点只会把线甩走）。
    /// </param>
    private void FinishCollapse(bool fadeIn = false, bool anchor = false)
    {
        if (_expanded) return;

        StopSlide();                                      // 收尾时窗口只归这条路管，滑入的计时器一律作废
        _collapsing = false;

        // 先按住透明度，等落位之后再放出来 —— 顺序反了会先闪一帧不透明的小条
        if (fadeIn) SetPanelOpacity(0f);

        ExpandedView.IsVisible = false;
        CollapsedView.IsVisible = true;
        // 收起态只是个抓手、不是卡片：去掉 1px 描边（上游同款 —— 否则细条上那圈浅灰线几乎绕满两侧，像多了一圈边框）
        Panel.BorderThickness = new Thickness(0);
        ApplyCornerRadius();                              // 竖线样式下窗口马上要缩到 6 宽，圆角得先降下来，不然两端被裁尖

        // 一次到位：收起尺寸 + 贴边位。窗口只在内侧缩回去，外边缘和竖线原来的位置完全重合。
        try
        {
            var size = CollapsedSize();
            var pos = CollapsedPosition(size, anchor);
            MoveResizeWin(pos, size.Width, size.Height);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "收尾落位", ex, Core.LogLevel.Debug);
        }

        if (fadeIn) FadePanelOpacity(1, 90);
        else ResetPanelOpacity();

        ReassertCollapsed();
        UpdateHitPad();                                   // 收好位就把隐形热区摆上（鼠标/手指的容错区）
    }

    private void ResetPanelOpacity() => SetPanelOpacity(1f);

    /// <summary>
    /// 把整块面板的透明度按住（不走动画）。收起后要给抓手"淡入"，就先用它把面板压到 0。
    /// 移植说明：原版走 ElementCompositionPreview 直改合成器 Visual 的 Opacity；
    ///    Avalonia 没有这套 API，直接设 <c>Panel.Opacity</c>（这一处本来就不需要动画）。
    /// </summary>
    private void SetPanelOpacity(double value)
    {
        try
        {
            StopFade();
            Panel.Opacity = value;
        }
        catch { }
    }

    /// <summary>
    /// 面板透明度从当前值过渡到 <paramref name="to"/>（展开淡入 / 收起淡出共用）。
    /// 移植说明：原版是合成器 ScalarKeyFrameAnimation + 缓出贝塞尔；Avalonia 没有逐 Visual 的
    ///    合成动画，这里用 16ms 按帧计时器做线性过渡 —— 100~140ms 的透明度变化，肉眼差别可以忽略。
    /// </summary>
    private void FadePanelOpacity(double to, double ms, Action? done = null)
    {
        try
        {
            StopFade();
            var from = Panel.Opacity;
            if (ms <= 0 || Math.Abs(to - from) < 0.001)
            {
                Panel.Opacity = to;
                done?.Invoke();
                return;
            }

            var sw = Stopwatch.StartNew();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            timer.Tick += (_, _) =>
            {
                var t = Math.Clamp(sw.Elapsed.TotalMilliseconds / ms, 0, 1);
                Panel.Opacity = from + (to - from) * t;
                if (t >= 1)
                {
                    Panel.Opacity = to;
                    StopFade();
                    done?.Invoke();
                }
            };
            _fadeTimer = timer;
            timer.Start();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "面板透明度过渡", ex, Core.LogLevel.Debug);
            Panel.Opacity = to;
            done?.Invoke();
        }
    }

    private void StopFade()
    {
        _fadeTimer?.Stop();
        _fadeTimer = null;
    }

    /// <summary>
    /// 展开滑入的起点：整块面板**完全在屏幕外**，沿"从这条边滑进来"的方向摆。
    /// 与 <see cref="EdgePosition"/> 用同一套沿边位置 —— 滑动全程只有垂直于那条边的坐标在变。
    /// </summary>
    private PixelPoint OffScreenPosition(PixelPoint target, int width, int height)
    {
        var work = WorkAreaRect();
        return _edge switch
        {
            "left" => new PixelPoint(work.X - width, target.Y),
            "right" => new PixelPoint(work.X + work.Width, target.Y),
            "top" => new PixelPoint(target.X, work.Y - height),
            _ => new PixelPoint(target.X, work.Y + work.Height)
        };
    }

    /// <summary>
    /// 沿"往屏幕外"的方向把点挪开 <paramref name="distance"/> 像素（贴哪条边就往哪边外推）。
    /// 展开滑入的起点、收起滑出的终点都靠它，两边方向正好相反。
    /// </summary>
    private PixelPoint OutwardOffset(PixelPoint from, int distance) => _edge switch
    {
        "left" => new PixelPoint(from.X - distance, from.Y),
        "right" => new PixelPoint(from.X + distance, from.Y),
        "top" => new PixelPoint(from.X, from.Y - distance),
        _ => new PixelPoint(from.X, from.Y + distance)
    };

    /// <summary>
    /// 收起滑出：整个窗口往贴着的那条边推出去，滑完交给 <paramref name="done"/> 收尾。
    ///
    /// <para>
    /// 必须推到**整块窗口都在屏幕外**（距离 = 当前厚度 + 2px 余量），而不是只推"展开宽度 − 收起宽度"：
    /// 否则滑完还剩一条展开态的窄边贴在屏幕上，紧接着又被 Resize 成抓手 ——
    /// 肉眼就是"没滑出去就突然变身"。推到全出去之后，"面板→竖线"那一下发生在屏幕外，
    /// 用户看到的是"面板滑走 → 抓手淡入"。
    /// </para>
    /// <para>
    /// 返回 false = 没有窗口可滑（句柄没就绪 / 起点终点重合），调用方退回原地淡出。
    /// </para>
    /// </summary>
    private bool SlideOutToEdge(Action done)
    {
        StopSlide();

        var hwnd = Hwnd();
        if (hwnd == IntPtr.Zero) return false;

        var from = WinPos();
        var size = WinSizePx();
        var thickness = IsFlat ? size.Height : size.Width;
        if (thickness <= 0) return false;

        var to = OutwardOffset(from, thickness + 2);
        SlideWindow(from, to, CollapseSlideMs, done);
        return true;
    }

    /// <summary>
    /// 把窗口从 <paramref name="from"/> 缓出地挪到 <paramref name="to"/>（只挪位置，不改尺寸）。
    ///
    /// <para>
    /// 最后一拍**必须**用精确坐标再挪一次：按帧插值收尾时可能还差一两像素，
    ///    不补这一下那条缝会一直留在屏幕边上。
    /// 中断（收起 / 隐藏 / 切缩放 / 重新贴边）一律只调 <see cref="StopSlide"/>：
    ///    不要在此移动窗口 —— 收起流程会在淡出后自行落位，两处同时落位会导致位置跳变。
    /// </para>
    /// </summary>
    private void SlideWindow(PixelPoint from, PixelPoint to, double ms = ExpandSlideMs, Action? done = null)
    {
        StopSlide();
        _slideTarget = to;                                // 收起打断滑入时，先摆到这里再收（见 Collapse）
        _hasSlideTarget = true;

        var hwnd = Hwnd();
        if (ms <= 0 || hwnd == IntPtr.Zero || from == to)
        {
            MoveWin(hwnd, to);
            done?.Invoke();
            return;
        }

        try
        {
            var epoch = ++_slideEpoch;
            MoveWin(hwnd, from);

            var sw = Stopwatch.StartNew();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(SlideFrameMs) };
            timer.Tick += (_, _) =>
            {
                if (epoch != _slideEpoch) return;         // 被中断了：这一拍之后不再碰窗口

                var t = Math.Clamp(sw.Elapsed.TotalMilliseconds / ms, 0, 1);
                var k = 1 - Math.Pow(1 - t, 3);           // easeOutCubic：起步快、收尾稳
                var x = from.X + (int)Math.Round((to.X - from.X) * k);
                var y = from.Y + (int)Math.Round((to.Y - from.Y) * k);
                MoveWin(hwnd, new PixelPoint(x, y));

                if (t < 1) return;

                MoveWin(hwnd, to);                        // 精确落位
                StopSlide();
                done?.Invoke();
            };
            _slideTimer = timer;
            timer.Start();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "滑入动画", ex, Core.LogLevel.Debug);
            MoveWin(Hwnd(), to);
            done?.Invoke();
        }
    }

    /// <summary>停掉滑入（不动窗口）。批次号 +1，已经排上的那一拍也会自己作废。</summary>
    private void StopSlide()
    {
        _slideEpoch++;
        _slideTimer?.Stop();
        _slideTimer = null;
    }

    /// <summary>
    /// 下一帧再确认一次"收起态"的尺寸和位置。
    /// 有些时候尺寸/位置要等系统下一帧才对得上（尤其是刚快速开关过），再兜一次就不会跑偏。
    /// 只在"仍然是收起态"时才兜 —— 用户这会儿要展开的话，不能跟展开打架。
    /// </summary>
    private void ReassertCollapsed()
    {
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (_expanded) return;

                // 已经落对了就**什么都别做**。多挪一次窗口就多一帧重绘 ——
                //    动画刚结束那一下最容易看出抖动，不能无脑再摆一次。
                var size = CollapsedSize();
                var pos = EdgePosition(size.Width, size.Height);
                var now = WinSizePx();
                var at = WinPos();
                if (now.Width == size.Width && now.Height == size.Height
                    && Math.Abs(at.X - pos.X) <= 2 && Math.Abs(at.Y - pos.Y) <= 2) return;

                Log("兜底落位｜结果=执行｜原因=尺寸或位置不符｜次数=1");
                MoveResizeWin(pos, size.Width, size.Height);
            }
            catch (Exception ex)
            {
                Core.AppLog.Catch("sidebar", "兜底落位", ex, Core.LogLevel.Debug);
            }
        });
    }

    /// <summary>
    /// 显示器缩放 / 分辨率变了：按新缩放把尺寸、贴边位置和隐形热区重算一遍。
    ///
    /// <para>
    /// 为什么必须重算：窗口自己会被 Avalonia 按 DIP 重设尺寸，但贴边位置、收起条空隙、
    /// 以及用 <see cref="Scale"/> 换算物理像素的隐形热区（<see cref="_hitPad"/>，一个**独立原生窗口**）
    /// 都不在 Avalonia 的布局里 —— 切完缩放它们还停在旧位置旧大小，用户看到的就是
    /// 「侧边栏明明在，点上去/贴边滑却没反应」。热区甚至可能横在别处挡住点击。
    /// </para>
    ///
    /// <para>
    /// 延后一帧（Loaded）再算：<c>ScalingChanged</c> 触发时，系统的 WM_DPICHANGED
    /// 新尺寸/新位置可能还没落到窗口上，立刻量会量到旧尺寸，贴边会差一截。
    /// </para>
    /// </summary>
    private void OnScalingChanged()
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (Hwnd() == IntPtr.Zero) return;

                StopSlide();                     // 缩放变了：滑入的旧坐标全作废，下面按新缩放重新落位
                ApplySize();
                MoveToEdge();                    // 末尾会 UpdateHitPad；展开态热区自己收走
                ApplyCornerRadius();             // 圆角上限跟收起条厚度走（dip 不变，兜一次）
                ResetPanelOpacity();             // 变身中途切缩放：别把面板留在半透明
                InvalidateVisual();              // 让整窗按新缩放重画一遍，别停在旧像素/旧形状

                Log($"缩放变化重排｜贴边={_edge}｜缩放={Scale():0.##}｜展开={_expanded}");
            }
            catch (Exception ex)
            {
                Core.AppLog.Catch("sidebar", "缩放变化后重排", ex, Core.LogLevel.Debug);
            }
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void Touch()
    {
        if (!_expanded || _pressed) return;
        if (App.Settings.Current.SidebarPinned) return;    // 常驻：不启动自动收起计时
        _idle.Stop();
        _idle.Start();
    }

    private void Collapse_Click(object? sender, RoutedEventArgs e) => Collapse();

    /// <summary>常驻开关：钉住 = 展开后不自动收起（手动「收起」还是能收）。</summary>
    private void Pin_Click(object? sender, RoutedEventArgs e)
    {
        var pinned = !App.Settings.Current.SidebarPinned;
        App.Settings.Current.SidebarPinned = pinned;
        App.Settings.Save();

        _idle.Stop();                       // 先把已经排队的自动收起取消掉
        UpdatePinVisual();
        Touch();                            // 松开时重新起计时；钉住时 Touch 自己会跳过
        if (pinned) StopOutsideWatch();      // 钉住 = 点别处也不收
        else if (_expanded) StartOutsideWatch();
        Log($"常驻模式｜状态={(pinned ? "开" : "关")}");
    }

    // ══════════════════════════════════════════════════════════════════
    //  点别处就收起（只认"真的点了外面"，不认焦点变化）
    //
    //  不能用"看前台窗口"的方案 —— 边条是 Topmost 工具窗口，点收起条展开时它
    //  根本拿不到前台（前台还是主界面），刚展开就会被判成"点了别处"直接收掉。
    //  现在改成只看**鼠标左键的新一次按下**：
    //   · 展开后先给 700ms 冷静期（展开那一下的按下不能算数）；
    //   · 之后每次检测到"左键从没按着 → 按着"，取光标下的窗口：
    //       是自己 / 自己的弹层（owner 链）→ 不管；否则才收起；
    //   · 光标只是移出去、或者焦点变了，都**不会**收 —— 只有真点下去才收。
    // ══════════════════════════════════════════════════════════════════

    /// <summary>展开后多久内不理会鼠标按下（dip/毫秒）：展开那一下的点击不能把自己收掉。</summary>
    private const int OutsideWatchGraceMs = 700;

    /// <summary>冷静期到期的时刻（Environment.TickCount64 毫秒）。</summary>
    private long _outsideWatchArmedAt;

    /// <summary>上一拍左键是否按着（用来识别"新的一次按下"）。</summary>
    private bool _lastLeftDown;

    /// <summary>上一拍的前台窗口（触摸不置 VK_LBUTTON，只能靠"前台变了"兜底，见 <see cref="CheckOutsideClick"/>）。</summary>
    private IntPtr _lastForeground;

    private void StartOutsideWatch()
    {
        if (App.Settings.Current.SidebarPinned) return;   // 钉住：不看守

        _outsideWatchArmedAt = Environment.TickCount64 + OutsideWatchGraceMs;
        _lastLeftDown = IsLeftButtonDown();               // 展开时如果正按着，别把这一下算成"点外面"
        _lastForeground = ForegroundOrZero();             // 展开这一刻的前台不算"变了"

        if (_outsideWatch is null)
        {
            _outsideWatch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            _outsideWatch.Tick += (_, _) => CheckOutsideClick();
        }

        _outsideWatch.Stop();
        _outsideWatch.Start();
    }

    private static IntPtr ForegroundOrZero()
    {
        try { return NativeMethods.GetForegroundWindow(); }
        catch { return IntPtr.Zero; }
    }

    // ══════════════════════════════════════════════════════════════════
    //  进程内的"按下"通知
    //
    //  为什么需要：触摸输入在 Windows 上走 WM_POINTER，**不会**把 VK_LBUTTON 置成按下状态，
    //     所以 <see cref="CheckOutsideClick"/> 里那套 GetAsyncKeyState 轮询在触摸屏上永远看不到"按下"。
    //  做法：App 给每个 Window 挂一个隧道阶段的 PointerPressed 钩子（触摸/鼠标都有），
    //     按下时通知这里。点在侧边栏自己的窗口 / 它的弹层上不算，其余窗口（主界面、工具窗…）都算"别处"。
    //     别的程序 / 桌面上的触摸点击不在本进程里，仍然由 CheckOutsideClick 的"前台变了"兜底。
    // ══════════════════════════════════════════════════════════════════

    /// <summary>给一个应用窗口挂"按下就通知侧边栏"的钩子。App 在 OnFrameworkInitializationCompleted 里统一注册。</summary>
    public static void TrackWindowForOutsideClick(Window window)
    {
        try
        {
            window.AddHandler(InputElement.PointerPressedEvent,
                (_, _) => NotifyPointerPressedInApp(window),
                RoutingStrategies.Tunnel, handledEventsToo: true);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "挂载窗口鼠标按下钩子", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>应用内任意窗口收到按下：通知所有没钉住的展开面板"是不是该收了"。</summary>
    public static void NotifyPointerPressedInApp(Window source)
    {
        if (_pool.Count == 0) return;
        foreach (var w in _pool.Values)
        {
            try { w.OnAppPointerPressed(source); }
            catch (Exception ex) { Core.AppLog.Catch("sidebar", "进程内点别处处理", ex, Core.LogLevel.Debug); }
        }
    }

    private void OnAppPointerPressed(Window source)
    {
        if (!_visible || !_expanded) return;
        if (App.Settings.Current.SidebarPinned || _pressed || SuppressAutoCollapse) return;
        if (Environment.TickCount64 < _outsideWatchArmedAt) return;   // 展开那一下自己的按下不算

        if (ReferenceEquals(source, this)) return;                    // 点在面板里

        var self = Backdrop.TryGetHwnd(this);
        var other = Backdrop.TryGetHwnd(source);
        if (self != IntPtr.Zero && other != IntPtr.Zero && IsSelfOrOwnedBy(other, self)) return;  // 自己的弹层

        Log("收起展开面板｜触发=进程内点击外部｜常驻=否");
        Collapse();
    }

    private void StopOutsideWatch()
    {
        _outsideWatch?.Stop();
    }

    private static bool IsLeftButtonDown()
    {
        try { return (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LBUTTON) & 0x8000) != 0; }
        catch { return false; }
    }

    /// <summary>检测"新的按下"落在外面 → 收起（钉住 / 按住 / 有弹层 / 冷静期内都不动）。</summary>
    private void CheckOutsideClick()
    {
        try
        {
            if (!_expanded || !_visible)
            {
                StopOutsideWatch();
                return;
            }

            var down = IsLeftButtonDown();
            var freshPress = down && !_lastLeftDown;      // 这一拍刚按下去
            _lastLeftDown = down;

            // 触摸按下不置 VK_LBUTTON（WM_POINTER 路线）—— 再补一条"前台窗口变了"：
            // 本进程内的窗口按下由 TrackWindowForOutsideClick 直接通知（见 NotifyPointerPressedInApp），
            // 这里只管**别的程序 / 桌面**：新前台不属于本进程才算点了外面。
            var fg = ForegroundOrZero();
            var fgChanged = fg != IntPtr.Zero && fg != _lastForeground;
            _lastForeground = fg;

            if (!freshPress && !fgChanged) return;        // 只认真按下 / 前台真的换了；移出去、焦点在被自己抢走都不算

            // 钉住（常驻）/ 正按着边条 / 有弹层挂着（Flyout、确认框、模块库菜单…）→ 都不收
            if (App.Settings.Current.SidebarPinned || _pressed || SuppressAutoCollapse) return;

            // 冷静期：刚刚才展开（那一下的按下不算）
            if (Environment.TickCount64 < _outsideWatchArmedAt) return;

            var self = Backdrop.TryGetHwnd(this);
            if (self == IntPtr.Zero) return;

            bool outside;
            if (freshPress)
            {
                if (!NativeMethods.GetCursorPos(out var pt)) return;

                // 光标落在哪个窗口上：自己 → 点在面板里，不是"别处"；
                // 自己的弹层（owner 链能走到自己）→ 也不收；其余（主界面/桌面/别的程序）才算。
                var target = NativeMethods.WindowFromPoint(pt);
                if (target == IntPtr.Zero) return;
                outside = !IsSelfOrOwnedBy(target, self);
            }
            else
            {
                _ = NativeMethods.GetWindowThreadProcessId(fg, out var fgPid);
                outside = fgPid != (uint)Environment.ProcessId;   // 本进程的窗口另有通知钩子，这里不重复处理
            }

            if (!outside) return;

            Log($"收起展开面板｜触发={(freshPress ? "进程内点击外部" : "前台切换到其他程序（触摸兜底）")}｜常驻=否");
            Collapse();
        }
        catch (Exception ex)
        {
            // 看守本身挂了不该影响边条使用：停掉它，退回原来的 10 秒自动收起
            StopOutsideWatch();
            Log("点别处看守异常，已停用: " + ex.Message);
        }
    }

    /// <summary>窗口 <paramref name="hwnd"/> 是不是 <paramref name="owner"/> 自己，或者它 owner 链上的子窗口。</summary>
    private static bool IsSelfOrOwnedBy(IntPtr hwnd, IntPtr owner)
    {
        var w = hwnd;
        for (var depth = 0; depth < 8 && w != IntPtr.Zero; depth++)
        {
            if (w == owner) return true;
            w = NativeMethods.GetWindow(w, NativeMethods.GW_OWNER);
        }
        return false;
    }

    /// <summary>「常驻」键的样子：钉住 = 实心钉 + 主题色；松开 = 空心钉。</summary>
    private void UpdatePinVisual()
    {
        try
        {
            var pinned = App.Settings.Current.SidebarPinned;
            if (_pinIcon is not null)
            {
                _pinIcon.Glyph = pinned ? "\uE840" : "\uE718";      // Pinned / Pin
                if (pinned)
                {
                    _pinIcon.Foreground = new SolidColorBrush(AccentColor());
                }
                else
                {
                    // 松开状态**清掉本地值、跟着主题走**：写死颜色（暗色白/亮色黑）在换主题时
                    //    不会跟着重刷（ActualThemeVariantChanged 只刷面板底色），暗色下启动再切亮色
                    //    会变成「白钉子压白底」，整颗图标消失。
                    //    清掉本地值后它回到 IconElement 默认前景（主题画刷），深浅色都自动对。
                    // 移植说明：FontIcon（FluentAvalonia）继承 IconElement，ForegroundProperty 走同一个。
                    _pinIcon.ClearValue(FontIcon.ForegroundProperty);
                }
            }

            // 网格面板顶条那颗「常驻」跟着一起换样子（两套展开样式共用同一个设置）
            if (_gridPinIcon is not null)
            {
                _gridPinIcon.Glyph = pinned ? "\uE840" : "\uE718";
                if (pinned) _gridPinIcon.Foreground = new SolidColorBrush(AccentColor());
                else _gridPinIcon.ClearValue(FontIcon.ForegroundProperty);   // 回到主题画刷，深浅色都对
            }

            if (_quickPinIcon is not null)
            {
                _quickPinIcon.Glyph = pinned ? "\uE840" : "\uE718";
                if (pinned) _quickPinIcon.Foreground = new SolidColorBrush(AccentColor());
                else _quickPinIcon.ClearValue(FontIcon.ForegroundProperty);
            }

            if (PinButton is not null)
                ToolTip.SetTip(PinButton, pinned
                    ? "常驻中：展开后不会自动收起（再点一下松开）"
                    : "常驻：展开后不自动收起（手动点「收起」还是能收）");
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "常驻外观更新", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 系统强调色。原版走 WinRT UISettings.GetColorValue(Accent)；
    /// Avalonia 对应 PlatformSettings.GetColorValues()（Win 上就是系统强调色），拿不到给经典蓝兜底。
    /// </summary>
    private static Color AccentColor()
    {
        try
        {
            var v = Application.Current?.PlatformSettings?.GetColorValues();
            if (v is not null) return v.AccentColor1;
        }
        catch { }
        return Color.FromArgb(255, 0, 120, 212);
    }


    /// <summary>隐藏：收起悬浮窗和附属工具；下次启动仍按启用设置自动打开。</summary>
    private void Hide_Click(object? sender, RoutedEventArgs e) => HideSidebar();

    /// <summary>
    /// 打开应用：把**主窗口**叫出来（可能收在托盘里、也可能只是最小化了）。
    /// 侧边栏是独立小窗，经常是屏幕上唯一露着的东西 —— 给老师留一条回主界面的近路。
    /// </summary>
    private void OpenApp_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            App.MainWindow?.ShowFromTray();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "打开主界面", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>设置里的模块清单变了（侧边布局页改完调它）：重建按钮 + 重新量尺寸贴边（左右两条都要）。</summary>
    public static void ApplyModules()
    {
        if (!App.Settings.Current.SidebarEnabled) return;
        foreach (var w in _pool.Values) w.RebuildModules();
    }

    /// <summary>
    /// 底排那几颗按钮（收起 / 常驻 / 位置复原 / 隐藏 / 打开应用）的显示开关变了
    /// （「侧边布局」页底部那六个开关，逐颗）。
    /// 跟换模块清单走同一条路：重排 + 重新量尺寸 —— 面板高矮、横条宽窄都跟着**可见颗数**变。
    /// </summary>
    public static void ApplyFooterSetting() => ApplyModules();

    private void RebuildModules()
    {
        try
        {
            BuildToolButtons();
            BuildGridButtons();
            SyncStyleViews();
            ApplyEdgeLayout();
            ApplySize();
            MoveToEdge();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "重建模块", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 「侧边布局」页改了**展开样式 / 收起样式** → 所有实例重排（跟换模块清单同一条路）。
    ///
    /// <para>
    /// 收起样式换的是**窗口尺寸**（grip 20×110 / 紧凑 12×72 → line 6×220），所以不能只换视图，
    ///    必须走完整的 ApplySize + MoveToEdge，否则收起条会按老尺寸贴边、看着就歪。
    /// </para>
    /// </summary>
    public static void ApplyStyle()
    {
        if (!App.Settings.Current.SidebarEnabled) return;
        foreach (var w in _pool.Values) w.RebuildModules();
    }

    /// <summary>
    /// 「侧边布局 → 收起条长度」滑杆动了 → 只把收起尺寸重算一遍（不重建模块按钮）。
    ///
    /// <para>
    /// 跟 <see cref="ApplyStyle"/> 的分工：那边是换**样式**（要重建按钮、换视图），
    ///    这边只动 <c>CollapsedDipW/H</c> 的两个长度值，滑杆拖动会连发很多次，
    ///    所以走这条轻路子（ApplySize + MoveToEdge + 圆角，不碰视图）。
    ///    展开态下改它没有可见变化（收起尺寸只在收起时用），但也不会出错。
    /// </para>
    /// </summary>
    public static void ApplyCollapsedLength()
    {
        if (!App.Settings.Current.SidebarEnabled) return;
        foreach (var w in _pool.Values) w.RefreshCollapsedMetrics();
    }

    /// <summary>收起条长度变了：重算尺寸 + 重新贴边（含圆角，长度短了圆角半径也会跟着缩）。</summary>
    private void RefreshCollapsedMetrics()
    {
        try
        {
            ApplySize();
            MoveToEdge();
            ApplyCornerRadius();
            BuildQuickBar();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "改收起条长度", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 按设置把四块视图摆好：两套展开样式（经典竖排 / 图标网格）二选一，
    /// 两套收起样式（抓手 / 细竖线）二选一。
    ///
    /// <para>
    /// ⚠️ 切换是**纯 IsVisible**，不动事件接线：CollapsedView 无论哪种收起样式都是同一层、
    ///    挂同一套按下/抬起/滑动处理器；GridPanel 与 ExpandedStack 同在一个 Grid 里，
    ///    可见的那块盖住另一块。
    /// </para>
    /// </summary>
    /// <summary>
    /// 标题行那颗「&lt;」：在「竖排列表」和「网格」之间切换（对应设置项 SidebarPanelStyle）。
    /// 2026-11-29：竖排工具一多就得滚动，用户要求给个一键切换。
    /// </summary>
    private void StyleToggle_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var toGrid = !UseGridStyle;
            App.Settings.Current.SidebarPanelStyle = toGrid ? "grid" : "classic";
            App.Settings.Save();
            SyncStyleViews();
            UpdateStyleToggleIcon();

            // 样式变了窗口宽高也得跟着变（网格是 3 列，比竖排宽），否则格子会挤在一起。
            ApplySize();
            MoveToEdge();
            ApplyCornerRadius();
            Core.AppLog.Info("sidebar", "展开样式切换｜样式=" + (toGrid ? "grid" : "classic"));
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "切换展开样式", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>「&lt;」在竖排时指向网格、在网格时指回竖排。</summary>
    private void UpdateStyleToggleIcon()
    {
        try
        {
            if (StyleToggleIcon is null) return;
            StyleToggleIcon.Glyph = UseGridStyle ? "\uE76B" : "\uE76B";
            if (StyleToggleButton is not null)
                Avalonia.Controls.ToolTip.SetTip(StyleToggleButton, UseGridStyle ? "切回竖排列表" : "切换成网格");
        }
        catch { }
    }


    /// <summary>
    /// 网格样式底部那行快捷按钮：按设置 <c>SidebarQuickButtons</c> 动态生成。
    /// 2026-11-29（用户：下面这排也要能自定义）：原来是写死的四颗，现在顺序/数量都能改。
    /// </summary>
    private void BuildQuickBar()
    {
        try
        {
            if (QuickGrid is null || QuickBar is null) return;

            var ids = (App.Settings.Current.SidebarQuickButtons ?? "")
                .Split(new[] { ',', '，', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim().ToLowerInvariant())
                .Where(x => x.Length > 0)
                .Distinct()          // 老存档里可能有重复项（写入端以前没去重），这里再兜一道
                .ToList();

            QuickGrid.Children.Clear();
            QuickGrid.ColumnDefinitions.Clear();

            if (ids.Count == 0)
            {
                QuickBar.IsVisible = false;
                return;
            }

            QuickBar.IsVisible = true;
            for (var i = 0; i < ids.Count; i++)
                QuickGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));

            for (var i = 0; i < ids.Count; i++)
            {
                var (glyph, text, handler) = QuickButtonSpec(ids[i]);
                if (handler is null) continue;

                var icon = new FontIcon { Glyph = glyph, FontSize = 16, HorizontalAlignment = HorizontalAlignment.Center };
                if (ids[i] == "pin") _quickPinIcon = icon;

                var btn = new Button
                {
                    MinWidth = 0,
                    MinHeight = 46,
                    Padding = new Thickness(2, 4),
                    Margin = new Thickness(2, 0),
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    Content = new StackPanel
                    {
                        Spacing = 2,
                        Children =
                        {
                            icon,
                            new TextBlock { Text = text, FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center },
                        },
                    },
                };
                ToolTip.SetTip(btn, text);
                btn.Tag = ids[i];                 // 模块类按钮靠 Tag 走 Tool_Click
                btn.Click += handler;

                Grid.SetColumn(btn, i);
                QuickGrid.Children.Add(btn);
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "生成快捷按钮行", ex, Core.LogLevel.Debug);
        }
    }

    private FontIcon? _quickPinIcon;

    private (string Glyph, string Text, EventHandler<RoutedEventArgs>? Handler) QuickButtonSpec(string id)
    {
        // 2026-11-29（用户：快捷按钮要能加所有组件）：先按侧栏模块表查，查到就用模块自己的图标/名字，
        // 点击等同点侧栏里那一颗（见 InvokeModule）。
        var m = SidebarModules.Find(id);
        if (m is not null)
        {
            var module = m;
            return (module.Glyph, SidebarModule.LabelOf(module), (s2, e) => Tool_Click(s2, e));
        }
        return id switch
        {
            "fold" => ("\uE76B", "收起", (_, e) => Collapse_Click(this, e)),
            "pin" => ("\uE718", "常驻", (_, e) => Pin_Click(this, e)),
            "hide" => ("\uED1A", "隐藏", (_, e) => Hide_Click(this, e)),
            "openapp" => ("\uE80F", "打开应用", (_, e) => QuickOpenApp_Click(this, e)),
            "shutdown" => ("\uE7E8", "关机", (_, e) => QuickShutdown_Click(this, e)),
            "lock" => ("\uE72E", "锁定", (_, e) => QuickLock_Click(this, e)),
            "restart" => ("\uE72C", "重启", (_, e) => QuickRestart_Click(this, e)),
            _ => ("", "", null),
        };
    }


    // ── 网格样式：拉左边缘改列数（2026-11-29）──────────────────────
    // 侧栏贴右边时，左边那条缝就是"多宽"，宽度换算成列数即时生效，
    // 拖的过程中就能看到格子数量变化（松手不用再做别的）。

    private bool _gridColDrag;
    private const double GridColDragEdgeDip = 12;

    private void GridPanel_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        try
        {
            if (!UseGridStyle) return;
            var p = e.GetPosition(this);              // 窗口坐标
            var left = GridPanel.Bounds.X - 4;         // 面板左缘（窗口坐标）
            if (p.X > left + GridColDragEdgeDip) return;

            _gridColDrag = true;
            e.Pointer.Capture(GridPanel);
            e.Handled = true;
        }
        catch { }
    }

    private void GridPanel_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_gridColDrag) return;
        try
        {
            var p = e.GetPosition(this);
            var widthDip = Math.Max(80, Bounds.Width - p.X);      // 从指针到窗口右缘 = 想要的面板宽
            var cell = GridCellDip;
            var target = (int)Math.Round((widthDip - 16) / cell);
            target = Math.Clamp(target, 2, 6);

            if (target != App.Settings.Current.SidebarGridColumns)
            {
                App.Settings.Current.SidebarGridColumns = target;
                App.Settings.Save();
                ApplySize();
                RenderGridPageNow();
                Core.AppLog.Info("sidebar", "拖拽改列数｜列=" + target + "｜宽=" + (int)widthDip + "dip");
            }
            e.Handled = true;
        }
        catch { }
    }

    private void GridPanel_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_gridColDrag) return;
        _gridColDrag = false;
        try { e.Pointer.Capture(null); ApplySize(); MoveToEdge(); ApplyCornerRadius(); } catch { }
    }

    private void SyncStyleViews()
    {
        try
        {
            var grid = UseGridStyle;

            GridPanel.IsVisible = grid;
            ExpandedStack.IsVisible = !grid;

            if (grid) RenderGridPageNow();
            UpdateStyleToggleIcon();
            BuildQuickBar();   // 快捷行按设置重建（原来只在改长度时才建，导致一开始是空条）

            // 收起样式的内芯：只有「圆角抓手」画那截 5×48，细竖线保持光溜溜（见 ApplyCollapsedGrip）。
            ApplyCollapsedGrip();
            ApplyCornerRadius();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "切换样式", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 收起态的内芯小条（上游原版那个「圆角抓手」）：标准档 5×48 dip、紧凑档 4×34，
    /// 圆角 3、透明度 0.6，竖条时竖着、横条时横着。窗口尺寸仍由
    /// <see cref="CollapsedDipW"/> / <see cref="CollapsedDipH"/> 决定，这里只摆内芯、按样式决定显不显。
    /// 只在 grip 样式画内芯，line 样式保持无内芯（细竖线的既定外观）。
    /// </summary>
    private void ApplyCollapsedGrip()
    {
        try
        {
            // 尺寸照抄上游：标准档 5×48，紧凑档 4×34
            var flat = IsFlat;
            var gripLong = CompactCollapsed ? 34 : 48;
            var gripStub = CompactCollapsed ? 4 : 5;
            GripStack.Orientation = flat ? Orientation.Horizontal : Orientation.Vertical;
            Grip.Width = flat ? gripLong : gripStub;
            Grip.Height = flat ? gripStub : gripLong;
            GripStack.IsVisible = !UseLineCollapsed;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "摆放收起抓手", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 窗口圆角不能超过**半宽**：收起成细竖线后窗口只有 6dip 宽，
    /// 还按 XAML 里写死的 8 裁，GDI 区域就会把两端裁成尖的（椭圆比矩形宽）。
    /// 展开态一律用默认 8，别跟着网格面板的尺寸缩。
    /// </summary>
    private void ApplyCornerRadius()
    {
        try
        {
            double minDip;
            if (_expanded)
            {
                minDip = UseGridStyle
                    ? Math.Min(GridPanelDip().W, GridPanelDip().H)
                    : Math.Min(ExpandedThicknessDip, PanelLengthDip);
            }
            else
            {
                minDip = Math.Min(CollapsedDipW, CollapsedDipH);
            }

            var r = Math.Min(RoundedCorners.DefaultCornerRadiusDip, Math.Max(1, minDip / 2.0));
            Panel.CornerRadius = new CornerRadius(r);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "计算侧栏圆角", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 快捷应用栏摆在工具上方（竖排时）。对应「侧边栏 → 快捷应用的位置」=
    /// 工具左侧 / 工具上方（上游 dv1.2.5 的 <c>SidebarPinnedPosition</c>）。
    /// 横条（贴上/下边）不吃这项：固定排在「工具」与「底排」之间。
    /// </summary>
    private bool PinnedAbove =>
        !IsFlat && string.Equals(App.Settings.Current.SidebarPinnedPosition, "top", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 快捷应用独立栏额外占的宽度：只有「竖排 + 摆在左侧 + 真有应用」时才另起一列，
    /// 与上游 SoftwareBarWidth 同口径（左栏 = 工具列的内宽 + 1 的右侧分隔线）。
    /// </summary>
    private int SoftwareBarWidth =>
        HasPinnedApps && !IsFlat && !PinnedAbove ? SoftwarePaneWidth + 1 : 0;

    /// <summary>左侧快捷应用栏的宽度（= 工具列内宽，与上游 CellWidth 同口径；面板边距 10 + 分隔线 1）。</summary>
    private int SoftwarePaneWidth => Math.Max(48, ExpandedThicknessDip - 10);

    /// <summary>磁贴按钮（Tag = pinapp:…）—— 与模块按钮共用 _toolButtons，算工具行列数时要扣掉。</summary>
    private static bool IsPinnedButton(Button b) =>
        b.Tag is string t && t.StartsWith("pinapp:", StringComparison.Ordinal);

    private int ModuleButtonCount =>
        Math.Max(1, _toolButtons.Count(b => !IsPinnedButton(b)));

    /// <summary>
    /// 按 AppSettings.SidebarModuleIds（= 「侧边布局」页里勾选+排序的结果）生成工具按钮。
    /// 清单里认不出来的 id（老设置里存了后来删掉的模块）直接跳过，不会崩。
    /// </summary>
    private void BuildToolButtons()
    {
        ToolStack.Children.Clear();
        SoftwareStack.Children.Clear();
        _toolButtons.Clear();

        // 快捷应用（自上游 dv1.2.4-insider1.4 移植）：模块单独取出，渲染成独立应用栏的磁贴而不是模块按钮
        //（自上游 dv1.2.5 起按 SidebarPinnedPosition 摆左侧 / 上方 / 横条中间；磁贴不再混进 ToolStack 按钮流）。
        var (pinnedModule, pinnedApps) = TakePinned();
        var pinnedUsed = pinnedModule is not null && pinnedApps.Count > 0
            ? AddPinnedTiles(pinnedApps) : 0;
        if (pinnedUsed == 0) SoftwarePane.IsVisible = false;

        foreach (var id in App.Settings.Current.SidebarModuleIds ?? Array.Empty<string>())
        {
            var m = SidebarModules.Find(id);
            if (m is null) continue;
            if (m.Kind == SidebarModuleKinds.Pinned) continue;   // 已按应用磁贴渲染，跳过模块位本身

            var content = new StackPanel { Spacing = 3 };
            content.Children.Add(new FontIcon
            {
                Glyph = m.Glyph,
                // 紧凑档（SidebarExpandedDensity = compact）图标按 CompactScale 缩一点；
                // 按钮本身的最小尺寸（MinHeight 52）不跟着缩 —— 细条上的键必须点得中。
                FontSize = CompactBody ? 20 * CompactScale : 20,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
            });
            content.Children.Add(new TextBlock
            {
                Text = SidebarModule.LabelOf(m),
                FontSize = CompactBody ? 11 * CompactScale : 11,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
            });

            var btn = new Button
            {
                Tag = m.Id,
                MinWidth = 0,
                MinHeight = 52,
                Padding = new Thickness(0, 8, 0, 8),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                Content = content
            };
            // **故意不给模块按钮挂 ToolTip**：展开面板上本来就显示模块名，tooltip 纯冗余；
            //    且 tooltip 是 Popup，弹出后按下去那一下会被 Popup 的轻 dismiss 吃掉，
            //    表现为「按钮点第一次没反应需要点第二次」。模块按钮是高频点击件，
            //    宁可没有提示也不能丢点击。

            if (m.Kind == SidebarModuleKinds.Action && TeachingActions.IsHold(m.Id))
            {
                // 按住型（放大镜）：按下开始 → 松手结束。按住期间别让侧边栏自动收起，
                // 否则按钮被一起收走、指针捕获也会断，放大镜就"按两下才亮"了。
                var holdId = m.Id;
                // handledEventsToo: true —— Button 内部会把 PointerPressed 标成 handled
                //（WinUI 的 UIElement 路由事件 → Avalonia 挂在控件实例上：control.AddHandler(event, handler, route, handledEventsToo)）
                btn.AddHandler(InputElement.PointerPressedEvent,
                    new EventHandler<PointerPressedEventArgs>((_, _) =>
                    {
                        SuppressAutoCollapse = true;
                        TeachingActions.Begin(holdId);
                    }), RoutingStrategies.Bubble, true);
                btn.AddHandler(InputElement.PointerReleasedEvent,
                    new EventHandler<PointerReleasedEventArgs>((_, _) => EndHold(holdId)), RoutingStrategies.Bubble, true);
                btn.AddHandler(InputElement.PointerCaptureLostEvent,
                    new EventHandler<PointerCaptureLostEventArgs>((_, _) => EndHold(holdId)), RoutingStrategies.Bubble, true);
            }
            else
            {
                btn.Click += Tool_Click;
            }

            ToolStack.Children.Add(btn);
            _toolButtons.Add(btn);
        }

        // 一个模块都没选：面板里给一句说明，别让用户以为坏了
        // （快捷应用磁贴也算内容：只添加了应用、没勾任何模块时不再弹这句）
        if (_toolButtons.Count == 0 && pinnedUsed == 0)
        {
            ToolStack.Children.Add(new TextBlock
            {
                Text = "还没选模块\n去「侧边布局」挑几个",
                FontSize = 11,
                Opacity = 0.7,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                Margin = new Thickness(2, 6, 2, 6)
            });
        }
    }

    // ── 快捷应用磁贴（自上游 dv1.2.4-insider1.4 移植）──────────────────────

    /// <summary>
    /// 把应用铺成磁贴，放进独立的应用栏（<see cref="SoftwareStack"/>，容器 <see cref="SoftwarePane"/>）；
    /// 返回铺下的颗数（给「还没选模块」提示做判断）。
    ///
    /// <para>
    /// 2026-12-19 对齐上游 dv1.2.5：快捷应用不再插在工具按钮流里，而是独立成栏，按
    /// <c>SidebarPinnedPosition</c> 摆：竖排 left = 左侧贯穿整列的独立列（<see cref="ApplyBodyLayout"/>），
    /// top = 排在工具上方（同一列、独立行），贴上/下边 = 夹在「工具」与「底排」之间的一行。
    /// 图标网格样式（<c>UseGridStyle</c>）下仍由 <see cref="BuildGridButtons"/> 把磁贴铺进网格，
    /// 不丢快捷应用入口。
    /// </para>
    ///
    /// <para>
    /// 图标走 <see cref="AppIconService.Get"/>（shell 取图标，带缓存），⛔ 别用文件缩略图：
    /// 开始菜单的 .lnk 用缩略图接口取不到，只剩通用字形（上游同一条踩坑结论）。
    /// </para>
    /// </summary>
    private int AddPinnedTiles(List<PinnedApp> apps)
    {
        SoftwareStack.Children.Clear();
        foreach (var app in apps)
        {
            var btn = BuildPinnedTile(app);
            SoftwareStack.Children.Add(btn);
            _toolButtons.Add(btn);
        }

        // 独立栏有没有内容：没应用时整块栏藏掉（行列归属见 ApplyBodyLayout）。
        SoftwarePane.IsVisible = apps.Count > 0;
        return apps.Count;
    }

    /// <summary>一颗应用磁贴：图标（取不到退回 E731 字形）+ 显示名。单击启动，右键「打开 / 移除」。</summary>
    private Button BuildPinnedTile(PinnedApp app)
    {
        // 图标宿主：字形垫底、取到真图标就盖上（与上游 BuildSoftwareTile / AddPinnedButton 同思路）
        var iconHost = new Grid
        {
            Width = CompactBody ? 20 * CompactScale + 4 : 24,
            Height = CompactBody ? 20 * CompactScale + 4 : 24,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
        };
        var glyph = new FontIcon
        {
            Glyph = "\uE731",
            FontSize = CompactBody ? 20 * CompactScale : 20,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        var image = new Image
        {
            Width = CompactBody ? 16 * CompactScale : 16,
            Height = CompactBody ? 16 * CompactScale : 16,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            IsVisible = false,
        };
        iconHost.Children.Add(glyph);
        iconHost.Children.Add(image);
        LoadPinnedIcon(image, glyph, app.Path);

        var content = new StackPanel { Spacing = 3 };
        content.Children.Add(iconHost);
        content.Children.Add(new TextBlock
        {
            Text = PinnedAppLauncher.DisplayName(app),
            FontSize = CompactBody ? 11 * CompactScale : 11,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        var btn = new Button
        {
            Tag = $"pinapp:{app.Id}",
            MinWidth = 0,
            MinHeight = 52,
            Padding = new Thickness(0, 8, 0, 8),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            Content = content,
        };
        // 与模块按钮同一条结论：不给磁贴挂 ToolTip（Popup 会吃掉点击，见 BuildToolButtons 注释）。

        btn.Click += PinnedApp_Click;

        // 右键菜单：打开 / 移除（菜单项照上游；本仓库 MenuFlyout+MenuItem 的写法见 UninstallPage.ShowAppMenu）
        var openItem = new MenuItem { Header = "打开", Tag = $"pinapp:{app.Id}" };
        openItem.Click += PinnedApp_Click;
        var removeItem = new MenuItem { Header = "移除", Tag = $"pinapp:{app.Id}" };
        removeItem.Click += PinnedApp_Remove_Click;
        var flyout = new MenuFlyout();
        flyout.Items.Add(openItem);
        flyout.Items.Add(removeItem);
        btn.ContextFlyout = flyout;

        return btn;
    }

    /// <summary>
    /// 快捷应用的图标。走 shell 取图标而不是文件缩略图 ——
    /// 开始菜单里的 .lnk 用缩略图接口多半取不到，只剩一个通用字形（上游同款结论）。
    /// </summary>
    private static void LoadPinnedIcon(Image image, FontIcon fallback, string path)
    {
        try
        {
            var source = AppIconService.Get(path);
            if (source is null) return;

            image.Source = source;
            image.IsVisible = true;
            fallback.IsVisible = false;
        }
        catch
        {
            // 取不到就留着字形垫底，不提示
        }
    }

    private void PinnedApp_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control element || element.Tag is not string tag) return;
        if (!tag.StartsWith("pinapp:", StringComparison.Ordinal)) return;

        var app = PinnedAppLauncher.FindById(tag["pinapp:".Length..]);
        if (app is null) return;

        if (PinnedAppLauncher.Launch(app) is { } error)
        {
            // 启动失败：本地没有上游的 ShowPinnedError 弹层分支，借用「要先问一句」那套
            // 原生 Flyout 当提示通道（不弹确认、只给「知道了」）。
            ShowPinnedError(element as Button, error);
            return;
        }

        Collapse();                                        // 成功启动才收起边条，别挡住刚开的程序
    }

    private void PinnedApp_Remove_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control element || element.Tag is not string tag) return;
        if (!tag.StartsWith("pinapp:", StringComparison.Ordinal)) return;
        if (!PinnedAppLauncher.RemoveById(tag["pinapp:".Length..])) return;

        // 清单变了：重建磁贴 + 重新量尺寸（与模块清单变更同一条路）
        RebuildModules();
    }

    /// <summary>磁贴启动失败的提示：借确认 Flyout 的皮，只给「知道了」，不摆红键。</summary>
    private void ShowPinnedError(Button? anchor, string message)
    {
        SuppressAutoCollapse = true;
        ShowConfirmFlyout(anchor, "快捷应用", message, "知道了", () => { },
            onClosed: () => { SuppressAutoCollapse = false; }, dangerStyle: false);
    }

    // ── 展开样式的第二套：图标网格 ──────────────────────────

    /// <summary>网格里固定补的两颗格子的 id（**不是模块 id**，只活在内存里，不进设置存档）。</summary>
    private const string GridHomeId = "__home";
    private const string GridSettingsId = "__settings";

    /// <summary>
    /// 「展开样式 = 图标网格」那一套的格子：**同一份模块清单**（用户在「侧边布局」勾的那些），
    /// 末尾固定补「主页」「设置」两颗 —— 跟参考图里的 主页 / 设置 对应。
    ///
    /// <para>
    /// 这里只把格子建出来放进 <see cref="_gridCells"/>；摆到 <c>ToolGrid</c> 上、翻页都归
    ///    <see cref="RenderGridPage"/> 管。为什么不每页重建 Button：重建会把按住型模块（放大镜）
    ///    的指针捕获、以及按钮的悬停/回弹动画全部弄断。
    /// </para>
    /// </summary>
    private void BuildGridButtons()
    {
        _gridCells.Clear();
        _gridPage = 0;

        foreach (var id in App.Settings.Current.SidebarModuleIds ?? Array.Empty<string>())
        {
            var m = SidebarModules.Find(id);
            if (m is null) continue;                       // 老设置里留下的已删模块：跳过，不崩
            if (m.Kind == SidebarModuleKinds.Pinned)
            {
                // 快捷应用：模块位不进格子，换成应用磁贴（图标走 AppIconService，与竖排同口径）
                var (_, apps) = TakePinned();
                foreach (var app in apps)
                    _gridCells.Add(CreatePinnedGridCell(app));
                continue;
            }
            _gridCells.Add(CreateGridCell(m.Id, m.Glyph, SidebarModule.LabelOf(m), m.Note ?? m.Name, m));
        }

        // 固定补两颗（放最后 —— 翻到最后一页总能找到）
        _gridCells.Add(CreateGridCell(GridHomeId, "\uE80F", "主页", "打开应用主界面（主窗口在托盘里或最小化时，点它叫出来）", null));
        _gridCells.Add(CreateGridCell(GridSettingsId, "\uE713", "设置", "打开应用设置页", null));
    }

    /// <summary>建一颗网格格子。<paramref name="m"/> 为 null = 固定补的那两颗（主页 / 设置）。</summary>
    private Control CreateGridCell(string id, string glyph, string shortName, string tip, SidebarModule? m)
    {
        var cell = GridCellDip;
        var content = new StackPanel { Spacing = 3 };
        content.Children.Add(new FontIcon
        {
            Glyph = glyph,
            FontSize = GridIconFontSize(cell),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
        });
        content.Children.Add(new TextBlock
        {
            Text = shortName,
            FontSize = GridLabelFontSize(cell),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
        });

        var btn = new Button
        {
            Tag = id,
            MinWidth = cell,
            MinHeight = cell,
            Padding = new Thickness(2, 6, 2, 6),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            Content = content
        };
        ToolTip.SetTip(btn, tip);

        if (m is not null && m.Kind == SidebarModuleKinds.Action && TeachingActions.IsHold(m.Id))
        {
            // 按住型（放大镜）：跟经典竖排那套一模一样 —— 按下开始、松手结束，
            // 按住期间压住自动收起，免得面板被收走把指针捕获也一起断掉。
            var holdId = m.Id;
            btn.AddHandler(InputElement.PointerPressedEvent,
                new EventHandler<PointerPressedEventArgs>((_, _) =>
                {
                    SuppressAutoCollapse = true;
                    TeachingActions.Begin(holdId);
                }), RoutingStrategies.Bubble, true);
            btn.AddHandler(InputElement.PointerReleasedEvent,
                new EventHandler<PointerReleasedEventArgs>((_, _) => EndHold(holdId)), RoutingStrategies.Bubble, true);
            btn.AddHandler(InputElement.PointerCaptureLostEvent,
                new EventHandler<PointerCaptureLostEventArgs>((_, _) => EndHold(holdId)), RoutingStrategies.Bubble, true);
        }
        else
        {
            btn.Click += GridCell_Click;
        }

        return btn;
    }

    /// <summary>
    /// 网格样式里的快捷应用格子：与 <see cref="CreateGridCell"/> 同款尺寸/字号，
    /// 图标换应用真图标（AppIconService），点击转 <see cref="PinnedApp_Click"/>。
    /// </summary>
    private Control CreatePinnedGridCell(PinnedApp app)
    {
        var cell = GridCellDip;
        var iconHost = new Grid
        {
            Width = Math.Round(cell * 22.0 / GridCellDefaultDip, 1) + 4,
            Height = Math.Round(cell * 22.0 / GridCellDefaultDip, 1) + 4,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
        };
        var glyph = new FontIcon
        {
            Glyph = "\uE731",
            FontSize = GridIconFontSize(cell),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        var image = new Image
        {
            Width = Math.Round(cell * 16.0 / GridCellDefaultDip, 1),
            Height = Math.Round(cell * 16.0 / GridCellDefaultDip, 1),
            Stretch = Stretch.Uniform,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            IsVisible = false,
        };
        iconHost.Children.Add(glyph);
        iconHost.Children.Add(image);
        LoadPinnedIcon(image, glyph, app.Path);

        var content = new StackPanel { Spacing = 3 };
        content.Children.Add(iconHost);
        content.Children.Add(new TextBlock
        {
            Text = PinnedAppLauncher.DisplayName(app),
            FontSize = GridLabelFontSize(cell),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = cell - 8,
        });

        var btn = new Button
        {
            Tag = $"pinapp:{app.Id}",
            MinWidth = cell,
            MinHeight = cell,
            Padding = new Thickness(2, 6, 2, 6),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            Content = content,
        };
        // 网格格子统一走 GridCell_Click：那边有横滑手势的收尾判定，直接挂 PinnedApp_Click
        // 会在滑动结束时误当点击触发（见 GridCell_Click 注释）。
        btn.Click += GridCell_Click;
        return btn;
    }

    // 格子里图标与短名的字号都按边长等比缩放：60 dip 时是 22 / 10.5（老观感），
    // 调大调小两边一起走，不会出现"格子变大、字还那么小"的空洞感。
    private static double GridIconFontSize(int cell) => Math.Round(cell * 22.0 / GridCellDefaultDip, 1);

    private static double GridLabelFontSize(int cell) => Math.Round(cell * 10.5 / GridCellDefaultDip, 1);

    /// <summary>
    /// 「网格图标大小」改了：把**已经建好**的格子就地改尺寸与字号，然后重新量一遍面板。
    ///
    /// <para>
    /// ⚠️ 不重建格子（不走 <see cref="BuildGridButtons"/>）：滑杆是拖动时连续触发的，
    /// 重建会拆掉按钮、断掉悬停动画与按住型（放大镜）的指针捕获，拖动过程中一路闪。
    /// </para>
    /// </summary>
    public static void ApplyGridCellSize()
    {
        foreach (var w in _pool.Values)
        {
            try
            {
                w.RefreshGridCellSize();
                w.SnapToSetting();                        // 尺寸变了要重新量 + 重新贴边
            }
            catch { }
        }
    }

    /// <summary>把现有格子的边长 / 字号刷成当前设置值（见 <see cref="ApplyGridCellSize"/>）。</summary>
    private void RefreshGridCellSize()
    {
        var cell = GridCellDip;
        var iconSize = GridIconFontSize(cell);
        var labelSize = GridLabelFontSize(cell);

        foreach (var control in _gridCells)
        {
            if (control is not Button btn) continue;
            btn.MinWidth = cell;
            btn.MinHeight = cell;

            if (btn.Content is not StackPanel sp) continue;
            if (sp.Children.Count > 0 && sp.Children[0] is FontIcon icon) icon.FontSize = iconSize;
            if (sp.Children.Count > 1 && sp.Children[1] is TextBlock label) label.FontSize = labelSize;
        }

        // 网格高度是按边长算死的（见 RenderGridPage）：尺寸变了这里也得跟着改，
        // 否则行高还是老值，格子会被拉扁或被裁。
        try { RenderGridPageNow(); } catch { }
    }

    /// <summary>网格里那两颗固定格子（主页 / 设置）的动作；其余格子转给经典那套 <see cref="Tool_Click"/>。</summary>
    private void GridCell_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string id) return;

        // 这一下是横滑手势的收尾，不是点格子：Button 的 Click 先于 ToolGrid 的抬手处理器触发，
        // 所以这里看到的 _gridSwiping 还是滑动时置上的标记（见 ToolGrid_PointerMoved）。
        if (_gridSwiping) return;

        try
        {
            if (id == GridHomeId)
            {
                // 「主页」＝底排那颗「打开应用」的等价物，所以同样**不收起**边条
                App.MainWindow?.ShowFromTray();
                return;
            }

            if (id == GridSettingsId)
            {
                // 「设置」＝跳主窗口的某一页，跟模块里 kind=page 的一样：先把边条收了，别挡着主窗口
                Collapse();
                App.MainWindow?.ShowFromTray();
                App.MainWindow?.Shell.NavigateTo("settings");
                return;
            }

            // 快捷应用磁贴（Tag = pinapp:{应用Id}）：不进模块表，直接转磁贴那套点击逻辑
            if (id.StartsWith("pinapp:", StringComparison.Ordinal))
            {
                PinnedApp_Click(sender, e);
                return;
            }

            Tool_Click(sender, e);                          // 模块：跟竖排共用同一套点击逻辑
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "网格格子打开", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 把当前页的格子摆进 <c>ToolGrid</c>，并按页数显隐 / 重建分页点。
    ///
    /// <para>
    /// 列数会随"贴哪条边"变（左右 4 列 / 上下 8 列），所以每次都重设行列定义；
    ///    格子本身**不重建**，只是从上一个父容器里搬过来（<c>Children.Clear()</c> 会先摘干净）。
    /// </para>
    /// </summary>
    private void RenderGridPage()
    {
        try
        {
            var cols = GridCols;
            var rows = GridRows;
            var per = cols * rows;
            var pages = GridPages;
            if (_gridPage >= pages) _gridPage = 0;           // 模块变少了：这一页已经不存在

            ToolGrid.Children.Clear();
            ToolGrid.ColumnDefinitions.Clear();
            ToolGrid.RowDefinitions.Clear();
            for (var c = 0; c < cols; c++)
                ToolGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (var r = 0; r < rows; r++)
                ToolGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            // 锁死网格区高度：外层 GridPanel 是竖排 StackPanel，ToolGrid 的期望高取自当前页
            // 格子数 —— 翻到格子少的一页 Star 行塌下去，底下的分页点 / QuickBar 会整体上移。
            // 按行数算死高度，翻页时快捷设置行位置纹丝不动。
            ToolGrid.Height = rows * GridCellDip + (rows - 1) * GridGapDip;

            for (var i = 0; i < per; i++)
            {
                var idx = _gridPage * per + i;
                if (idx >= _gridCells.Count) break;
                var cell = _gridCells[idx];
                Grid.SetRow(cell, i / cols);
                Grid.SetColumn(cell, i % cols);
                ToolGrid.Children.Add(cell);
            }

            BuildPagerDots(pages);

            // 分页行（◀ 点 ▶）：多页才露面（单页没有可翻的东西）
            var showPager = pages > 1;
            PagerRow.IsVisible = showPager;
            GridPrevPage.IsVisible = showPager;
            GridNextPage.IsVisible = showPager;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "网格翻页", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 「立刻换页、不走过渡」的入口：主题变更、换展开样式这类**重新渲染**用它。
    /// 与 <see cref="GoToPage"/> 的区别只在动画 —— 顺带把可能停在半路的透明度归 1。
    /// </summary>
    private void RenderGridPageNow()
    {
        CancelGridFade();
        RenderGridPage();
    }

    /// <summary>
    /// 把 <c>ToolGrid</c> 的透明度从当前值过渡到 <paramref name="to"/>（翻页淡出 / 淡入共用）。
    ///
    /// <para>
    /// 与 <see cref="FadePanelOpacity"/> 同一套写法（16ms 按帧、线性），但用**独立**计时器：
    /// 面板自身的展开 / 收起淡入淡出可能同时在跑，共用一个计时器会互相掐断。
    /// </para>
    /// </summary>
    private void FadeGridTo(double to, double ms, Action? done = null)
    {
        try
        {
            StopGridFade();
            var from = ToolGrid.Opacity;
            if (ms <= 0 || Math.Abs(to - from) < 0.001)
            {
                ToolGrid.Opacity = to;
                done?.Invoke();
                return;
            }

            var sw = Stopwatch.StartNew();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            timer.Tick += (_, _) =>
            {
                var t = Math.Clamp(sw.Elapsed.TotalMilliseconds / ms, 0, 1);
                ToolGrid.Opacity = from + (to - from) * t;
                if (t >= 1)
                {
                    ToolGrid.Opacity = to;
                    StopGridFade();
                    done?.Invoke();
                }
            };
            _gridFadeTimer = timer;
            timer.Start();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "网格透明度过渡", ex, Core.LogLevel.Debug);
            ToolGrid.Opacity = to;
            done?.Invoke();
        }
    }

    private void StopGridFade()
    {
        _gridFadeTimer?.Stop();
        _gridFadeTimer = null;
    }

    /// <summary>
    /// 取消进行中的翻页过渡，并把网格恢复到不透明。
    ///
    /// <para>
    /// 收起面板、换展开样式、主题变更这类"重新渲染"的场合必须调：否则透明度停在半路，
    /// 下次展开整块网格是半透明的，看起来像坏了。
    /// </para>
    /// </summary>
    private void CancelGridFade()
    {
        _gridFadeEpoch++;                                  // 作废已经排上的那一段收尾
        _gridFadeTarget = -1;
        _gridFadingOut = false;
        StopGridFade();
        try { ToolGrid.Opacity = 1; } catch { }
    }

    /// <summary>
    /// 分页点。一页放得下就整行收掉（面板也跟着矮一截，见 <see cref="GridPanelDip"/>）。
    /// 圆点外面包一层 Button 当触摸靶（8dip 的点在触屏上点不中）。
    /// </summary>
    private void BuildPagerDots(int pages)
    {
        PagerRow.IsVisible = pages > 1;
        PagerDots.Children.Clear();
        if (pages <= 1) return;

        var dark = Root.ActualThemeVariant == ThemeVariant.Dark;
        var idle = new SolidColorBrush(dark ? Color.FromRgb(0x8A, 0x8A, 0x8A) : Color.FromRgb(0x60, 0x60, 0x60));
        var accent = new SolidColorBrush(AccentColor());

        for (var p = 0; p < pages; p++)
        {
            var me = p;
            var dot = new Border
            {
                Width = 8,
                Height = 8,
                CornerRadius = new CornerRadius(4),
                Opacity = p == _gridPage ? 1.0 : 0.35,
                Background = p == _gridPage ? accent : idle,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            var hit = new Button
            {
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(7, 9),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Content = dot
            };
            // Avalonia 的 ToolTip 是**附加属性**，C# 里只能用 SetTip 写，不能塞进对象初始化器
            ToolTip.SetTip(hit, "第 " + (p + 1) + " / " + pages + " 页");
            hit.Click += (_, _) => GoToPage(me);
            PagerDots.Children.Add(hit);
        }
    }

    /// <summary>网格上滚滚轮翻页（触屏直接点分页点）。</summary>
    private void GridPanel_Wheel(object? sender, PointerWheelEventArgs e)
    {
        try
        {
            if (!UseGridStyle || GridPages <= 1) return;
            var next = _gridPage + (e.Delta.Y < 0 ? 1 : -1);
            if (next < 0) next = GridPages - 1;
            if (next >= GridPages) next = 0;
            if (next == _gridPage) return;
            e.Handled = true;
            GoToPage(next);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "网格滚轮翻页", ex, Core.LogLevel.Debug);
        }
    }

    // ── 网格换页：两侧半透明小箭头 + 触屏左右滑动 ──

    /// <summary>翻一页（dir = +1 下一页 / -1 上一页，循环）。滚轮、箭头、触屏滑动共用这一个入口。</summary>
    private void FlipPage(int dir)
    {
        if (GridPages <= 1) return;
        var next = (_gridPage + dir) % GridPages;
        if (next < 0) next += GridPages;
        if (next == _gridPage) return;
        GoToPage(next);
    }

    /// <summary>
    /// 跳到指定页 —— 箭头、分页点、滚轮、触屏滑动都走这一个入口（<see cref="FlipPage"/> 也一样）。
    ///
    /// <para>
    /// 过渡是「当前页淡出 → 换内容 → 新页淡入」（<see cref="GridFadeOutMs"/> + <see cref="GridFadeInMs"/>）。
    /// 为什么不做交叉淡化：格子是**复用**的 —— <c>_gridCells</c> 里的 Button 只是搬进搬出 <c>ToolGrid</c>，
    /// 同一颗按钮不可能同时挂在两层上，所以没有"新旧两页并存"的那一帧。
    /// </para>
    ///
    /// <para>
    /// 淡出期间又来一次请求（连滚、连点下一页）：只改 <see cref="_gridFadeTarget"/>，不重启动画 ——
    /// 否则每次请求都重新淡出一遍，Opacity 会在 1 和 0 之间来回抖。
    /// </para>
    /// </summary>
    private void GoToPage(int page)
    {
        if (page < 0 || page >= GridPages || page == _gridPage) return;

        if (_gridFadingOut && _gridFadeTimer is not null)  // 淡出中：记下目标，由这一段收尾时接上
        {
            _gridFadeTarget = page;
            return;
        }

        StopGridFade();                                   // 淡入中又来一次：掐掉剩下的淡入，重新走一轮
        _gridFadingOut = true;
        _gridFadeTarget = page;
        var epoch = ++_gridFadeEpoch;

        FadeGridTo(0, GridFadeOutMs, () =>
        {
            if (epoch != _gridFadeEpoch) return;           // 被收起 / 换样式 / 新一轮翻页作废
            _gridFadingOut = false;

            var target = _gridFadeTarget;
            _gridFadeTarget = -1;
            if (target >= 0 && target < GridPages && target != _gridPage)
            {
                _gridPage = target;
                RenderGridPage();
                Touch();
                Log($"网格翻页｜页={_gridPage + 1}/{GridPages}");
            }
            FadeGridTo(1, GridFadeInMs);
        });
    }

    private void GridPrevPage_Click(object? sender, RoutedEventArgs e) => FlipPage(-1);
    private void GridNextPage_Click(object? sender, RoutedEventArgs e) => FlipPage(1);

    // ── 触屏滑动翻页 ──
    //
    //  做法：**完全不抢指针**。不把指针从格子的 Button 上抢走 ——
    //  在 Win7 上无边框浮窗自己做的指针捕获会立刻丢（PointerCaptureLost），
    //  捕获一丢状态就被清空，抬手时的位移算不出来，表现为"滑了没反应"。
    //  格子 Button 自己捕获指针时，移动/抬手事件照样会从
    //  Button 沿视觉树冒泡到 Root（挂的是 handledEventsToo=true，见构造区），位移一直能算；
    //  唯一要解决的是"滑完抬手，Button 还会照常算一次点击" —— 用 _gridSwiping 标记：
    //  横滑一过锁判就在 Button 的 Click 之前置位（Click 在 Button 自己的 PointerReleased
    //  里同步触发，先于冒泡到 Root 的处理器），GridCell_Click 看到标记直接吞掉这一下。

    /// <summary>横向位移到这里就判成"要翻页"：本轮之后格子的 Click 一律作废（dip）。</summary>
    private const double GridSwipeLockDip = 12;

    /// <summary>判成滑动之后，抬手时横向位移到这里就翻页（dip）。</summary>
    private const double GridSwipeFlipDip = 24;

    /// <summary>没来得及在移动中判成滑动、只在抬手时才发现是横滑的，仍要这么多位移才算（dip）。</summary>
    private const double GridSwipeLooseDip = 40;

    /// <summary>触屏滑动翻页的起点（PointerPressed 时记下，Released 时算位移）。</summary>
    private Avalonia.Point? _gridSwipeStart;

    /// <summary>这一轮按下已经判成横向滑动 —— 抬手时按"滑动"算，且这一轮格子的 Click 作废。</summary>
    private bool _gridSwiping;

    private void ToolGrid_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _gridSwiping = false;
        _gridSwipeStart = null;

        // 单页没什么可翻的：一律不接管，免得这点逻辑掺和到"点格子"里
        if (!UseGridStyle || !GridPanel.IsVisible || GridPages <= 1) return;

        // 只认"从网格里按下去"的手势：分页行、快捷行、标题条上按下都不算（那里有自己的点击）
        var p = e.GetPosition(ToolGrid);
        if (p.X < 0 || p.Y < 0 || p.X > ToolGrid.Bounds.Width || p.Y > ToolGrid.Bounds.Height) return;
        _gridSwipeStart = p;
    }

    private void ToolGrid_PointerMoved(object? sender, PointerEventArgs e)
    {
        try
        {
            if (_gridSwiping || _gridSwipeStart is null) return;

            var now = e.GetPosition(ToolGrid);
            var dx = now.X - _gridSwipeStart.Value.X;
            var dy = now.Y - _gridSwipeStart.Value.Y;

            // 必须"横向明显占优"才判：纵向挪动（比如想滚动、或手指歪了）不能当成翻页
            if (Math.Abs(dx) < GridSwipeLockDip || Math.Abs(dx) < Math.Abs(dy) * 1.2) return;

            _gridSwiping = true;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "网格滑动跟踪", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 抬手前先判一次"这是不是滑动"（隧道阶段，跑在格子 Button 的 Click 之前）。
    /// 手快的时候按下到抬手之间可能一个 PointerMoved 都没有，只在移动里判会漏；
    /// 这里按抬手位置补一刀，命中就把格子的 Click 作废（见 <see cref="GridCell_Click"/>）。
    /// </summary>
    private void ToolGrid_PointerReleasedTunnel(object? sender, PointerReleasedEventArgs e)
    {
        if (_gridSwiping || _gridSwipeStart is null) return;

        try
        {
            var end = e.GetPosition(ToolGrid);
            var dx = end.X - _gridSwipeStart.Value.X;
            var dy = end.Y - _gridSwipeStart.Value.Y;
            if (Math.Abs(dx) < GridSwipeFlipDip || Math.Abs(dx) < Math.Abs(dy) * 1.2) return;
            _gridSwiping = true;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "网格滑动判定", ex, Core.LogLevel.Debug);
        }
    }

    private void ToolGrid_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var start = _gridSwipeStart;
        var swiping = _gridSwiping;
        _gridSwipeStart = null;
        _gridSwiping = false;

        try
        {
            if (start is null) return;
            if (!UseGridStyle || GridPages <= 1) return;

            var end = e.GetPosition(ToolGrid);
            var dx = end.X - start.Value.X;
            var dy = end.Y - start.Value.Y;

            // 已经判成横滑的只要 24dip；只在抬手时才看出来的按老规矩 40dip、且要明显比纵向大
            var need = swiping ? GridSwipeFlipDip : GridSwipeLooseDip;
            var dominance = swiping ? 1.0 : 1.4;
            if (Math.Abs(dx) < need || Math.Abs(dx) <= Math.Abs(dy) * dominance) return;

            FlipPage(dx < 0 ? 1 : -1);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "网格滑动翻页", ex, Core.LogLevel.Debug);
        }
    }

    // ── 网格面板的「快捷」行（关机 / 锁定 / 重启 / 打开应用）────────
    //
    // 关机 / 重启 = 走系统 shutdown 命令（/t 0 立即执行，不弹确认）；
    // 锁定       = user32 LockWorkStation —— 回到登录界面，本会话和本程序都继续活着；
    // 打开应用   = 底排「打开应用」同一条路（不收边条）。

    private void QuickShutdown_Click(object? sender, RoutedEventArgs e) => RunPowerCommand("/s /t 0", "关机");

    private void QuickRestart_Click(object? sender, RoutedEventArgs e) => RunPowerCommand("/r /t 0", "重启");

    private void QuickLock_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            Log("网格动作｜动作=锁定｜系统调用=LockWorkStation");
            Platform.NativeMethodsShell.LockWorkStation();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "网格动作｜动作=锁定", ex, Core.LogLevel.Debug);
        }
    }

    private void QuickOpenApp_Click(object? sender, RoutedEventArgs e) => OpenApp_Click(sender, e);

    /// <summary>执行 shutdown 命令（关机 / 重启共用）。Window 隐藏、不抢焦点。</summary>
    private void RunPowerCommand(string args, string what)
    {
        try
        {
            Log("网格动作｜动作=" + what);
            using var p = new System.Diagnostics.Process();
            p.StartInfo = new System.Diagnostics.ProcessStartInfo("shutdown", args)
            {
                UseShellExecute = true,
                CreateNoWindow = true
            };
            p.Start();
        }
        catch (Exception ex)
        {
            Log(what + "失败: " + ex.Message);
        }
    }

    private void Tool_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string id) return;
        try
        {
            var m = SidebarModules.Find(id);
            if (m is null) return;

            // 快捷应用的模块位本身没有动作（渲染时已换成应用磁贴；快捷行里若被选中，
            // 点它等同没点）—— 必须在落到下面的小浮窗分支之前拦住，否则会按 id 去开
            // 一个不存在的「pinned-apps」浮窗。
            if (m.Kind == SidebarModuleKinds.Pinned) return;

            // 讲台动作：按一下就干活（放大镜是"按住"型，走的是按下/松手那条路，不走这里）
            if (m.Kind == SidebarModuleKinds.Action)
            {
                // 「安全选项」= 弹一个三行小菜单（锁定 / 切换用户 / 注销），不直接干活
                if (m.Id == "security")
                {
                    ShowSecurityFlyout(b);
                    return;
                }

                // 「PPT 触控」= 弹二级菜单（两个开关），不直接切换
                // （自上游 dv1.2.1 移植；为什么是弹菜单而不是一按就切，见 ShowPptTouchFlyout 的注释）
                if (m.Id == "ppttouch")
                {
                    ShowPptTouchFlyout(b);
                    return;
                }

                // 「要先问一句」的动作（关全部）不能按老办法在 Run 之后就还焦点：
                //    侧边栏一失活，刚弹出来的确认面板就会被系统按"点了别处"关掉。
                //    Run 里已经按 AsksFirst 区分过了，这里只管把面板弹出来。
                var asks = TeachingActions.AsksFirst(m.Id);
                var hint = TeachingActions.Run(m.Id);

                if (hint is { Length: > 0 })
                {
                    // ① 边条**不许收**（失焦/空闲两条自动收起路都要压住，否则他还得重新点开）；
                    // ② 用**原生 Flyout** 弹确认（框架自带的描边/圆角/投影 + 点别处自动收）。
                    SuppressAutoCollapse = true;
                    var lines = hint.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                    var title = lines.Length > 0 ? lines[0].Trim() : hint;
                    var body = lines.Length > 1 ? lines[1].Trim() : null;

                    var confirmed = false;

                    // 不只是"待确认"能走到这儿：出错时也会有提示（例如"截屏启动失败，看日志"）。
                    //    那种没什么可确认的，给个「知道了」就行 —— 不摆红色危险键、也不执行。
                    ShowConfirmFlyout(b, title, body, asks ? TeachingActions.ConfirmLabel(m.Id) : "知道了", () =>
                    {
                        if (!asks) return;                 // 纯提示：按掉就完事
                        confirmed = true;
                        SuppressAutoCollapse = false;
                        TeachingActions.ConfirmPending(m.Id);
                        Touch();
                    },
                    onClosed: () =>
                    {
                        // 面板没了：只有"没真执行"（取消 / 超时 / 点别处）才把焦点还给用户原来的窗口，
                        // 别打断讲课。真执行了就不还 —— 那些窗口刚被关掉，还给谁都不对。
                        if (!confirmed) TeachingActions.RefocusPrevious();
                    },
                    dangerStyle: asks);

                    // 这里**绝不能**再调 RefocusPrevious()：那会立刻把侧边栏踢下台，
                    //    刚弹出的面板当场被关掉 —— 这正是"前台有窗口时按了没反应"的直接原因。
                }
                else
                {
                    HideConfirmFlyout();
                    Collapse();
                }
                return;
            }

            // 贴边展开的常驻面板（音量 / 屏幕亮度 / 课件续页卡）：挨着边条长一栏，不跳窗口、不开新窗
            if (m.Kind == SidebarModuleKinds.Panel)
            {
                if (m.Id == "brightness") ToggleBrightness();
                else if (m.Id == "ppt-card")
                {
                    // 课件续页悬浮卡：跟音量同一套「边条不收、面板贴着边条长出来」。
                    // 必须先压住自动收起：面板一显形就抢焦点的话，边条会以为自己"失焦"当场缩回去。
                    SuppressAutoCollapse = true;
                    SetFlyoutAnchor(this);
                    Log("模块点击｜模块=课件续页｜动作=开合悬浮卡｜锚点=" + _edge);
                    try
                    {
                        PptResumeService.Current.ToggleCardFromSidebar();
                        Log($"模块结果｜模块=课件续页｜卡片可见={PptResumeService.Current.CardVisible}");
                    }
                    catch (Exception ex)
                    {
                        Core.AppLog.Catch("sidebar", "开合课件续页悬浮卡", ex, Core.LogLevel.Debug);
                    }
                }
                else ToggleVolume();
                return;
            }

            Collapse();                                        // 先把边条收起来，别挡着工具窗口
            if (m.Kind == SidebarModuleKinds.Page && m.Page is not null)
                App.MainWindow?.OpenToolSettings(m.Page);      // 拉出主窗口并跳到那一页
            else if (m.Kind == SidebarModuleKinds.Window)
            {
                // 独立窗口：文件快搜自己一扇浮窗，其余三件学科工具共用学科工具窗
                if (string.Equals(m.WindowTool, "file-search", StringComparison.Ordinal))
                    FileSearchWindow.ShowWindow();
                else if (string.Equals(m.WindowTool, "quick-lookup", StringComparison.Ordinal))
                    QuickLookupWindow.ShowWindow();               // 查阅单词小浮窗（1.8）
                else if (string.Equals(m.WindowTool, "ppt-resume", StringComparison.Ordinal))
                    PptResumeService.Current.OpenPanel();
                else if (string.Equals(m.WindowTool, "hash-check", StringComparison.Ordinal))
                    HashCheckWindow.Show();                       // 哈希校验小浮窗（1.8）
                else if (string.Equals(m.WindowTool, "image-color", StringComparison.Ordinal))
                    ImageColorWindow.Show();                      // 图片取色小浮窗（1.10）
                else if (string.Equals(m.WindowTool, "qrcode", StringComparison.Ordinal))
                    QrShareWindow.Show();                         // 二维码分享小浮窗（1.2.3-insider1.1）
                else if (string.Equals(m.WindowTool, "markdown", StringComparison.Ordinal))
                    MarkdownStudioWindow.Show();                  // Markdown 工作台（自上游 1.2.5 对齐，2026-12-19）
                else if (string.Equals(m.WindowTool, "free-view", StringComparison.Ordinal))
                    FreeViewWindow.Show();                        // 自由视角（1.2.3-insider1.2）
                else
                    SubjectToolsWindow.ShowTool(m.WindowTool);   // 单开一扇轻量窗，不碰主界面
            }
            else
                ToolPaletteWindow.ShowTool(m.Id);              // 小浮窗
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "打开工具", ex, Core.LogLevel.Debug);
        }
    }


    // ── 贴边面板（音量 / 屏幕亮度）──────────────────────────────────────────

    /// <summary>
    /// 「音量」模块的入口：**边条不收**（浮窗是挨着边条长出来的一栏，边条留着才像一个整体），
    /// 直接把主音量浮窗开在边条内侧；浮窗里再点「展开」看合成器。
    /// 必须先把自动收起压住：浮窗一显形就抢焦点，边条会以为自己"失焦"当场缩回去。
    /// </summary>
    private void ToggleVolume()
    {
        SuppressAutoCollapse = true;
        SetFlyoutAnchor(this);          // 必须在这之前：浮窗的边/锚点都看它（点左条就贴左边弹）
        Log("模块点击｜模块=音量｜动作=开合音量浮窗｜锚点=" + _edge);
        try
        {
            VolumeWindow.Toggle(VolumeWindow.Target.Volume);
            Log($"模块结果｜模块=音量｜浮窗可见={(VolumeWindow.IsVisible ? "是" : "否")}"
                + (VolumeWindow.IsVisible ? "" : "｜提示=点击开但浮窗未显示，详见 app.log"));
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "开合音量浮窗｜模块=音量", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 「屏幕亮度」模块：跟音量**同一个浮窗**（换成亮度那一栏：下面那颗键是自动亮度，没有二级浮窗）。
    /// 其余（挨着边条、边条不收）完全一样。
    /// </summary>
    private void ToggleBrightness()
    {
        SuppressAutoCollapse = true;
        SetFlyoutAnchor(this);          // 同音量：亮度的浮窗也必须贴在被点的那条边条上
        Log("模块点击｜模块=屏幕亮度｜动作=开合亮度栏｜锚点=" + _edge);
        try
        {
            VolumeWindow.Toggle(VolumeWindow.Target.Brightness);
            Log($"模块结果｜模块=屏幕亮度｜浮窗可见={(VolumeWindow.IsVisible ? "是" : "否")}"
                + (VolumeWindow.IsVisible ? "" : "｜提示=点击开但浮窗未显示，详见 app.log"));
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "开合亮度浮窗｜模块=屏幕亮度", ex, Core.LogLevel.Debug);
        }
    }

    private void EndHold(string id)
    {
        try { TeachingActions.End(id); }
        finally { SuppressAutoCollapse = false; }
    }

    // ── "要先问一句"的原生 Flyout ────────────────────────────
    //
    // 为什么是原生 Flyout（而不是自己开个小窗口）：自己开窗要自己管窗口边框/背景/置顶/圆角。
    // 用框架的 Flyout：描边/圆角/投影/主题全归系统，点别处自动收（light dismiss），也不用管 z 序。
    //
    // 移植说明：原版那句 `ShouldConstrainToRootBounds = false`（不把 Flyout 裁在 92dip 宽的
    //    边条窗口里）在 Avalonia 没有 —— Avalonia 的 Popup/Flyout 天生就是独立弹层，不裁边。
    //    资源键 ButtonBackground* / ButtonForeground* / ButtonBorderBrush* 在 Avalonia Fluent
    //    主题里同名存在，红底危险键那套写法可以原样照搬。

    /// <summary>
    /// 在边条旁边弹一个原生确认 Flyout（红底确定键）。
    /// `onClosed`：面板消失后调（不管用户是按了红键、按取消、点别处还是超时自动收）。
    /// </summary>
    // ── 安全选项菜单（系统快捷三件套，自上游 dv1.1.3 移植）──────────────────────

    /// <summary>
    /// 「安全选项」弹出的小菜单：锁定 / 切换用户 / 注销。
    /// Ctrl+Alt+Del 的蓝色界面属系统安全桌面，普通程序调不起来 —— 这里给的是它上面的操作本身。
    /// </summary>
    private void ShowSecurityFlyout(Button anchor)
    {
        try
        {
            HideSecurityFlyout();
            HideConfirmFlyout();

            var panel = new StackPanel { Width = 216, Spacing = 1 };
            panel.Children.Add(new TextBlock
            {
                Text = "安全选项",
                FontSize = 12,
                Opacity = 0.7,
                Margin = new Thickness(12, 8, 12, 6),
            });

            void Item(string glyph, string text, Action act)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
                row.Children.Add(new FontIcon
                {
                    Glyph = glyph,
                    FontSize = 16,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                });
                row.Children.Add(new TextBlock
                {
                    Text = text,
                    FontSize = 14,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                });

                // 看着像系统菜单项：透明底、无边框、内容靠左
                var item = new Button
                {
                    Content = row,
                    MinHeight = 40,
                    Padding = new Thickness(12, 6, 12, 6),
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                };
                item.Click += (_, _) =>
                {
                    HideSecurityFlyout();
                    try { act(); }
                    catch (Exception ex) { Core.AppLog.Catch("sidebar", "执行安全选项", ex, Core.LogLevel.Debug); }
                };
                panel.Children.Add(item);
            }

            // 锁定 / 切换用户：按下去就干，没什么可问的
            Item("\uE72E", "锁定电脑", () => TeachingActions.Begin("lock"));
            Item("\uE748", "切换用户", () => TeachingActions.Begin("switchuser"));
            // 注销：会把所有程序关掉、没保存的内容会丢 → 跟「关全部」一样先问一句
            Item("\uE7E8", "注销…", () => BeginLogout(anchor));

            var flyout = new Flyout
            {
                Placement = ConfirmPlacement(),
                Content = panel,
            };
            flyout.Closed += (_, _) =>
            {
                if (ReferenceEquals(_securityFlyout, flyout)) _securityFlyout = null;

                // 菜单收掉 = 用户没在继续操作 → 恢复自动收起。
                // 例外：点「注销」会**紧接着**弹确认面板（那时 _confirmFlyout 已经挂上了），
                //    这种情况不能解除压制，否则确认面板当场被收起来的边条一起带走。
                if (_confirmFlyout is null) SuppressAutoCollapse = false;
            };

            SuppressAutoCollapse = true;                // 菜单挂着的时候边条不许自己收
            _securityFlyout = flyout;
            flyout.ShowAt(anchor);
            Log("安全选项｜结果=菜单已弹出");
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "安全选项菜单弹出", ex, Core.LogLevel.Debug);
            SuppressAutoCollapse = false;
        }
    }

    private void HideSecurityFlyout()
    {
        try
        {
            var f = _securityFlyout;
            _securityFlyout = null;
            f?.Hide();
        }
        catch { /* 收不掉就算了，下一个会顶掉它 */ }
    }

    // ═══════════════════════════════════════════════════════════════════════
    //  「PPT 触控」菜单（自上游 dv1.2.1 移植）
    //
    //  跟着「安全选项」同一个做法：Kind 仍是 Action，只在点击那一下按 id 分派到
    //  弹菜单（见 Tool_Click）。菜单里两个开关，状态**一律现读**（见 RefreshPptTouch），
    //  与「PPT 触控优化」页共用同一份配置：在页面上改过再回来点这颗键，
    //  菜单里显示的就是改过之后的状态。
    //
    //  ⚠️ 为什么要有这颗键：这功能改的是全局输入行为（放映时轻点翻页、长按弹菜单），
    //     真在课堂上出岔子时，老师得能在**不离开放映、不开设置页**的前提下立刻关掉。
    // ═══════════════════════════════════════════════════════════════════════

    private void ShowPptTouchFlyout(Button anchor)
    {
        try
        {
            HidePptTouchFlyout();
            HideSecurityFlyout();
            HideConfirmFlyout();

            var panel = new StackPanel { Width = 248, Spacing = 1 };

            void Header(string text) => panel.Children.Add(new TextBlock
            {
                Text = text,
                FontSize = 12,
                Opacity = 0.7,
                Margin = new Thickness(12, 8, 12, 6),
            });

            // 一行开关：左边两行字（名称 + 说明），右边开关。
            // ⚠️ Avalonia 的 ToggleSwitch 与 WinUI 的默认内边距不同，
            //    放进 248 宽的菜单里要显式压掉左右留白，否则文字被挤没了。
            void SwitchRow(string title, string note, bool initial, Func<bool, bool> apply)
            {
                var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                text.Children.Add(new TextBlock { Text = title, FontSize = 14 });
                text.Children.Add(new TextBlock
                {
                    Text = note,
                    FontSize = 11,
                    Opacity = 0.7,
                    TextWrapping = TextWrapping.Wrap,
                });

                var toggle = new ToggleSwitch
                {
                    IsChecked = initial,
                    MinWidth = 0,
                    OnContent = "",
                    OffContent = "",
                    Padding = new Thickness(0),
                    VerticalAlignment = VerticalAlignment.Center,
                };

                // 铺初值会触发一次 Checked/Unchecked（回声），铺完再放行；
                // 拨动后按**实际结果**回写 —— 失败时把真状态还回来，界面不能显示假状态。
                var ready = false;
                toggle.IsCheckedChanged += (_, _) =>
                {
                    if (!ready) return;

                    var want = toggle.IsChecked == true;
                    var actual = apply(want);
                    if (actual == want) return;

                    ready = false;
                    toggle.IsChecked = actual;
                    ready = true;
                };
                ready = true;

                // ⚠️ Avalonia 的 Grid 没有 ColumnSpacing（WinUI 的写法），
                //    这里用右列的左边距代替。
                var row = new Grid { Margin = new Thickness(12, 4, 12, 6) };
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetColumn(text, 0);
                Grid.SetColumn(toggle, 1);
                toggle.Margin = new Thickness(12, 0, 0, 0);
                row.Children.Add(text);
                row.Children.Add(toggle);
                panel.Children.Add(row);
            }

            Header("PowerPoint 触控");

            var cfg = PptTouchConfig.Load();
            SwitchRow("触控手势", "放映时轻点翻页、上下滑换页", cfg.Enabled, SetPptTouchGesture);
            SwitchRow("长按菜单", "长按弹出本程序菜单，替代系统右键菜单", cfg.CustomMenu, SetPptTouchMenu);

            var flyout = new Flyout
            {
                Placement = ConfirmPlacement(),
                Content = panel,
            };
            flyout.Closed += (_, _) =>
            {
                if (ReferenceEquals(_pptFlyout, flyout)) _pptFlyout = null;

                // 菜单收掉 = 用户不再操作了 → 恢复自动收起，并补收一次边条
                Dispatcher.UIThread.Post(() =>
                {
                    if (_confirmFlyout is not null) return;     // 后面还跟着确认面板 → 由它收尾
                    SuppressAutoCollapse = false;
                    CollapseAfterPopupsClosed();
                });
            };

            SuppressAutoCollapse = true;                // 菜单挂着的时候边条不许自己收
            _pptFlyout = flyout;
            flyout.ShowAt(anchor);
            AppLog.Debug("sidebar", "PPT 触控｜菜单已弹出");
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "弹出 PPT 触控菜单", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>拨动「触控手势」总开关，返回**实际生效**的状态（失败时与传入值不同）。</summary>
    private static bool SetPptTouchGesture(bool on)
    {
        try
        {
            return PptTouchConfig.Update(c => c.Enabled = on).Enabled;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "切换 PPT 触控手势", ex, Core.LogLevel.Debug);
            return PptTouchConfig.Load().Enabled;
        }
    }

    /// <summary>拨动「长按菜单」，返回**实际生效**的状态。</summary>
    private static bool SetPptTouchMenu(bool on)
    {
        try
        {
            return PptTouchConfig.Update(c => c.CustomMenu = on).CustomMenu;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "切换 PPT 长按菜单", ex, Core.LogLevel.Debug);
            return PptTouchConfig.Load().CustomMenu;
        }
    }

    private void HidePptTouchFlyout()
    {
        try
        {
            var f = _pptFlyout;
            _pptFlyout = null;
            f?.Hide();
        }
        catch { /* 收不掉就算了，下一个会顶掉它 */ }
    }

    /// <summary>「注销」两段式：先弹确认面板（会关掉所有程序），用户点了才真注销。</summary>
    private void BeginLogout(Button anchor)
    {
        var hint = TeachingActions.Begin("logout");
        if (string.IsNullOrEmpty(hint)) return;

        SuppressAutoCollapse = true;
        var lines = hint.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var title = lines.Length > 0 ? lines[0].Trim() : hint;
        var body = lines.Length > 1 ? lines[1].Trim() : null;

        ShowConfirmFlyout(anchor, title, body, "确定注销",
            () => TeachingActions.ConfirmPending("logout"), dangerStyle: true);
    }

    private void ShowConfirmFlyout(Button? anchor, string title, string? body, string okText, Action onConfirm,                                   Action? onClosed = null, bool dangerStyle = true)
    {
        try
        {
            HideConfirmFlyout();

            var panel = new Grid { Width = 300 };
            panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var text = new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 0, 12) };
            text.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 14,
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap,
            });
            if (!string.IsNullOrWhiteSpace(body))
            {
                text.Children.Add(new TextBlock
                {
                    Text = body,
                    FontSize = 12,
                    Opacity = 0.78,
                    TextWrapping = TextWrapping.Wrap,
                });
            }
            Grid.SetRow(text, 0);
            panel.Children.Add(text);

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            };

            // 纯提示（非危险动作）不给「取消」——那会和「知道了」语义重复
            if (dangerStyle)
            {
                var cancel = new Button { Content = "取消", FontSize = 13, MinWidth = 76, Padding = new Thickness(0, 6, 0, 6) };
                cancel.Click += (_, _) => HideConfirmFlyout();
                buttons.Children.Add(cancel);
            }

            var danger = new Button { Content = okText, FontSize = 13, MinWidth = 88, Padding = new Thickness(0, 6, 0, 6) };
            if (dangerStyle)
            {
                // 红底危险键：这条资源链上按钮的刷子全改红，否则一 hover/按下就变回主题灰
                var red = new SolidColorBrush(Color.FromArgb(255, 0xC4, 0x2B, 0x1C));
                var redHover = new SolidColorBrush(Color.FromArgb(255, 0xD1, 0x43, 0x35));
                var redPressed = new SolidColorBrush(Color.FromArgb(255, 0xA8, 0x22, 0x16));
                var white = new SolidColorBrush(Color.FromArgb(255, 0xFF, 0xFF, 0xFF));
                var clear = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
                danger.Resources["ButtonBackground"] = red;
                danger.Resources["ButtonBackgroundPointerOver"] = redHover;
                danger.Resources["ButtonBackgroundPressed"] = redPressed;
                danger.Resources["ButtonBackgroundDisabled"] = redPressed;
                danger.Resources["ButtonForeground"] = white;
                danger.Resources["ButtonForegroundPointerOver"] = white;
                danger.Resources["ButtonForegroundPressed"] = white;
                danger.Resources["ButtonBorderBrush"] = clear;
                danger.Resources["ButtonBorderBrushPointerOver"] = clear;
                danger.Resources["ButtonBorderBrushPressed"] = clear;
            }
            buttons.Children.Add(danger);

            Grid.SetRow(buttons, 1);
            panel.Children.Add(buttons);

            var flyout = new Flyout
            {
                Placement = ConfirmPlacement(),
                Content = panel,
            };
            flyout.Closed += (_, _) =>
            {
                if (ReferenceEquals(_confirmFlyout, flyout)) _confirmFlyout = null;
                SuppressAutoCollapse = false;            // 面板没了 → 恢复自动收起
                try { onClosed?.Invoke(); } catch (Exception ex) { Core.AppLog.Catch("sidebar", "确认面板收尾", ex, Core.LogLevel.Debug); }
            };
            danger.Click += (_, _) =>
            {
                // 顺序要紧：先把"确认"做完（onConfirm 会把 confirmed 立起来），再收面板。
                //    反过来的话，Closed 里的收尾会误当成"用户取消了"而去抢焦点。
                try { onConfirm(); } catch (Exception ex) { Core.AppLog.Catch("sidebar", "执行确认面板动作", ex, Core.LogLevel.Debug); }
                flyout.Hide();
            };

            _confirmFlyout = flyout;

            var target = (Control?)anchor ?? Root;
            flyout.ShowAt(target);
            Log($"确认面板｜结果=原生 Flyout 已弹出｜标题={title}｜锚点={(target as Control)?.Name}｜方位={flyout.Placement}");

            // 兜底：20 秒还没人理就自己收（原生 Flyout 不退的话会一直挂着挡点击）
            _ = System.Threading.Tasks.Task.Delay(20000).ContinueWith(_ =>
            {
                try
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (ReferenceEquals(_confirmFlyout, flyout)) HideConfirmFlyout();
                    });
                }
                catch { }
            });
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "确认面板弹出", ex, Core.LogLevel.Debug);
            SuppressAutoCollapse = false;            // 面板没弹出来 → 别把"禁止收起"这个旗一直立着
        }
    }

    private void HideConfirmFlyout()
    {
        try
        {
            var f = _confirmFlyout;
            _confirmFlyout = null;
            f?.Hide();
        }
        catch { }
    }

    /// <summary>边条贴哪条边 → Flyout 往哪边弹（贴左往右弹，依此类推）。
    /// 收起态那条离屏幕边缘留了 <see cref="CollapsedGapDip"/> 的空隙，所以"贴边"的
    ///    判据不能再用写死的 8px —— 得把空隙（按当前缩放换算）加进去，否则认不出这条边。</summary>
    private PlacementMode ConfirmPlacement()
    {
        try
        {
            if (CurrentRect is { } r)
            {
                var work = WorkAreaRect();
                var tol = 8 + (int)Math.Round(CollapsedGapDip * Scale());
                if (r.X <= work.X + tol) return PlacementMode.Right;
                if (r.X + r.Width >= work.X + work.Width - tol) return PlacementMode.Left;
                if (r.Y <= work.Y + tol) return PlacementMode.Bottom;
                if (r.Y + r.Height >= work.Y + work.Height - tol) return PlacementMode.Top;
            }
        }
        catch { }
        return PlacementMode.Right;
    }

    // ── 收起状态：点一下展开 / 按住拖动 ──────────────────────

    private void Strip_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _pressed = true;
        _idle.Stop();                                    // 按住期间别自动收起
        _pressScreen = ((IRenderRoot)this).PointToScreen(e.GetPosition(this));
        _dragAnchorScreen = _pressScreen;
        _dragging = false;
        _dragStartWin = WinPos();

        Log($"收起条｜事件=按下｜指针类型={e.Pointer.Type}");
        // 捕获目标**必须是 CollapsedView 自己**（不能用祖先 Root）：
        //    Avalonia 的指针捕获会把后续事件**路由到被捕获的那个控件**
        //    （Root 是 CollapsedView 的祖先，事件只会从 Root 往上冒泡，永远回不到 CollapsedView）——
        //    捕获 Root 时 PointerMoved / PointerReleased 全都收不到，只有 PointerCaptureLost 会来。
        //    捕获自己之后 Moved/Released 才真正到手，拖动才有意义。
        e.Pointer.Capture(CollapsedView);
        e.Handled = true;
    }

    /// <summary>
    /// 拖动只依赖「按下时的窗口原点 + 屏幕坐标差」，绝不读取当前窗口位置。
    /// 否则窗口每移动一像素，窗口内坐标也跟着变，下一帧会反向修正，表现为持续抽搐。
    /// </summary>
    private static PixelPoint ComputeDragPosition(
        PixelPoint startWin, PixelPoint anchorScreen, PixelPoint currentScreen,
        PixelSize size, PixelRect work)
    {
        var x = startWin.X + currentScreen.X - anchorScreen.X;
        var y = startWin.Y + currentScreen.Y - anchorScreen.Y;
        x = Math.Clamp(x, work.X - size.Width * 3 / 4, work.X + work.Width - size.Width / 4);
        y = Math.Clamp(y, work.Y - size.Height * 3 / 4, work.Y + work.Height - size.Height / 4);
        return new PixelPoint(x, y);
    }

    private void Strip_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_pressed) return;

        try
        {
            var screen = ((IRenderRoot)this).PointToScreen(e.GetPosition(this));

            if (_dragging)
            {
                var size = WinSizePx();
                var target = ComputeDragPosition(_dragStartWin, _dragAnchorScreen, screen, size, WorkAreaRect());
                MoveWin(target);
                if (IsDual) FollowPartner(target.Y, size.Height);
                e.Handled = true;
                return;
            }

            if (_expanded) return;

            var threshold = (int)Math.Round(DragThresholdDip * Math.Max(1, Scale()));
            var dx = screen.X - _pressScreen.X;
            var dy = screen.Y - _pressScreen.Y;
            if (Math.Abs(dx) < threshold && Math.Abs(dy) < threshold) return;

            // 越过阈值才开始拖：把起点重置到当前位置，避免第一帧突然跳 4dip。
            _dragStartWin = WinPos();
            _dragAnchorScreen = screen;
            _dragging = true;
            HideHitPad();
            try
            {
                ToolTip.SetIsOpen(CollapsedView, false);
                ToolTip.SetTip(CollapsedView, null);
            }
            catch { }
            e.Handled = true;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "收起条移动处理", ex, Core.LogLevel.Debug);
        }
    }

    private void Strip_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_pressed) return;
        _pressed = false;
        var wasDragging = _dragging;
        _dragging = false;
        try { e.Pointer.Capture(null); } catch { }

        if (wasDragging)
        {
            try { ToolTip.SetTip(CollapsedView, CollapsedTip); } catch { }
            DockToNearestEdge();
            e.Handled = true;
            return;
        }

        Log("收起条｜手势=单击｜处置=展开");
        Expand();
        e.Handled = true;
    }

    private void Strip_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_pressed) return;
        _pressed = false;
        if (_dragging)
        {
            _dragging = false;
            try { ToolTip.SetTip(CollapsedView, CollapsedTip); } catch { }
            DockToNearestEdge();
            return;
        }

        // 未激活的工具窗口上，按下常常只换来一次捕获丢失（没有正常的 Released）——
        // 这里若不展开，那一下点击就彻底丢了。
        Log("收起条｜事件=捕获丢失｜处置=按单击处理并展开");
        Expand();
    }

    /// <summary>收起条的悬停高亮（鼠标搭上去就亮一下，触屏不会触发）。</summary>
    private void Strip_PointerEntered(object? sender, PointerEventArgs e)
    {
        _hoverStrip = true;
        ApplyHover();
    }

    private void Strip_PointerExited(object? sender, PointerEventArgs e)
    {
        // 按着的时候不熄：捕获还在手上，指针挪出条外是常事，这时熄掉看着像"闪一下"
        if (_pressed) return;
        _hoverStrip = false;
        ApplyHover();
    }

    /// <summary>两个悬停来源取"或"后统一刷一次（避免从热区挪到线上时来回闪）。</summary>
    private void ApplyHover()
    {
        var on = _hoverStrip || _hoverPad;
        if (on == _hover) return;
        _hover = on;
        UpdateCollapsedLook();
    }

    // ── 收起条隐形热区（线太细点不着 / 手指滑不开）─────────

    /// <summary>热区朝**屏幕里**多让出来的带宽（dip）。18 ≈ 鼠标"差一点点"也中、手指也能落进来。</summary>
    private const int HitPadInwardDip = 18;

    /// <summary>热区沿线的两端各延伸多少（dip）—— 长度方向也留点容错。</summary>
    private const int HitPadEndDip = 12;

    /// <summary>热区里悬停：把那条线点亮（跟鼠标直接搭在线上同一个效果）。</summary>
    private void SetPadHover(bool on)
    {
        _hoverPad = on;
        ApplyHover();
    }

    /// <summary>
    /// 按当前状态摆/收隐形热区。收起且可见 → 摆到「竖线 + 到屏幕边的空隙 + 内侧容错带」；
    /// 展开 / 隐藏 → 收走，一像素输入都不多占。
    /// </summary>
    private void UpdateHitPad()
    {
        try
        {
            if (!_visible || _expanded)
            {
                _hitPad?.Hide();
                return;
            }

            _hitPad ??= SidebarHitPad.TryCreate(_edge, Expand, SetPadHover);
            if (_hitPad is null) return;                       // 创建失败 = 没有容错区，点击照旧走 Avalonia

            var size = CollapsedSize();
            var at = EdgePosition(size.Width, size.Height);
            var scale = Scale();
            var padIn = (int)Math.Round(HitPadInwardDip * scale);
            var padEnd = (int)Math.Round(HitPadEndDip * scale);
            var gap = (int)Math.Round(CollapsedGapDip * scale);

            int x, y, w, h;
            switch (_edge)
            {
                case "left":
                    x = at.X - gap; y = at.Y - padEnd;
                    w = size.Width + gap + padIn; h = size.Height + padEnd * 2;
                    break;
                case "top":
                    x = at.X - padEnd; y = at.Y - gap;
                    w = size.Width + padEnd * 2; h = size.Height + gap + padIn;
                    break;
                case "bottom":
                    x = at.X - padEnd; y = at.Y - padIn;
                    w = size.Width + padEnd * 2; h = size.Height + padIn + gap;
                    break;
                default: // right：外侧要盖住到屏幕边的空隙（把指针怼到屏幕边也点得中），内侧多让一条容错带
                    x = at.X - padIn; y = at.Y - padEnd;
                    w = size.Width + padIn + gap; h = size.Height + padEnd * 2;
                    break;
            }

            _hitPad.Place(new PixelRect(x, y, Math.Max(8, w), Math.Max(8, h)),
                Hwnd(),                                        // z 序：排在收起条下面一层
                (int)Math.Round(14 * scale),                   // 点击容错
                (int)Math.Round(10 * scale));                  // 朝屏幕里滑的阈值
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "摆放边缘热区", ex, Core.LogLevel.Debug);
        }
    }

    private void HideHitPad() => _hitPad?.Hide();

    /// <summary>
    /// 收起条的悬停效果：整条铺一层半透明强调色（两套收起样式一致）。
    /// 只动这一层，**绝不碰 Panel 底色 / 窗口背景** —— 那套是防白闪的（见 ApplyPanelBrush）。
    /// </summary>
    private void UpdateCollapsedLook()
    {
        try
        {
            // 悬停时整条铺一层半透明强调色当反馈；熄掉时清掉本地画刷，回到主题那支
            LineHover.Opacity = _hover ? 1.0 : 0;
            if (_hover) LineHover.Background = new SolidColorBrush(AccentColor(), 0.35);
            else LineHover.ClearValue(Border.BackgroundProperty);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "收起条悬停效果", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 松手时定位置：看窗口中心离哪条边最近就吸过去，沿边的位置按松手处记下来。
    ///   · 自由模式：左/右/上/下**四条边**都参与吸附，吸到哪条边存进 <c>SidebarFreeEdge</c>。
    ///   · 贴靠模式：**只吸左右两条** —— 松手时中心若更靠上下，也按左右就近归位（贴靠 = 左右模式）。
    ///     双边模式（设置 = both）下**不许换边** —— 换边就等于把"两边都有"拆成单边了。
    /// </summary>
    private void DockToNearestEdge()
    {
        try
        {
            var work = WorkAreaRect();
            var size = WinSizePx();
            var pos = WinPos();

            double cx = pos.X + size.Width / 2.0;
            double cy = pos.Y + size.Height / 2.0;

            var dl = Math.Abs(cx - work.X);
            var dr = Math.Abs(work.X + work.Width - cx);

            string edge;
            if (IsDual)
            {
                edge = _edge;                            // 留在自己这条边，只挪上下
            }
            else
            {
                var dt = Math.Abs(cy - work.Y);
                var db = Math.Abs(work.Y + work.Height - cy);
                var min = Math.Min(Math.Min(dl, dr), Math.Min(dt, db));
                edge = min == dl ? "left" : min == dr ? "right" : min == dt ? "top" : "bottom";

                if (IsFreeMode)
                {
                    App.Settings.Current.SidebarFreeEdge = edge;    // 四条边都收
                }
                else
                {
                    // 贴靠模式没有上下边：更靠上/下时按左右就近归位
                    if (edge is "top" or "bottom") edge = dl <= dr ? "left" : "right";
                    App.Settings.Current.SidebarEdge = edge;
                }
            }

            // 松手这一刻把沿边比例落盘。
            // 只在松手写，拖动过程中绝不写 —— 拖动时反复 Save 既卡，
            //    又会把「开机最小化」启动早期"窗口尺寸还没定"的中间态当成最终位置存下来。
            var along = edge is "left" or "right"
                ? pos.Y + size.Height / 2.0 - work.Y
                : pos.X + size.Width / 2.0 - work.X;
            var span = edge is "left" or "right"
                ? Math.Max(1, work.Height)
                : Math.Max(1, work.Width);
            _liveRatio = Math.Clamp(along / span, 0, 1);
            App.Settings.Current.SidebarPosRatio = _liveRatio;

            App.Settings.Save();

            // 单边模式换边必须走 ApplySetting()：实例化之后 _edge 是**实例级只读**字段，
            //   只改设置再 SnapToSetting() 没用 —— 这条实例仍按自己那条老边走，松手一贴就弹回原边。
            //   ApplySetting() 按新设置重建实例集合（新的那条建出来、这条藏起来）再贴过去。
            if (edge != _edge)
            {
                Log("换边｜原贴边=" + _edge + "｜新贴边=" + edge);

                // 比例已在松手时按目标边算好，交给 ApplySetting 在建/取实例时就写好。
                ApplySetting(edge, _liveRatio);
                return;
            }

            SnapToSetting();

            // 双边：比例共享，让对面那条也落回同一高度收尾
            Partner()?.SnapToSetting();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "切换侧栏贴边方向", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 双边模式的位置联动：把自己当前的沿边位置算成 0~1 比例甩给对面那条，让它立刻贴到同一高度。
    ///
    /// 拖动中每帧都会调，所以**故意不落盘** —— 每帧写一次 settings.json 会顿；
    /// 沿边比例统一在松手时落盘（<see cref="DockToNearestEdge"/>），启动 / 重建时恢复（<see cref="SyncInstances"/>）。
    /// 用 <c>verify: false</c> 挪对面：跟着走的东西要跟手，别一帧里读回位置纠偏好几次。
    /// </summary>
    private void FollowPartner(int myY, int myHeight)
    {
        var other = Partner();
        if (other is null) return;
        try
        {
            var work = WorkAreaRect();
            // 比例记「沿边中心」（见 EdgePosition），与对面窗口的长度无关
            var span = Math.Max(1, work.Height);
            _liveRatio = Math.Clamp((myY + myHeight / 2.0 - work.Y) / span, 0, 1);
            other.MoveToEdge(verify: false);
            other.UpdateHitPad();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "联动对面侧栏", ex, Core.LogLevel.Debug);
        }
    }

    // ── 动画 ─────────────────────────────────────────────────

    // ── 排版 / 位置 / 尺寸 ───────────────────────────────────

    /// <summary>
    /// 竖排时快捷应用栏（在左 / 在上）实际占的高度，含它与工具之间那 3 dip 间距。
    /// 最多显示 3 行（横条同口径），多出来的在栏内滚动。
    /// </summary>
    private double TopSoftwareBarHeight()
    {
        if (IsFlat || !PinnedAbove || !HasPinnedApps) return 0;
        var count = _toolButtons.Count(IsPinnedButton);
        if (count <= 0) return 0;
        var rows = Math.Min(count, TopSoftwareMaxRows);
        // 磁贴最小高度 52（ApplyEdgeLayout 统一下发），行间距 3，再加它与工具之间那 3 dip
        return rows * 52 + Math.Max(0, rows - 1) * 3 + 3;
    }

    /// <summary>「应用在工具上方」最多占几行，再多在栏内滚动。</summary>
    private const int TopSoftwareMaxRows = 3;

    /// <summary>
    /// 快捷应用独立栏与工具区 / 分隔线 / 底排共用 <see cref="BodyArea"/>，这里只切行列归属
    /// （上游 dv1.2.5 的 ApplyBodyLayout；⛔ 不搬控件，避免丢滚动位置与焦点）。
    ///   · 横条（贴上/下边）：工具 / 快捷应用 / 分隔线 / 底排，自上而下四段；
    ///   · 竖排·快捷应用在上：上方快捷应用栏 + 下方 工具 / 分隔线 / 底排；
    ///   · 竖排·快捷应用在左：左列快捷应用栏（贯穿工具到底排）+ 右列 工具 / 分隔线 / 底排。
    /// </summary>
    private void ApplyBodyLayout()
    {
        try
        {
            var flat = IsFlat;
            var above = !flat && PinnedAbove && HasPinnedApps;
            // 没勾快捷应用模块 / 没应用：SoftwarePane.IsVisible 为 false，按默认左列位置摆着不占宽。
            var left = !flat && !above;

            BodyArea.RowDefinitions[1].Height = flat ? GridLength.Auto : new GridLength(1, GridUnitType.Star);

            SoftwareStack.Orientation = flat ? Orientation.Horizontal : Orientation.Vertical;
            SoftwareStack.Spacing = flat ? 8 : 3;
            SoftwareStack.HorizontalAlignment = flat
                ? Avalonia.Layout.HorizontalAlignment.Center
                : Avalonia.Layout.HorizontalAlignment.Stretch;

            SoftwareScroll.VerticalScrollBarVisibility = flat ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
            SoftwareScroll.HorizontalScrollBarVisibility = flat ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            SoftwareScroll.MaxHeight = !flat && PinnedAbove && HasPinnedApps
                ? Math.Max(0, TopSoftwareBarHeight() - 3)
                : double.PositiveInfinity;
            SoftwareScroll.MaxWidth = double.PositiveInfinity;
            SoftwareScroll.MinHeight = 0;

            if (flat)
            {
                Place(SoftwarePane, 1, 0, 1, 2);
                Place(ToolsScroll, 0, 0, 1, 2);
                Place(Sep, 2, 0, 1, 2);
                Place(FooterStack, 3, 0, 1, 2);
                SoftwarePane.BorderThickness = new Thickness(0);
                SoftwarePane.Width = double.NaN;
                // 行距 3（Avalonia 的 Grid 没有 RowSpacing，用上边距让位）；与底排/分隔线留缝
                SoftwarePane.Margin = new Thickness(0, 3, 0, 0);
                return;
            }

            if (above)
            {
                Place(SoftwarePane, 0, 0, 1, 2);
                Place(ToolsScroll, 1, 0, 1, 2);
                Place(Sep, 2, 0, 1, 2);
                Place(FooterStack, 3, 0, 1, 2);
                SoftwarePane.BorderThickness = new Thickness(0, 0, 0, 1);
                SoftwarePane.Width = double.NaN;
                SoftwarePane.Margin = new Thickness(0, 0, 0, 3);
                return;
            }

            // 竖排·快捷应用栏在左：左列贯穿（RowSpan 3 = 工具 / 分隔线 / 底排），右列照旧。
            Place(SoftwarePane, 1, 0, 3, 1);
            Place(ToolsScroll, 1, 1, 1, 1);
            Place(Sep, 2, 1, 1, 1);
            Place(FooterStack, 3, 1, 1, 1);
            SoftwarePane.BorderThickness = new Thickness(0, 0, 1, 0);
            SoftwarePane.Width = left ? SoftwarePaneWidth : double.NaN;
            SoftwarePane.Margin = new Thickness(0);

            static void Place(Control el, int row, int col, int rowSpan, int colSpan)
            {
                Grid.SetRow(el, row);
                Grid.SetColumn(el, col);
                Grid.SetRowSpan(el, rowSpan);
                Grid.SetColumnSpan(el, colSpan);
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "快捷应用栏排版", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>按贴的边决定排版：贴左右 = 一列；贴上/下 = 两行（工具一行、按钮一行）。</summary>
    private void ApplyEdgeLayout()
    {
        try
        {
            var edge = Edge;
            var flat = edge is "top" or "bottom";

            // 收起状态：窗口本身就是那条边条（厚/长见 CollapsedDipW/H），内芯只在
            // 「圆角抓手」样式里画（见 ApplyCollapsedGrip）。
            ApplyCollapsedGrip();

            // 容器只改行列归属，不搬控件（上游 2026-11-22 的结论：搬运会丢滚动位置与焦点）。
            // 快捷应用独立栏见 SoftwarePane / SoftwareStack（磁贴在 BuildToolButtons → AddPinnedTiles 里铺）。
            ApplyBodyLayout();

            // 展开面板：工具区滚动，底栏固定停靠，避免按钮增多后把「隐藏 / 打开应用」裁掉。
            TitleRow.IsVisible = !flat;

            ToolStack.Orientation = flat ? Orientation.Horizontal : Orientation.Vertical;
            ToolStack.Spacing = flat ? 8 : 3;
            ToolStack.HorizontalAlignment = flat ? Avalonia.Layout.HorizontalAlignment.Center : Avalonia.Layout.HorizontalAlignment.Stretch;

            Sep.Margin = flat ? new Thickness(10, 4, 10, 4) : new Thickness(2, 3, 2, 3);

            FooterStack.Orientation = flat ? Orientation.Horizontal : Orientation.Vertical;
            FooterStack.Spacing = flat ? FooterFlatSpacingDip : 2;
            FooterStack.HorizontalAlignment = flat ? Avalonia.Layout.HorizontalAlignment.Center : Avalonia.Layout.HorizontalAlignment.Stretch;

            // 底部那排按钮是**逐颗**开关（「侧边布局」页底部那六个开关，key 见 SidebarFooterKeys）。
            // 关掉的那颗用 Collapsed —— StackPanel 不吃折叠子项，整排自己跟着收；一颗都不剩时连分隔线一起收。
            // 但**别靠 Visibility 反推高度**：尺寸那几处都有独立的"可见颗数"分支
            //    （<see cref="PlannedSize"/> / <see cref="ExpandedLimits"/> / <see cref="ApplyScrollLimit"/>），
            //    靠 Visibility 算会在"重排前先量尺寸"的顺序上算错。
            // 可见判定统一走 FooterButtonVisible：同时认 SidebarFooterHidden 与 SidebarQuickButtons
            // （设置页那几个开关写的是后者，以前只看前者 → 改了没反应，2026-12-06 修）。
            foreach (var (key, btn) in FooterItems())
                btn.IsVisible = FooterButtonVisible(key);

            var footerCount = VisibleFooterCount();
            FooterStack.IsVisible = footerCount > 0;
            Sep.IsVisible = footerCount > 0;

            // 排障用：底排到底显示了哪几颗（只在变化时记一条，别在拖动/重排时刷屏）。
            // 设置页「底部按钮」那排开关是否真的生效，看这条日志即可。
            var visibleKeys = string.Join(",", FooterItems().Where(i => i.Btn.IsVisible).Select(i => i.Key));
            if (visibleKeys != _lastFooterSignature)
            {
                _lastFooterSignature = visibleKeys;
                Core.AppLog.Debug("sidebar", $"底排按钮可见=[{visibleKeys}] 共{footerCount}颗");
            }

            // 贴上下边时为按钮留出宽度，避免堆叠
            foreach (var b in _toolButtons)
            {
                b.MinWidth = flat ? 64 : 0;
                b.MinHeight = flat ? 48 : 52;
                b.Padding = flat ? new Thickness(4, 6, 4, 6) : new Thickness(0, 8, 0, 8);

                // 快捷应用磁贴（Tag = pinapp:…）：横条时跟模块按钮一个体格，
                // 竖排时按模块按钮的同款尺寸走（磁贴内容自带图标 + 短名，同一套观感）。
                if (b.Tag is string t && t.StartsWith("pinapp:", StringComparison.Ordinal))
                {
                    b.MinWidth = flat ? 64 : 0;
                    b.MinHeight = flat ? 48 : 52;
                    b.Padding = flat ? new Thickness(4, 6, 4, 6) : new Thickness(0, 8, 0, 8);
                }
            }
            foreach (var (_, b) in FooterItems())
            {
                b.MinWidth = flat ? FooterFlatButtonWidthDip : 0;
                // 横条时矮一点，不然两行加起来超出面板高度，下面一排会被裁掉
                b.MinHeight = flat ? 32 : 44;
                b.Padding = flat ? new Thickness(6, 2, 6, 2) : new Thickness(8, 4, 8, 4);
                b.HorizontalContentAlignment = flat ? Avalonia.Layout.HorizontalAlignment.Center : Avalonia.Layout.HorizontalAlignment.Stretch;
            }

            ApplyFooterContent(flat);

            // 模块多了就让工具区自己滚动（贴上下边时改成左右滚）
            // WinUI 的 Vertical/HorizontalScrollMode（触摸平移开关）在 Avalonia 的 ScrollViewer
            //    上没有对应 API；滚动方向的启停已由下面两行 ScrollBarVisibility 完整控制，故降级丢弃。
            ToolsScroll.VerticalScrollBarVisibility = flat ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
            ToolsScroll.HorizontalScrollBarVisibility = flat ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            ApplyScrollLimit();

            // ── 网格面板：顶条那四颗小键也按「侧边布局 → 侧边栏底部按钮」的开关逐颗显隐
            //    （两套展开样式共用同一份设置，免得"设置里关掉了、网格上还在"）。
            //    「打开应用」那颗没进来 —— 网格末尾固定补的「主页」格子干的就是同一件事。
            if (GridHideButton is not null) GridHideButton.IsVisible = FooterButtonVisible(SidebarFooterKeys.Hide);
            if (GridPinButton is not null) GridPinButton.IsVisible = FooterButtonVisible(SidebarFooterKeys.Pin);
            if (GridFoldButton is not null) GridFoldButton.IsVisible = FooterButtonVisible(SidebarFooterKeys.Fold);

            // 箭头 = "点了会往哪边收"：贴着哪条边就朝哪边收（网格顶条那颗同理）
            var dir = edge;
            var foldGlyph = dir switch
            {
                "left" => "\uE76C",      // 往左收
                "top" => "\uE70D",       // 往下收
                "bottom" => "\uE70E",    // 往上收
                _ => "\uE76B",           // 往右收
            };
            if (_foldIcon is not null) _foldIcon.Glyph = foldGlyph;
            if (_gridFoldIcon is not null) _gridFoldIcon.Glyph = foldGlyph;

            ApplyCornerRadius();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "侧栏排版", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 底下**五颗**按钮（收起 / 常驻 / 位置复原 / 隐藏 / 打开应用）的内容：
    /// 贴左右边是**竖条** → 图标在上、文字在下（跟工具块一个样式）；
    /// 贴上/下边是**横条**（面板只有 112 高）→ 左图标、右文字，竖排会被裁掉。
    /// 「打开应用」那颗是**图片图标**（软件自己的图标），走 SetFooterImageButton，别跟字形混。
    /// </summary>
    private void ApplyFooterContent(bool flat)
    {
        // 网格面板顶条那两颗的图标：XAML 里只把 FontIcon 当成 Content 摆着，这里把实例抓出来存住。
        //
        // 不能指望在 FontIcon 上写 x:Name 让字段自动赋值：Avalonia 的 x:Name 只往 XAML
        //    编译出来的那个同名字段里写，与手声明的 _gridFoldIcon / _gridPinIcon 不是同一个字段
        //    （CS0649：两个字段永远为 null，顶条的钉住状态、箭头方向不再跟着变）。
        //    所以照经典那套的路子 —— 从内容里取实例（经典那套是 SetFooterButton 的 out 参数）。
        _gridFoldIcon = GridFoldButton?.Content as FontIcon;
        _gridPinIcon = GridPinButton?.Content as FontIcon;

        SetFooterButton(FoldButton, "\uE76C", "收起", flat, out _foldIcon);
        SetFooterButton(PinButton, "\uE718", "常驻", flat, out _pinIcon);
        SetFooterButton(HideButton, "\uED1A", "隐藏", flat, out _);
        SetFooterImageButton(OpenAppButton, "打开应用", flat);
        UpdatePinVisual();
    }

    /// <summary>
    /// 底排那颗「打开应用」：版式跟 SetFooterButton 一模一样，只是把字形换成**软件自己的图标**
    /// （Assets\AppIcon-512.png，内嵌资源）。
    /// </summary>
    private static void SetFooterImageButton(Button b, string label, bool flat)
    {
        var text = new TextBlock
        {
            Text = label,
            FontSize = flat ? 11 : 10.5,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        var img = new Image
        {
            Source = AppIconImage(),
            Width = flat ? 14 : 17,
            Height = flat ? 14 : 17,
            Stretch = Stretch.Uniform,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
        };

        if (flat)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            row.Children.Add(img);
            row.Children.Add(text);
            b.Content = row;
        }
        else
        {
            text.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center;
            var col = new StackPanel { Spacing = 2 };
            col.Children.Add(img);
            col.Children.Add(text);
            b.Content = col;
        }
    }

    private static IImage? _appIconImage;

    /// <summary>软件自己的图标（内嵌 AppIcon-512.png，只解一次、缓存住）。解不开就返回 null（那颗按钮只剩文字，不会崩）。</summary>
    private static IImage? AppIconImage()
    {
        if (_appIconImage is not null) return _appIconImage;
        try
        {
            var path = EmbeddedAssets.ExtractToCache("AppIcon-512.png", "AppIcon-512.png");
            if (string.IsNullOrEmpty(path)) return null;
            // 移植说明：原版用 BitmapImage.DecodePixelWidth=64 省内存；Avalonia 的 Bitmap 没有
            //    解码尺寸选项，直接整张解（PNG 512² 解一次就缓存，代价可接受）。
            using var fs = System.IO.File.OpenRead(path);
            _appIconImage = new Bitmap(fs);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "解析应用图标", ex, Core.LogLevel.Debug);
        }
        return _appIconImage;
    }

    private static void SetFooterButton(Button b, string glyph, string label, bool flat, out FontIcon icon)
    {
        var text = new TextBlock
        {
            Text = label,
            FontSize = flat ? 11 : 10.5,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        icon = new FontIcon
        {
            Glyph = glyph,
            FontSize = flat ? 13 : 15,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
        };

        if (flat)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            row.Children.Add(icon);
            row.Children.Add(text);
            b.Content = row;
        }
        else
        {
            text.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center;
            var col = new StackPanel { Spacing = 2 };
            col.Children.Add(icon);
            col.Children.Add(text);
            b.Content = col;
        }
    }

    /// <summary>
    /// 底排五颗按钮 + 各自的设置 key（顺序 = 在侧边栏上的先后）。
    /// key 是**存档格式**的一部分（<see cref="SidebarFooterKeys"/>），别随手改字面量。
    /// </summary>
    private (string Key, Button Btn)[] FooterItems() => new (string, Button)[]
    {
        (SidebarFooterKeys.Fold, FoldButton),
        (SidebarFooterKeys.Pin, PinButton),
        (SidebarFooterKeys.Hide, HideButton),
        (SidebarFooterKeys.OpenApp, OpenAppButton),
    };

    /// <summary>
    /// 底排当前**可见**几颗（0~4）。
    ///
    /// <para>
    /// 尺寸处处用它，不要写死颗数：逐颗开关之后，少一颗面板就得少一截。
    /// </para>
    /// <para>
    /// ⚠️ 2026-12-06 修：以前按 <see cref="SidebarFooterKeys.All"/> 数（5 个，含没有对应按钮的
    /// <c>reset</c>），于是默认状态下算成 5 颗、实际只有 4 颗 —— 面板每次多留一颗按钮的高度。
    /// 现在只数**真实存在**的按钮（<see cref="FooterItems"/>）+ 同一套可见判定。
    /// </para>
    /// </summary>
    private int VisibleFooterCount()
        => FooterItems().Count(item => FooterButtonVisible(item.Key));

    /// <summary>
    /// 底排某一颗按钮该不该显示。
    ///
    /// <para>
    /// 2026-12-06 修：以前这里**只看** <c>SidebarFooterHidden</c>，而设置页里那几个
    /// 「底部按钮」开关写的是 <c>SidebarQuickButtons</c> —— 两套设置互不相通，
    /// 于是用户在设置里关掉一颗，竖排样式下面那颗照样在（「能改，但改不了」）。
    /// 现在两个都认：任一为"关"就不显示，两套设置谁写都生效。
    /// </para>
    /// <para>⚠️ <c>SidebarQuickButtons</c> 为空时按"全显示"处理 —— 老存档没这一项，别把底排整个弄没。</para>
    /// </summary>
    private static bool FooterButtonVisible(string key)
    {
        var hidden = App.Settings.Current.SidebarFooterHidden ?? Array.Empty<string>();
        if (hidden.Contains(key)) return false;

        var quick = (App.Settings.Current.SidebarQuickButtons ?? "")
            .Split(new[] { ',', '，', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim().ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal);
        if (quick.Count == 0) return true;
        return quick.Contains(key);
    }

    private double Scale() => RenderScaling > 0 ? RenderScaling : 1.0;

    /// <summary>当前状态下窗口该多大（dip → 物理像素）。尺寸会跟着模块数量走。</summary>
    private PixelSize PlannedSize()
    {
        var scale = Scale();
        // 工具按钮数（不含快捷应用磁贴 —— 它们自上游 1.2.5 起独立成栏，不占工具流，见 ModuleButtonCount）
        var count = ModuleButtonCount;
        var pinnedCount = _toolButtons.Count(IsPinnedButton);
        // 底排现在能看见几颗（逐颗开关，见 VisibleFooterCount）：尺寸处处按它算，
        // 少一颗竖条矮一截、横条窄一截，一颗不剩时横条还会从两行变一行（薄一截）。
        var footerCount = VisibleFooterCount();
        int dipW, dipH;
        if (_expanded)
        {
            if (UseGridStyle)
            {
                // 图标网格：宽按"一页铺得开的列数"算死（不随模块数变，多了只加页），
                // 高按 顶条 + 网格 + 分页点(可选) + 快捷设置行 加起来，再夹到工作区内。
                // 这条分支**不走 ExpandedLimits** —— 那套为竖排列表设定（横条固定 112 高），
                //    网格面板贴上下边时要自己的一套。
                var g = GridPanelDip();
                var sc = Scale();
                var work = WorkAreaRect();
                dipW = (int)Math.Min(g.W, work.Width / sc - 32);
                dipH = (int)Math.Min(g.H, work.Height / sc - 32);
            }
            else
            {
                var lim = ExpandedLimits();
                if (IsFlat)
                {
                    // 上/下边：竖着两行 —— 第一行工具、第二行底排按钮（一颗不剩就只剩第一行）。
                    // 宽度取**两行里更宽的那行**：底排是固定几颗（不被裁的硬要求），
                    // 工具行多到放不下时由 ToolsScroll 横向滚动兜底。
                    var toolsRow = count * 64 + (count - 1) * 8 + FlatRowPadDip;
                    // 快捷应用行（贴上/下边时夹在工具与底排之间，自上游 1.2.5 起独立一行）
                    var pinnedRow = pinnedCount > 0
                        ? pinnedCount * 64 + (pinnedCount - 1) * 8 + FlatRowPadDip
                        : 0;
                    var footerRow = footerCount > 0
                        ? footerCount * FooterFlatButtonWidthDip
                          + (footerCount - 1) * FooterFlatSpacingDip + FlatRowPadDip
                        : 0;

                    dipW = (int)Math.Min(Math.Max(Math.Max(PanelLengthFlatDip, toolsRow), Math.Max(footerRow, pinnedRow)), lim.W);
                    dipH = (footerCount > 0 ? PanelThicknessFlatDip : PanelThicknessFlatBareDip)
                        + (pinnedCount > 0 ? FlatPinnedRowHeightDip : 0);
                    // 顶多占工作区的 92%，别把横条撑到屏幕外
                    dipH = (int)Math.Min(dipH, lim.H);
                }
                else
                {
                    // 竖排：快捷应用栏在左时额外加一列（SoftwareBarWidth；在左/在上/未勾选时是 0）
                    dipW = ExpandedThicknessDip + SoftwareBarWidth;
                    // 展开后实际要多高：让内容自己报，见 ExpandedHeight
                    dipH = ExpandedHeight(dipW, lim.H);
                }
            }
        }
        else
        {
            return CollapsedSize();
        }

        return new PixelSize((int)Math.Round(dipW * scale), (int)Math.Round(dipH * scale));
    }

    /// <summary>
    /// 竖条展开后**实际需要多高**（dip）。
    ///
    /// 老算法是 <c>max(PanelLengthDip(450), 200+55×个数) + 底排</c>，而 <see cref="ExpandedLimits"/>
    /// 的 <c>H</c> 又拿「屏幕的 85%」当下限，模块一少就白空一大块。
    ///
    /// 现在**让内容自己报高度**：把整个展开面板按「面板宽度 × 不限高」量一遍，取它的 DesiredSize
    /// （工具区是 ScrollViewer，<see cref="ApplyScrollLimit"/> 已经给它设了 MaxHeight ⇒ 内容超限时
    /// 它报的就是那个上限，正好实现"封顶后滚动"）。量不出来再退回按内容估算的公式。
    /// </summary>
    private int ExpandedHeight(int dipW, double limitH)
    {
        // 锁定高度（「自适应高度」关掉）：滑块值就是面板高度，内容少也照撑满 —— 下面留白是预期的。
        // 只对竖条（贴左右边、单列）生效：横条厚度固定（112 / 72），不参与这套。
        if (!HeightAuto && !IsFlat) return (int)Math.Round(limitH);

        try
        {
            // 快捷应用栏在左时它贯穿整列、不参与定高：量之前把它的最大高度压成 0，
            // 否则应用一多面板就跟着长高（上游 MeasurePanelHeight 同一条修法）。
            var pinInColumn = !IsFlat && !(PinnedAbove && HasPinnedApps);
            var cap = SoftwarePane.MaxHeight;
            if (pinInColumn) SoftwarePane.MaxHeight = 0;
            try
            {
                ExpandedView.Measure(new Size(dipW, double.PositiveInfinity));
                var want = ExpandedView.DesiredSize.Height;
                if (want > 1) return (int)Math.Min(Math.Ceiling(want) + 2, limitH);   // +2 给边框留余量
            }
            finally
            {
                if (pinInColumn) SoftwarePane.MaxHeight = cap;
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "测量展开面板高度", ex, Core.LogLevel.Debug);
        }

        // 兜底：不 Measure 了，按行数估算（跟按钮实际高度走，别写死数字）
        // 工具区是**单列**（没有上游的「每行三个」），行数 = 模块按钮数（快捷应用磁贴独立成栏，不计入）
        var rows = ModuleButtonCount;
        var fn = VisibleFooterCount();
        var above = TopSoftwareBarHeight();
        var body = 34 + above + rows * (52 + 3) + (fn > 0 ? 10 + fn * (44 + 2) : 0) + 14;
        return (int)Math.Min(body, limitH);
    }

    /// <summary>
    /// 展开面板最多占多大（dip）。模块再多也不让它长满整屏 —— 超出的部分交给工具区滚动（ToolsScroll）。
    /// </summary>
    private (double W, double H) ExpandedLimits()
    {
        var scale = Scale();
        var work = WorkAreaRect();
        var workW = work.Width / scale - 32;          // 离屏幕两边留点空
        var workH = work.Height / scale - 32;
        var footerCount = VisibleFooterCount();

        if (IsFlat)
        {
            // 横条：快捷应用独立行（夹在工具与底排之间）另加一段高度，封顶在工作区内
            var flatH = (footerCount > 0 ? PanelThicknessFlatDip : PanelThicknessFlatBareDip)
                + (HasPinnedApps ? FlatPinnedRowHeightDip : 0);
            return (Math.Min(workW, Math.Max(PanelLengthFlatDip, workW * 0.92)),
                    Math.Min(workH, flatH));
        }

        // 竖条：快捷应用栏在左时额外加一列（SoftwareBarWidth，在左/在上/未勾选时是 0）
        // 高度上限＝「工作区高度 × 用户调的比例」（0.45~0.95，默认 0.75），
        //    不要拿"屏幕的 85%"当下限 —— 那正是「模块少还空一大块」的根源（见 ExpandedHeight）。
        return (Math.Min(workW, ExpandedThicknessDip + SoftwareBarWidth), workH * SingleColumnMaxHeightRatio);
    }

    /// <summary>工具区最多能占多高/多宽（面板高度 - 标题/分隔线/底排按钮）。</summary>
    private void ApplyScrollLimit()
    {
        try
        {
            if (!_expanded) return;

            // 图标网格那套不滚动：一页几列几行是定死的，模块多了只加页（分页点切），
            // 所以这里既不用算竖排那套 chrome，也不该把 ToolsScroll 的范围留成上一次的旧值。
            if (UseGridStyle)
            {
                ToolsScroll.MaxHeight = double.PositiveInfinity;
                ToolsScroll.MaxWidth = double.PositiveInfinity;
                return;
            }

            var scale = Scale();
            var work = WorkAreaRect();

            if (IsFlat)
            {
                var chrome = 12 + 24;                                    // 面板 padding + 间距余量
                ToolsScroll.MaxWidth = Math.Max(120, work.Width / scale - 32 - chrome);
                ToolsScroll.MaxHeight = double.PositiveInfinity;
                ToolsScroll.MinHeight = 0;                               // 横条厚度固定，不吃自适应这套
            }
            else
            {
                var title = TitleRow.IsVisible ? 26 : 0;
                // 底排：可见 n 颗 → n×44 + (n−1)×2；一颗都不显示时这段是 0（工具区能多吃掉这份高度）
                var fn = VisibleFooterCount();
                var footer = fn > 0 ? fn * 44 + (fn - 1) * 2 : 0;
                // 快捷应用栏摆在工具上方时，上面那条要单独留出高度（在左时整列贯穿，不占工具区高度）
                var above = TopSoftwareBarHeight();
                var chrome = title + 7 + footer + 17 + 9 + above;        // + 分隔线 + 面板 padding + 几个间距
                var max = Math.Max(120, ExpandedLimits().H - chrome);
                ToolsScroll.MaxHeight = max;
                // 锁定高度时把工具区撑到上限：底排按钮贴住面板下沿，空白留在工具与底排之间会很难看
                // （自适应时 MinHeight 归零，让内容自己决定多高）
                ToolsScroll.MinHeight = !HeightAuto ? max : 0;
                ToolsScroll.MaxWidth = double.PositiveInfinity;
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "计算滚动范围", ex, Core.LogLevel.Debug);
        }
    }


    private void ApplySize()
    {
        try
        {
            ApplyScrollLimit();
            var size = PlannedSize();
            ResizeWin(size.Width, size.Height);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "调整侧栏尺寸", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>收起态的窗口尺寸（跟 PlannedSize 的收起分支同一套算法，抽出来给动画算落位用）。</summary>
    private PixelSize CollapsedSize()
    {
        var scale = Scale();
        // 两种收起样式尺寸不一样（grip 20×110、紧凑 12×72 / line 6×220，长度可调），换算式都收在
        //    CollapsedDipW / CollapsedDipH 里 —— 圆角也是从那儿读的，改就一起改。
        return new PixelSize(
            (int)Math.Round(CollapsedDipW * scale),
            (int)Math.Round(CollapsedDipH * scale));
    }

    /// <summary>
    /// 收起态那条离屏幕边缘留多少 dip —— **默认值兜底**。
    /// 可在「侧边布局 → 收起时离屏幕边缘」调整 → <c>AppSettings.SidebarCollapsedGap</c>；
    /// 真正用的是 <see cref="CollapsedGapDip"/>。
    ///
    /// 只作用于**收起态**：展开态的间距是写死的 <see cref="ExpandedGapDip"/>，不跟这一项走。
    /// 连带 <see cref="ConfirmPlacement"/> 里"这条边"的判定阈值必须跟着放宽 ——
    ///    它拿 `work.X + 8` 当"贴左"的判据，空隙一大就认不出来了。
    /// </summary>
    private const int CollapsedEdgeGapDip = 6;

    /// <summary>
    /// 展开面板离屏幕边缘留多少 dip。
    ///
    /// 写死、**不进设置**：收起态那道缝是用户可调的（<see cref="CollapsedGapDip"/>），
    ///    展开态的间距只是统一视觉口径（面板别跟屏幕边糊在一起）。
    /// 单位是 dip（跟本类其余尺寸一致）：200% 缩放的实际屏幕上就是 10 物理像素。
    /// 四个方向都往**屏幕里**让，落位算式见 <see cref="EdgePosition"/>；滑入动画的终点也走它。
    /// </summary>
    private const int ExpandedGapDip = 5;

    /// <summary>离屏幕边缘最多能留多少（dip）—— 再大就不是"贴边"了。</summary>
    private const int MaxCollapsedGapDip = 24;

    /// <summary>
    /// 当前该留的空隙（dip）：读设置并夹到 <c>0 ~ MaxCollapsedGapDip</c>。
    /// 夹取不能省：存档里躺着一个离谱的值时，边条会被推到屏幕中间去。
    /// </summary>
    private static int CollapsedGapDip
    {
        get
        {
            try
            {
                var v = App.Settings.Current.SidebarCollapsedGap;
                return v < 0 ? 0 : v > MaxCollapsedGapDip ? MaxCollapsedGapDip : v;
            }
            catch
            {
                return CollapsedEdgeGapDip;
            }
        }
    }

    /// <summary>
    /// 收起态的落位。
    ///
    /// <para>
    /// <paramref name="anchor"/> = true：把竖线的沿边中心钉在**当前面板的沿边中心**上，再把等价比例写回
    /// <see cref="_liveRatio"/> —— 这样随后的 <see cref="ReassertCollapsed"/> / <see cref="UpdateHitPad"/> /
    /// <see cref="MoveToEdge"/> 算出来都是同一个点，竖线不会在收好之后又被搬去别处。
    /// </para>
    /// <para>
    /// <paramref name="anchor"/> = false：按比例重新算（窗口刚出现 / 截图这类面板不在原位的场合）。
    /// </para>
    /// <para>
    /// ⚠️ 反推比例必须**校验**：收起紧跟在展开滑入后面发生时，<c>GetWindowRect</c> 有可能仍返回
    /// 上一次 SetWindowPos 前的几何，或者干脆是 (0,0)。拿这种数据反推出来的比例会贴近 0，
    /// 表现就是竖线偶发甩到面板左上角。所以量到的尺寸小于竖线尺寸、或比例与 <see cref="_liveRatio"/>
    /// 差出 0.2 以上时，一律判为不可信，沿用现有比例。
    /// </para>
    /// </summary>
    private PixelPoint CollapsedPosition(PixelSize size, bool anchor)
    {
        if (anchor)
        {
            try
            {
                var work = WorkAreaRect();
                var now = WinSizePx();
                var at = WinPos();
                var flat = Edge is "top" or "bottom";
                var alongLen = flat ? work.Width : work.Height;

                var myLen = flat ? now.Width : now.Height;
                var minLen = flat ? size.Width : size.Height;
                var plausible = myLen > 0 && alongLen > 0 && myLen >= minLen;

                if (plausible)
                {
                    var center = flat ? at.X + now.Width / 2.0 : at.Y + now.Height / 2.0;
                    var start = flat ? work.X : work.Y;
                    var derived = Math.Clamp((center - start) / alongLen, 0, 1);

                    // 正常收起时 derived 与 _liveRatio 本来就相等（面板中心就是按它摆的）；
                    // 差太多说明这次读到的是滑动/缩放中途的临时几何，丢掉。
                    if (_liveRatio < 0 || Math.Abs(derived - _liveRatio) <= 0.2)
                        _liveRatio = derived;
                    else
                        Log($"收起锚定｜结果=按既有比例落位｜原因=位置不可信｜位置={at.X},{at.Y}｜尺寸={now.Width}x{now.Height}"
                        + $"｜推算比例={derived:0.###}｜沿用比例={_liveRatio:0.###}");
                }
                else
                {
                    Log($"收起锚定｜结果=按既有比例落位｜原因=窗口几何未稳定｜位置={at.X},{at.Y}｜尺寸={now.Width}x{now.Height}");
                }
            }
            catch (Exception ex)
            {
                Log("收起锚定失败（退回按比例）: " + ex.Message);
            }
        }

        return EdgePosition(size.Width, size.Height);
    }

    /// <summary>按当前贴的边算"贴边位置"（**纯计算，不动窗口**）。参数是窗口按哪套尺寸算。
    /// 两种状态都会往里让空隙：收起态用 <see cref="CollapsedGapDip"/>（用户可在「侧边布局 → 收起时离屏幕边缘」调），
    ///    展开态用写死的 <see cref="ExpandedGapDip"/>。</summary>
    private PixelPoint EdgePosition(int width, int height)
    {
        var work = WorkAreaRect();

        var edge = Edge;
        var flat = edge is "top" or "bottom";

        var alongLen = flat ? work.Width : work.Height;
        var myLen = flat ? width : height;
        var free = Math.Max(0, alongLen - myLen);

        // 位置记忆已移除：它和「开机最小化」相互打架，而且拖完记住的位置
        //    常常不再合适。启动/重建时一律沿边**居中**；
        //    拖动过程中对面靠 <see cref="_liveRatio"/> 跟随，但那只是内存状态，不落盘。
        //
        // _liveRatio 的语义是「**沿边中心**在工作区里的比例」（0.5 = 正中），不是"可移动范围的顶端比例"。
        //    原因：面板与收起条长度差好几倍，按顶端比例算的话，同一比例在两种状态下中心偏差很大 ——
        //    收起时竖线会从面板中间跳到另一处，展开时面板又从竖线上方斜着冒出来。
        //    改成中心对齐后，收起/展开两个方向都围绕同一条竖线对称生长。
        var ratio = double.IsNaN(_liveRatio) || _liveRatio < 0 ? 0.5 : Math.Clamp(_liveRatio, 0, 1);
        var center = (flat ? work.X : work.Y) + ratio * alongLen;
        var offset = Math.Clamp(center - myLen / 2.0 - (flat ? work.X : work.Y), 0, free);

        // 离边空隙（换算成物理像素）：收起态跟设置走，展开态固定 5dip
        var gap = (int)Math.Round((_expanded ? ExpandedGapDip : CollapsedGapDip) * Scale());

        return edge switch
        {
            "left" => new PixelPoint(work.X + gap, (int)Math.Round(work.Y + offset)),
            "top" => new PixelPoint((int)Math.Round(work.X + offset), work.Y + gap),
            "bottom" => new PixelPoint((int)Math.Round(work.X + offset), work.Y + work.Height - height - gap),
            _ => new PixelPoint(work.X + work.Width - width - gap, (int)Math.Round(work.Y + offset))
        };
    }

    /// <summary>贴到设置里那条边；沿边位置按记忆比例（<see cref="_liveRatio"/>：松手落盘、启动恢复）。</summary>
    /// <param name="verify">
    /// false = 只挪一次，**不读回位置做纠偏**。纠偏最多会连挪 4 次窗口，放在动画前会把头几帧挤掉，
    /// 所以动画路径上用它（落位精度由动画自己的最后一帧保证）。
    /// </param>
    private void MoveToEdge(bool verify = true)
    {
        try
        {
            // 用自己的目标尺寸算，别读窗口实测尺寸 —— Resize 刚调完它还没更新，会按老尺寸贴边
            var size = PlannedSize();
            var pos = EdgePosition(size.Width, size.Height);
            var x = pos.X;
            var y = pos.Y;

            if (!verify)
            {
                MoveWin(pos);
                return;
            }

            // 移动有时不精确，量一下再纠偏几次
            var target = new PixelPoint(x, y);
            for (var i = 0; i < 4; i++)
            {
                MoveWin(target);
                var now = WinPos();
                var dx = x - now.X;
                var dy = y - now.Y;
                if (Math.Abs(dx) <= 2 && Math.Abs(dy) <= 2) break;
                target = new PixelPoint(target.X + dx, target.Y + dy);
            }

            // 窗口动了，隐形热区跟着挪（展开态它自己会收走）
            UpdateHitPad();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "侧栏贴边", ex, Core.LogLevel.Debug);
        }
    }

    // ── Win32 窗口操作（原版 AppWindow 的等价物；无边框窗口外框 = 客户区）──

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOREDRAW = 0x0008;
    private const uint SWP_NOACTIVATE = 0x0010;

    private IntPtr Hwnd() => Backdrop.TryGetHwnd(this);

    private void MoveWin(PixelPoint p) => MoveWin(Hwnd(), p);

    /// <summary>
    /// 动画里每帧都用它：句柄开头取一次，别每帧再走一遍平台查询。
    /// <paramref name="noRedraw"/> 只给滑动中间帧 —— 一次性的落位**必须**让它重画，
    /// 否则 Win7（靠 WM_PAINT 出图）挪完那一下会停在旧像素上。
    /// </summary>
    private void MoveWin(IntPtr hwnd, PixelPoint p, bool noRedraw = false)
    {
        if (hwnd == IntPtr.Zero) { Position = p; return; }
        var flags = SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE;
        if (noRedraw) flags |= SWP_NOREDRAW;
        _ = NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, p.X, p.Y, 0, 0, flags);
    }

    private void ResizeWin(int w, int h)
    {
        var hwnd = Hwnd();
        if (hwnd == IntPtr.Zero) { ClientSize = new Size(w / Scale(), h / Scale()); return; }
        _ = NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, w, h, SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    private void MoveResizeWin(PixelPoint p, int w, int h)
    {
        var hwnd = Hwnd();
        if (hwnd == IntPtr.Zero) { Position = p; ClientSize = new Size(w / Scale(), h / Scale()); return; }
        _ = NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, p.X, p.Y, w, h, SWP_NOZORDER | SWP_NOACTIVATE);
    }

    private PixelPoint WinPos()
    {
        try
        {
            var hwnd = Hwnd();
            if (hwnd != IntPtr.Zero && NativeMethods.GetWindowRect(hwnd, out var r))
                return new PixelPoint(r.Left, r.Top);
        }
        catch { }
        return Position;
    }

    private PixelSize WinSizePx()
    {
        try
        {
            var hwnd = Hwnd();
            if (hwnd != IntPtr.Zero && NativeMethods.GetWindowRect(hwnd, out var r))
                return new PixelSize(r.Width, r.Height);
        }
        catch { }
        return new PixelSize((int)Math.Round(ClientSize.Width * Scale()), (int)Math.Round(ClientSize.Height * Scale()));
    }

    /// <summary>主显示器工作区（物理像素）= 原版 DisplayArea.Primary.WorkArea。
    /// ⚠️ Avalonia 的 Screens 挂在窗口实例上（原版 DisplayArea 是静态 API），所以这里只能做成实例方法。</summary>
    private PixelRect WorkAreaRect()
    {
        try
        {
            return Screens.Primary.WorkingArea;
        }
        catch
        {
            // 屏幕枚举不可用（极少见）：给个常见桌面大小的兜底，别让定位计算崩掉
            return new PixelRect(0, 0, 1920, 1040);
        }
    }

    // ── 日志 ─────────────────────────────────────────────────

    private static void Log(string message)
    {
        try
        {
            // 移植说明：上游 dv1.1.0 起日志统一走 Core.AppLog（带级别、写 logs\ 子目录）。
            Core.AppLog.Info("sidebar", message);
        }
        catch { }
    }
}
