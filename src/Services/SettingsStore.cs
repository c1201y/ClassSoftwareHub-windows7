using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// 侧边栏展开面板**底部那六个按钮**的稳定 key（数组顺序 = 显示顺序，跟侧边栏上排的先后一致）。
/// ⚠️ 这是**存档格式**的一部分（<see cref="AppSettings.SidebarFooterHidden"/> 按它记账）——
///    改名 / 换字面量等于让所有用户已经拨好的开关状态全部失效，别动。
/// </summary>
public static class SidebarFooterKeys
{
    public const string Fold = "fold";          // 收起
    public const string Pin = "pin";            // 常驻
    public const string Reset = "reset";        // 位置复原
    public const string Hide = "hide";          // 隐藏
    public const string OpenApp = "openapp";    // 打开应用

    public static readonly string[] All = { Fold, Pin, Reset, Hide, OpenApp };
}

/// <summary>可持久化的用户设置。</summary>
public sealed class AppSettings
{
    public string Backdrop { get; set; } = "acrylic";          // acrylic | mica | solid
    // ── 自定义背景图（Backdrop = "image" 时生效）──────────────────────────
    // 图片顶替亚克力：窗口自己把图画在底层，可选模糊 + 暗化保证前景可读。
    // 详见 Platform/BackdropImage.cs。
    /// <summary>浅色主题（或不分深浅时唯一）那张图的完整路径。</summary>
    public string BackdropImage { get; set; } = "";
    /// <summary>深色主题那张图；只有 <see cref="BackdropImageThemePair"/> 打开时才用。</summary>
    public string BackdropImageDark { get; set; } = "";
    /// <summary>深浅色各用一张图。</summary>
    public bool BackdropImageThemePair { get; set; }
    /// <summary>模糊强度 0~30（推荐 16，见 <see cref="Platform.BackdropImage.RecommendedBlur"/>）。</summary>
    public double BackdropImageBlur { get; set; } = 16;
    /// <summary>暗化比例 0~0.8（推荐 0.25）：把图压暗一层，保证文字对比度。</summary>
    public double BackdropImageDim { get; set; } = 0.25;
    /// <summary>铺法：cover（铺满裁边，默认）/ contain（整张可见）/ fill（拉伸）/ tile（平铺）。</summary>
    public string BackdropImageStretch { get; set; } = "cover";
    /// <summary>浮窗（常用工具、文件快搜、查阅单词、侧边栏…）也跟着用这张图。</summary>
    public bool BackdropImageOnFloating { get; set; }
    public string Theme { get; set; } = "system";              // system | light | dark
    /// <summary>分体：外部组件（侧边栏 / 常用工具浮窗 / 截图编辑窗）用**单独**的外观设置。</summary>
    public bool SplitTheme { get; set; }
    /// <summary>外部组件的外观（system | light | dark）；只有 <see cref="SplitTheme"/> 打开时才起作用。</summary>
    public string ExternalTheme { get; set; } = "system";

    public bool AlwaysOnTop { get; set; }

    /// <summary>
    /// 置顶守卫档位，取值见 <see cref="TopmostGuardModes"/>（2026-12-06 上游，Win7 版移植）。
    /// 默认「窗口层级变化时」：既不会每秒打扰系统，也能在别的东西抢顶层后立刻拉回来。
    /// </summary>
    public string TopmostGuardMode { get; set; } = TopmostGuardModes.ZOrder;

    public bool AutoStart { get; set; }
    /// <summary>开机启动时直接最小化（只有 AutoStart = true 时才有意义）。</summary>
    public bool MinimizeOnStart { get; set; }
    public bool TelemetryEnabled { get; set; }                 // 默认关闭
    public bool TelemetryAsked { get; set; }

    /// <summary>点关闭 = 收进托盘（不退出程序），默认开；关了就直接退出。</summary>
    public bool CloseToTray { get; set; } = true;

    /// <summary>
    /// 「收进托盘」的提示气泡是否已经出现过了（只提示一次）。
    ///
    /// 为什么要有：收进托盘后用户可能不知道程序还在后台跑，重启后点桌面图标
    /// 会以为程序"打不开"。托盘图标一旦被系统折进溢出区，更是一点线索都没有。
    /// </summary>
    public bool TrayHideHintShown { get; set; }

    /// <summary>
    /// 导航栏 New / Beta 角标的计时起点：**本版本第一次运行**的时间（UTC，ISO 8601）。
    /// <para>
    /// 为什么要有：角标是"刚装上新版本"那段时间的提示，装完十几天还不撤，
    /// 用户就把它当装饰看了，这条信息等于废掉（2026-11-04 Nick 定：装完 15 天后自动消失）。
    /// 版本号一变就重新起算，所以升级后新功能还能再提示一轮。
    /// </para>
    /// <para>⚠️ 这是存档格式：改字段名等于让所有人重新计时一次，别动。</para>
    /// </summary>
    public string BadgeSinceVersion { get; set; } = "";

    /// <summary>见 <see cref="BadgeSinceVersion"/>；跟它成对出现，一个是版本、一个是时间。</summary>
    public string BadgeSinceUtc { get; set; } = "";

    // ── 初次配置（OOBE，自上游 dv1.2.0-insider1.8 移植）──────────────

    /// <summary>
    /// 初次配置向导走到哪了，见 <see cref="OobeStates"/>。
    /// <para>
    /// ⚠️ 升级上来的老存档里没有这个字段 → 读出来是 <see cref="OobeStates.Unknown"/> → 不弹向导。
    ///    别改成"为假就弹"，那会把所有老用户都拽进一遍初次配置。
    /// </para>
    /// </summary>
    public int OobeState { get; set; }

    // ── 初次配置草稿 / 断点（自上游 dv1.2.5-insider1.1 移植，2026-12-19）──

    /// <summary>
    /// 向导中途关闭时保留下来的已填内容（JSON）。空串 = 没有草稿。
    /// <para>
    /// 下次打开向导时取回来，不丢已选项；完成后由向导清空。
    /// </para>
    /// </summary>
    public string OobeDraftJson { get; set; } = "";

    /// <summary>向导中断时停在的步骤序号；0 = 没有断点（从头开始）。</summary>
    public int OobePendingStep { get; set; }

    // ── 文件快搜（insider1.4）──────────────────────────────

    /// <summary>
    /// 「文件快搜」索引哪些磁盘（根路径，如 <c>C:\</c>）。空数组 = 所有已就绪的固定 / 可移动磁盘。
    /// 改选会在「文件快搜」页里触发一次重建（见 <see cref="FileSearchService.RebuildForScopeChange"/>）。
    /// </summary>
    public string[] FileSearchDrives { get; set; } = Array.Empty<string>();

    /// <summary>「文件快搜」浮窗是否始终置顶，默认开。</summary>
    public bool FileSearchOnTop { get; set; } = true;

    /// <summary>工具浮窗是否始终置顶，默认开。</summary>
    public bool PaletteOnTop { get; set; } = true;

    /// <summary>工具浮窗上次的位置（物理像素）；-99999 = 还没存过（那就默认右下角）。</summary>
    public int PaletteX { get; set; } = -99999;
    public int PaletteY { get; set; } = -99999;

    /// <summary>工具浮窗上次的客户区尺寸（dip）；0 = 还没存过（用默认 400×360）。
    /// 浮窗支持拖边缩放，尺寸跟位置一起记。</summary>
    public int PaletteW { get; set; }
    public int PaletteH { get; set; }

    /// <summary>
    /// 位置记忆的版本：老版本（没有这个字段 = 0）存在右下角的旧坐标会被忽略一次，
    /// 让浮窗按新默认值（屏幕正中间）摆一次。用户拖过之后就一直是他的位置了。
    /// </summary>
    public int PalettePosVersion { get; set; }

    /// <summary>工具浮窗上次停在哪个工具：pick-number | timer | clock</summary>
    public string PaletteTool { get; set; } = "pick-number";

    /// <summary>屏幕右边那条工具侧边栏要不要显示（默认开：全屏播放时也能点到工具）。</summary>
    public bool SidebarEnabled { get; set; } = true;

    /// <summary>悬浮窗置顶策略：startup = 仅启动时置顶；change = 层级变化时恢复（默认）；fast = 每 50ms 置顶。</summary>
    public string SidebarTopMostMode { get; set; } = "change";

    /// <summary>
    /// ClassIsland 联动方式（2026-12-08，随「ClassIsland 移到全局设置」新增）。
    /// <list type="bullet">
    ///   <item><c>auto</c>（默认）：发现 ClassIsland 就自动装精简版插件、自动共用记录；</item>
    ///   <item><c>manual</c>：只在设置页手动点按钮时装/改，启动时不主动动 ClassIsland；</item>
    ///   <item><c>off</c>：完全关闭联动，CSH 不碰 ClassIsland 的任何文件。</item>
    /// </list>
    /// ⚠️ 这是**存档格式**的一部分，别随手改字面量。
    /// </summary>
    public string ClassIslandLinkMode { get; set; } = "auto";

    /// 是否启用「课件续页」（2026-12-11）。关掉后 CSH 启动时**完全不碰**这套东西：
    /// 不建 worker 线程、不装窗口钩子、不轮询希沃 MCP、不监听 127.0.0.1:47822 的本机 API，
    /// 也不会往 ClassIsland 装插件。
    /// <para>以前这里是硬编码无条件的，用户没法关 —— 老师报的「课件续页没法关闭」就是指这个。</para>
    /// </summary>
    public bool PptResumeEnabled { get; set; } = true;

    /// <summary>
    /// **贴靠模式**下侧边栏贴哪条边：<c>left</c> | <c>right</c>，外加 <c>both</c>
    /// （= 左右两条同时显示，共用 <see cref="SidebarPosRatio"/> 所以上下位置天然联动）。
    /// ⚠️ 贴靠模式**只有左右两条边**（贴靠 = 左右模式）。
    ///    上/下边归属自由模式，见 <see cref="SidebarFreeEdge"/>。
    /// ⚠️ <c>both</c> 只是**设置层**的值：运行时会拆成 left + right 两个 ToolSidebarWindow 实例
    /// （见 <c>ToolSidebarWindow.SyncInstances</c>），每个实例自己的边存私有字段，不读这个。
    /// </summary>
    public string SidebarEdge { get; set; } = "right";

    /// <summary>
    /// 侧边栏的行为模式：
    /// <list type="bullet">
    ///   <item><c>dock</c>（默认）= 贴靠模式：只吸屏幕的**左右两条边**，可选「左右两边」同时显示两条，
    ///         沿边位置存 <see cref="SidebarPosRatio"/>。</item>
    ///   <item><c>free</c> = 自由模式：**四条边都能吸**（<c>left</c> / <c>right</c> / <c>top</c> / <c>bottom</c>，
    ///         贴上/下边时是横条），贴哪条边存 <see cref="SidebarFreeEdge"/>。
    ///         ⚠️ 它**不是**"浮在屏幕中间"—— 侧边栏永远吸在某条边上，只是可选范围比贴靠模式大。</item>
    /// </list>
    /// ⚠️ 认不出的值一律当 <c>dock</c>（见 <c>ToolSidebarWindow.IsFreeMode</c>）。
    /// </summary>
    public string SidebarMode { get; set; } = "dock";

    /// <summary>
    /// 侧边栏沿边位置（0~1）；-1 = 居中（默认）。两种模式共用。
    /// 写入时机只有一处：
    /// <c>ToolSidebarWindow.DockToNearestEdge()</c>（松手那一下），拖动过程中绝不写盘 ——
    /// 当初出问题正是拖动时反复 Save（卡顿 + 把启动早期的中间尺寸当成最终位置）。
    /// </summary>
    public double SidebarPosRatio { get; set; } = -1;

    /// <summary>
    /// **自由模式**下侧边栏贴哪条边：<c>left</c> | <c>right</c> | <c>top</c> | <c>bottom</c>（默认 right）。
    /// ⚠️ 只有一个值 —— 自由模式不提供「左右两边」，要双边请用贴靠模式。
    /// </summary>
    public string SidebarFreeEdge { get; set; } = "right";

    /// <summary>
    /// 常驻：展开之后**不自动收起**（鼠标移开不收、切窗口不收、也不会因为 10 秒没动就收）。
    /// 手动点「收起」照样能收。
    /// </summary>
    public bool SidebarPinned { get; set; }

    /// <summary>
    /// 快捷应用在侧边栏里的摆放位置（自上游 dv1.2.5-insider1.1 移植）：
    /// <c>left</c> = 独立一栏贯穿工具区左侧；<c>top</c> = 排在工具按钮上方。
    /// </summary>
    public string SidebarPinnedPosition { get; set; } = "left";

    /// <summary>
    /// 侧边栏按钮上写**长名**（最多四个字，便于辨认）而不是两三个字的短名。
    /// 由「初次配置 → 侧边工具栏」与「侧边布局」页共用，文案见 <c>SidebarModule.LongName</c>。
    /// </summary>
    public bool SidebarLongLabels { get; set; }

    /// <summary>
    /// 侧边栏里显示哪些模块（顺序 = 显示顺序），见 Data/SidebarModules.All —— 在「侧边布局」页里勾选/排序。
    /// 空数组 = 只留底下那排自己的按钮（收起 / 位置复原 / 隐藏）。
    /// </summary>
    public string[] SidebarModuleIds { get; set; } = { "pick-number", "timer", "stopwatch", "clock" };

    /// <summary>
    /// 侧边栏展开面板**底部那一排按钮**（收起 / 常驻 / 位置复原 / 隐藏 / 打开应用）里
    /// **被关掉**的那几颗，key 见 <see cref="SidebarFooterKeys"/>。空数组 = 五颗全显示（默认）。
    /// 在「侧边布局」页底部**逐颗**切换；关掉任意一颗后侧边栏按剩余内容收缩
    /// （竖条变矮、横条变窄 —— 见 <c>ToolSidebarWindow.PlannedSize</c>）。
    /// ⚠️ 记的是"关掉的"而不是"打开的"：这样以后往底排**加新按钮**时，老用户默认能看见它
    ///    （记"打开的"就得为每台老存档补一次迁移，漏了就是"新按钮永远不出现"）。
    /// </summary>
    public string[] SidebarFooterHidden { get; set; } = Array.Empty<string>();

    /// <summary>
    /// 「动画方案」：拖放卡片落位时的收尾效果 —— <c>plain</c> 平滑收势 | <c>dip</c> 轻落一下（默认）。
    /// 在「侧边布局」页选择，见 <c>SidebarLayoutPage.SettleGhost</c>。
    /// ⚠️ 认不出的值一律当 <c>dip</c>（见 <c>SidebarLayoutPage.DropDipScale</c>）。
    /// 自上游 dv1.1.0 同步加入（两种落位收尾都保留，交用户自选）。
    /// </summary>
    public string SidebarDropAnim { get; set; } = "dip";

    /// <summary>
    /// 「展开样式」：侧边栏展开之后用哪套外观 ——
    ///   <c>classic</c> 工具竖排列表（原版，默认）| <c>grid</c> 图标网格（4 列一页 + 分页点 + 快捷设置行）。
    /// 在「侧边布局」页选择。
    /// ⚠️ 认不出的值一律当 <c>classic</c>（见 <c>ToolSidebarWindow.UseGridStyle</c>）。
    /// <c>grid</c> 为后加的第二套展开面板。
    /// </summary>
    public string SidebarPanelStyle { get; set; } = "classic";

    /// <summary>
    /// 「收起样式」：侧边栏收起来之后留屏幕上那一小截长什么样 ——
    ///   <c>grip</c> 圆角抓手（默认）| <c>line</c> 细竖线（窗口本身缩成 6×220 的圆角细线）。
    /// 在「侧边布局」页选择。
    /// ⚠️ 认不出的值一律当 <c>grip</c>（见 <c>ToolSidebarWindow.UseLineCollapsed</c>）。
    /// </summary>
    public string SidebarCollapsedStyle { get; set; } = "grip";

    /// <summary>
    /// 侧边栏**收起条**的大小样式（自上游 1.2.0 移植）：
    /// <list type="bullet">
    ///   <item><c>standard</c>（默认）= 现在这套：抓手 20×110，展开后面板宽 92 dip，按钮 52 高、图标 20、图标下面带短名。</item>
    ///   <item><c>compact</c> = 紧凑：细条 + 小图标小字，但**按钮本身的点击区域不跟着缩到底**（细条上的键点不准）。</item>
    /// </list>
    /// ⚠️ 认不出的值一律当 <c>standard</c>（见 <c>ToolSidebarWindow.CompactCollapsed</c>）。
    ///
    /// ⚠️ 这项**只决定收起态**（那条小抓手），展开面板改由
    ///    <see cref="SidebarExpandedDensity"/> 决定 —— 有用户要「收起时紧凑省地方、展开后仍用标准」。
    ///    它的默认值 <c>same</c> 会让展开面板继续跟随本项，所以老用户升上来观感不变。
    /// </summary>
    public string SidebarDensity { get; set; } = "standard";

    /// <summary>
    /// 侧边栏**展开后**（面板态）的大小样式（自上游 1.2.0 移植）：
    /// <list type="bullet">
    ///   <item><c>same</c>（默认）= 跟随 <see cref="SidebarDensity"/>，上下两态一致。</item>
    ///   <item><c>standard</c> / <c>compact</c> = 无论收起态怎么设，展开面板固定用这一套。</item>
    /// </list>
    /// ⚠️ 只认这三个值，别的（含 <c>null</c>）一律当 <c>same</c>（见 <c>ToolSidebarWindow.CompactBody</c>）。
    /// </summary>
    public string SidebarExpandedDensity { get; set; } = "same";

    /// <summary>
    /// 「收起条长度」（dip，竖条=高 / 横条=宽）。<c>0</c> = 按样式自带默认
    /// （圆角抓手 110 / 细竖线 220）；&gt; 0 = 用户钉死的值，两个样式共用。
    /// 「侧边布局」页一个滑杆，拖动立即生效。
    /// ⚠️ 范围 60~400（见 <c>ToolSidebarWindow.MinCollapsedLengthDip</c>），进页面时会夹回范围内。
    /// </summary>
    public int SidebarCollapsedLength { get; set; }

    /// <summary>
    /// 「图标网格」样式下每颗格子的边长（dip）。
    ///
    /// <para>
    /// ⚠️ 只有一个值：格子是**正方形**（图标在上、短名在下），宽度与高度用同一个数，
    ///    面板尺寸由它乘列数/行数推出来，所以「调整大小」只需要调这一边。
    /// </para>
    ///
    /// <para>
    /// 默认 60（<c>ToolSidebarWindow.GridCellDefaultDip</c>），范围 44~96
    /// （<c>GridCellMinDip</c> / <c>GridCellMaxDip</c>，进设置页时会夹回范围内）。
    /// 只对 <c>SidebarPanelStyle == "grid"</c> 生效；经典竖排列表不吃这一项。
    /// </para>
    /// </summary>
    public int SidebarGridCellSize { get; set; } = 60;

    /// <summary>
    /// 图标网格一页几列（贴左右边时有效；2~6，默认 4）。
    /// 2026-11-29：用户要求可自定义，之前写死 4 列。
    /// </summary>
    public int SidebarGridColumns { get; set; } = 4;

    /// <summary>
    /// 网格样式底部那行快捷按钮：逗号分隔的 id，顺序即显示顺序。
    /// 可选：fold（收起）/ pin（常驻）/ hide（隐藏）/ openapp（打开应用）/
    ///       shutdown（关机）/ lock（锁定）/ restart（重启）。空 = 不显示这一行。
    /// </summary>
    public string SidebarQuickButtons { get; set; } = "fold,pin,hide,openapp";

    /// <summary>
    /// ⚠️ **已弃用**（已从"一个总开关"改成"逐颗一个开关"）：
    /// 老存档里 <c>false</c> = 底排全部隐藏。现在只用来做**一次性迁移**
    /// （见 <c>SettingsStore.MigrateSidebarFooter</c>，迁完就把它拨回 true 当"已迁"标记）。
    /// 留给老存档是为了不让用户"我明明全关了"这个状态在升级后丢掉。
    /// </summary>
    public bool SidebarFooterEnabled { get; set; } = true;

    /// <summary>
    /// 侧边栏「新模块补入」的批次号。
    /// 设置里存的是一份**用户自己勾选好的**模块清单，光在代码里加新模块它不会自己冒出来，
    /// 于是升级后用户会发现"我要的东西没在侧边栏上"。靠这个标记做**一次性**补入
    /// （见 <see cref="SettingsStore.EnsureNewSidebarModules"/>）。
    /// ⚠️ 有它才能保证「用户主动删掉的模块不会被下次启动又塞回来」。
    /// </summary>
    public int SidebarModulesRevision { get; set; }

    /// <summary>
    /// 导航栏里被用户**额外提到一级**的项（tag：页面 tag 或工具 Id）。
    ///
    /// <para>
    /// ⚠️ 与 <see cref="NavSecondLevel"/> 一起只存「与默认不同」的那部分，默认状态下两个都是空数组
    /// —— 这样以后往工具清单里加新工具，老用户升级后仍然按默认位置看到它，不会被一份旧快照挡住。
    /// 判定与读写全在 <c>Data/NavLayout.cs</c>，别在别处另算一套。
    /// </para>
    /// </summary>
    public string[] NavTopLevel { get; set; } = Array.Empty<string>();

    /// <summary>导航栏里被用户**收进二级分组**的项（目前是教室喊话 / 查阅单词 / 文档库）。</summary>
    public string[] NavSecondLevel { get; set; } = Array.Empty<string>();

    // ── 虚拟键盘（实验性功能）──────────
    // ⚠️ 总开关默认**关**：它要装全局触摸钩子、跑 UIA 探测，属于"用户明确想要才开"的功能，
    //    不能替所有人默认打开。关着的时候整套东西一行系统 API 都不会碰。

    /// <summary>启用虚拟键盘（会装触摸监听 + 落点判定）。</summary>
    public bool VirtualKeyboardEnabled { get; set; }

    /// <summary>
    /// 接管系统触摸键盘：写 <c>HKCU\...\TabletTip\1.7\EnableDesktopModeAutoInvoke = 0</c>，
    /// 让系统那个别在桌面模式下自动弹。
    /// ⛔ **默认关** —— 它是这套功能里**唯一会动注册表**的地方，得用户显式同意；
    ///    开启前会自动备份原值，关掉功能或取消勾选时原样还原。
    /// </summary>
    public bool VirtualKeyboardCaptureSystem { get; set; }

    /// <summary>布局模式：<c>full</c>（完整，**默认**）/ <c>compact</c>（精简）。见 <c>Data.KeyboardLayouts</c>。</summary>
    public string VirtualKeyboardMode { get; set; } = "full";

    /// <summary>当前层：letters / symbols / numpad。</summary>
    public string VirtualKeyboardLayer { get; set; } = "letters";

    /// <summary>键帽缩放（0.7 ~ 1.6），连续可调。</summary>
    public double VirtualKeyboardScale { get; set; } = 1.0;

    /// <summary>键盘宽度占工作区的比例（0.35 ~ 1.0）。</summary>
    public double VirtualKeyboardWidthRatio { get; set; } = 1.0;
    /// <summary>
    /// 虚拟键盘面板的透明度：1 = 不透明，越小越透（0.2 起，再低就看不清键帽了）。
    /// 只有面板底色跟着变，键帽保持系统实色 —— 整块都透会把字糊掉。
    /// </summary>
    public double VirtualKeyboardOpacity { get; set; } = 0.75;

    /// <summary>键帽文字缩放（0.8 ~ 1.3）。</summary>
    public double VirtualKeyboardFontScale { get; set; } = 1.0;

    /// <summary>键盘底色：<c>system</c>（跟随系统）/ <c>light</c> / <c>dark</c>。颜色本体一律走主题画刷。</summary>
    public string VirtualKeyboardTheme { get; set; } = "system";

    /// <summary>排列方式：true = 自由悬浮（位置记在下面两个），false = 贴屏幕底边。</summary>
    public bool VirtualKeyboardFloating { get; set; }

    /// <summary>悬浮时的窗口左上角（物理像素）；负值 = 还没摆过，按贴底算。</summary>
    public double VirtualKeyboardFloatX { get; set; } = -1;
    public double VirtualKeyboardFloatY { get; set; } = -1;

    /// <summary>截图后自动存一份原图（默认开）。目录见 ShotSaveDir，空 = 桌面。</summary>
    public bool ShotAutoSave { get; set; } = true;
    /// <summary>截图自动保存目录；空 = 系统桌面。</summary>
    public string ShotSaveDir { get; set; } = "";

    /// <summary>更新通道：stable（正式版）| insider（预览版）。默认值跟着构建走（见 ShellConfig.DefaultUpdateChannel）。</summary>
    public string UpdateChannel { get; set; } = Core.ShellConfig.DefaultUpdateChannel;

    /// <summary>用户是否在设置页亲手选过通道（没选过就按构建默认，选过就完全听用户的）。</summary>
    public bool UpdateChannelSetByUser { get; set; }

    /// <summary>上次检查更新的时间（Unix 秒；0 = 没检查过）。</summary>
    public long LastUpdateCheck { get; set; }

    /// <summary>跳过/忽略的版本（不再提示这个版本）。</summary>
    public string SkipUpdateVersion { get; set; } = "";

    /// <summary>自动检查更新（启动时静默查一次，默认开）。</summary>
    public bool AutoCheckUpdate { get; set; } = true;

    /// <summary>
    /// 发现更新后在后台静默下载，不再弹询问窗（自上游 1.2.4 移植）。
    /// 下载仍然走「任务进行」页，可随时取消；下完是否自动装由 <see cref="UpdateInstallMode"/> 决定。
    /// </summary>
    public bool AutoDownloadUpdate { get; set; } = true;

    /// <summary>
    /// 下载完成后的安装时机，取值见 <see cref="Updating.UpdateInstallModes"/>（自上游 1.2.4 移植）。
    /// 默认下次启动时安装：装的时候不显示窗口，也不打断正在做的事。
    /// </summary>
    public string UpdateInstallMode { get; set; } = Updating.UpdateInstallModes.OnNextLaunch;

    /// <summary>软件下载页的卡片视图：tile（磁贴，3 列带简介）| grid（网格，5 列紧凑）。</summary>
    public string AppCardView { get; set; } = "tile";
    public bool WebTransparent { get; set; } = true;
    public int WindowWidth { get; set; } = 1280;
    public int WindowHeight { get; set; } = 820;

    /// <summary>
    /// 上次退出时窗口左上角的位置（屏幕坐标）。<c>int.MinValue</c> = 没记过。
    /// （自上游 1.2.0 移植：记住窗口位置与大小，换台机器/换分辨率要按屏幕夹一趟。）
    /// </summary>
    public int WindowLeft { get; set; } = int.MinValue;
    public int WindowTop { get; set; } = int.MinValue;

    /// <summary>上次退出时是不是最大化（下次启动照旧最大化）。</summary>
    public bool WindowMaximized { get; set; }

    /// <summary>
    /// 记住上次窗口大小/位置（默认开）。关掉就每次启动都直接最大化，不还原窗口态。
    /// </summary>
    public bool RememberWindowBounds { get; set; } = true;

    public double WebZoom { get; set; } = 1.0;
    public string LastUrl { get; set; } = "";

    /// <summary>站点上报的顶栏底色（#RRGGBB），用于纯色兜底时的对齐。</summary>
    public string TitleBarTint { get; set; } = "";

    /// <summary>
    /// true = 把网页上报的标题栏拖动区注册成原生 caption 区域（手感更跟手，但拖动不经过桥接消息）；
    /// false = 按规格书走「网页判断 → 桥接消息 → 原生拖动」。
    /// </summary>
    public bool NativeCaptionRegions { get; set; } = false;

    /// <summary>
    /// 本地安装包保留数量（1~10，默认 3）：启动时自动清理 <c>updates</c> 目录，
    /// 按修改时间从新到旧留 N 个、其余删掉。留着的包给「装回旧版本」用 —— 本地有就不再下载。
    /// 使用处会自行夹取（见 InstallerCleanup.Clean），存档里不夹是为了老档里出现怪值时也不至于越界。
    /// </summary>
    public int InstallerKeepCount { get; set; } = 3;

    /// <summary>
    /// 后台下载完成的更新安装包绝对路径（空 = 没有）。下载校验通过就记下，
    /// 通知里的「稍后安装」和首页横幅都认它；装好新版本启动后由首页自检清掉。
    /// </summary>
    public string UpdatePendingPath { get; set; } = "";

    /// <summary>后台下载完成的版本号（配 UpdatePendingPath，仅供展示）。</summary>
    public string UpdatePendingTag { get; set; } = "";

    /// <summary>
    /// 待装包下载时记下的校验值。⛔ 安装前必须据此**重新核验**：
    /// 下载那一刻校验通过，不代表几天后这个文件还是同一个 —— 它可能被磁盘错误写坏、
    /// 被同名文件覆盖、被人替换。执行安装包是整条链路里破坏性最大的一步，不能只看文件存在。
    /// </summary>
    public string UpdatePendingMd5 { get; set; } = "";
    public string UpdatePendingSha256 { get; set; } = "";

    // ── 更新日志「已看过」版本 / WebView2 缺失选择（自上游 dv1.2.5-insider1.1 移植，2026-12-19）──

    /// <summary>
    /// 上次弹过更新日志窗时的版本号。启动时版本变了且向导未在待完成状态 → 弹更新日志并写回。
    /// </summary>
    public string LastChangelogVersion { get; set; } = "";

    /// <summary>
    /// 缺 WebView2 时的选择（记忆「不再提示」）；空 = 还没选过。
    /// </summary>
    public string WebView2MissingChoice { get; set; } = "";

    /// <summary>
    /// 素材缓存保留数量（1~10，默认 3）：启动时自动清理 <c>cache</c> 下「按版本分的子目录」，
    /// 按目录名里的时间从新到旧留 N 个、其余删掉。**当前正在用的那个版本目录永不删**。
    /// 使用处会自行夹取（见 CacheHome.Clean），存档里不夹是为了老档出现怪值时不至于越界。
    /// </summary>
    public int CacheKeepCount { get; set; } = 3;

    /// <summary>
    /// 日志保留天数（默认 7；<c>0</c> = 永不删除）：启动时自动清理 <c>logs</c> 下
    /// 「启动时间早于 今天-N 天」的会话目录。**当前正在运行的那个会话目录永不删**。
    /// 会话化日志见 <see cref="LogHome"/>：一次启动一个目录，所以"过期"就是整目录一起收。
    /// </summary>
    public int LogKeepDays { get; set; } = 7;

    /// <summary>GitHub 下载取用路径：auto（自动）/ selfhosted（自建加速服务）/ github（GitHub 源）。
    /// 默认 auto，与上游设置页「GitHub 应用更新加速源」一致。由设置页选择；
    /// <see cref="Services.GithubRoute"/> 据此把软件下载链接翻译成实际要抓的链接。</summary>
    public string GithubDownloadRoute { get; set; } = "auto";

    /// <summary>
    /// 下载**存到哪个文件夹**（自上游 insider1.8 移植）。
    ///
    /// <para>
    /// 空串 = 跟着系统「下载」文件夹走（<see cref="Services.DownloadService.DefaultDir"/>，用户改过系统
    /// 下载位置也照样生效）。填了就用这个目录。
    /// </para>
    /// <para>
    /// ⚠️ 与上面 <see cref="GithubDownloadRoute"/> 是两回事：那条决定「从哪儿取」，这条决定「放哪儿」。
    /// 也不影响应用自身的更新包 —— 更新包必须留在已知位置，装完才好收拾。
    /// </para>
    /// </summary>
    public string DownloadFolder { get; set; } = "";

    /// <summary>
    /// 「安装或解压完成后自动删除安装包或压缩包」（自上游 1.2.0 移植，默认关）。
    /// ⚠️ 默认关：删掉的是用户刚下到硬盘上的那个文件，不能替人做主。
    /// </summary>
    public bool AutoDeletePackage { get; set; }

    /// <summary>
    /// 「解压完成后自动打开所在文件夹」（自上游 1.2.0 移植，默认开）：
    /// 解压这个动作的目的就是去拿里面的东西，解完直接把产物目录摆到眼前最省事。
    /// </summary>
    public bool AutoOpenExtractFolder { get; set; } = true;

    /// <summary>
    /// 课堂计时器到点的自定义铃声（完整路径；空 = 用内嵌的默认铃声）。
    /// ⚠️ 只存路径不存副本：这是本地工具，用户自己挑的文件放在他自己知道的地方；
    ///    哪天文件没了由 <c>TimerAlarm.ResolvePath</c> 退回默认，不会静默哑掉。
    /// </summary>
    public string TimerAlarmPath { get; set; } = "";

    /// <summary>
    /// 全屏倒计时 / 全屏秒表的背景是否沿用「全屏时钟」那套外观（背景图、蒙版、底色、字色）。
    /// 开着的场合，投影出来的计时盘跟教室那块全屏时钟长一样，不会一边一个画风。
    /// </summary>
    public bool TimerUseClockBackground { get; set; }

    // ── 教室喊话（自建 Worker 中继，设计稿 docs/教室喊话功能设计.md）──
    // ⚠️ 总开关默认**关**：它要后台轮询外网接口，属于"用户明确想要才开"的功能，
    //    不能替所有人默认打开；关着的时候一行网络请求都不会发。

    /// <summary>启用教室喊话（后台轮询 + 全屏弹窗）。</summary>
    public bool AnnounceEnabled { get; set; }

    /// <summary>
    /// 兼容字段（历史遗留）：本机配对码现由设备指纹确定性导出（<see cref="AnnounceService.MyPairCode"/>），不再落盘。
    /// </summary>
    public string AnnouncePairCode { get; set; } = "";

    /// <summary>轮询间隔秒数（10~120，默认 30；实际每次带 ±20% 抖动）。</summary>
    public int AnnounceIntervalSec { get; set; } = 30;

    /// <summary>安静模式：只展示不出声（提示音、朗读全免）。</summary>
    public bool AnnounceQuietMode { get; set; }

    /// <summary>朗读正文（非安静模式下生效；关了就只有一声提示音）。</summary>
    public bool AnnounceSpeakText { get; set; } = true;

    /// <summary>
    /// 已配对设备（互填配对码即配对，名单与勾选状态本地持久化）：{"id":"对方 6 位配对码","name":"对方机器名"}。
    /// 空 = 尚未添加 —— 发送须先在喊话页勾选目标设备（一码一机，无广播语义）。
    /// </summary>
    public List<AnnounceDevice> AnnounceDevices { get; set; } = new();

    /// <summary>
    /// 打开教室喊话页时默认展开哪一栏：<c>receive</c> | <c>send</c>
    /// （有些用户主要是发，不该每次都先看到接收）。认不出的值按接收处理。
    /// </summary>
    public string AnnounceDefaultView { get; set; } = "receive";

    /// <summary>
    /// 本机标识：例如「高28班」「三楼办公室」。
    /// 随局域网心跳广播出去，发送端的设备列表直接显示它 —— 老师一眼知道这台机是哪里的。
    /// 空 = 显示机器名。
    /// </summary>
    public string AnnounceLabel { get; set; } = "";

    /// <summary>局域网接收开关（默认关：开了会占用 UDP/TCP 两个端口并接受同网段的喊话）。</summary>
    public bool AnnounceLanEnabled { get; set; }

    /// <summary>发送端「已保存的电脑」（手动填过的配对码，勾选即发）。</summary>
    public List<AnnounceSavedPeer> AnnounceSavedPeers { get; set; } = new();

    /// <summary>
    /// 接收端「谁保存了本机配对码」（对方保存时经局域网登记的）。
    /// ⚠️ 只是登记记录，不是白名单：删掉它不等于对方失去发送能力（见页面上的说明）。
    /// </summary>
    public List<AnnounceBinder> AnnounceBinders { get; set; } = new();

    /// <summary>删除登记时对方不在线、还没通知到它的移除请求（等它下次出现再补发）。</summary>
    public List<PendingUnbind> AnnouncePendingUnbinds { get; set; } = new();

    /// <summary>
    /// 全屏喊话的出场方式：<c>typewriter</c> 打字机 / <c>slide</c> 按行交错划入 /
    /// <c>pop</c> 弹入 / <c>none</c> 不做动画（兜底，给不喜欢动画的人）。认不出的值按 none 处理。
    /// </summary>
    public string AnnounceAnimation { get; set; } = "typewriter";

    /// <summary>提示音路径；空 = 用内嵌的 announce-alert.wav。文件不存在时自动退回内嵌。</summary>
    public string AnnounceSoundPath { get; set; } = "";

    // ══ Hub AI / 学科工具 等新设置（自上游 1.2.0-insider1.3 移植）

    /// <summary>
    /// Hub AI **上次停留的那个会话 id**（空 = 新对话）。
    /// 对话到一半切到别的页面再回来时，页面一旦因任何原因被重建
    /// （缓存被顶掉 / 导航栈清理），内存里的会话与当前 id 全丢；把 id 落到存档，重建后能自动选回那一段。
    /// </summary>
    public string HubAiLastSessionId { get; set; } = "";
/// <summary>
    /// 学科工具窗上次停在哪个工具（<c>function-plot</c> / <c>equation</c> / <c>chemistry</c>）。
    /// 侧边栏那颗「学科」只传 null，窗口就按这个值恢复 —— 上次算化学，下次点开还是化学。
    /// 认不出的值由 <c>SubjectToolsWindow.Normalize</c> 兜回第一件，不用在这里校验。
    /// </summary>
    public string SubjectToolsLastTool { get; set; } = "function-plot";


    /// <summary>
    /// 侧边栏工具区**每行摆几个**（单列排下来太占地方，支持折行）：
    /// <c>1</c>（默认）= 单列竖着排；<c>3</c> = 每行三个、满了自动折行。
    /// ⚠️ 只对**贴左右两边**（竖条）生效 —— 贴上/下边是横条，本来就是横向排一排，这个值不参与。
    /// ⚠️ 只认 1 / 3，别的值一律当 1（见 <c>ToolSidebarWindow.Columns</c>）。
    /// </summary>
    public int SidebarColumns { get; set; } = 1;


    /// <summary>
    /// 侧边栏**收起**时那条小抓手离屏幕边缘留多少 dip。
    /// <c>0</c> = 紧贴屏幕边缘；默认 <c>6</c>（与 <c>ToolSidebarWindow.CollapsedGapDip</c> 的默认值一致）。
    ///
    /// ⚠️ 只在**收起态**生效 —— 展开态的面板跟屏幕边也有间距，但那是写死的 5 dip
    ///    （<c>ToolSidebarWindow.ExpandedGapDip</c>），不跟这一项走。
    /// ⚠️ 值会被夹到 0~24（见 <c>ToolSidebarWindow.CollapsedGapDip</c>）：存档里万一存了离谱的数，
    ///    边条会被推到屏幕中间去，那就不是"贴边"了。
    /// </summary>
    public int SidebarCollapsedGap { get; set; } = 6;


    /// <summary>
    /// 侧边栏展开面板的高度上限占工作区高度的几成（交用户自己拖）。
    /// 取值 <c>0.45</c>～<c>0.95</c>，默认 <c>0.75</c>。对应「侧边布局 → 展开面板高度」那根滑块。
    ///
    /// ⚠️ 它只是**封顶**，不是"给个固定高度"：面板仍按内容实测，模块少时该多矮就多矮
    ///    （见 <c>ToolSidebarWindow.ExpandedHeight</c> / <c>ApplyScrollLimit</c>）。
    /// ⚠️ 只在**单列**（「工具排列模式 → 紧凑模式」）生效；每行三个时行数天然少、不受这一项约束。
    /// ⚠️ 用的人自行夹取（<c>ToolSidebarWindow.SingleColumnMaxHeightRatio</c>），存档里出现怪值也不会撑爆屏幕。
    /// </summary>
    public double SidebarHeightRatio { get; set; } = 0.75;


    /// <summary>
    /// 展开面板的高度是否**跟随内容**（默认开）。
    /// · <c>true</c>（自适应）= 高度由里面模块的数量决定，<see cref="SidebarHeightRatio"/> 只当**上限**；
    ///   只有两个模块时面板就矮矮的，下面不留白。
    /// · <c>false</c>（锁定）= 高度固定为 <see cref="SidebarHeightRatio"/> × 工作区高度，
    ///   模块少时下面会留白。两者用「侧边布局 → 自适应高度」切换。
    /// ⚠️ 都只在单列（紧凑模式）下有意义；横条是固定厚度，不参与。
    /// </summary>
    public bool SidebarHeightAuto { get; set; } = true;


    /// <summary>
    /// 侧边栏「关机」按钮的关机方式：
    /// <list type="bullet">
    ///   <item><c>slide</c>（**默认**）= 手动关机：调系统的 <c>SlideToShutDown.exe</c>，弹出「下滑关机」界面，
    ///         下滑滑块才真正关机；不滑就一直停着，本身即确认步骤。</item>
    ///   <item><c>shutdown</c> = 直接关机：直接执行 <c>shutdown /s /f /t 0</c>，立即关闭计算机。</item>
    /// </list>
    /// ⚠️ 认不出的值一律当 <c>slide</c>（见 <c>TeachingActions</c> 的归一化）。
    /// </summary>
    public string ShutdownMode { get; set; } = "slide";


    /// <summary>
    /// Hub AI 的**总闸**。
    ///
    /// <para>
    /// 闸门关闭后的表现：
    /// <list type="bullet">
    ///   <item>软件下载页的**入口卡隐藏**（不占位、不留灰块）；</item>
    ///   <item>导航里的「Hub AI」**保留**，点进去给一张"去启用"的引导，而不是直接报错；</item>
    ///   <item>已经填过的配置全部保留。</item>
    /// </list>
    /// </para>
    /// <para>
    /// 默认 <c>true</c>：先让人看见有这么个东西，再用引导带他去配置。
    /// ⚠️ 模型服务商 / 模型名 / Base URL / 参数这些**不放这里**：密钥要单独走 DPAPI 加密存文件，
    /// 其余配置等二级设置页做的时候另开一组字段，⛔ 别把密钥塞进 settings.json。
    /// </para>
    /// </summary>
    public bool HubAiEnabled { get; set; } = true;


    /// <summary>
    /// 模型服务商预设 id（见 <c>AiProviders</c>）：deepseek / tongyi / zhipu / openai / local / custom。
    /// ⚠️ 只是"预设"不是"事实" —— 用户改过服务地址后，这里仍然记着当初选的预设，
    /// 界面按 <see cref="HubAiBaseUrl"/> 的实际值显示，别拿预设去覆盖用户填的地址。
    /// </summary>
    public string HubAiProvider { get; set; } = "deepseek";


    /// <summary>兼容 OpenAI 协议的服务根地址，例如 <c>https://api.deepseek.com/v1</c>。</summary>
    public string HubAiBaseUrl { get; set; } = "https://api.deepseek.com/v1";


    /// <summary>模型名。<see cref="HubAiProvider"/> 换了预设时由界面带出默认值，用户可改。</summary>
    public string HubAiModel { get; set; } = "deepseek-v4-flash";


    /// <summary>
    /// 是否开启思考模式。默认开 —— 主流思考模型现在都默认开，关掉反而要额外解释。
    /// ⚠️ 各家写法不同（<c>thinking.type</c> / <c>enable_thinking</c> / 仅 <c>reasoning_effort</c>），
    /// 由 <c>AiClient.ApplyThinking</c> 按服务商翻译，⛔ 别在这里存"最终发给服务商的字段"。
    /// </summary>
    public bool HubAiThinking { get; set; } = true;


    /// <summary>思考强度：<c>low</c> / <c>high</c> / <c>max</c>。服务商不支持时会被忽略。</summary>
    public string HubAiEffort { get; set; } = "high";


    /// <summary>
    /// 用户希望 AI 怎么称呼自己。空 = 未设置，AI 就用「你」。
    /// ⚠️ 只进 prompt，**不进日志**、不参与统计。
    /// </summary>
    public string UserDisplayName { get; set; } = "";


    /// <summary>
    /// 已配置的模型列表。同一个服务商可以配多条。
    /// ⚠️ 上面的 <c>HubAiProvider/HubAiBaseUrl/HubAiModel/HubAiThinking/HubAiEffort</c> 现在只是
    /// **当前那条的镜像**，供尚未改造的代码读取；真正的数据源是这里 + <see cref="HubAiActiveModelId"/>。
    /// </summary>
    public System.Collections.Generic.List<HubAi.AiModelEntry> HubAiModels { get; set; } = new();


    /// <summary>当前使用哪一条模型（对应 <see cref="HubAiModels"/> 里的 Id）。</summary>
    public string? HubAiActiveModelId { get; set; }


    /// <summary>Hub AI 左侧历史栏是否收起。</summary>
    public bool HubAiHistoryCollapsed { get; set; }


    /// <summary>
    /// Hub AI 是否允许联网检索（输入框上的「联网」开关）。
    /// ⚠️ 只有开启且工具总闸也开着时，搜索工具才会交给模型。
    /// </summary>
    public bool HubAiWebEnabled { get; set; }


    /// <summary>
    /// 是否启用 AI 工具包。
    ///
    /// <para>
    /// 工具包是**可选安装**：不装就不占空间，装了才有"查磁盘明细 / 检索软件库"这些能力。
    /// ⚠️ 开关关掉只是不把工具交给模型，**不删已下载的包** —— 用户可能只是想暂时不用，
    /// 下次打开不该再等一次下载。真要删走「移除」按钮。
    /// </para>
    /// </summary>
    public bool HubAiToolsEnabled { get; set; }

    /// <summary>Hub AI 助手模板（自上游 dv1.2.4 移植）：<c>default</c> / <c>course</c> / <c>solver</c> / <c>coder</c>。</summary>
    public string HubAiTemplate { get; set; } = "default";

    // ── 查阅单词（自上游 dv1.2.0-insider1.8 移植）────────────

    /// <summary>
    /// 词源优先级：<c>offline-first</c>（默认）/ <c>online-first</c> / <c>offline-only</c> / <c>online-only</c>。
    /// 见 <c>Core.Dictionary.DictSourceModes</c>；老存档或手改坏的值由它归一。
    /// </summary>
    public string DictionarySource { get; set; } = Core.Dictionary.DictSourceModes.OfflineFirst;

    /// <summary>查词历史（最近在前，最多十条）。由查阅页自己裁剪，存档里不夹长度。</summary>
    public System.Collections.Generic.List<string> DictionaryHistory { get; set; } = new();

    // ── 快捷应用（自上游 dv1.2.3-insider1.1 移植）────────────

    /// <summary>
    /// 侧边栏「快捷应用」栏里的程序。
    /// <para>
    /// 每条可以是文件路径，也可以是 <c>shell:AppsFolder\&lt;AUMID&gt;</c>（商店应用）——
    /// 两种都由 <see cref="PinnedAppLauncher"/> 启动，⛔ 别在这里做路径合法性校验：
    /// 用户可能先加了一项、过几天才装上那个程序。
    /// </para>
    /// </summary>
    public System.Collections.Generic.List<PinnedApp> PinnedApps { get; set; } = new();

    /// <summary>快捷应用的全局快捷键表：<c>PinnedApp.Id</c> → 组合键字符串（如 <c>Ctrl+Alt+5</c>）。</summary>
    public System.Collections.Generic.Dictionary<string, string> SidebarAppHotkeys { get; set; } = new();

    /// <summary>
    /// 资源管理器右键菜单开关（自上游 dv1.2.3-insider1.1 移植）。
    /// <para>
    /// 默认<b>关</b>：注册表项一旦写进去，用户在任何文件上右键都会看到多出来的一行，
    /// 这属于「没问过我就在系统里加东西」—— 要用户自己在设置里打开。
    /// </para>
    /// </summary>
    public bool ShellMenuEnabled { get; set; }

    // ── 全局快捷键（自上游 dv1.2.3-insider1.2 移植）────────────

    /// <summary>全局快捷键总开关。默认关：不经用户同意不占系统级组合键。</summary>
    public bool HotkeysEnabled { get; set; }

    public string HotkeyShow { get; set; } = "Ctrl+Alt+1";

    public string HotkeyAnnounce { get; set; } = "Ctrl+Alt+2";

    public string HotkeyTimer { get; set; } = "Ctrl+Alt+3";

    public string HotkeyPptTouch { get; set; } = "Ctrl+Alt+0";

    public string HotkeyFileSearch { get; set; } = "Ctrl+Alt+4";

    // ── Markdown 写作（自上游 dv1.2.4 移植）────────────

    /// <summary>Markdown 编辑区字体族（照上游 <c>MarkdownEditorFont</c> 口径）。默认跟全站内嵌字体。</summary>
    public string MarkdownEditorFontFamily { get; set; } = "HarmonyOS Sans SC";

    /// <summary>Markdown 编辑区字号（像素，与预览正文同一把尺）。照上游 8 档之一。</summary>
    public double MarkdownEditorFontSize { get; set; } = 15;
}

/// <summary>
/// 侧边栏「快捷应用」里的一条（自上游 dv1.2.3-insider1.1 移植）。
/// <para>
/// <c>Id</c> 是稳定标识：快捷键绑定、移除、按项查找全都按它认。
/// 老存档里没有这个字段，<see cref="PinnedAppLauncher.EnsureIds"/> 会在首次读取时补一个。
/// </para>
/// </summary>
public sealed class PinnedApp
{
    public string Id { get; set; } = "";

    /// <summary>显示名。空则退回文件名（见 <see cref="PinnedAppLauncher.DisplayName"/>）。</summary>
    public string Name { get; set; } = "";

    /// <summary>程序路径，或 <c>shell:AppsFolder\&lt;AUMID&gt;</c> 形式的商店应用标识。</summary>
    public string Path { get; set; } = "";

    /// <summary>启动参数（可空）。</summary>
    public string Arguments { get; set; } = "";
}

/// <summary>教室喊话发送端的已配对设备（一台电脑一个码）。</summary>
public sealed class AnnounceDevice
{
    /// <summary>目标机的 6 位配对码。</summary>
    public string Id { get; set; } = "";

    /// <summary>目标机轮询时上报的机器名（如"教室机-01"），纯展示，可空。</summary>
    public string Name { get; set; } = "";

    /// <summary>是否勾选为本次发送目标（勾选状态也持久化 —— "下次打开勾一下就行"再进一步：连勾都记着）。</summary>
    public bool Selected { get; set; }
}

/// <summary>设置存储：%LOCALAPPDATA%\ClassSoftwareHub\settings.json</summary>
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static string Dir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClassSoftwareHub");

    public string FilePath { get; } = Path.Combine(Dir, "settings.json");

    public AppSettings Current { get; private set; } = new();

    /// <summary>
    /// 上次 Load 是不是因为「非 JSON 问题」失败了（多半是文件被临时占用 / 权限）。
    ///
    /// 为什么要记这一笔：Load 失败时内存里是默认值，若放任下一次 Save() 写盘，
    /// 就会把用户**完好的**旧设置永久覆盖掉 —— 而且用户只是想切个主题而已。
    /// 所以失败之后，Save() 会先尝试把文件读回来，读得到才允许写。
    /// </summary>
    private bool _loadFailed;

    /// <summary>
    /// Save 会被 UI 线程和各种后台任务同时调用（主题切换、下载完成、语言设置……）。
    /// 整段串行化，避免本进程内两路同时改写临时文件 / 同时 File.Replace。
    ///
    /// <para>
    /// ⚠️ 跨进程不受这把锁保护 —— 那一路由「临时文件名带 GUID」解决，见 <see cref="SaveCore"/>。
    /// </para>
    /// </summary>
    private readonly object _saveGate = new();

    public void Load()
    {
        try
        {
            var json = ReadTolerant();
            if (json is not null)
                Current = JsonSerializer.Deserialize<AppSettings>(json, JsonOpts) ?? new AppSettings();
            _loadFailed = false;
        }
        catch (JsonException)
        {
            // 只有「内容真的坏了」才退回默认值。坏文件先留一份 .bad ——
            // 用户可能想找回里面的设置，直接覆盖就再也拿不回来了。
            KeepCorruptCopy();

            // ⚠️ 自上游 dv1.2.3-insider1.2 移植：主文件坏了先别急着退回默认值 ——
            //    SaveCore 每次写盘都用 File.Replace 留了一份 .bak，那份通常就是上一次
            //    完好的设置。原来这里直接 new AppSettings()，等于把用户的全部设置清零。
            //    先拿备份顶上去，备份也没有（或也坏了）才真的退回默认值。
            if (!TryRestoreFromBackup()) Current = new AppSettings();
            _loadFailed = false;
        }
        catch (Exception ex)
        {
            // IO / 权限类异常：**不动**内存里的值，也标记住不让后面盲目写盘
            _loadFailed = true;
            Log($"读取设置失败，本次不覆盖原文件: {ex.Message}");
        }

        // 用户没自己挑过通道时，通道跟着「这个安装包是哪条线」走
        // （预览版安装包默认收预发布，正式版安装包默认收 Latest；老 settings.json 从这里也能纠正过来）
        if (!Current.UpdateChannelSetByUser)
            Current.UpdateChannel = Core.ShellConfig.DefaultUpdateChannel;

        // 读盘失败时内存里是默认值，这时候别去动用户文件（Save 自己也会拦一道）
        if (!_loadFailed)
        {
            EnsureNewSidebarModules();
            MigrateSidebarFooter();
            MigrateAlwaysOnTop();
        }
    }

    /// <summary>
    /// 一次性迁移：主窗口不再支持置顶（2026-12-05）。
    /// 老存档里若开着 <see cref="AppSettings.AlwaysOnTop"/>，启动时清掉 —— 否则每次升级都会看到
    /// "主界面又压在所有窗口最前面"，而设置页里已经没有那个开关了，用户无处可关。
    /// 存档字段本身保留（Web 壳还在读写它，删字段会让旧壳报错）。
    /// </summary>
    private void MigrateAlwaysOnTop()
    {
        if (!Current.AlwaysOnTop) return;

        Current.AlwaysOnTop = false;
        Save();
        Core.AppLog.Info("settings", "迁移｜主窗口置顶已关闭（该项已从设置页移除）");
    }

    /// <summary>
    /// 一次性迁移：老存档只有一个总开关（<see cref="AppSettings.SidebarFooterEnabled"/>），
    /// <c>false</c> = 底排五颗全隐藏。改成"逐颗一个开关"后，把这个状态搬进
    /// <see cref="AppSettings.SidebarFooterHidden"/>。
    /// ⚠️ 迁完把总开关拨回 <c>true</c> 当"已迁"标记 —— 否则每次启动都会重迁一遍，
    ///    把用户后来打开的那几颗又按回去。
    /// </summary>
    private void MigrateSidebarFooter()
    {
        if (Current.SidebarFooterEnabled) return;      // 开着 = 全显示 = 新默认值，无事可做

        var hidden = (Current.SidebarFooterHidden ?? Array.Empty<string>()).ToList();
        foreach (var key in SidebarFooterKeys.All)
            if (!hidden.Contains(key)) hidden.Add(key);

        Current.SidebarFooterHidden = hidden.ToArray();
        Current.SidebarFooterEnabled = true;           // 已迁
        Save();
    }

    /// <summary>
    /// 把「后来才加进侧边栏的模块」补给老用户，每批只补一次（用 <see cref="AppSettings.SidebarModulesRevision"/> 记账）。
    ///
    /// <para>
    /// 记账机制说明：<c>SidebarModulesRevision</c> 是单调递增的版本号，<c>&lt; N</c> 才执行第 N 批。
    /// <b>已经记成 N 的存档不会再进第 N 批</b>，所以迁移逻辑一旦发出去就改不动了 ——
    /// 要改只能新开一个号。这不是洁癖：老代码里真的因为「直接改 rev4」而返工过一次（见下方表格注释）。
    /// </para>
    ///
    /// <para>
    /// ⚠️ 这张表就是全部迁移逻辑。以前是 9 段各约 25 行的复制粘贴（每加一个模块就再抄一段），
    /// 加模块的人要在九段几乎一样的代码里找到"该照哪段改"，改错一次就是一次发版事故。
    /// 现在只加一行数据：<c>(版本号, 模块 id, 摆放规则, 附加条件)</c>。
    /// </para>
    /// </summary>
    private void EnsureNewSidebarModules()
    {
        // 列定义：版本号 | 模块 id | 锚点（null = 不用锚点）| 锚点缺席时的落位 | 附加条件（null = 无条件）
        //
        // ⚠️ 「锚点缺席时的落位」必须**逐行显式写出来**，不要靠某一行的隐含默认：
        //    rev2（亮度）锚点是 volume，音量被删了就退回「动作类之前」；
        //    rev9（重启资源管理器）锚点是 explorer，没有 explorer 时原逻辑是**追加到末尾**。
        //    这两行的备用落位本来就不同 —— 共用一个默认值就会把其中一个改错。
        var steps = new (int Revision, string Id, string? Anchor, Placement Fallback, Func<bool>? When)[]
        {
            // rev1（音量）：插在讲台动作类前面（工具 → 音量 → 动作），不打断用户已排好的顺序
            (1, "volume", null, Placement.BeforeFirstAction, null),

            // rev2（屏幕亮度）：紧挨着音量后面（这俩是一对儿）；用户把音量删了，就退回插在动作类前
            (2, "brightness", "volume", Placement.BeforeFirstAction, null),

            // rev3（虚拟键盘）：放在讲台动作类最前面 —— 键盘是上课最常用的那一下
            (3, "keyboard", null, Placement.BeforeFirstAction, null),

            // rev4（文件快搜）：跟「图片取色 / 编码」这些一次性工具排在一起，插在动作类最前
            (4, "file-search", null, Placement.BeforeFirstAction, null),

            // rev5（二维码分享）：摆在学科工具之后、动作按钮之前，跟学科工具一样是单开小窗的用法。
            //    ⛔ 别指望重跑 —— 存档里已经记成 4 的用户不会再进 rev4 那段，改 rev4 是白改。
            (5, "tool-qrcode", null, Placement.BeforeFirstAction, null),

            // rev6（Markdown 工具）：与 rev5 同理，必须单开一个号
            (6, "tool-markdown", null, Placement.BeforeFirstAction, null),

            // rev7（自由视角）：同上
            (7, "free-view", null, Placement.BeforeFirstAction, null),

            // rev8（快捷应用）：只有真的添加过应用才补 —— 侧边栏位置很贵，空栏不占位。
            //    老存档里加过快捷应用但清单里没有 pinned-apps（那个年代本地还没有
            //    SidebarModuleKinds.Pinned，插入是悬空 id），照上游 rev14 的写法插在最前面。
            (8, "pinned-apps", null, Placement.AtStart, () => HasPinnedApps()),

            // rev9（重启资源管理器）：插在 explorer 之后（上游 0f0f2d4 的对应段落）。
            //    ⚠️ 原逻辑是「没有 explorer 就 Add 到末尾」，不是"挪到动作类前面"——别改。
            //    已有该模块的不动，用户删了也尊重（revision 挡重跑）。
            (9, "restart-explorer", "explorer", Placement.Append, null),

            // rev10（课件续页悬浮卡）：2026-12-20 悬浮卡从 Win32 原生窗改成侧边栏旁的 Avalonia 卡，
            //    侧边栏里给它一个一级入口（Kind=Panel，点一下在边条旁弹出），老用户升级后也直接能看到。
            //    原来那个「课件库」（id=ppt-resume，打开控制面板）保持不变。
            (10, "ppt-card", null, Placement.BeforeFirstAction, null),
        };

        var changed = false;

        foreach (var step in steps)
        {
            if (Current.SidebarModulesRevision >= step.Revision) continue;

            try
            {
                if (step.When is not { } when || when())
                    InsertModule(step.Id, step.Anchor, step.Fallback);
            }
            catch (Exception ex)
            {
                // 单批出错不影响后续批次：宁可少补一个模块，也别让整段迁移中断
                Log($"补侧边栏模块失败｜模块={step.Id}｜版本={step.Revision}｜{ex.Message}");
            }

            Current.SidebarModulesRevision = step.Revision;
            changed = true;
        }

        // 标记必须落盘，否则下次启动又会"补"一遍，用户删了也白删
        if (changed) Save();
    }

    /// <summary>rev8 的附加条件：用户确实添加过快捷应用。</summary>
    private bool HasPinnedApps() => Current.PinnedApps is { Count: > 0 };

    /// <summary>模块的摆放规则。取代原先九段各写一遍的「FindIndex + Insert / Add」四行样板。</summary>
    private enum Placement
    {
        /// <summary>插在最前面（等同原先的 <c>list.Insert(0, id)</c>）。</summary>
        AtStart,

        /// <summary>追加到末尾（等同原先的 <c>list.Add(id)</c>）。</summary>
        Append,

        /// <summary>插在第一个「讲台动作类」模块之前；没有动作类就追加。</summary>
        BeforeFirstAction,
    }

    /// <summary>
    /// 按规则把模块 id 插进用户当前的侧边栏清单（幂等：已在清单里就什么都不做）。
    ///
    /// <para>
    /// <paramref name="anchor"/> 非空时优先「插在锚点之后」；锚点在清单里找不到（用户把它删了）
    /// 就退回 <paramref name="fallback"/>。这个"退回哪"必须由调用方逐条给出 ——
    /// rev2 与 rev9 的备用落位不同（前者动作类之前、后者末尾），不能共用一个默认值。
    /// </para>
    /// </summary>
    private void InsertModule(string id, string? anchor, Placement fallback)
    {
        var list = (Current.SidebarModuleIds ?? Array.Empty<string>()).ToList();
        if (list.Contains(id)) return;

        // 锚点优先
        if (anchor is not null)
        {
            var at = list.IndexOf(anchor);
            if (at >= 0)
            {
                list.Insert(at + 1, id);
                Current.SidebarModuleIds = list.ToArray();
                return;
            }
        }

        switch (fallback)
        {
            case Placement.AtStart:
                list.Insert(0, id);
                break;

            case Placement.Append:
                list.Add(id);
                break;

            case Placement.BeforeFirstAction:
                {
                    var at = FirstActionIndex(list);
                    if (at < 0) list.Add(id); else list.Insert(at, id);
                    break;
                }
        }

        Current.SidebarModuleIds = list.ToArray();
    }

    /// <summary>第一个「讲台动作类」模块在清单里的下标；没有则返回 -1。</summary>
    private static int FirstActionIndex(List<string> list)
        => list.FindIndex(id => Data.SidebarModules.Find(id)?.Kind == Data.SidebarModuleKinds.Action);

    /// <summary>
    /// 宽容读取：用 FileShare.ReadWrite 打开。
    /// 默认的 File.ReadAllText 只给 FileShare.Read，安全软件正在扫这个文件时会直接抛异常，
    /// 然后就被当成"设置坏了"退回默认值 —— 这个失败太容易发生了。
    ///
    /// <para>
    /// ⛔ 不要再写成 <c>if (!File.Exists(p)) return null;</c> 再 Open 的两步式：
    ///    那是 TOCTOU —— 文件在这两步之间消失（另一实例 File.Replace、清理工具）时
    ///    <see cref="FileNotFoundException"/> 会冒到 <see cref="Load"/> 的通用 catch，
    ///    把 <c>_loadFailed</c> 置真，于是**这一整次运行都不再落盘**，用户改设置毫无反应。
    ///    这里直接 Open，按异常种类判定「没有这个文件」。
    /// </para>
    /// </summary>
    private string? ReadTolerant() => ReadTolerant(FilePath);

    /// <summary>同 <see cref="ReadTolerant()"/>，但读指定文件（恢复 .bak 时也要走同一条宽容路径）。</summary>
    private static string? ReadTolerant(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs);
            return reader.ReadToEnd();
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public void Save()
    {
        lock (_saveGate)
        {
            SaveCore();
        }
    }

    /// <summary>
    /// 整份换成新的设置并落盘（设置迁移导入用，自上游 dv1.2.3-insider1.1 移植）。
    /// <para>
    /// ⚠️ 只有 <see cref="ConfigMigration"/> 该调它：其余地方一律改 <see cref="Current"/> 再 Save，
    /// 整份替换会把调用方没准备的那部分一起换掉。
    /// </para>
    /// </summary>
    public void Replace(AppSettings settings)
    {
        Current = settings ?? throw new ArgumentNullException(nameof(settings));
        Save();
    }

    private void SaveCore()
    {
        try
        {
            // 上次没读成功：写盘前再试一次。读得到说明文件其实是好的，先用它覆盖内存，
            // 免得把用户的旧设置冲掉；还是读不到就这轮先不写。
            if (_loadFailed)
            {
                try
                {
                    var existing = ReadTolerant();
                    if (existing is not null)
                    {
                        var saved = JsonSerializer.Deserialize<AppSettings>(existing, JsonOpts);
                        // ⚠️ 不能直接 Current = saved：启动后用户可能已经改过设置（比如刚切的主题），
                        //    直接换掉就把这些改动吞了。以旧存档为底，只把「与默认值不同」的字段盖上去。
                        if (saved is not null) Current = MergePendingOnto(saved);
                        _loadFailed = false;
                    }
                }
                catch
                {
                    Log("设置文件仍然读不到，跳过本次保存");
                    return;
                }
            }

            Directory.CreateDirectory(Dir);

            // 原子替换：先写临时文件，再整体换过去。
            // 直接 File.WriteAllText 会**先截断原文件**，写到一半断电 / 崩溃就留下半截 JSON，
            // 下次启动直接解析失败、设置全丢 —— 这个窗口必须堵掉。
            // 快照式序列化：一次性把 Current 固化成字符串，再写临时文件。
            // ⚠️ Save 已持有 _saveGate，但改 Current 的 UI 线程不持这把锁；集合恰在遍历期间被改动
            //    会抛 InvalidOperationException，被外层 catch 吞成「保存设置失败」丢掉本次全部改动。
            //    这里只在锁内有限重试取快照，绝不等待 UI 线程（Save 可能正由 UI 线程调用，等它会死锁）。
            string json = "";
            for (var attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    json = JsonSerializer.Serialize(Current, JsonOpts);
                    break;
                }
                catch (InvalidOperationException)
                {
                    if (attempt == 3) throw;
                    System.Threading.Thread.Sleep(10);
                }
            }
            // ⚠️ 临时文件名必须**每次唯一**：`_saveGate` 只串行化本进程；便携版/更新器会在
            //    同一用户下起第二个实例，两个进程共用同一个 `settings.json.tmp` 就会互相截断，
            //    然后 File.Replace 把半截 JSON 换到正式文件上 —— 用户设置直接清空。
            //    （同一个坑 Ledger 已经踩过并按 GUID 命名修掉了，这里照同一套做法。）
            var tmp = FilePath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            try
            {
                File.WriteAllText(tmp, json);

                if (File.Exists(FilePath))
                {
                    // File.Replace 是原子的，并且会保留一份 .bak（出问题时可人工找回）
                    File.Replace(tmp, FilePath, FilePath + ".bak", ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(tmp, FilePath);
                }
            }
            catch
            {
                // 中途失败要把自己的临时文件收掉，否则每次失败都在数据目录里留一份残渣
                try { File.Delete(tmp); } catch { }
                throw;
            }
        }
        catch (Exception ex)
        {
            // 设置写失败不影响主流程
            Log("保存设置失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 把内存里「改过的」设置合并到刚读回来的旧存档上（读盘失败后的补救路径）。
    /// 判据是「与 <see cref="AppSettings"/> 的默认值不同」—— 读盘失败时 Current 就是默认值，
    /// 所以不同的那些字段只可能是用户后来改的。合并失败就保守地用旧存档。
    /// </summary>
    private AppSettings MergePendingOnto(AppSettings saved)
    {
        try
        {
            var defaults = JsonSerializer.SerializeToNode(new AppSettings(), JsonOpts)!.AsObject();
            var pending = JsonSerializer.SerializeToNode(Current, JsonOpts)!.AsObject();
            var target = JsonSerializer.SerializeToNode(saved, JsonOpts)!.AsObject();

            foreach (var (key, value) in pending)
            {
                // .NET 6 没有 JsonNode.DeepEquals / DeepClone，比较/复制都走一次 JSON 文本
                if (string.Equals(value?.ToJsonString(), defaults[key]?.ToJsonString(),
                        StringComparison.Ordinal))
                    continue;
                target[key] = value is null ? null : System.Text.Json.Nodes.JsonNode.Parse(value.ToJsonString());
            }

            return target.Deserialize<AppSettings>(JsonOpts) ?? saved;
        }
        catch (Exception ex)
        {
            Log("合并设置失败，沿用旧存档: " + ex.Message);
            return saved;
        }
    }

    private void KeepCorruptCopy()
    {
        try
        {
            if (File.Exists(FilePath))
                File.Copy(FilePath, FilePath + ".bad", overwrite: true);
        }
        catch
        {
            // 留不下副本也不能影响启动
        }
    }

    /// <summary>
    /// 主存档解析失败时，用 <c>settings.json.bak</c> 顶上（自上游 dv1.2.3-insider1.2 移植）。
    ///
    /// <para>
    /// <see cref="SaveCore"/> 每次都是 <c>File.Replace(tmp, FilePath, FilePath + ".bak")</c> 落盘，
    /// 所以 <c>.bak</c> 恒为**上一次写完的完好内容**。主文件因为断电 / 磁盘满 / 手工编辑
    /// 变成半截 JSON 时，这份备份就是用户全部设置的最后一道保险。
    /// </para>
    ///
    /// <para>
    /// 恢复到内存后立刻重写一次主文件：否则下次启动还会再走一遍恢复流程，而用户这期间
    /// 新改的设置要等下一次 Save 才落地。重写放在 <c>_loadFailed = false</c> 之后由调用方触发，
    /// 这里只负责把内容读出来。
    /// </para>
    /// </summary>
    /// <returns>备份可用并成功解析时返回 true。</returns>
    private bool TryRestoreFromBackup()
    {
        var backup = FilePath + ".bak";
        try
        {
            // ⛔ 必须走 ReadTolerant：.bak 就在 .json 旁边，同样会被安全软件实时扫描占用。
            //    这里若是 File.ReadAllText（只给 FileShare.Read），恢复会以 IOException 失败，
            //    然后落回 new AppSettings() —— 用户全部设置静默清零。
            //    这个失败模式正是 ReadTolerant 存在的理由（见 Load 里的注释），恢复路径不能例外。
            var json = ReadTolerant(backup);
            if (json is null) return false;

            var restored = JsonSerializer.Deserialize<AppSettings>(json, JsonOpts);
            if (restored is null) return false;

            Current = restored;
            Log("设置文件损坏，已从 settings.json.bak 恢复上一份完好设置");
            return true;
        }
        catch (Exception ex)
        {
            Log($"设置备份也读不出来，退回默认值: {ex.Message}");
            return false;
        }
    }

    /// <summary>settings.log 的大小上限（256 KB）。超出就只保留最后一段。</summary>
    /// <remarks>
    /// 为什么要设上限：这份日志**不走** <see cref="LogHome"/> 的会话目录与保留策略，
    /// 而是从安装那天起一直追加。教室机一开一学期，每次迁移 / 每次保存失败都写一行，
    /// 又没有轮转 —— 属于「没人清、没人看、只涨不跌」的文件。
    /// 256 KB 足够容纳几千行诊断信息，超出后按「留后一半」截断，不引入额外文件。
    /// </remarks>
    private const long LogMaxBytes = 256 * 1024;

    private static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var path = Path.Combine(Dir, "settings.log");

            // 先判大小再追加：小文件只多一次 stat，代价可以忽略
            try
            {
                var info = new FileInfo(path);
                if (info.Exists && info.Length > LogMaxBytes) TrimLog(path);
            }
            catch { /* 量不到大小就照常写，别因为日志把设置流程带崩 */ }

            File.AppendAllText(path, $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] {message}\n");
        }
        catch
        {
            // 日志写不进去就算了
        }
    }

    /// <summary>把超限的 settings.log 截成「后一半」，只留最近的记录。</summary>
    private static void TrimLog(string path)
    {
        try
        {
            var all = File.ReadAllLines(path);
            var keep = all.Length / 2;
            if (keep <= 0) { File.WriteAllText(path, ""); return; }

            var sb = new StringBuilder();
            sb.Append("[日志已按大小上限截断，以下为最近记录]\n");
            for (var i = keep; i < all.Length; i++) sb.Append(all[i]).Append('\n');
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        }
        catch { /* 截断失败就让它继续涨，不能因此丢了本次这条记录 */ }
    }
}
