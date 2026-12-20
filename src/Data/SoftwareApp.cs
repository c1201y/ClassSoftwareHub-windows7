using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Data;

/// <summary>一条下载项（对应 app JSON 里 downloads[] 的元素）。</summary>
public sealed class DownloadItem
{
    public string Platform { get; set; } = "";
    public string Note { get; set; } = "";
    public string Size { get; set; } = "";
    public string Url { get; set; } = "";
    public string Hash { get; set; } = "";

    /// <summary>维护者显式声明的落地方式（file / store / netdisk / page；自上游 1.2.0 移植）。
    /// 不写就由 <see cref="DownloadLinkKind"/> 按域名与后缀推断。</summary>
    public string DeclaredKind { get; set; } = "";

    /// <summary>这条下载项该怎么落地（按钮文案与点击行为都跟着它走）。</summary>
    public DownloadKind Kind => DownloadLinkKind.Of(Url, DeclaredKind);

    /// <summary>
    /// 下载按钮上的文案 —— 与站点 <c>downloadLink.ts</c> 的 actionLabel 同一套：
    /// 文件直链＝下载；网盘＝前往网盘；官网＝前往官网；商店＝打开商店。
    /// 落地方式要与文案一致，不要一律写「下载」。
    /// </summary>
    public string ActionText => Kind switch
    {
        DownloadKind.File => "下载",
        DownloadKind.Netdisk => "前往网盘",
        DownloadKind.Store => "打开商店",
        _ => "前往官网",
    };

    /// <summary>
    /// 跳转项的一句说明；
    /// 能直接下载的返回空串，界面上整行收起，不占位。
    /// </summary>
    public string KindHint => Kind switch
    {
        DownloadKind.Netdisk => "该链接为第三方网盘分享页，将跳转至网盘获取安装包",
        DownloadKind.Page => "该软件仅提供官方下载页，将跳转至官网获取安装包",
        _ => "",
    };

    /// <summary>有没有那行跳转说明（Avalonia 没有 Visibility 枚举，直接绑 IsVisible）。</summary>
    public bool KindHintVisibility => KindHint.Length > 0;

    /// <summary>平台旁边的小字（备注 / 体积），都没填就返回空串。</summary>
    public string Subtitle
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Note)) parts.Add(Note);
            if (!string.IsNullOrWhiteSpace(Size)) parts.Add(Size);
            return string.Join(" · ", parts);
        }
    }

    public bool HasUrl => !string.IsNullOrWhiteSpace(Url);
    public bool HasHash => !string.IsNullOrWhiteSpace(Hash);

    /// <summary>校验值只显示首尾几位（完整值在按钮上点击复制）。</summary>
    public string HashShort => Hash.Length > 16 ? Hash[..8] + "…" + Hash[^6..] : Hash;

    private static readonly Dictionary<int, string> HashAlgorithms = new()
    {
        [32] = "MD5",
        [40] = "SHA-1",
        [56] = "SHA-224",
        [64] = "SHA-256",
        [96] = "SHA-384",
        [128] = "SHA-512",
    };

    /// <summary>按长度推断算法名（站点同款规则）。</summary>
    public string HashAlgorithmName =>
        HashAlgorithms.TryGetValue(Hash.Length, out var name) ? name : "校验值";

    /// <summary>校验值那一行按钮上的字：算法 + 首尾 + 复制。</summary>
    public string HashChipText => HasHash ? $"{HashAlgorithmName} {HashShort}   复制" : "";

    // Avalonia 没有 Visibility 枚举，控件显隐一律用 bool 绑 IsVisible —— 故下面两个由
    //    Microsoft.UI.Xaml.Visibility 改为 bool（值 Visible/Collapsed → true/false）。
    public bool HashVisibility => HasHash;

    /// <summary>GitHub 链接才给「加速下载」入口。</summary>
    public bool MirrorVisibility => Core.GithubMirror.IsMirrorableUrl(Url);

    /// <summary>
    /// 能直链下载的用可拆分的按钮（右边那半是「下载到其他文件夹…」）；网盘 / 官网只能跳转，
    /// 给一颗普通按钮 —— 跳转项底下挂一个"存到哪儿"的菜单是没有意义的。
    /// </summary>
    public bool FileActionVisibility => Kind == DownloadKind.File;

    /// <summary>上一条的反面：跳转类走这颗普通按钮。</summary>
    public bool JumpActionVisibility => Kind != DownloadKind.File;
}

/// <summary>一个软件（字段与站点 data/index.ts 的 PICK 白名单一致）。</summary>
public sealed class SoftwareApp : System.ComponentModel.INotifyPropertyChanged
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Icon { get; set; } = "";
    public string Category { get; set; } = "";
    public string Tagline { get; set; } = "";
    public string Description { get; set; } = "";
    public string Version { get; set; } = "";
    public string Size { get; set; } = "";
    public string System { get; set; } = "";

    /// <summary>
    /// 适用的操作系统 key 列表（数据里 <c>platforms[]</c>，取值为 软件数据/platforms.json 的顶层 key：
    /// windows / macos / linux / android / ios / web）。
    /// 和 <see cref="System"/> 是两回事，别合并：System 是给人看的自由文字（「Windows XP+」「Android 8.0+」），
    /// platforms 是给筛选用的机器值。桌面版原来只读了 System，所以「按系统筛选」一直做不了
    /// （对齐网页版 HomePage.vue 的 platformItems 才补上）。
    /// </summary>
    public List<string> Platforms { get; set; } = new();

    /// <summary>这条软件是否适配某个平台 key（空 key = 全部系统，恒真）。</summary>
    public bool SupportsPlatform(string key) => key.Length == 0 || Platforms.Contains(key);

    public string Website { get; set; } = "";
    public string Github { get; set; } = "";

    /// <summary>
    /// 开发者名称（可选，2026-11-01 加）：个人或团队。投稿时由提交者填，详情页有值才显示。
    /// 主要给用户自制软件用 —— 官方软件顺着 Github / Website 就能找到作者，不必重复一遍。
    /// </summary>
    public string Author { get; set; } = "";

    /// <summary>
    /// 开源协议（可选，2026-11-01 加）：SPDX 标识或协议全名，如 MIT / GPL-3.0。
    /// 不开源的软件留空，界面不显示这一行（⛔ 不要填「未标注」之类的占位）。
    /// </summary>
    public string License { get; set; } = "";

    public string Notice { get; set; } = "";
    public string Store { get; set; } = "";

    /// <summary>
    /// 本站托管的预览图地址（最多 5 张，形如 /api/preview?k=…；2026-12-19 对齐上游 Data/SoftwareApp.cs:149 / T32）。
    /// 服务端下发 <c>previews</c> 数组；由 <c>Core/ContentStore.LoadApps</c> 解析并按 http(s) 过滤、去重、截到 5 张。
    /// ⚠️ 解析在范围外的 ContentStore 里，需由 lead 接线（见回复）；本字段只负责承载。
    /// </summary>
    public List<string> Previews { get; set; } = new();

    /// <summary>有没有可用预览图（详情页截图整块的开关；没有就整块隐藏，不留空标题）。</summary>
    public bool HasPreviews => Previews.Count > 0;

    public List<DownloadItem> Downloads { get; set; } = new();

    /// <summary>
    /// 有没有存在本站对象存储里的文件（下载地址以 <c>oss://</c> 开头）。
    ///
    /// <para>
    /// 这是唯一一种「文件真的在咱们机器上」的分发方式，其余全是官方直链或网盘跳转。
    /// 有它就要在详情页说明来源：文件是投稿者自己传的，不是官方渠道 —— 出问题时用户
    /// 能判断该找谁，而不是回头找下载站。
    /// </para>
    /// </summary>
    public bool HasOssDownload =>
        Downloads.Any(d => d.Url.StartsWith("oss://", StringComparison.OrdinalIgnoreCase));

    /// <summary>卡片副标题：有版本号显示版本，否则显示一句话简介。</summary>
    public string CardSubtitle => Version.Length > 0 ? "v" + Version : Tagline;

    /// <summary>
    /// 短简介（详情页右栏「推荐应用」用）：
    /// 优先 Tagline，其次 Description，最后退分类名。
    /// 数据里 Description 可能很长，界面要自己限行数（MaxLines）。
    /// </summary>
    public string IntroText =>
        !string.IsNullOrWhiteSpace(Tagline) ? Tagline.Trim()
        : !string.IsNullOrWhiteSpace(Description) ? Description.Trim()
        : CategoryDisplay;

    /// <summary>分类显示名（载入内容后由 ContentStore 填，界面当徽标用）。</summary>
    public string CategoryDisplay { get; set; } = "";

    /// <summary>
    /// 卡片上的版本小字：数字开头才补个 v（数据里既有「3.5.2」也有「v0.9.0」「跟随官网」
    /// 「上次更新日期 2026/8/7」这类写法，不能无脑加前缀，否则会出「v上次更新日期」）。
    /// </summary>
    public string VersionText =>
        Version.Length == 0 ? "" : char.IsDigit(Version[0]) ? "v" + Version : Version;

    /// <summary>磁贴卡的一行小字：分类 · 版本 · 体积 · 系统（有哪个写哪个）。</summary>
    public string MetaText => Join(CategoryDisplay, VersionText, Size, System);

    /// <summary>紧凑卡的一行小字：版本 · 体积。</summary>
    public string CompactMeta => Join(VersionText, Size);

    private static string Join(params string[] parts) =>
        string.Join(" · ", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()));

    // 原版用 Microsoft.UI.Xaml.Media.ImageSource（WinUI 的抽象图像源）；
    //    Avalonia 的对应抽象类型是 Avalonia.Media.IImage（Bitmap 同时实现 IImage 与 IImageBrushSource，
    //    故界面既可绑 Image.Source 也可绑 ImageBrush.Source）。
    private IImage? _icon;
    private bool _iconResolved;
    private bool _iconLoaded;

    /// <summary>同时最多下几个图标。一口气放几十个请求出去，教室那点带宽全被图标吃掉了。</summary>
    private static readonly SemaphoreSlim IconGate = new(6, 6);

    /// <summary>图标本地缓存目录（下一个存一个，以后启动直接读本地，不再碰网络）。</summary>
    private static string IconCacheDir
    {
        get
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ClassSoftwareHub", "icons");
            try { Directory.CreateDirectory(dir); } catch { }
            return dir;
        }
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    private void Raise(string name) =>
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));

    /// <summary>
    /// 占位字形（购物袋）的显隐：**没图 / 正在下载 / 下载失败都显示**，只有图片真的加载成功才收掉。
    /// 必须由属性 + 通知驱动（而不是光靠 Image 元素事件）：列表控件会回收容器，
    /// 复用到一个"没有图标"的软件时，之前被藏掉的字形不会自己回来 → 卡片就空一块。
    /// Avalonia 没有 Visibility 枚举，这里返回 bool 绑 IsVisible。
    /// </summary>
    public bool IconPlaceholder => !_iconLoaded;

    /// <summary>
    /// 图标没能加载出来时的兜底头像：**应用名首字 + 一个稳定的底色**。
    ///
    /// 为什么要有它：icon 字段是**网上下载**的图片（见 <see cref="IconImage"/>），而地址全是第三方 CDN ——
    ///    google.cn / github / bing / 各家小站。教室里这些域名大半连不上，图标就一张都出不来；
    ///    原来的兜底只是个 35% 透明的灰购物袋字形，多张卡片连成一片灰，
    ///    看着就是"这个应用没图标"，还完全认不出是谁。
    ///    换成彩色方块 + 首字之后：网再差，界面也是彩色的、每个应用一眼认得出。
    /// </summary>
    public string AvatarText
    {
        get
        {
            var n = (Name ?? "").Trim();
            return n.Length == 0 ? "?" : n[0].ToString();
        }
    }

    private IBrush? _avatar;

    /// <summary>头像底色：按 id 稳定取色（同一个应用每次都是同一个颜色，不会刷一次变一个）。</summary>
    public IBrush AvatarBrush => _avatar ??= MakeAvatarBrush(Id.Length > 0 ? Id : Name);

    private static readonly Color[] AvatarPalette =
    {
        Color.FromRgb(0x00, 0x78, 0xD4), Color.FromRgb(0x10, 0x7C, 0x41),
        Color.FromRgb(0xC2, 0x39, 0x34), Color.FromRgb(0x88, 0x17, 0x98),
        Color.FromRgb(0x00, 0x5B, 0x70), Color.FromRgb(0xCA, 0x50, 0x10),
        Color.FromRgb(0x4A, 0x54, 0x5E), Color.FromRgb(0x0F, 0x6C, 0xBD),
    };

    private static IBrush MakeAvatarBrush(string key)
    {
        var hash = 0;
        foreach (var c in key) hash = (hash * 31 + c) & 0x7FFFFFFF;
        return new SolidColorBrush(AvatarPalette[hash % AvatarPalette.Length]);
    }

    /// <summary>卡片图标（http 地址就下载显示；空的话界面用占位字形兜底）。</summary>
    public IImage? IconImage
    {
        get
        {
            if (_iconResolved) return _icon;
            _iconResolved = true;
            try
            {
                if (Icon.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                {
                    // 本地（随包内置 / 磁盘缓存）优先、网络走 AppIconCache 的镜像换线 + 落盘，
                    // 这套顺序全在 LoadIconAsync 里（含 AppIconCache 的 epoch 失效判定）——
                    // 别在这里再并行踢一次 EnsureCachedAsync：那会让同一张图下两遍。
                    var uri = new Uri(Icon);
                    // SVG 图标（chrome 等）：原版用 SvgImageSource 解（矢量，缩放不糊）。
                    // Avalonia 核心不含 SVG 解码器（需第三方包 Avalonia.Svg.Skia）——本移植版不引新包，
                    //    于是与"解不出来就一直等着"等价：占位字形自然留在那儿。
                    // TODO(win7): 日后若引入 Avalonia.Svg.Skia，这里换成 SvgImageSource 的等价物。
                    if (!uri.AbsolutePath.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
                    {
                        // 必须丢到线程池：LoadIconAsync 的**第一个 await 在很后面**，
                        //    前面"内置图标 / 本地缓存"两条路径是 File.OpenRead + Bitmap.DecodeToWidth
                        //    **同步**跑完的。而本 getter 是绑定在 UI 线程上调的，
                        //    直接 `_ = LoadIconAsync(uri)` 就等于把整页几十个图标的解码
                        //    全压在 UI 线程上 —— Win7 教室机首屏/刷新明显卡顿。
                        //    （方法内部的 UI 更新本来就是 Dispatcher.UIThread.Post，换线程不影响。）
                        _ = Task.Run(() => LoadIconAsync(uri));
                    }
                }
            }
            catch { /* 图标地址坏了就当没有 */ }
            return _icon;
        }
    }

    /// <summary>
    /// 图标当画刷用（详情页顶栏、推荐列表的圆角小图标）。
    /// 圆角 Border 靠 Background 画最稳（子元素 Image 要靠 ClipToBounds 才裁得干净）。
    /// Avalonia 的对应物是 <see cref="ImageBrush"/>（Bitmap 实现 IImageBrushSource）。
    /// </summary>
    public IBrush? IconBrush
    {
        get
        {
            if (_iconBrushMade) return _iconBrush;
            _iconBrushMade = true;
            try
            {
                if (IconImage is IImageBrushSource src)
                {
                    _iconBrush = new ImageBrush(src)
                    {
                        Stretch = Stretch.UniformToFill,
                        AlignmentX = AlignmentX.Center,
                        AlignmentY = AlignmentY.Center,
                    };
                }
            }
            catch { /* 取不到就当没有，界面用占位字形兜底 */ }
            return _iconBrush;
        }
    }

    private IBrush? _iconBrush;
    private bool _iconBrushMade;

    /// <summary>
    /// 后台下载 + 限宽解码图标，完成后回 UI 线程通知。**本地优先**：
    ///   ⓪ 随安装包内置的 <c>ContentIcons\</c>（零网络）
    ///   ① 老版本留下的本目录缓存（<c>%LOCALAPPDATA%\ClassSoftwareHub\icons</c>，兼容已装机器）
    ///   ② AppIconCache 的统一磁盘缓存（<c>content\icons</c>，站点数据更新后按 epoch 判陈旧）
    ///   ③ 网络：**一律经 <see cref="AppIconCache"/>** —— GitHub 地址按用户在设置里选的线路
    ///      换镜像、并发去重、成功后落盘。
    ///
    /// 解码仍限宽 128：卡片上图标最大也就 72px（详情页），按原图（256/512）解码纯属浪费 ——
    /// 教学机 8G 内存，一页 50 多个图标就是几十 MB。
    ///
    /// 失败后界面上是**彩色首字头像**（<see cref="AvatarText"/> / <see cref="AvatarBrush"/>），
    /// 不是过去那个灰扑扑的购物袋字形；失败留一行 icons.log 便于排障。
    /// </summary>
    private async Task LoadIconAsync(Uri uri)
    {
        // ⓪ **随安装包内置的图标**：
        //    构建期把内容包里所有应用的图标抓下来、压到 128px、放进安装目录 ContentIcons\。
        //    命中就**完全不碰网络** —— 教室机上那些第三方 CDN（google.cn / bing / 各家小站）
        //    大半连不上，靠"下载成功一次才有缓存"救不了第一次开机。
        var bundled = BundledIconPath();
        if (bundled is not null && TryDecodeIcon(bundled, out var bundledBmp))
        {
            PostIcon(bundledBmp!);
            return;
        }

        // ① 老缓存命中：直接读盘，完全不碰网络（兼容升级上来的机器，新下载不再写这里）
        var legacy = IconCachePath(uri);
        if (legacy is not null && File.Exists(legacy))
        {
            if (TryDecodeIcon(legacy, out var legacyBmp))
            {
                PostIcon(legacyBmp!);
                return;
            }
            try { File.Delete(legacy); } catch { }   // 缓存坏了 → 删掉，走下面的路径
        }

        // ② 统一图标缓存（AppIconCache）：陈旧/没有都由它按需刷新。
        //    仍受本类 IconGate 限制 —— 镜像换线会一路试好几条，几十个图标一起放出去会把带宽吃光。
        string? unified;
        await IconGate.WaitAsync().ConfigureAwait(false);
        try
        {
            unified = await AppIconCache.EnsureCachedFileAsync(uri.AbsoluteUri).ConfigureAwait(false);
        }
        finally
        {
            IconGate.Release();
        }
        if (unified is not null && TryDecodeIcon(unified, out var unifiedBmp))
        {
            PostIcon(unifiedBmp!);
            return;
        }

        // ③ 失败：头像兜底留在那儿（与原版 ImageFailed 一致）
        LogIconFailure(uri, unified is null ? "各条线路均取不到图标" : "图标文件无法解码");
        Dispatcher.UIThread.Post(() =>
        {
            _iconLoaded = false;
            Raise(nameof(IconPlaceholder));
        });
    }

    /// <summary>解成 128 宽的位图；坏文件 / 不支持的格式（如 svg）返回 false。</summary>
    private static bool TryDecodeIcon(string file, out Bitmap? bmp)
    {
        bmp = null;
        try
        {
            using var fs = File.OpenRead(file);
            bmp = Bitmap.DecodeToWidth(fs, 128);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>解码结果回 UI 线程：换图必须通知（Avalonia 的 Bitmap 是纯数据对象）。</summary>
    private void PostIcon(Bitmap bmp) => Dispatcher.UIThread.Post(() =>
    {
        _icon = bmp;
        _iconLoaded = true;
        Raise(nameof(IconImage));
        Raise(nameof(IconBrush));
        Raise(nameof(IconPlaceholder));
    });

    /// <summary>缓存文件名：id + URL 哈希（同一应用换了图标地址会各存一份，不会读串）。</summary>
    private string? IconCachePath(Uri uri)
    {
        try
        {
            var hash = 0;
            foreach (var c in uri.AbsoluteUri) hash = (hash * 31 + c) & 0x7FFFFFFF;

            return Path.Combine(IconCacheDir, $"{SafeId()}_{hash:X8}.img");
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 随安装包内置的图标路径（<c>{安装目录}\ContentIcons\&lt;id&gt;.png</c>，见 <see cref="LoadIconAsync"/> ⓪）。
    /// 没有就返回 null —— 走原来的缓存 / 网络路径。
    /// </summary>
    private string? BundledIconPath()
    {
        try
        {
            var id = SafeId();
            if (id.Length == 0) return null;
            var p = Path.Combine(AppContext.BaseDirectory, "ContentIcons", id + ".png");
            return File.Exists(p) ? p : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>id 清洗成文件名安全串（与缓存文件名同一条规则）。</summary>
    private string SafeId()
    {
        var safeId = new string((Id ?? "").Where(char.IsLetterOrDigit).ToArray());
        if (safeId.Length == 0) safeId = "app";
        if (safeId.Length > 40) safeId = safeId[..40];
        return safeId;
    }

    /// <summary>图标取不到留一行日志（写进 icons.log —— 诊断控制台会把整个目录实时回显出来）。</summary>
    private static void LogIconFailure(Uri uri, string reason)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ClassSoftwareHub");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "icons.log"),
                $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] 图标取不到 {uri.Host}: {reason}\n");
        }
        catch
        {
        }
    }

    // 搜索用：名称 + 简介 + id 都参与匹配
    public bool Matches(string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword)) return true;
        var k = keyword.Trim();
        return Has(Name, k) || Has(Tagline, k) || Has(Id, k) || Has(Description, k);
    }

    private static bool Has(string haystack, string needle) =>
        haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;
}

/// <summary>分类（对应 软件数据/categories.json）。</summary>
public sealed class DownloadCategory
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Icon { get; set; } = "";
    /// <summary>界面用：分类显示名 + 该类软件数量。</summary>
    public string Display { get; set; } = "";
}

/// <summary>数据加载问题（首屏红条用；逻辑与网页端 dataLoadIssues 一致）。</summary>
/// <summary>
/// 一个操作系统平台（对应 软件数据/platforms.json 的顶层项）。
/// 只取 key / name 两级：versions 里那些细分版本（XP / 7 / 10 / 11…）
/// 现在只有提交页的「系统版本」多选会用到，列表筛选不展开（与网页版下拉一致）。
/// </summary>
public sealed class DownloadPlatform
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
}

public sealed class DataIssue
{
    public string File { get; set; } = "";
    public string Message { get; set; } = "";
}
