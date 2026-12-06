using System;
using Avalonia;
using Avalonia.Controls;
using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>当前主显示器的关键参数（设置页「显示器」一行用）。</summary>
public sealed record DisplayInfo(double Scale, double WidthRaw, double HeightRaw,
                                 string ColorKind, bool IsHdr, bool IsWideGamut)
{
    public string Summary => $"缩放 {Scale:0%} · {WidthRaw}×{HeightRaw} · {ColorKind}"
                             + (IsHdr ? " · HDR" : "");
}

/// <summary>
/// 显示器能力探测（自上游 dv1.2.3-insider1.3 移植）。
///
/// <para>
/// 上游直接查 <c>GetMonitorInfo</c> + 高级色彩信息（HDR / 广色域）。Avalonia 已把
/// 缩放与工作区封装好了，所以这里改用 <c>TopLevel.Screens</c> 取缩放与分辨率；
/// 高级色彩在 Win7 上无对应 API，固定报「标准色域」——
/// ⛔ 不要为了对齐上游去 P/Invoke <c>GetDeviceInfo</c>：那是 Win10 1803 起才有的导出，
///    Win7 上直接抛 EntryPointNotFoundException。
/// </para>
/// </summary>
public static class DisplayCapabilities
{
    public static DisplayInfo Current { get; private set; } = new(1.0, 0, 0, "标准色域", false, false);

    /// <summary>按当前窗口所在显示器刷新。</summary>
    public static void Refresh(Window? window)
    {
        try
        {
            var screens = window?.Screens;
            var screen = (window is not null ? screens?.ScreenFromWindow(window) : null) ?? screens?.Primary;

            if (screen is null)
            {
                // 没有屏幕信息（极少见）：至少把缩放报准，别留 0×0
                var scaleOnly = window?.RenderScaling is > 0 ? window.RenderScaling : 1.0;
                Current = new DisplayInfo(scaleOnly, 0, 0, "标准色域", false, false);
                return;
            }

            var bounds = screen.Bounds;

            Current = new DisplayInfo(
                screen.Scaling > 0 ? screen.Scaling : 1.0,
                bounds.Width,
                bounds.Height,
                "标准色域",
                IsHdr: false,
                IsWideGamut: false);
        }
        catch (Exception ex)
        {
            AppLog.Catch("display", "读取显示器信息", ex, LogLevel.Debug);
        }
    }
}
