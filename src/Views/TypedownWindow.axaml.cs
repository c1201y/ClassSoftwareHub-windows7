using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using Microsoft.Web.WebView2.Core;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// 新版写作窗（自上游 dv1.2.3-insider1.4 移植，2026-12-06）：编辑器本体是 Typedown 的网页前端
/// （<c>WebTools/typedown</c>，MIT，版权归原作者），标题栏、命令条、菜单与文件对话框全部原生。
///
/// <para>
/// 与 <see cref="MarkdownWindow"/> 并存，不替换旧窗口 —— 旧窗口是 TextBox 那套自研实现，
/// 这里出问题时用户仍有一条能用的路。入口在 Markdown 工具页的命令条上。
/// </para>
///
/// <para>
/// ⚠️ 前端讲的消息协议见 <see cref="TypedownBridge"/>；本类只负责窗口、文件与导出，
/// 具体的 RPC 应答全在桥上，别在这儿另开一套解析。
/// </para>
///
/// <para>
/// ⚠️ Win7 平台差异：Avalonia 没有 WebView2 控件，网页由 <see cref="WebSheetHost"/>
/// （自建 WS_CHILD 子窗口 + CoreWebView2）承载，父窗口是**本窗口**的 HWND；
/// 子窗口位置随 <see cref="Host"/> 边框在 <see cref="Reposition"/> 里摆（物理像素）。
/// </para>
/// </summary>
public sealed partial class TypedownWindow : Window
{
    /// <summary>本地目录映射出来的虚拟域名，和内置网页工具（csh.tools）分开，避免路径串味。</summary>
    private const string VirtualHost = "csh.typedown";

    private static TypedownWindow? _instance;

    private WebSheetHost? _web;
    private TypedownBridge? _bridge;

    private string? _filePath;

    /// <summary>编辑器还没起来之前先攒着，<see cref="OnEditorReady"/> 里再灌进去。</summary>
    private string? _pendingText;
    private string? _pendingPath;

    private bool _allowClose;
    private bool _confirming;
    private bool _webClosing;

    /// <summary>⚠️ 必须存成字段：局部 DispatcherTimer 会被 GC 收走就再也不 tick（上游踩过的坑）。</summary>
    private readonly Avalonia.Threading.DispatcherTimer _throttle;

    private TypedownWindow()
    {
        InitializeComponent();

        _throttle = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _throttle.Tick += (_, _) => UpdateStatus();

        Configure();
    }

    /// <summary>不带内容：开一个空白窗口。</summary>
    public static void Show() => ShowCore(null, null);

    /// <summary>带内容：从旧编辑器或右键菜单过来，把当前文本接住。</summary>
    public static void Show(string? text, string? path = null) => ShowCore(text, path);

    private static void ShowCore(string? text, string? path)
    {
        try
        {
            var win = _instance ??= new TypedownWindow();
            // ⚠️ 实例 Show() 与静态 Show() 同名遮蔽（PORTING.md §5.2）：实例显示必须 base 转发。
            ((Window)win).Show();
            win.Activate();

            // ⚠️ 对齐上游 dv1.2.5（上游 ShowCore 无条件 Adopt）：新建实例也要接住传进来的 text / path ——
            //    编辑器未就绪时 Adopt 会攒进 _pendingText/_pendingPath，OnEditorReady 再灌进去。
            //    旧版写成「只有 !created 才 Adopt」，首次从工具页带内容打开时内容会被丢掉。
            win.Adopt(text, path);

            AppLog.Step("markdown", "新版写作窗口已打开");
        }
        catch (Exception ex)
        {
            AppLog.Exception("markdown", ex, "打开新版写作窗口");
        }
    }

    /// <summary>退出应用时真正销毁（由主窗口的退出链路调用；没开过就什么都不做）。</summary>
    public static void CloseForExit()
    {
        var window = _instance;
        _instance = null;
        try { window?.Close(); } catch { }
    }

    private void Configure()
    {
        try
        {
            Title = "Markdown 文档";
            ShowInTaskbar = true;
            CanResize = true;
            MinWidth = 720;
            MinHeight = 480;

            ThemeCompat.Apply(Root);

            SizeToDefault();
            CenterOnScreen();

            Closing += OnClosing;

            Closed += (_, _) =>
            {
                CloseWeb("窗口关闭");
                _instance = null;
            };

            _ = StartAsync();
        }
        catch (Exception ex)
        {
            AppLog.Exception("markdown", ex, "新版写作窗口初始化");
        }
    }

    /// <summary>第一次打开时编辑器还没就绪，先把内容记下；已经就绪就直接灌。</summary>
    private void Adopt(string? text, string? path)
    {
        if (string.IsNullOrEmpty(text) && string.IsNullOrEmpty(path)) return;

        if (_bridge?.IsReady == true)
        {
            if (!string.IsNullOrEmpty(text))
            {
                _bridge.PushDocument(text!, path);
                _filePath = path;
            }
            else
            {
                _ = OpenPathAsync(path!);
            }

            UpdateTitle();
            return;
        }

        _pendingText = text;
        _pendingPath = path;
    }

    /// <summary>
    /// 等窗口真正显示出来（最长 10 秒兜底）。构造期就启动的 <see cref="StartAsync"/> 里要弹
    /// 缺运行时对话框 —— ContentDialog.ShowAsync(owner) 在 owner 还没 Show 时会失败，所以先等一手。
    /// </summary>
    private async Task WaitForOpenedAsync()
    {
        if (IsVisible) return;

        var tcs = new TaskCompletionSource<bool>();
        void OnOpened(object? sender, EventArgs e) => tcs.TrySetResult(true);
        Opened += OnOpened;
        try
        {
            await Task.WhenAny(tcs.Task, Task.Delay(10000));
        }
        finally
        {
            Opened -= OnOpened;
        }
    }

    private async Task StartAsync()
    {
        try
        {
            // 构造期就调到这里，此时窗口还没 Show —— 先让出并等窗口真正显示，
            // 后面的缺运行时对话框才有可见的 owner 可弹（ContentDialog.ShowAsync(owner) 要求 owner 已显示）。
            await WaitForOpenedAsync();

            var folder = Path.Combine(AppContext.BaseDirectory, "WebTools", "typedown");
            if (!File.Exists(Path.Combine(folder, "index.html")))
            {
                AppLog.Warn("markdown", "新版编辑器资源缺失：" + folder);
                return;
            }

            if (!WebViewRuntimeService.IsRuntimeInstalled())
            {
                AppLog.Warn("markdown", "WebView2 运行时不可用，新版编辑器无法启动");
                // 2026-12 对齐上游 dv1.2.5（C4）：不静默空白 —— 提示 + 退路（安装 / 旧写作页）。
                ShowHostPlaceholder("新版编辑器需要 WebView2 运行时（Microsoft Edge 内核组件，免费）。\n" +
                                    "可安装后重试，或改用旧写作页（无需运行时）。");
                // 用户选「打开旧写作页」的话，这扇空窗口就没有留着的意思了，替他关掉。
                if (await WebSheetHost.ShowWebView2MissingAsync(this))
                {
                    try { _allowClose = true; Close(); } catch { }
                }
                return;
            }

            // 等窗口 HWND 就绪（构造期还没显示，句柄可能拿不到）
            var hwnd = IntPtr.Zero;
            for (var i = 0; i < 40 && hwnd == IntPtr.Zero; i++)
            {
                hwnd = Backdrop.TryGetHwnd(this);
                if (hwnd == IntPtr.Zero) await Task.Delay(50);
            }
            if (hwnd == IntPtr.Zero)
            {
                AppLog.Warn("markdown", "窗口句柄未就绪，新版编辑器未启动");
                ShowHostPlaceholder("新版编辑器未能启动：窗口句柄未就绪。请改用旧写作页。");
                return;
            }

            // ⚠️ 拖放：这里**保持** WebView 默认的外部拖放（allowExternalDrop 默认 true）——
            //    拖到编辑器区域时由 Typedown 前端自己处理（例如拖入图片插入正文），
            //    与上游「网页里接到的是文件路径，宿主负责打开」的分工一致；
            //    拖到窗口外壳（工具栏 / 状态栏 / 标题区）时事件落到根 Grid 的 Root_Drop，按整篇打开。
            //    ⛔ 别在这里改成 false：那会把「往编辑器里拖图」也抢走，变成整篇替换。
            var host = await WebSheetHost.CreateAsync(hwnd, App.WebRuntime);
            if (host is null)
            {
                // 运行时检测是通过的（上面那关过了），这里失败多半是宿主建不出来 ——
                // 给一句可读的说明而不是空白，但不重复弹「缺运行时」对话框（那会误导）。
                AppLog.Warn("markdown", "网页宿主创建失败，新版编辑器未启动");
                ShowHostPlaceholder("新版编辑器未能启动：网页宿主创建失败。请改用旧写作页。");
                return;
            }
            _web = host;
            // 真编辑器起来了，撤掉缺运行时 / 起不来时放的占位说明。
            try { Host.Child = null; } catch { }

            var core = host.Core;
            if (core is null)
            {
                AppLog.Warn("markdown", "内核未就绪，新版编辑器未启动");
                ShowHostPlaceholder("新版编辑器未能启动：网页内核未就绪。请改用旧写作页。");
                return;
            }

            // ⚠️ 本地 html 不能用 file://（同源策略拦 fetch），统一映射成 https 虚拟主机。
            core.SetVirtualHostNameToFolderMapping(
                VirtualHost,
                folder,
                CoreWebView2HostResourceAccessKind.Allow);

            _bridge = new TypedownBridge(core, IsDarkNow);
            _bridge.BecameReady += OnEditorReady;
            _bridge.TextChanged += OnTextChanged;
            _bridge.OpenUriRequested += uri => _ = OpenUriAsync(uri);
            _bridge.SaveRequested += () => _ = SaveAsync(false);

            host.WebMessageReceived += OnWebMessageReceived;
            host.NavigationCompleted += async ok =>
            {
                if (!ok)
                {
                    AppLog.Warn("markdown", "新版编辑器加载失败");
                    return;
                }

                // Ctrl+S 在前端没有处理，注入一个监听转成宿主消息（照上游）。
                try
                {
                    await core.ExecuteScriptAsync(@"
document.addEventListener('keydown', function (e) {
  if ((e.ctrlKey || e.metaKey) && (e.key === 's' || e.key === 'S')) {
    e.preventDefault();
    window.chrome.webview.postMessage(JSON.stringify({ type: 'message', name: 'SaveRequested', body: null }));
  }
}, true);");
                }
                catch (Exception ex)
                {
                    AppLog.Warn("markdown", "注入保存快捷键失败：" + ex.Message);
                }
            };
            core.ProcessFailed += (_, args) =>
                AppLog.Warn("markdown", $"编辑器内核异常：{args.ProcessFailedKind}");

            host.Navigate($"https://{VirtualHost}/index.html");
            Reposition();
            AppLog.Step("markdown", "新版编辑器已导航");
        }
        catch (Exception ex)
        {
            AppLog.Exception("markdown", ex, "初始化新版编辑器");
        }
    }

    /// <summary>
    /// 编辑器起不来时（缺运行时 / 宿主创建失败）在 Host 区域放一句说明，别留一片空白
    /// （2026-12 对齐上游 dv1.2.5，报告 C4）。
    /// </summary>
    private void ShowHostPlaceholder(string message)
    {
        try
        {
            Host.Child = new TextBlock
            {
                Text = message,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13.5,
                Opacity = 0.75,
                Margin = new Thickness(24, 24, 24, 24),
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
                Foreground = ThemeBrush.Get(Root, "TextFillColorSecondaryBrush"),
            };
        }
        catch
        {
            // 占位画不出来也不影响主流程
        }
    }

    private void OnEditorReady()
    {
        _bridge?.PushTheme();

        if (!string.IsNullOrEmpty(_pendingText))
        {
            _bridge?.PushDocument(_pendingText!, _pendingPath);
            _filePath = _pendingPath;
            _pendingText = null;
            _pendingPath = null;
        }
        else if (!string.IsNullOrEmpty(_pendingPath))
        {
            var path = _pendingPath;
            _pendingPath = null;
            _ = OpenPathAsync(path!);
        }

        UpdateTitle();
    }

    private void OnTextChanged()
    {
        UpdateTitle();

        // 行列统计走 300ms 节流：正文每次变更都会触发，逐字算没必要。
        _throttle.Stop();
        _throttle.Start();
    }

    private void OnWebMessageReceived(string raw, string? source)
    {
        try
        {
            // WebSheetHost 上报的是 JSON/字符串两种形态都可能是原始包 —— 桥自己解析。
            if (!string.IsNullOrEmpty(raw)) _bridge?.Handle(Unwrap(raw));
        }
        catch (Exception ex)
        {
            AppLog.Warn("markdown", "桥接消息解析失败：" + ex.Message);
        }
    }

    /// <summary>WebSheetHost 把消息包成 JSON 对象上报；桥要的是原始字符串，这里剥回去。</summary>
    private static string Unwrap(string json)
    {
        // WebMessageAsJson 形如 "\"...\""（字符串再包一层 JSON）；字符串形态原样过。
        if (json.Length >= 2 && json[0] == '"' && json[^1] == '"')
        {
            try
            {
                return System.Text.Json.JsonSerializer.Deserialize<string>(json) ?? json;
            }
            catch { return json; }
        }
        return json;
    }

    private bool IsDarkNow() =>
        Root.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;

    // ── 文件 ────────────────────────────────────────────────────

    private async void Open_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;

            var files = await top.StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
            {
                Title = "打开 Markdown 文档",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new Avalonia.Platform.Storage.FilePickerFileType("Markdown 文档")
                        { Patterns = new[] { "*.md", "*.markdown", "*.txt" } },
                },
            });
            if (files.Count == 0) return;

            await OpenPathAsync(files[0].Path.LocalPath);
        }
        catch (Exception ex)
        {
            AppLog.Warn("markdown", "选择文件失败：" + ex.Message);
        }
    }

    private async Task OpenPathAsync(string path)
    {
        // 编辑器还没就绪：先记下路径，OnEditorReady 再走这里（别静默丢掉拖入/传入的文件）。
        if (_bridge is null)
        {
            _pendingPath = path;
            return;
        }

        try
        {
            var text = await File.ReadAllTextAsync(path);
            _filePath = path;
            _bridge.PushDocument(text, path);
            UpdateTitle();
        }
        catch (Exception ex)
        {
            AppLog.Warn("markdown", "打开文件失败：" + ex.Message);
        }
    }

    // ── 拖放打开（自上游 dv1.2.5 移植，上游 TypedownWindow.xaml.cs:109-111,652-668）──

    /// <summary>拖入的文件是不是本工具认的文稿类型（与「打开」对话框同一口径）。</summary>
    private static bool IsMarkdownPath(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(".md", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".markdown", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".txt", StringComparison.OrdinalIgnoreCase);
    }

    private void Root_DragOver(object? sender, DragEventArgs e)
    {
        var files = e.Data.GetFiles();
        if (files is null) return;

        foreach (var item in files)
        {
            if (item.TryGetLocalPath() is { } path && IsMarkdownPath(path))
            {
                e.DragEffects = DragDropEffects.Copy;
                return;
            }
        }

        e.DragEffects = DragDropEffects.None;
    }

    private async void Root_Drop(object? sender, DragEventArgs e)
    {
        try
        {
            var files = e.Data.GetFiles();
            if (files is null) return;

            foreach (var item in files)
            {
                var path = item.TryGetLocalPath();
                if (string.IsNullOrEmpty(path) || !IsMarkdownPath(path!)) continue;

                await OpenPathAsync(path!);
                return;
            }

            AppLog.Warn("markdown", "拖放的第一个文件不是 Markdown 文稿，已忽略");
        }
        catch (Exception ex)
        {
            AppLog.Warn("markdown", "拖放打开失败：" + ex.Message);
        }
    }

    private async void Save_Click(object? sender, RoutedEventArgs e) => await SaveAsync(false);

    private async void SaveAs_Click(object? sender, RoutedEventArgs e) => await SaveAsync(true);

    private async Task<bool> SaveAsync(bool saveAs)
    {
        if (_bridge is null) return false;

        var text = _bridge.Markdown;
        var target = _filePath;

        if (saveAs || string.IsNullOrEmpty(target))
        {
            try
            {
                var suggested = string.IsNullOrEmpty(_filePath)
                    ? "未命名"
                    : Path.GetFileNameWithoutExtension(_filePath);
                var top = TopLevel.GetTopLevel(this);
                if (top is null) return false;

                var file = await top.StorageProvider.SaveFilePickerAsync(
                    new Avalonia.Platform.Storage.FilePickerSaveOptions
                    {
                        Title = "保存 Markdown 文档",
                        SuggestedFileName = suggested,
                        DefaultExtension = "md",
                        FileTypeChoices = new[]
                        {
                            new Avalonia.Platform.Storage.FilePickerFileType("Markdown 文档")
                                { Patterns = new[] { "*.md" } },
                        },
                    });
                if (file is null) return false;
                target = file.Path.LocalPath;
            }
            catch (Exception ex)
            {
                AppLog.Warn("markdown", "选择保存位置失败：" + ex.Message);
                return false;
            }
        }

        try
        {
            // 编辑器内部用 \n，存盘统一成 CRLF，别的编辑器打开才不会并成一行。
            var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n");
            await File.WriteAllTextAsync(target!, normalized);
        }
        catch (Exception ex)
        {
            AppLog.Warn("markdown", "保存失败：" + ex.Message);
            return false;
        }

        _filePath = target;
        _bridge.ClearDirty();
        UpdateTitle();
        return true;
    }

    private async void OpenExternal_Click(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_filePath) || !File.Exists(_filePath)) return;

        try
        {
            await OpenUriAsync(new Uri(_filePath).AbsoluteUri);
        }
        catch (Exception ex)
        {
            AppLog.Warn("markdown", "用默认程序打开失败：" + ex.Message);
        }
    }

    private async Task OpenUriAsync(string uri)
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;
            await top.Launcher.LaunchUriAsync(new Uri(uri));
        }
        catch (Exception ex)
        {
            AppLog.Warn("markdown", "打开链接失败：" + ex.Message);
        }
    }

    // ── 导出 ────────────────────────────────────────────────────

    private async void ExportHtml_Click(object? sender, RoutedEventArgs e)
    {
        if (_bridge is null) return;

        try
        {
            var html = MarkdownExport.ToHtml(_bridge.Markdown, DocumentTitle);

            var target = await PickSaveAsync("导出 HTML", DocumentTitle, "网页", "html");
            if (string.IsNullOrEmpty(target)) return;

            await File.WriteAllTextAsync(target, html);
        }
        catch (Exception ex)
        {
            AppLog.Warn("markdown", "导出 HTML 失败：" + ex.Message);
        }
    }

    private async void ExportText_Click(object? sender, RoutedEventArgs e)
    {
        if (_bridge is null) return;

        try
        {
            var target = await PickSaveAsync("导出文本", DocumentTitle, "纯文本", "txt");
            if (string.IsNullOrEmpty(target)) return;

            await File.WriteAllTextAsync(target, _bridge.Markdown);
        }
        catch (Exception ex)
        {
            AppLog.Warn("markdown", "导出文本失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 导出 PDF（本机为 HTML）。2026-12 对齐上游 dv1.2.5 Typedown 的「导出 PDF」入口
    /// （上游 TypedownWindow.xaml.cs:430-470 走 WebView2 PrintToPdfAsync）。
    /// ⚠️ Win7 平台差异：打印通路不可靠（运行时止于 109、打印到文件依赖系统打印栈）→
    /// 与旧写作页 / 工作台同一降级：导出 HTML 并在状态栏写明，⛔ 不要静默失败。
    /// </summary>
    private async void ExportPdf_Click(object? sender, RoutedEventArgs e)
    {
        if (_bridge is null) return;

        try
        {
            var html = MarkdownExport.ToHtml(_bridge.Markdown, DocumentTitle);

            var target = await PickSaveAsync("导出 PDF（本机为 HTML）", DocumentTitle, "HTML 网页", "html");
            if (string.IsNullOrEmpty(target)) return;

            await File.WriteAllTextAsync(target, html);

            try { FileStatusText.Text = "已导出 HTML（PDF 需要打印内核，本机不可用）"; } catch { }
        }
        catch (Exception ex)
        {
            AppLog.Warn("markdown", "导出 PDF 失败：" + ex.Message);
        }
    }

    /// <summary>保存位置选择（本地惯例：TopLevel.StorageProvider.SaveFilePickerAsync）。</summary>
    private async Task<string?> PickSaveAsync(string title, string suggestedName, string typeName, string ext)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return null;

        var file = await top.StorageProvider.SaveFilePickerAsync(
            new Avalonia.Platform.Storage.FilePickerSaveOptions
            {
                Title = title,
                SuggestedFileName = suggestedName,
                DefaultExtension = ext,
                FileTypeChoices = new[]
                {
                    new Avalonia.Platform.Storage.FilePickerFileType(typeName)
                        { Patterns = new[] { $"*.{ext}" } },
                },
            });
        return file?.Path.LocalPath;
    }

    // ── 查找替换（浮层在宿主，匹配在编辑器） ────────────────────

    private void Find_Click(object? sender, RoutedEventArgs e)
    {
        FindBar.IsVisible = true;
        FindBox.Focus();
        FindBox.SelectAll();
        _bridge?.Send("SearchOpenChange", new { open = 1 });
    }

    private void FindClose_Click(object? sender, RoutedEventArgs e)
    {
        FindBar.IsVisible = false;
        _bridge?.Send("SearchOpenChange", new { open = 0 });
        FocusEditor();
    }

    private void FindBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            StepSearch("next");
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            FindClose_Click(sender, e);
            e.Handled = true;
        }
    }

    private void FindNext_Click(object? sender, RoutedEventArgs e) => StepSearch("next");

    private void FindPrev_Click(object? sender, RoutedEventArgs e) => StepSearch("prev");

    private void StepSearch(string action)
    {
        if (_bridge is null) return;

        PushSearch();
        _bridge.Send("Find", new { action });
    }

    /// <summary>把查找词与选项推给编辑器。选项先固定为默认：区分大小写 / 整词 / 正则都不开。</summary>
    private void PushSearch()
    {
        _bridge?.Send("Search", new
        {
            value = FindBox.Text,
            opt = new
            {
                searchIsCaseSensitive = false,
                searchIsWholeWord = false,
                searchIsRegexp = false,
            },
        });
    }

    private void Replace_Click(object? sender, RoutedEventArgs e) => DoReplace(true);

    private void ReplaceAll_Click(object? sender, RoutedEventArgs e) => DoReplace(false);

    private void DoReplace(bool single)
    {
        if (_bridge is null || string.IsNullOrEmpty(FindBox.Text)) return;

        _bridge.Send("Replace", new
        {
            searchValue = FindBox.Text,
            value = ReplaceBox.Text,
            opt = new
            {
                isSingle = single,
                searchIsCaseSensitive = false,
                searchIsWholeWord = false,
                searchIsRegexp = false,
            },
        });
    }

    private void FocusEditor()
    {
        try
        {
            _ = _web?.Core?.ExecuteScriptAsync(
                "document.querySelector('.muya-editor')?.focus()");
        }
        catch { }
    }

    // ── 复制 ────────────────────────────────────────────────────

    private async void CopyPlain_Click(object? sender, RoutedEventArgs e)
    {
        if (_bridge is null) return;

        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null) return;
            await clipboard.SetTextAsync(_bridge.Markdown);
        }
        catch (Exception ex)
        {
            AppLog.Warn("markdown", "复制纯文本失败：" + ex.Message);
        }
    }

    // ── 视图模式（都由编辑器前端实现，宿主只发设置） ────────────

    private bool _sourceMode;
    private bool _focusMode;
    private bool _typewriterMode;
    private bool _fullScreen;

    private void View_Click(object? sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        menu.Items.Add(FormatToggle("源码模式", _sourceMode, v => { _sourceMode = v; _bridge?.Send("SettingsChanged", new { sourceCode = v }); }));
        menu.Items.Add(FormatToggle("专注模式", _focusMode, v => { _focusMode = v; _bridge?.Send("SettingsChanged", new { focusMode = v }); }));
        menu.Items.Add(FormatToggle("打字机模式", _typewriterMode, v => { _typewriterMode = v; _bridge?.Send("SettingsChanged", new { typewriter = v }); }));
        menu.Items.Add(new Avalonia.Controls.Separator());
        menu.Items.Add(FormatToggle("全屏", _fullScreen, v => { _fullScreen = v; ApplyFullScreen(v); }));
        menu.Placement = PlacementMode.Bottom;
        menu.ShowAt(ViewButton);
    }

    /// <summary>带勾选态的菜单项：本地用 Avalonia MenuItem，勾选态画在标题前（Avalonia 无 ToggleMenuFlyoutItem 的渲染等价物，PORTING.md 有记录）。</summary>
    private static MenuItem FormatToggle(string text, bool isOn, Action<bool> onChange)
    {
        var item = new MenuItem { Header = (isOn ? "✓ " : "　 ") + text };
        item.Click += (_, _) =>
        {
            var next = !isOn;
            item.Header = (next ? "✓ " : "　 ") + text;
            onChange(next);
        };
        return item;
    }

    private void ApplyFullScreen(bool on)
    {
        try { WindowState = on ? WindowState.FullScreen : WindowState.Normal; }
        catch (Exception ex) { AppLog.Warn("markdown", "切换全屏失败：" + ex.Message); }
    }

    private void More_Click(object? sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        var saveAs = new MenuItem { Header = "另存为" };
        saveAs.Click += (_, _) => _ = SaveAsync(true);
        menu.Items.Add(saveAs);
        var copy = new MenuItem { Header = "复制纯文本" };
        copy.Click += (_, _) => CopyPlain_Click(sender, e);
        menu.Items.Add(copy);
        menu.Items.Add(new Avalonia.Controls.Separator());
        var expText = new MenuItem { Header = "导出文本" };
        expText.Click += (_, _) => ExportText_Click(sender, e);
        menu.Items.Add(expText);
        var expHtml = new MenuItem { Header = "导出 HTML" };
        expHtml.Click += (_, _) => ExportHtml_Click(sender, e);
        menu.Items.Add(expHtml);
        // 与上游「导出 PDF」同位（本机降级为 HTML，提示见 ExportPdf_Click）。
        var expPdf = new MenuItem { Header = "导出 PDF（本机为 HTML）" };
        expPdf.Click += (_, _) => ExportPdf_Click(sender, e);
        menu.Items.Add(expPdf);
        menu.Items.Add(new Avalonia.Controls.Separator());
        var openExt = new MenuItem { Header = "用默认程序打开" };
        openExt.Click += (_, _) => OpenExternal_Click(sender, e);
        menu.Items.Add(openExt);
        menu.Placement = PlacementMode.Bottom;
        menu.ShowAt(MoreButton);
    }

    // ── 窗口 ────────────────────────────────────────────────────

    private string DocumentTitle =>
        string.IsNullOrEmpty(_filePath) ? "未命名" : Path.GetFileNameWithoutExtension(_filePath);

    private void UpdateTitle()
    {
        var name = string.IsNullOrEmpty(_filePath) ? "未命名" : Path.GetFileName(_filePath);
        var dirty = _bridge?.IsDirty == true ? " •" : "";
        var title = $"{name}{dirty} — Markdown 文档";

        TitleText.Text = title;
        Title = title;

        FileStatusText.Text = name + (_bridge?.IsDirty == true ? " · 未保存" : "");
    }

    private void UpdateStatus()
    {
        if (_bridge is null) return;

        var text = _bridge.Markdown;
        var lines = text.Length == 0 ? 0 : text.Split('\n').Length;

        var chars = 0;
        foreach (var ch in text)
            if (!char.IsWhiteSpace(ch)) chars++;

        StatusText.Text = $"{lines} 行 · {chars} 字";
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_webClosing || _allowClose || _bridge?.IsDirty != true || _confirming) return;

        // 先拦下来，问完再决定要不要真的关
        e.Cancel = true;
        _confirming = true;

        try
        {
            var dialog = new FluentAvalonia.UI.Controls.ContentDialog
            {
                Title = "尚未保存",
                Content = "文档有未保存的改动。",
                PrimaryButtonText = "保存",
                SecondaryButtonText = "不保存",
                CloseButtonText = "关闭",
                DefaultButton = FluentAvalonia.UI.Controls.ContentDialogButton.Primary,
            };

            var result = await dialog.ShowAsync();

            // 点「关闭」返回 None ＝ 撤销这次关闭，什么都不做。
            if (result == FluentAvalonia.UI.Controls.ContentDialogResult.None) return;

            if (result == FluentAvalonia.UI.Controls.ContentDialogResult.Primary && !await SaveAsync(false)) return;

            _allowClose = true;
            _webClosing = true;
            Close();
        }
        catch (Exception ex)
        {
            AppLog.Exception("markdown", ex, "关闭窗口前确认未保存修改");
        }
        finally
        {
            _confirming = false;
        }
    }

    private void CloseWeb(string reason)
    {
        var web = _web;
        _web = null;
        _bridge = null;

        if (web is null) return;
        try { web.Dispose(); } catch { }
        AppLog.Step("markdown", $"网页编辑器已释放（{reason}）");
    }

    // 尺寸与定位照本地 MarkdownWindow 的惯例。
    private void SizeToDefault()
    {
        try
        {
            var work = Screens.Primary?.WorkingArea;
            if (work is null) return;

            var scale = RenderScaling > 0 ? RenderScaling : 1.0;
            var maxW = work.Value.Width / scale - 40;
            var maxH = work.Value.Height / scale - 60;

            var w = Math.Clamp(1080, MinWidth, Math.Max(MinWidth, maxW));
            var h = Math.Clamp(780, MinHeight, Math.Max(MinHeight, maxH));

            ClientSize = new Size(w, h);
        }
        catch (Exception ex)
        {
            AppLog.Catch("markdown", "设置窗口尺寸", ex);
        }
    }

    private void CenterOnScreen()
    {
        try
        {
            var work = Screens.Primary?.WorkingArea;
            if (work is null) return;

            var scale = RenderScaling > 0 ? RenderScaling : 1.0;
            var pw = (int)Math.Round(ClientSize.Width * scale);
            var ph = (int)Math.Round(ClientSize.Height * scale);

            Position = new PixelPoint(
                work.Value.X + Math.Max(0, (work.Value.Width - pw) / 2),
                work.Value.Y + Math.Max(0, (work.Value.Height - ph) / 2));
        }
        catch (Exception ex)
        {
            AppLog.Catch("markdown", "定位新版写作窗口", ex, Core.LogLevel.Debug);
        }
    }

    private void CaptionClose_Click(object? sender, RoutedEventArgs e)
    {
        try { Close(); } catch { }
    }

    /// <summary>窗口布局变了，子窗口跟着 Host 边框重摆（物理像素）。</summary>
    protected override void OnResized(WindowResizedEventArgs e)
    {
        base.OnResized(e);
        Reposition();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        Reposition();
    }

    private void Reposition()
    {
        if (_web is null || !_web.IsReady) return;

        try
        {
            // Host 边框相对窗口客户的坐标 + 窗口在屏幕上的位置，换算成物理像素给子窗口。
            var origin = Host.TranslatePoint(new Point(0, 0), this);
            if (origin is not { } p) return;

            var scale = RenderScaling > 0 ? RenderScaling : 1.0;
            var px = Position;
            var x = px.X + (int)Math.Round(p.X * scale);
            var y = px.Y + (int)Math.Round(p.Y * scale);
            var w = (int)Math.Round(Host.Bounds.Width * scale);
            var h = (int)Math.Round(Host.Bounds.Height * scale);

            _web.ShowAt(x, y, w, h, scale);
        }
        catch { /* 摆不上去就当作没显示 */ }
    }
}
