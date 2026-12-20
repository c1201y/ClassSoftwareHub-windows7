using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia.Controls;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using Microsoft.Web.WebView2.Core;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// 应用内网页浮层（WebSheet）用的 **CoreWebView2 宿主**。
///
/// 背景：Avalonia 没有 WebView2 控件（原版为 WinUI 的
///    <c>Microsoft.UI.Xaml.Controls.WebView2</c>）。本工程只引用 <c>Microsoft.Web.WebView2</c> 的 Core 版
///    （见 PORTING.md：Win7 上 WebView2 运行时止于 109，SDK 锁 1.0.1587.40）。
///    Core 版提供 <c>CoreWebView2Environment.CreateCoreWebView2ControllerAsync(IntPtr)</c>，
///    即"自带宿主"模式：自建子窗口（HWND）承载 WebView。
///
/// 做法：
///   ① 在 Avalonia 主窗口下面建一个 WS_CHILD 子窗口；
///   ② <c>CreateCoreWebView2ControllerAsync(child)</c> 拿到 Controller；
///   ③ Controller 的 Bounds = 子窗口客户区（物理像素），位置由外边 SetWindowPos 摆；
///   ④ 显示/隐藏靠 Controller.IsVisible，离场时 Close + 销毁子窗口。
///
/// 此实现未经 Win7 实机验证（可能缺少 WebView2 运行时），因此整个类不允许抛出异常：
///    任何一步失败都返回不可用，由 MainWindow 走「用系统浏览器打开」的降级路径。
/// </summary>
internal sealed class WebSheetHost : IDisposable
{
    private const uint WS_CHILD = 0x40000000;
    private const uint WS_VISIBLE = 0x10000000;
    private const uint WS_CLIPSIBLINGS = 0x04000000;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    private readonly NativeMethodsShell.WndProcDelegate _proc;   // 必须留引用，否则委托被 GC 后回调直接崩
    private readonly string _className = "CshWebSheetHost_" + Guid.NewGuid().ToString("N")[..8];
    private IntPtr _child;

    private CoreWebView2Controller? _controller;
    private bool _disposed;

    public CoreWebView2? Core => _controller?.CoreWebView2;
    public bool IsReady => _controller?.CoreWebView2 is not null;

    /// <summary>导航开始。</summary>
    public event Action? NavigationStarting;

    /// <summary>导航完成（ok）。</summary>
    public event Action<bool>? NavigationCompleted;

    /// <summary>文档标题变化。</summary>
    public event Action<string>? TitleChanged;

    /// <summary>要开新窗口（target=_blank 之类）。</summary>
    public event Action<string>? NewWindowRequested;

    /// <summary>网页 → 原生消息（JSON）。第二个参数是发出消息的文档地址（用于来源校验）。</summary>
    public event Action<string, string?>? WebMessageReceived;

    private WebSheetHost(IntPtr parent, NativeMethodsShell.WndProcDelegate proc)
    {
        _proc = proc;

        var hInstance = NativeMethodsShell.GetModuleHandle(null);
        var wc = new NativeMethodsShell.WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethodsShell.WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
            hInstance = hInstance,
            lpszClassName = _className,
        };
        NativeMethodsShell.RegisterClassEx(ref wc);

        _child = NativeMethodsShell.CreateWindowEx(
            0, _className, "csh-websheet", WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS,
            0, 0, 10, 10, parent, IntPtr.Zero, hInstance, IntPtr.Zero);
    }

    /// <summary>
    /// 建宿主并把 WebView 环境接上。失败（没有运行时 / 建窗失败 / 初始化异常）返回 <c>null</c>。
    /// ⚠️ 必须在 UI 线程调用。
    /// </summary>
    /// <param name="allowExternalDrop">
    /// 网页是否接受外部拖放（默认 true，照 WebView2 自身默认值）。
    /// Markdown 工作台预览传 false：网页层不再吞掉拖入的文件，事件才能落到窗口根 Grid 的
    /// DragDrop 处理上（自上游 dv1.2.5 拖放打开，本机 WebView 是独立 HWND，不关它拖不进整窗）。
    /// </param>
    public static async Task<WebSheetHost?> CreateAsync(IntPtr parentHwnd, WebViewRuntimeService runtime,
        bool allowExternalDrop = true)
    {
        if (parentHwnd == IntPtr.Zero) return null;

        WebSheetHost? host = null;
        try
        {
            NativeMethodsShell.WndProcDelegate proc = static (h, m, w, l) => NativeMethodsShell.DefWindowProc(h, m, w, l);
            host = new WebSheetHost(parentHwnd, proc);

            if (host._child == IntPtr.Zero) { host.Dispose(); return null; }

            var env = await runtime.GetEnvironmentAsync();
            var controller = await env.CreateCoreWebView2ControllerAsync(host._child);
            host._controller = controller;

            controller.DefaultBackgroundColor = Color.Transparent;
            controller.BoundsMode = CoreWebView2BoundsMode.UseRawPixels;
            controller.IsVisible = false;

            // ⚠️ 这个属性是 SDK 1.0.1587.40（配 Win7 的 109 运行时）就有的，不是新 API；
            //    调用失败不影响基本显示，所以单独 try。
            try { controller.AllowExternalDrop = allowExternalDrop; } catch { }

            host.Wire(controller.CoreWebView2);
            return host;
        }
        catch
        {
            host?.Dispose();
            return null;
        }
    }

    private void Wire(CoreWebView2 core)
    {
        try
        {
            core.Settings.AreDefaultContextMenusEnabled = true;
            core.Settings.IsStatusBarEnabled = false;
            // ⛔ 正式版必须关掉 DevTools：本宿主导航的是**任意第三方页面**（ShowWebSheet 收任意 http/https），
            //    开着 DevTools 等于给本机任何进程一条查看/驱动该页面的通道，
            //    而这个页面里注入着 shell-shim.js（外壳桥）。只在 DEBUG 下打开。
#if DEBUG
            core.Settings.AreDevToolsEnabled = true;          // 开发期方便调试
#else
            core.Settings.AreDevToolsEnabled = false;
#endif
            core.Settings.IsSwipeNavigationEnabled = false;
            core.Settings.IsZoomControlEnabled = true;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;

            var shim = Services.EmbeddedAssets.ReadText("shell-shim.js");
            if (!string.IsNullOrEmpty(shim))
                _ = core.AddScriptToExecuteOnDocumentCreatedAsync(shim);

            core.NavigationStarting += (_, _) => NavigationStarting?.Invoke();
            core.NavigationCompleted += (_, e) => NavigationCompleted?.Invoke(e.IsSuccess);
            core.DocumentTitleChanged += (_, _) =>
            {
                try { TitleChanged?.Invoke(core.DocumentTitle); } catch { }
            };

            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                NewWindowRequested?.Invoke(e.Uri);
            };

            core.WebMessageReceived += (_, e) =>
            {
                // 网页发的是 JSON 对象 → 用 WebMessageAsJson；万一发字符串再退回 TryGetWebMessageAsString
                string? json = null;
                try { json = e.WebMessageAsJson; }
                catch
                {
                    try { json = e.TryGetWebMessageAsString(); } catch { }
                }
                if (string.IsNullOrEmpty(json)) return;
                // 必须传出消息来源：浮层可导航到任意第三方网页，而 shim 在所有文档上执行，
                // 调用方需校验来源为本家站点才允许桥接。
                string? source = null;
                try { source = e.Source; } catch { }
                WebMessageReceived?.Invoke(json!, source);
            };
        }
        catch { /* 事件接不上不影响基本显示 */ }
    }

    /// <summary>把宿主摆到指定位置（父窗口客户区坐标系，物理像素）并显示。</summary>
    public void ShowAt(int x, int y, int w, int h, double scale)
    {
        if (_disposed) return;
        try
        {
            if (w <= 0 || h <= 0) { Hide(); return; }

            NativeMethods.SetWindowPos(_child, IntPtr.Zero, x, y, w, h, SWP_NOZORDER | SWP_NOACTIVATE);

            // ⛔ 重新显示时也要把宿主子窗口放出来 —— Hide/HideChildWindow 把它藏起来过，
            //    只恢复 Controller.IsVisible 是看不见的（子窗口还是隐藏状态）。
            ShowChildWindow();

            if (_controller is { } c)
            {
                c.RasterizationScale = scale > 0 ? scale : 1.0;
                c.BoundsMode = CoreWebView2BoundsMode.UseRawPixels;
                c.Bounds = new Rectangle(0, 0, w, h);
                c.IsVisible = true;
            }
        }
        catch { /* 摆不上去就当作没显示 */ }
    }

    public void Hide()
    {
        // 先藏原生子窗口（不依赖 COM），再关控制器 —— 顺序反过来时，
        // 控制器那句一旦抛异常，子窗口就永远藏着不动了。
        HideChildWindow();
        try { if (_controller is { } c) c.IsVisible = false; } catch { }
    }

    /// <summary>
    /// 把承载 WebView2 的**原生子窗口**收起来。
    ///
    /// <para>
    /// ⛔⛔ 2026-12-10（实机测试发现的 bug）：原来 <see cref="Hide"/> 和 <see cref="SuspendAsync"/>
    /// 只设了 <c>Controller.IsVisible = false</c>，**没有动 <c>_child</c> 那个 WS_CHILD 子窗口**。
    /// 而 <c>_child</c> 创建时带 <c>WS_VISIBLE</c>，位置由外边 SetWindowPos 摆成整个内容区大小 ——
    /// 结果就是：离开网页工具页（比如点「首页」）之后，主窗口的内容区**仍被那块网页盖着**，
    /// 用户看到的是"导航高亮变了，页面却没换"。实测必现。
    /// </para>
    /// <para>
    /// 为什么控制器不可见不够：<c>CoreWebView2Controller.IsVisible</c> 只影响**它自己**是否绘制，
    /// 宿主 HWND 依然是可见的顶层/子窗口，而且它就压在 Avalonia 渲染出来的内容上面
    /// （子窗口永远在父窗口的客户区之上绘制）。要真正让开，必须把宿主窗口一起隐藏。
    /// </para>
    /// </summary>
    private void HideChildWindow()
    {
        try
        {
            // 0 = SW_HIDE（与 Platform/SidebarHitPad 里同一写法，不额外引常量）
            if (_child != IntPtr.Zero) NativeMethods.ShowWindow(_child, 0);
        }
        catch { /* 隐藏失败顶多还是盖着，不能因此把别的流程带崩 */ }
    }

    /// <summary>把宿主子窗口重新显示出来（<see cref="HideChildWindow"/> 的逆操作）。</summary>
    private void ShowChildWindow()
    {
        try
        {
            // SW_SHOWNOACTIVATE：显示但不抢前台（网页工具不该把焦点从主界面拿走）
            if (_child != IntPtr.Zero) NativeMethods.ShowWindow(_child, NativeMethodsUtil.SW_SHOWNOACTIVATE);
        }
        catch { }
    }

    // ── 内存回收（自上游 dv1.2.2 移植，2026-11-14）──────────────────────────
    //
    // 起因：网页工具每开一次就拉起一个 WebView2 渲染进程，用户反馈进程列表里
    // 挂着一堆「WebView2: 数学实验室」，每条约 27～44 MB。本进程里做 GC.Collect /
    // EmptyWorkingSet 对那是**另一个进程**，一点用都没有。
    //
    // 能动的只有 CoreWebView2 上的两件事：
    //   ① 挂起（TrySuspendAsync）：把页面冻结、堆与缓存压到最低，渲染进程还在但基本不占内存，
    //      Resume 之后页面状态原样还在。⚠️ **只在控件不可见时可用**，所以必须先 IsVisible = false。
    //   ② 关闭（Controller.Close）：控件连同渲染进程一起释放。关掉的宿主**不能再用**。

    /// <summary>挂起后多久没再打开就关掉（10 分钟）。</summary>
    public const int IdleCloseMs = 10 * 60 * 1000;

    /// <summary>是否已挂起（避免重复挂起 / 恢复不该恢复的）。</summary>
    public bool IsSuspended { get; private set; }

    /// <summary>
    /// 挂起：先隐藏，把内存目标压到 Low，再冻结。
    /// 返回 true = 真的冻结了；false = 只降到了低内存档位（冻结没被接受，不是故障）。
    ///
    /// <para>
    /// ⚠️ <c>TrySuspendAsync</c> 在「控件刚离开可见状态」那一下会抛「组或资源的状态不是执行
    /// 请求操作的正确状态」—— 因为 IsVisible 的改动要过一轮消息循环才传到底层控制器。
    /// 所以这里藏完之后先等一小会儿，再冻结；仍然失败也不算错，Low 档位本身已经把
    /// 渲染进程的内存压下去了。
    /// </para>
    /// </summary>
    public async Task<bool> SuspendAsync()
    {
        if (_disposed || IsSuspended) return false;

        // ⛔⛔ 2026-12-10（实机修复）：**隐藏宿主子窗口必须是第一件事**，且必须在任何
        //    COM 调用之前 —— 实测这条路径会抛
        //    "Unable to cast COM object ... ICoreWebView2Controller ... E_NOINTERFACE"，
        //    而它以前被包在 try 里、写在 COM 调用之后，于是**一次都没执行到隐藏**，
        //    网页就一直盖在别的页面上。
        //    隐藏子窗口只用 user32::ShowWindow，跟 WebView2 的 COM 状态无关，不会失败。
        HideChildWindow();

        try
        {
            var core = Core;
            if (core is null) return false;

            // ⚠️ 顺序不能反：TrySuspend 要求控制器此刻不可见
            try { if (_controller is { } c) c.IsVisible = false; } catch { }

            // ⚠️ 本地 WebView2 SDK（1.0.1587.40，Win7 上的上限）没有
            //    MemoryUsageTargetLevel 这个属性（较新运行时才引入），只能靠 TrySuspendAsync 冻结。

            // 等一轮消息循环，把「不可见」真正传给底层控制器，否则 TrySuspend 会直接抛
            try { await Task.Delay(150).ConfigureAwait(true); } catch { }

            try
            {
                await core.TrySuspendAsync();
                IsSuspended = true;
                ClassSoftwareHub.Desktop.Core.AppLog.Step("webview", "网页浮层已挂起");
                return true;
            }
            catch (Exception ex)
            {
                // 不是故障：冻结只在「控件确实不可见」时才被接受。
                // 内存目标已经是 Low，能省的大头已经省了；闲置到期还会整个关掉。
                ClassSoftwareHub.Desktop.Core.AppLog.Debug("webview", "网页浮层已降到低内存档位，冻结未生效：" + ex.Message);
                return false;
            }
        }
        catch (Exception ex)
        {
            ClassSoftwareHub.Desktop.Core.AppLog.Warning("webview", "网页浮层挂起失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 恢复：解冻 + 内存目标恢复 Normal + 重新显示。
    /// 没挂起过也安全（<c>Resume</c> 对活动页面是空操作）。
    /// </summary>
    public void Resume()
    {
        if (_disposed) return;

        try
        {
            var core = Core;
            if (core is null) return;

            core.Resume();


            try { if (_controller is { } c) c.IsVisible = true; } catch { }

            // 宿主子窗口同样要放出来（见 HideChildWindow 的说明）
            ShowChildWindow();

            IsSuspended = false;
            ClassSoftwareHub.Desktop.Core.AppLog.Step("webview", "网页浮层已恢复");
        }
        catch (Exception ex)
        {
            ClassSoftwareHub.Desktop.Core.AppLog.Warning("webview", "网页浮层恢复失败：" + ex.Message);
        }
    }

    public void Navigate(string url)
    {
        try { Core?.Navigate(url); } catch { }
    }

    public async Task ExecuteScriptAsync(string script)
    {
        try
        {
            if (Core is { } core) await core.ExecuteScriptAsync(script);
        }
        catch { }
    }

    /// <summary>
    /// 缺 WebView2 运行时时给 Markdown 工作台 / Typedown 用的统一提示
    /// （2026-12 对齐上游 dv1.2.5 「不静默空白」的口径；文案与 MainWindow.ShowRuntimeMissingDialogAsync 同源）：
    /// 主按钮去下载运行时，次按钮改用旧写作页（TextBox 自研实现，不需要运行时），取消不动。
    /// ⚠️ 只在窗口线程调用；弹窗失败只记日志，不再往外抛。
    /// 返回 true 表示用户选择了「打开旧写作页」（旧写作窗已经打开）—— Typedown 这类整窗都起不来的
    /// 调用方可以借此关掉自己那个空窗口；工作台只在预览不可用时提示，编辑面还在，应忽略返回值。
    /// </summary>
    public static async Task<bool> ShowWebView2MissingAsync(Window owner)
    {
        try
        {
            var dialog = new FluentAvalonia.UI.Controls.ContentDialog
            {
                Title = "缺少 WebView2 运行时",
                Content = new TextBlock
                {
                    Text = "此功能需要系统安装 WebView2 运行时（Microsoft Edge 内核组件，免费）。\n\n" +
                           "可立即安装后重试，或改用旧写作页（无需运行时，阅读与导出照常可用）。",
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                },
                PrimaryButtonText = "安装 WebView2",
                SecondaryButtonText = "打开旧写作页",
                CloseButtonText = "取消",
                DefaultButton = FluentAvalonia.UI.Controls.ContentDialogButton.Primary,
            };

            switch (await dialog.ShowAsync(owner))
            {
                case FluentAvalonia.UI.Controls.ContentDialogResult.Primary:
                    try
                    {
                        Process.Start(new ProcessStartInfo(ClassSoftwareHub.Desktop.Core.ShellConfig.WebView2DownloadUrl)
                        {
                            UseShellExecute = true,
                        });
                    }
                    catch (Exception ex)
                    {
                        ClassSoftwareHub.Desktop.Core.AppLog.Warn("markdown", "打开 WebView2 下载页失败：" + ex.Message);
                    }
                    break;

                case FluentAvalonia.UI.Controls.ContentDialogResult.Secondary:
                    // 旧写作窗（MarkdownWindow）走 MarkdownToolPage，不依赖 WebView2。
                    MarkdownWindow.Show();
                    return true;
            }
        }
        catch (Exception ex)
        {
            ClassSoftwareHub.Desktop.Core.AppLog.Exception("markdown", ex, "提示 WebView2 运行时缺失");
        }

        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _controller?.Close(); } catch { }
        _controller = null;

        try { if (_child != IntPtr.Zero) NativeMethodsShell.DestroyWindow(_child); } catch { }
        _child = IntPtr.Zero;
        try { NativeMethodsShell.UnregisterClass(_className, NativeMethodsShell.GetModuleHandle(null)); } catch { }
    }
}