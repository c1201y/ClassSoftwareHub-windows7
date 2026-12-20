using System;
using System.Collections.Generic;
using ClassSoftwareHub.Desktop.Pages.Tools;

namespace ClassSoftwareHub.Desktop.Data;

/// <summary>内置工具卡片定义（工具索引页用）。</summary>
public sealed class ToolDef
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Desc { get; init; } = "";
    /// <summary>SEGOEICONS 字形码。</summary>
    public string Glyph { get; init; } = "";

    /// <summary>归属分组（导航与工具索引页都按它分派）。默认课堂，新增系统工具时务必显式标注。</summary>
    public ToolGroup Group { get; init; } = ToolGroup.Classroom;
    /// <summary>点开要导航到的页面。</summary>
    public Type? Page { get; init; }

    /// <summary>
    /// 独立窗口型工具（自上游 dv1.2.5-insider1.1 的 <c>ToolDef.WindowType</c>，2026-12-19）：
    /// 非空 = 这个工具不开页面、只开独立窗口；导航/工具索引/搜索进入时只 Show 窗口，不切换当前页。
    /// Markdown 工具指向 <see cref="Views.MarkdownStudioWindow"/>（上游从 1.2.5 起默认开工作台）。
    /// </summary>
    public Type? WindowType { get; init; }

    /// <summary>
    /// 网页版工具包的 id。空 = 这个工具没有 Web 版，永远走 <see cref="Page"/>。
    /// <para>
    /// 填了它只是「有这个可能」：真正走不走 Web 由 <see cref="Services.ToolCarrier"/> 现场判定
    /// （WebView2 运行时在不在 + 本地有没有这个工具包）。两样缺一就静默走原生页。
    /// </para>
    /// </summary>
    public string? WebToolId { get; init; }

    /// <summary>
    /// 这个工具已经**单独占了一个导航栏顶层项**（自上游 1.8）。
    /// <para>
    /// 置 true 之后，「课堂工具 / 系统工具」的导航子项和工具索引页的卡片都不再出现它 ——
    /// 否则导航栏里会同时有顶层项和分组子项两个入口，看着像重复。
    /// </para>
    /// <para>
    /// 但它**仍然留在 <see cref="ToolCatalog.All"/> 里**，这一点与「教室喊话」不同（那个是整条移出）。
    /// 因为 <c>--tool=&lt;id&gt;</c>、学科工具窗、侧边栏模块、以及导航按 Id 反查页面类型，
    /// 全都依赖这张表；移出去会把那几条路一起打断。
    /// </para>
    /// </summary>
    public bool Standalone { get; init; }

    /// <summary>无障碍 / 调试用：列表项名字就是工具名。</summary>
    public override string ToString() => Name;
}

/// <summary>一个系统镜像下载入口（对应内容包 text/mirror-sites.json）。</summary>
public sealed class MirrorSite
{
    public string Name { get; set; } = "";
    public string Desc { get; set; } = "";
    public string Url { get; set; } = "";
    public string Color { get; set; } = "";
    public string Icon { get; set; } = "";

    /// <summary>显示域名（去掉 https:// 与路径）。</summary>
    public string Host
    {
        get
        {
            try { return new Uri(Url).Host; }
            catch { return ""; }
        }
    }

    /// <summary>没有图标时兜底：名字首字。</summary>
    public string Badge => Name.Length > 0 ? Name.Substring(0, 1).ToUpperInvariant() : "?";

    /// <summary>站点有没有自带图标（内容包里的 icon 字段）。
    /// Avalonia 没有 <c>Visibility</c> 枚举，控件显隐用 <c>bool IsVisible</c>，
    ///    故这里返回值由 <c>Visibility</c> 改为 <c>bool</c>（界面绑 <c>IsVisible</c>）。</summary>
    public bool IconVisibility => Icon.Length > 0;

    public bool BadgeVisibility => Icon.Length == 0;

    /// <summary>首字方块底色（站点色的淡染）；站点没写 color 就用主题蓝。</summary>
    public Avalonia.Media.IBrush BadgeBackground => Tint(0.12);

    public Avalonia.Media.IBrush BadgeBorder => Tint(0.40);

    private Avalonia.Media.IBrush Tint(double alpha)
    {
        var hex = Color.TrimStart('#');
        if (hex.Length != 6)
        {
            return new Avalonia.Media.SolidColorBrush(
                Avalonia.Media.Color.FromArgb(0, 0, 0, 0));
        }
        try
        {
            var r = Convert.ToByte(hex.Substring(0, 2), 16);
            var g = Convert.ToByte(hex.Substring(2, 2), 16);
            var b = Convert.ToByte(hex.Substring(4, 2), 16);
            return new Avalonia.Media.SolidColorBrush(
                Avalonia.Media.Color.FromArgb((byte)(Math.Clamp(alpha, 0, 1) * 255), r, g, b));
        }
        catch
        {
            return new Avalonia.Media.SolidColorBrush(
                Avalonia.Media.Color.FromArgb(0, 0, 0, 0));
        }
    }
}

/// <summary>系统镜像下载页的整页文字 + 站点清单。</summary>
public sealed class MirrorInfo
{
    public string Title { get; set; } = "系统镜像下载";
    public string Subtitle { get; set; } = "";
    public string Disclaimer { get; set; } = "";
    public string Note { get; set; } = "";
    public List<MirrorSite> Sites { get; } = new();
}

/// <summary>内置工具的分组（自上游 1.2.0-insider1.3 移植：导航把原「内置工具」拆成两项）。</summary>
public enum ToolGroup
{
    /// <summary>课堂上用的：抽号、计时、时钟、学科工具等。</summary>
    Classroom,

    /// <summary>实用工具（自上游 1.2.5 移植）：二维码、Markdown、图片取色这类与课堂/系统维护都不强相关的小工具。</summary>
    Utility,

    /// <summary>系统维护类：磁盘、关机、校验、取色等。</summary>
    System,
}

/// <summary>
/// 内置工具清单 —— 导航栏「内置工具」分组的子项、工具索引页的卡片，共用这一份。
/// <para>往这儿加工具：① 下面 <see cref="All"/> 加一条（Id/Name/Desc/Glyph/Page）；
/// ② 导航子项是 <c>ShellPage</c> 按 <see cref="ToolDef.Id"/> 动态生成的，<c>NavigateTagCore</c>
///    也是按 Id 反查 <see cref="All"/>，所以**不用再改导航**；③ 若首页卡片 / 浮窗有直达入口，另加。</para>
/// </summary>
public static class ToolCatalog
{
    public static readonly List<ToolDef> All = new()
    {
        new ToolDef
        {
            Id = "image-color", Name = "图片取色",
            Desc = "导入图片后自动提取一组柔和的配色（种子色 + 7 档明暗变体），单击色块即可复制。",
            Glyph = "\uE790", Page = typeof(ImageColorToolPage), Group = ToolGroup.Utility
        },
        new ToolDef
        {
            Id = "pick-number", Name = "随机抽号",
            Desc = "按学号范围或班级名单随机抽取，可一次抽多个、抽过不重复，也能一键随机分组。",
            Glyph = "\uE716", Page = typeof(PickNumberToolPage)
        },
        new ToolDef
        {
            Id = "timer", Name = "课堂计时器",
            Desc = "倒计时 / 秒表，大字号便于投影，到达设定时间响铃。",
            Glyph = "\uE916", Page = typeof(TimerToolPage)
        },
        new ToolDef
        {
            Id = "clock", Name = "全屏时钟",
            Desc = "将屏幕变为大型时钟：可设置背景图与蒙版，全屏显示查看时间。",
            Glyph = "\uE740", Page = typeof(ClockToolPage)
        },
        new ToolDef
        {
            Id = "message", Name = "桌面留言",
            Desc = "把要提醒的话显示出来：可调字号与颜色，既能做成置顶悬浮窗钉在桌面上，也能全屏铺满屏幕展示。",
            Glyph = "\uE8BD", Page = typeof(MessageToolPage)
        },
        new ToolDef
        {
            Id = "announce", Name = "教室喊话",
            Desc = "接收远端喊话（全屏大字 + 可选朗读），也能从本机给同配对码下的教室机群发一句话。",
            Glyph = "\uE720", Page = typeof(AnnouncePage)
        },
        new ToolDef
        {
            Id = "encoding", Name = "编码 / 哈希工具",
            Desc = "校验文件：拖入即得 MD5 / SHA-1 / SHA-256 / SHA-512，可粘贴官方值自动核对；也可做 Base64、URL 编解码。",
            Glyph = "\uE943", Page = typeof(EncodingToolPage), Group = ToolGroup.System
        },
        // 时间戳转换（2026-12-05 对齐网页版 tools/TimestampTool.vue）：Unix 秒/毫秒与日期互转，纯本地计算。
        new ToolDef
        {
            Id = "timestamp", Name = "时间戳转换",
            Desc = "Unix 时间戳与日期互转，秒 / 毫秒自动识别，附实时当前时间戳与相对时间。",
            Glyph = "\uE916", Page = typeof(TimestampToolPage), Group = ToolGroup.System
        },
        // 文本处理（2026-12-05 对齐网页版 tools/TextTool.vue）：去重/去空行/排序/大小写/中英标点互转，纯本地。
        new ToolDef
        {
            Id = "text-tool", Name = "文本处理",
            Desc = "批量整理文本：去重行、去空行、排序、大小写转换、中英文标点互转、折叠空格，并统计字数。",
            Glyph = "\uE8A1", Page = typeof(TextToolPage), Group = ToolGroup.System
        },
        // 正则测试（2026-12-05 对齐网页版 tools/RegexTool.vue）：实时匹配 / 分组 / 替换预览，纯本地。
        new ToolDef
        {
            Id = "regex", Name = "正则测试",
            Desc = "写正则表达式实时匹配文本，列出每处匹配与捕获分组，并预览替换结果。",
            Glyph = "\uE943", Page = typeof(RegexToolPage), Group = ToolGroup.System
        },
        // 文本对比（2026-12-05 对齐网页版 tools/TextDiffTool.vue）：逐行 LCS diff，纯本地。
        new ToolDef
        {
            Id = "text-diff", Name = "文本对比",
            Desc = "两段文本逐行比较，标出新增 / 删除 / 相同行，可忽略大小写与空白。",
            Glyph = "\uE8C4", Page = typeof(TextDiffToolPage), Group = ToolGroup.System
        },
        // 单位换算（2026-12-06 对齐网页版 tools/UnitConvertTool.vue）：长度/质量/温度/存储等，纯本地。
        new ToolDef
        {
            Id = "unit-convert", Name = "单位换算",
            Desc = "长度、质量、面积、体积、温度、时间、速度、存储、速率、能量、压强的常用单位互转。",
            Glyph = "\uE8EF", Page = typeof(UnitConvertToolPage), Group = ToolGroup.System
        },
        // 图片格式转换（2026-12-06 对齐网页版 tools/ImageConvertTool.vue）：JPG/PNG/WebP + 质量 + 最长边 + 底色。
        new ToolDef
        {
            Id = "image-convert", Name = "图片格式转换",
            Desc = "批量把图片转成 JPG / PNG / WebP，可调质量、限制最长边、为透明图铺底色。",
            Glyph = "\uE8B9", Page = typeof(ImageConvertToolPage), Group = ToolGroup.System
        },
          // ⚠️ 2026-12-08 合并：此处原有第二条 markdown（12-06 对齐网页版的精简版，Group=System），
          //    与下面 "Markdown 工具"（完整版，Group=Classroom，带打开本地文件 / 导出 PDF）**Id 撞了**，
          //    两条并存会让工具索引页出现两张同 Id 的卡、导航里两个同名子项 —— 已删除精简版，
          //    保留下面功能更完整的一项。侧边栏 tool-markdown / 搜索索引仍按 Id=markdown 对齐。
        // 颜色转换（2026-12-06 对齐网页版 tools/ColorConvertTool.vue）：HEX/RGB/HSL 互转 + 配色方案。
        new ToolDef
        {
            Id = "color-convert", Name = "颜色转换",
            Desc = "HEX / RGB / HSL 三向互转，并生成邻近、互补、分裂、三角、四角配色方案。",
            Glyph = "\uE790", Page = typeof(ColorConvertToolPage), Group = ToolGroup.System
        },
        // 二维码分享（2026-12-05 自 Win10 版移植）：把链接或本机文件变成二维码，手机扫码打开/下载。
        // ⚠️ 页面自己起一个临时 HTTP 服务，所以**没网也能用**（同一局域网即可）；有效期上限 10 分钟是原版口径。
        new ToolDef
        {
            Id = "qrcode", Name = "二维码分享",
            Desc = "把链接或本机文件生成二维码，手机扫码即可打开或下载；地址到期自动失效。",
            Glyph = "\uE8FE", Page = typeof(QrCodeToolPage), Group = ToolGroup.Utility
        },
        // .NET 环境（2026-12-05 自 Win10 版移植）：列出本机运行时/SDK 的安装情况，缺的旧的从微软官方源补装。
        // ⚠️ Win7 只能装到 .NET 6，装更高版本会失败 —— 那是系统限制，页面照实显示失败原因。
        new ToolDef
        {
            Id = "dotnet-env", Name = ".NET 环境",
            Desc = "查看本机各路 .NET 运行时与 SDK 的安装情况，缺的、旧的可从微软官方源补装。",
            Glyph = "\uE756", Page = typeof(DotNetPage), Group = ToolGroup.System
        },
        new ToolDef
        {
            Id = "autoshutdown", Name = "自动关机",
            Desc = "按星期设定关机时间点，到达时间后自动关机；可直接关机（可设延迟），也可用系统原生的滑动关机。",
            Glyph = "\uE787", Page = typeof(ClassSoftwareHub.Desktop.Pages.AutoShutdownPage), Group = ToolGroup.System
        },
        // 本移植版**保留**「系统镜像下载」功能（页面 Pages/Tools/MirrorToolPage 与侧边栏模块都还在），
        //    所以这条定义必须留着 —— 定义一旦从清单移除，导航项反查不到会落进 default 打开成首页。
        new ToolDef
        {
            Id = "mirror-download", Name = "系统镜像下载",
            Desc = "从多个镜像站下载 Windows / Office 等系统镜像，可复制校验值核对；镜像地址来自站点内容包。",
            // E896 = 云下载
            Glyph = "\uE896", Page = typeof(ClassSoftwareHub.Desktop.Pages.Tools.MirrorToolPage), Group = ToolGroup.System
        },
        // 「自动关机」已从「实验性功能」转正搬来这里 ——
        //    导航子项与工具索引页卡片都会自动跟着出现，不用另改导航（见本类注释）。
        new ToolDef
        {
            Id = "function-plot", Name = "函数图像",
            // 上游 1.8 把这段文案改成了网页版数学实验室（V1.26）的能力：几何作图、平行线 / 垂线 / 切线。
            //    本地这一页是**原生实现**，只有函数曲线（多条对比、缩放拖动、闭式性质分析），
            //    没有几何作图 —— 文案按本机实际能力写，别把网页版的能力也算进来。
            Desc = "输入含 x 的表达式即可绘制函数曲线，可同时绘制多条以便比较；"
                   + "支持滚轮缩放与拖动查看，命中已知原型时给出零点、单调性与渐近线等结论。",
            Glyph = "\uE9D2", Page = typeof(ClassSoftwareHub.Desktop.Pages.FunctionPlotPage),
            // 网页版工具包 id：有它且本机跑得起来就走 Web，否则静默走上面那个原生页。
            WebToolId = "function-plot",
            // 自上游 1.8：提到导航栏单独成项，工具分组与索引页里不再重复出现（见 Standalone 的说明）。
            Standalone = true
        },
        new ToolDef
        {
            Id = "disk-map", Name = "磁盘空间",
            Desc = "按占用面积画出目录结构，一眼看出空间被谁吃掉了；单击方块可逐层下钻。",
            // E7F1 = 硬盘
            Glyph = "\uE7F1", Page = typeof(ClassSoftwareHub.Desktop.Pages.Tools.DiskMapPage), Group = ToolGroup.System
        },

        // ────────────────────────────────────────────────────────────────
        // 2026-11-08 自上游 dv1.2.0 转正的五项：
        //   系统优化 / 系统功能 / 虚拟内存 / 幽灵文件清理 / PowerPoint 触控优化
        //
        // ⛔ 上游把它们**退出实验性功能**、移进「系统工具」，理由是本版正式发布、
        //    这五项已经跑过一个完整的 insider 周期。
        // ⚠️ 这五项此前只登记在 Data/ExperimentalFeature.cs 的清单里、**不在本表**，
        //    所以「转正」不能只删实验性清单那一条 —— 必须在这里补上定义，
        //    否则导航反查不到 Id 会落进 default 打开成首页（见本类注释第 130 行那条教训）。
        // ⚠️ 页面标题旁那枚「实验性功能」标记由 Data/ExperimentalFeatureCatalog.Find(tag)
        //    决定，删掉那边对应的条目后标记会自动消失，不用改页面。
        // ────────────────────────────────────────────────────────────────
        new ToolDef
        {
            Id = "systemtweaks", Name = "系统优化",
            Desc = "任务栏、资源管理器这些整机设置，选中后一次授权统一应用。",
            Glyph = "\uE713", Page = typeof(ClassSoftwareHub.Desktop.Pages.SystemTweaksPage), Group = ToolGroup.System
        },
        new ToolDef
        {
            Id = "sysfeatures", Name = "系统功能",
            Desc = "休眠、快速启动、电源计划等系统开关，排队后一次授权写入。",
            Glyph = "\uE7E8", Page = typeof(ClassSoftwareHub.Desktop.Pages.SystemFeaturesPage), Group = ToolGroup.System
        },
        new ToolDef
        {
            Id = "pagefile", Name = "虚拟内存",
            Desc = "逐个驱动器设置分页文件大小，重启后生效。",
            Glyph = "\uEDA2", Page = typeof(ClassSoftwareHub.Desktop.Pages.PageFilePage), Group = ToolGroup.System
        },
        new ToolDef
        {
            Id = "ghostfile", Name = "幽灵文件清理",
            Desc = "清理删不掉、双击提示找不到路径的残留条目。",
            Glyph = "\uE7C4", Page = typeof(ClassSoftwareHub.Desktop.Pages.GhostFilePage), Group = ToolGroup.System
        },
        new ToolDef
        {
            Id = "ppttouch", Name = "PowerPoint 触控优化",
            Desc = "放映时轻点屏幕翻到下一页，上下滑动切换页面，长按弹出放映菜单；"
                   + "用笔、荧光笔、橡皮或激光笔时不触发翻页。",
            Glyph = "\uE786", Page = typeof(ClassSoftwareHub.Desktop.Pages.PptTouchPage), Group = ToolGroup.System
        },
        new ToolDef
        {
            Id = "equation", Name = "方程求解",
            Desc = "一次方程组给出精确分数解；一元方程按方程本身求根，支持平方、三角函数、对数与指数。",
            // E8EF = 计算器
            Glyph = "\uE8EF", Page = typeof(ClassSoftwareHub.Desktop.Pages.Tools.EquationPage)
        },
        new ToolDef
        {
            Id = "chemistry", Name = "化学方程式配平",
            Desc = "输入 A + B = C 形式的方程式即可算出最小正整数系数，并逐种元素核对左右原子数。支持括号与结晶水。",
            // E80A = 九宫格（像元素周期表）。只用 E7/E8/E9 老码位，ED 段在 Win10 是空框
            Glyph = "\uE80A", Page = typeof(ClassSoftwareHub.Desktop.Pages.Tools.ChemistryPage)
        },
        // 课件续页：导入 CSES 课表后，按科目记住每份课件停在第几页，
        // 下次上这门课时在浮窗里一键从那一页继续放映（PowerPoint / WPS 都认）。
        new ToolDef
        {
            Id = "ppt-resume", Name = "课件续页",
            Desc = "记录每份课件讲到第几页，下次打开时接着上次那一页放映；导入 CSES 课表后还能认出当前科目。",
            // E714 = 播放画面（CshSymbols 里已映射；别用 E768，字体没映射会落到无关字形）
            Glyph = "\uE714", Page = typeof(PptResumePage)
        },
        // 文件快搜：后台建立本机文件索引，输入即搜；
        // 独立浮窗（Views/FileSearchWindow）与侧边栏模块共用同一份索引（Services/FileSearchService）。
        new ToolDef
        {
            Id = "file-search", Name = "文件快搜",
            Desc = "快速查找本机文件与文件夹：索引在后台建立并缓存在本机，输入关键词即时出结果。可单独开浮窗使用。",
            // E721 = 放大镜
            Glyph = "\uE721", Page = typeof(ClassSoftwareHub.Desktop.Pages.Tools.FileSearchPage),
            Group = ToolGroup.System
        },
        // Markdown 工具（自上游 dv1.2.3-insider1.1 移植）。
        // ⚠️ 它的页面同时被独立写作窗（侧边栏「Markdown 工具」）与右键菜单复用，
        //    Id 要跟侧边栏模块（sidebar 里的 tool-markdown）与搜索索引对得上。
        // ⚠️ qrcode / dotnet-env 两条已在「系统工具」区定义（2026-12-05 由 Win10 版移植），
        //    ⛔ 不要在这里再写一遍 —— 重复条目会让工具索引页出现两张相同的卡、导航里两个同名子项。
        new ToolDef
        {
            Id = "markdown", Name = "Markdown 工具",
            Desc = "编辑与预览分档切换的独立工作台，支持表格、任务列表与图片；可导出文本、网页或 PDF。",
            // E70F = 编辑（CshSymbols 有映射）
            Glyph = "\uE70F", Page = typeof(MarkdownToolPage),
            // 自上游 dv1.2.5-insider1.1 对齐（2026-12-19）：默认入口改成独立工作台（工具即窗口）；
            // 壳内旧工具页保留作退路（深链仍可达）。
            WindowType = typeof(ClassSoftwareHub.Desktop.Views.MarkdownStudioWindow),
            // 自上游 1.2.5 起归「实用工具」
            Group = ToolGroup.Utility
        },
        // 白板专杀 / AppData 管理 / 系统修复（自上游 1.8 从「实验性功能」转正进系统工具）：
        // 导航子项与索引页卡片都由这张表驱动，NavigateTagCore 里原来的三个 case 已删（按 Id 反查即可）。
        // Id 必须与原 tag 一字不差（easiguard / appdata / repair）：
        //    page= 启动参数、首页快捷方式、搜索索引与崩溃日志里的 CurrentTag 全都按它认。
        new ToolDef
        {
            Id = "easiguard", Name = "白板专杀",
            Group = ToolGroup.System,
            Desc = "到点结束希沃白板5 后台滞留的残留进程。只认白板家族（EasiNote*），不碰集控端与更新组件。",
            Glyph = "\uEA99", Page = typeof(ClassSoftwareHub.Desktop.Pages.EasiNoteGuardPage)
        },
        // 程序专杀（自上游 1.2.5 转正）：原「实验性功能」下唯一一项，验收通过后并入系统工具。
        // 图标取 E711（叉），与「系统功能」的 E7E8 区分开，导航内无第二处使用。
        // ⚠️ 与白板专杀各存各的配置、各跑各的定时器（Nick 明确要求白板独立）。
        new ToolDef
        {
            Id = "procguard", Name = "程序专杀",
            Group = ToolGroup.System,
            Desc = "为指定程序设定结束时间点，到点结束其后驻留的进程；每个程序独立配置时间点与开关，"
                   + "存在可见窗口时可选择跳过。",
            Glyph = "\uE711", Page = typeof(ClassSoftwareHub.Desktop.Pages.ProcessGuardPage)
        },
        new ToolDef
        {
            Id = "appdata", Name = "AppData 管理",
            Group = ToolGroup.System,
            Desc = "列出 AppData 下可安全清理的缓存目录，按占用排序，逐个确认后删除；禁碰区一律不列。",
            Glyph = "\uE8B7", Page = typeof(ClassSoftwareHub.Desktop.Pages.AppDataPage)
        },
        new ToolDef
        {
            Id = "repair", Name = "系统修复",
            Group = ToolGroup.System,
            Desc = "系统文件、组件存储、网络栈、系统服务的修复命令，按预设卡片执行，执行前原样列出命令。",
            Glyph = "\uE7EF", Page = typeof(ClassSoftwareHub.Desktop.Pages.SystemRepairPage)
        },
        // 「教室喊话」已改为导航栏一级功能项（ShellPage 的 Tag=announce），
        // 不要再往工具清单里加回来（否则导航里会出现两个入口）。
    };
}
