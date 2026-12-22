using System;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Platform;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Platform;

/// <summary>
/// Win7 系统 DPI 缩放补齐（「文字发虚 / 缩放和系统不一致」的根因修复）。
///
/// <para>
/// 现象：Win7 上把显示缩放设成 125%/150% 后，本程序整个界面（文字、图标、卡片、侧边栏）
///     仍按 100% 物理像素渲染，和系统里其它程序的字号对不上；字被系统放大显示时看着不清楚。
/// </para>
///
/// <para>
/// 根因：Avalonia 11.2.8 的 Win32 后端只在
///     <c>ShCoreAvailable &amp;&amp; Win32Platform.WindowsVersion &gt;= Windows8_1</c>
///     时用 <c>GetDpiForMonitor</c> 初始化 WindowImpl._scaling；Win7 上 shcore.dll 不存在，
///     且 WM_DPICHANGED 是 Win8.1+ 才有的消息，因此 RenderScaling 永远是 1.0，
///     不管系统 DPI 是多少。而进程本身通过 manifest(dpiAware=true/pm)+Avalonia 的
///     SetProcessDPIAware() 又是系统 DPI 感知的，Windows 不会对它做位图拉伸 —— 结果就是
///     界面按 96 DPI 画出来，和其它 125%/150% 的程序整个差一档。
/// </para>
///
/// <para>
/// 处理：Win7 上从 GDI 读系统 DPI（GetDeviceCaps(LOGPIXELSX)，Win2000+），
///     把 Screen.Scaling 与每扇窗口（含 PopupRoot 弹层）的 Avalonia WindowImpl
///     私有字段 _scaling/_dpi 改成系统缩放，并触发 ScalingChanged 让布局/渲染按新缩放重算。
///     Win10+ 完全不动（Avalonia 自己支持，而且那里还要支持每显示器不同缩放）。
/// </para>
///
/// ⚠️ 这是针对 Avalonia 11.2.8 的兼容补丁：字段名是 Avalonia 内部实现细节，
///    升级 Avalonia 后必须复核。任何反射失败都只记日志、退回 1.0，不影响启动。
/// </summary>
internal static class Win7Dpi
{
    private static readonly object Gate = new();
    private static bool _installed;
    private static double _scale = 1.0;
    private static bool _enabled;

    // Avalonia.Win32.WindowImpl 的私有字段（11.2.8）
    private const string ScalingField = "_scaling";
    private const string DpiField = "_dpi";

    /// <summary>当前生效的 Win7 缩放（1.0 = 未启用/100%）。</summary>
    internal static double Scale { get { lock (Gate) return _scale; } }

    /// <summary>是否真的对窗口动过缩放。</summary>
    internal static bool Enabled { get { lock (Gate) return _enabled; } }

    /// <summary>
    /// 在 App 初始化早期调用一次（必须在第一扇窗口创建之前）。
    /// </summary>
    internal static void Install()
    {
        lock (Gate)
        {
            if (_installed) return;
            _installed = true;
        }

        // Win10+ 由 Avalonia 自己处理 DPI；这里只管 Win7。
        // 注意用真实内核版本（OsInfo.Version）而不是 IsWindows7 —— 后者含 --simulate-win7，
        // 开发机上模拟 Win7 分支时不该把真实 Win10 的 DPI 链路改掉。
        var raw = OsInfo.Version;
        if (!(raw.Major == 6 && raw.Minor == 1))
        {
            AppLog.Info("dpi", "Win7 DPI 补齐｜跳过（当前内核 " + raw + "）");
            return;
        }

        var dpi = ReadSystemDpi();
        if (dpi <= 96)
        {
            AppLog.Info("dpi", "Win7 DPI 补齐｜系统 DPI=" + dpi + "（100% 或读不到），无需补齐");
            return;
        }

        var scale = dpi / 96.0;
        lock (Gate)
        {
            _scale = scale;
            _enabled = true;
        }

        AppLog.Info("dpi", $"Win7 DPI 补齐｜系统 DPI={dpi}｜缩放={scale:0.##}（Avalonia 在 Win7 上固定报 100%）");

        // 先补屏幕：主窗口构造期会按 Screens.Primary.Scaling 夹窗口尺寸，晚补会把窗口算大一档
        ApplyScreens(scale);

        try
        {
            Window.WindowOpenedEvent.AddClassHandler<Window>((w, _) => Apply(w, "Window"));
            AppLog.Info("dpi", "Win7 DPI 补齐｜已挂 WindowOpenedEvent，逐窗补齐缩放");
        }
        catch (Exception ex)
        {
            AppLog.Catch("dpi", "注册 Win7 DPI 窗口钩子", ex, LogLevel.Warning);
        }

        // 弹层（下拉菜单 / Flyout / ToolTip）是独立顶层窗口（PopupRoot），不走 WindowOpenedEvent，
        // 不补的话弹层字号会小一档。PopupSurfaceFix 用的也是这条 IsVisible 钩子。
        try
        {
            Visual.IsVisibleProperty.Changed.AddClassHandler<PopupRoot, bool>((root, e) =>
            {
                if (e.GetNewValue<bool>()) Apply(root, "PopupRoot");
            });
            AppLog.Info("dpi", "Win7 DPI 补齐｜已挂 PopupRoot 可见钩子");
        }
        catch (Exception ex)
        {
            AppLog.Catch("dpi", "注册 Win7 DPI 弹层钩子", ex, LogLevel.Warning);
        }
    }

    /// <summary>
    /// 把 Avalonia 缓存的 Screen.Scaling 改成系统缩放。
    /// 不补的话 Screens.Primary.Scaling 仍是 1.0，主窗口夹尺寸/贴边都会按错的比例算。
    /// </summary>
    private static void ApplyScreens(double scale)
    {
        try
        {
            // ⚠️ AvaloniaLocator.Current 在 NuGet 的 ref 程序集里被裁掉了（编译期不可见），
            //    只能像 Program.cs 注册 CompositionOptions 那样走反射。
            var locatorType = typeof(Avalonia.Media.Color).Assembly
                .GetType("Avalonia.AvaloniaLocator", throwOnError: true)!;
            var locator = locatorType.InvokeMember("Current",
                BindingFlags.Public | BindingFlags.Static | BindingFlags.GetProperty,
                null, null, Array.Empty<object>());
            var screenImpl = locator?.GetType().GetMethod("GetService")
                ?.Invoke(locator, new object?[] { typeof(IScreenImpl) }) as IScreenImpl;

            if (screenImpl is null)
            {
                AppLog.Info("dpi", "Win7 DPI 补齐｜拿不到 IScreenImpl，屏幕缩放未补");
                return;
            }

            var prop = typeof(Screen).GetProperty("Scaling");
            var setter = prop?.GetSetMethod(nonPublic: true);
            if (setter is null)
            {
                AppLog.Warn("dpi", "Win7 DPI 补齐｜Screen.Scaling 不可写（Avalonia 版本变化？）");
                return;
            }

            // ⚠️ IScreenImpl.AllScreens 在 ref 程序集里不可见（PrivateApi），同样走反射取。
            var allScreens = typeof(IScreenImpl)
                .GetProperty("AllScreens", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.GetValue(screenImpl) as System.Collections.IEnumerable;
            if (allScreens is null)
            {
                AppLog.Info("dpi", "Win7 DPI 补齐｜IScreenImpl.AllScreens 取不到，屏幕缩放未补");
                return;
            }

            var count = 0;
            foreach (var screen in allScreens)
            {
                if (screen is not Screen s) continue;
                setter.Invoke(s, new object[] { scale });
                count++;
            }

            AppLog.Info("dpi", $"Win7 DPI 补齐｜屏幕缩放已补｜数量={count}｜Scaling={scale:0.##}");
        }
        catch (Exception ex)
        {
            AppLog.Catch("dpi", "补齐屏幕缩放", ex, LogLevel.Warning);
        }
    }

    /// <summary>
    /// 读系统 DPI。Win7 没有 GetDpiForSystem；用桌面 DC 的 LOGPIXELSX（Win2000+）。
    /// </summary>
    private static int ReadSystemDpi()
    {
        var hdc = IntPtr.Zero;
        try
        {
            hdc = NativeMethods.GetDC(IntPtr.Zero);
            if (hdc == IntPtr.Zero) return 0;
            return NativeMethodsEx.GetDeviceCaps(hdc, NativeMethodsEx.LOGPIXELSX);
        }
        catch (Exception ex)
        {
            AppLog.Catch("dpi", "读 Win7 系统 DPI", ex, LogLevel.Debug);
            return 0;
        }
        finally
        {
            if (hdc != IntPtr.Zero)
            {
                try { NativeMethods.ReleaseDC(IntPtr.Zero, hdc); } catch { }
            }
        }
    }

    /// <summary>
    /// 对一扇窗口 / 弹层应用缩放，并把它当前的客户端尺寸同步进 Avalonia 的布局。
    ///
    /// <para>
    /// ⚠️ 为什么还要 Resized：我们在 ShowCore 的 <c>WindowOpenedEvent</c> 里改缩放时，
    ///    Avalonia 的 TopLevel.ClientSize 还是**按旧的 1.0 缩放**算出来并缓存的。
    ///    WindowImpl.ClientSize = GetClientRect / RenderScaling，只在 Resized 时被读一次；
    ///    只改 _scaling 不通知，布局仍按旧的 dip 尺寸排 —— 窗口里会留一大圈空白，
    ///    而且 Window.Resize 还会拿新缩放再乘一次尺寸。
    ///    真实 WM_DPICHANGED 路径里 WindowImpl 是先改缩放、再 SetWindowPos + 触发 Resized；
    ///    这里等价的补丁就是调 TopLevel.HandleResized（见 TopLevel.HandleResized：它会同时
    ///    更新 ClientSize / Width / Height、跑一次布局、再通知 Renderer.Resized）。
    /// </para>
    /// </summary>
    private static void Apply(object? topLevel, string label)
    {
        if (topLevel is not TopLevel tl) return;

        // ⚠️ 主窗口的 Width/Height 是逻辑 dip 尺寸（设置/启动参数给的，或默认值），
        //    必须在 Avalonia 自己改写之前记下来：ShowCore / HandleResized 会把它们
        //    改成「新缩放下的 ClientSize」。
        Size? desired = null;
        if (tl is Window window && !double.IsNaN(window.Width) && !double.IsNaN(window.Height))
            desired = new Size(window.Width, window.Height);

        ApplyImpl(tl.PlatformImpl, label);

        // ⚠️ PopupRoot 不在这里同步尺寸：弹层的尺寸/位置由 PopupPositioner 按 RenderScaling
        //    自行重排（改完 _scaling 后 TopLevel.HandleScalingChanged 已让它重新量一次），
        //    而弹层此刻还没走第一次排列 —— 这时按 impl.ClientSize 同步会把弹层临时缩成旧尺寸。
        //    只有 Window 才需要在首帧后把客户区按新的缩放重新对一次。
        if (tl is not Window) return;

        // ⛔ 不能在 WindowOpenedEvent 里当场调 HandleResized：那会跑一次布局
        //    （TopLevel.HandleResized → LayoutManager.ExecuteLayoutPass），而此刻
        //    ShowCore 的 EnsureInitialized / ApplyStyling 还没执行，属于「样式还没上就排版」，
        //    容易把初始布局算错。排到 Loaded 优先级（首帧之后）再同步最安全。
        try
        {
            Dispatcher.UIThread.Post(() => SyncClientSize(tl, desired), DispatcherPriority.Loaded);
        }
        catch (Exception ex)
        {
            AppLog.Catch("dpi", "Win7 DPI 补齐｜排队同步窗口尺寸", ex, LogLevel.Debug);
        }
    }

    /// <summary>
    /// 首帧之后按新缩放重新读一次窗口的客户端尺寸并重跑布局（等价于 WM_DPICHANGED 的 Resized）。
    ///
    /// <para>
    /// WindowImpl.ClientSize = GetClientRect / RenderScaling 是**按调用当时的缩放**算的，
    /// 而 TopLevel.ClientSize 只在 Resized 时才更新 —— 我们改完 _scaling 之后，
    /// TopLevel 里缓存的还是 1.0 缩放的旧值。不同步的话：
    ///   · 布局按旧 dip 尺寸排版，窗口里会出现一大圈空白；
    ///   · Window.Resize 又会拿新缩放乘一次，窗口被放大两遍。
    /// 这两条都在 Win7 真机上会直接表现为「界面变小/留白/字号不对」。
    /// </para>
    /// </summary>
    private static void SyncClientSize(TopLevel tl, Size? desired)
    {
        try
        {
            var impl = tl.PlatformImpl;
            if (impl is null) return;

            // 如果主窗口还是「原来的 dip 尺寸」，先把客户区按这个逻辑尺寸重新设一遍，
            // 保证物理大小随缩放一起变大（否则 125% 下窗口还是 100% 那么大）。
            if (tl is Window w && desired is { } d)
            {
                w.Width = d.Width;
                w.Height = d.Height;

                // ⚠️ IWindowImpl.Resize 在 ref 程序集里是 PrivateApi（不可直接调用）→ 反射。
                //    里面会用新的 RenderScaling 换算成物理像素。
                impl.GetType()
                    .GetMethod("Resize", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    ?.Invoke(impl, new object[] { d, WindowResizeReason.Application });
            }

            // ⚠️ 客户端尺寸必须**在 Resize 之后**重新读：Resize 之前读到的是旧 1.0 缩放下的值。
            //    ITopLevelImpl.ClientSize 在 ref 程序集里不可见（接口成员是 PrivateApi），走反射取。
            var clientSize = impl.GetType()
                .GetProperty("ClientSize", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.GetValue(impl);
            if (clientSize is not Size size) return;

            var handleResized = typeof(TopLevel).GetMethod("HandleResized",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (handleResized is not null)
            {
                handleResized.Invoke(tl, new object[]
                {
                    size,
                    WindowResizeReason.DpiChange,
                });
            }
            else
            {
                tl.InvalidateVisual();
            }

            // 兜底：布局跑完后把主窗口的 Width/Height 写回逻辑尺寸（HandleResized 会改写成 dip 值，
            // 如果上面的 Resize 还没生效，这里至少保证下次 ShowCore/Resize 拿到的是逻辑尺寸）。
            if (tl is Window w2 && desired is { } d2)
            {
                w2.Width = d2.Width;
                w2.Height = d2.Height;
            }
        }
        catch (Exception ex)
        {
            AppLog.Catch("dpi", "Win7 DPI 补齐｜同步窗口尺寸", ex, LogLevel.Debug);
        }
    }

    /// <summary>
    /// 对单个顶层实现应用缩放。反射设置 WindowImpl 的私有字段，然后通知 TopLevel 重新布局。
    /// </summary>
    private static void ApplyImpl(object? impl, string label)
    {
        double scale;
        lock (Gate)
        {
            if (!_enabled) return;
            scale = _scale;
        }

        if (impl is null) return;

        try
        {
            var type = impl.GetType();
            var scaling = FindField(type, ScalingField);
            var dpi = FindField(type, DpiField);
            if (scaling is null || dpi is null)
            {
                AppLog.Warn("dpi", "Win7 DPI 补齐｜Avalonia 字段布局已变（找不到 _scaling/_dpi），跳过 "
                                   + label + "/" + type.FullName);
                return;
            }

            // 已经是对的值就不重复动（同一窗口只补一次；PopupRoot 复用时幂等）
            if (Math.Abs((double)scaling.GetValue(impl)! - scale) < 0.001) return;

            scaling.SetValue(impl, scale);
            dpi.SetValue(impl, (uint)Math.Round(scale * 96));
            AppLog.Info("dpi", $"Win7 DPI 补齐｜{label}={type.Name}｜RenderScaling={scale:0.##}");

            // 让 TopLevel/LayoutManager 按新缩放重新测量、重绘（等价于 WM_DPICHANGED 的通知）
            var changed = type.GetProperty("ScalingChanged", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (changed?.GetValue(impl) is Action<double> notify)
            {
                notify(scale);
            }
            else if (impl is Window window)
            {
                window.InvalidateVisual();
            }
        }
        catch (Exception ex)
        {
            AppLog.Catch("dpi", "Win7 DPI 补齐｜逐窗应用", ex, LogLevel.Warning);
        }
    }

    private static FieldInfo? FindField(Type type, string name)
    {
        for (var t = type; t is not null; t = t.BaseType)
        {
            var f = t.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (f is not null) return f;
        }
        return null;
    }
}
