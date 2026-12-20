using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// 喊话桌面便签（表2-1）：把一条喊话钉在桌面上，默认右上角、置顶，可移动 / 缩放 / 贴边隐藏 / 关闭。
///
/// <para>
/// ⛔ 拖动不靠 WinUI 的 <c>SetTitleBar</c>，也不自己抢指针：本仓库 Win7 真机踩过
/// 「无边框浮窗自己做指针捕获会立刻 PointerCaptureLost，拖不动」（见 MessageWindow / ToolSidebarWindow），
/// 这里按 MessageWindow 的既定做法把拖动交给 <see cref="Window.BeginMoveDrag"/>（系统模态移动循环）。
/// 工具条上的按钮命中区不参与拖动，点击照常路由给按钮。
/// </para>
/// <para>
/// ⛔ 收进屏幕边缘时不改窗口大小，只把窗口**挪到大部分出屏**的位置（留 6px）——
/// 改大小会让用户原本调好的尺寸被破坏，下次展开还得猜。
/// 与上游一致：贴边判定用工作区（<see cref="TopLevel.Screens"/> 的 WorkingArea，单位是物理像素）。
/// </para>
/// <para>
/// ⚠️ 移植说明：上游的 <c>AppWindow.Move / Resize / IsAlwaysOnTop</c> 在 Avalonia 里对应
/// <c>Window.Position / Width+Height / Topmost</c>；Position 是物理像素、Width/Height 是 DIP，
/// 窗口尺寸用 ClientSize 记录（DIP × RenderScaling 换回物理像素），避免高 DPI 下贴边判定算错。
/// 窗口保留系统边框（WS_THICKFRAME）以便边缘缩放，标题栏由 <see cref="SelfDrawnFrame"/> 吃掉：
/// 顶部 38dip 当拖动区、四周 6dip 当缩放带、按钮命中区照常收点击（Win7 真机上自己做指针捕获会丢，
/// 不能照搬上游的 Pointer 抓取 + AppWindow.Move）。
/// </para>
/// </summary>
public sealed partial class AnnounceStickyWindow : Window
{
    private static AnnounceStickyWindow? _current;

    // 默认尺寸（DIP）与上游 360×240 一致；贴边留白 / 提示条 / 贴边阈值都照上游的物理像素口径
    private const double DefaultWidthDip = 360;
    private const double DefaultHeightDip = 240;
    private const int EdgeGap = 24;
    private const int PeekWidth = 6;
    private const int DockThreshold = 8;

    private bool _hidden;
    private PixelPoint _expandedPos;
    private bool _docking;
    private bool _positioned;

    /// <summary>当前钉着的消息（「固定到桌面」转交过来，换内容时更新）。</summary>
    private AnnounceMessage? _msg;

    /// <summary>自绘窗口框架：拖动 / 边缘缩放交给系统（见 <see cref="SelfDrawnFrame"/>）。</summary>
    private SelfDrawnFrame? _frame;

    /// <summary>显示入口：已钉着一张就换内容并拉前台（不新开），否则新建。</summary>
    public static void Show(AnnounceMessage msg)
    {
        if (_current is not null)
        {
            try
            {
                // 已经钉着一张：换内容并叫回前台，不再开第二张
                _current.SetContent(msg);
                _current.BringUp();
                return;
            }
            catch
            {
                _current = null;   // 已销毁但字段没清
            }
        }

        var window = new AnnounceStickyWindow(msg);
        _current = window;
        window.Start();
    }

    /// <summary>退出程序时一并关掉，别留一个浮窗吊住进程（MainWindow.FinishExit 调它）。</summary>
    public static void CloseForExit()
    {
        try { _current?.Close(); } catch { }
        _current = null;
    }

    private AnnounceStickyWindow(AnnounceMessage msg)
    {
        InitializeComponent();
        Title = "喊话便签";

        // 主题跟应用主题走（对应上游 ThemeHost.Apply(Root)）
        ThemeCompat.Apply(Root);

        // 拖动 / 边缘缩放交给系统（工具条当标题栏，四周 6dip 缩放带）；
        // ⚠️ Win7 真机上无边框窗自己抢指针会立刻 PointerCaptureLost，不能照搬上游的 Pointer 抓取。
        AttachFrame();

        SetContent(msg);
    }

    private void AttachFrame()
    {
        try
        {
            _frame = SelfDrawnFrame.Attach(this);
            _frame.ResizeEnabled = true;
            _frame.ResizeBorder = 6;
            _frame.TitleBarHeight = 38;                 // 与 XAML 里拖动工具条同高
            _frame.InteractiveRegions = ToolbarInteractiveRegions;
            _frame.EraseColorProvider = SelfDrawnFrame.EraseColorFrom(Root);

            // 系统拖动 / 缩放循环结束时才知道最终位置 → 松手后再判贴边
            _frame.SizeMoveFinished += (_, _) => DockIfTouchingEdge();
        }
        catch (Exception ex)
        {
            _frame = null;
            // 退回手动拖动（DragBar_PointerPressed 里的 BeginMoveDrag），不致命
            AppLog.Catch("announce", "挂载便签自绘窗口框架", ex, LogLevel.Debug);
        }
    }

    /// <summary>工具条上的按钮要从「标题栏拖动区」里挖掉，否则点了会变拖窗口。</summary>
    private IReadOnlyList<Rect> ToolbarInteractiveRegions()
    {
        var list = new List<Rect>(2);
        AddRegion(list, PinButton);
        AddRegion(list, CloseButton);
        return list;
    }

    private void AddRegion(List<Rect> list, Control button)
    {
        try
        {
            if (button.IsVisible && button.Bounds.Width > 0 && button.Bounds.Height > 0)
            {
                var origin = button.TranslatePoint(new Point(0, 0), this);
                if (origin is { } p)
                    list.Add(new Rect(p.X, p.Y, button.Bounds.Width, button.Bounds.Height));
            }
        }
        catch { }
    }

    private void Start()
    {
        try
        {
            // 先按默认 DIP 尺寸 + 工作区把位置摆好再 Show，免得先闪一帧默认位置（同 MessageWindow 做法）
            Width = DefaultWidthDip;
            Height = DefaultHeightDip;
            PositionInitial();

            Show();

            // 显示后按实测缩放再校正一次（高 DPI 下首帧的像素换算以实测为准）
            _positioned = false;
            PositionInitial();

            // 显示后补一次：XAML 的 Topmost 在 Win7 上偶尔来不及生效（与 ToolSidebar 同一条坑）
            HardenTopmost();

            // 显示后刷新一次自绘框架（首帧按真实客户区重算一次，避免 Win7 无 DWM 合成时留旧边框）
            _frame?.RefreshFrame("喊话便签显示");

            PinButton.IsChecked = true;

            Closed += (_, _) =>
            {
                if (ReferenceEquals(_current, this)) _current = null;
            };

            // 收进边缝后，鼠标碰到露出来的那一条就展开
            Root.PointerEntered += (_, _) => ExpandIfHidden();

            // 位置变化后重新判定贴边（系统拖动 / 缩放循环进行中不判，交给 SizeMoveFinished；
            // 贴边自身触发的移动用 _hidden 挡掉，避免递归）
            PositionChanged += (_, _) =>
            {
                if (_frame?.InSizeMove == true) return;
                if (!_docking && !_hidden) DockIfTouchingEdge();
            };

            Activate();
        }
        catch (Exception ex)
        {
            // 启动失败时清掉单例，否则下次 Show 会打在一个没显示出来的窗口上
            if (ReferenceEquals(_current, this)) _current = null;
            AppLog.Exception("announce", ex, "打开喊话便签");
        }
    }

    private double Scale() => RenderScaling > 0 ? RenderScaling : 1.0;

    /// <summary>工作区（物理像素，= 上游 DisplayArea.Primary.WorkArea）。</summary>
    private PixelRect? WorkArea()
    {
        try
        {
            return (Screens.ScreenFromWindow(this) ?? Screens.Primary)?.WorkingArea;
        }
        catch
        {
            return null;
        }
    }

    private void PositionInitial()
    {
        if (_positioned) return;

        try
        {
            var scale = Scale();
            var pxW = (int)Math.Round(DefaultWidthDip * scale);
            var pxH = (int)Math.Round(DefaultHeightDip * scale);
            ClientSize = new Size(DefaultWidthDip, DefaultHeightDip);

            var work = WorkArea();
            if (work is { } area)
            {
                Position = new PixelPoint(
                    area.X + Math.Max(0, area.Width - pxW - EdgeGap),
                    area.Y + EdgeGap);
            }

            _positioned = true;
        }
        catch (Exception ex)
        {
            AppLog.Catch("announce", "摆放喊话便签", ex, LogLevel.Debug);
        }
    }

    /// <summary>拉回前台（已开着时换内容后的激活；不改变位置与尺寸）。</summary>
    private void BringUp()
    {
        try
        {
            if (_hidden) ExpandIfHidden();
            if (!IsVisible) Show();
            Activate();
            HardenTopmost();
        }
        catch (Exception ex)
        {
            AppLog.Catch("announce", "激活喊话便签", ex, LogLevel.Debug);
        }
    }

    /// <summary>Topmost 钉一次（Win7 上 XAML 属性偶发不生效，显示后补 SetWindowPos）。</summary>
    private void HardenTopmost()
    {
        if (!Topmost) return;
        try
        {
            var hwnd = Backdrop.TryGetHwnd(this);
            if (hwnd == IntPtr.Zero) return;
            _ = NativeMethods.SetWindowPos(hwnd, NativeMethodsUtil.HWND_TOPMOST, 0, 0, 0, 0,
                NativeMethodsUtil.SWP_NOMOVE | NativeMethodsUtil.SWP_NOSIZE | NativeMethodsUtil.SWP_NOACTIVATE);
        }
        catch { /* 置顶失败不致命 */ }
    }

    /// <summary>换内容：正文 / 署名 + 时间（「固定到桌面」再次传来时也走这里，不新开窗）。</summary>
    private void SetContent(AnnounceMessage msg)
    {
        if (msg is null) return;

        _msg = msg;
        BodyText.Text = msg.Text ?? "";

        UpdateMeta();
    }
    private void UpdateMeta()
    {
        var msg = _msg;
        if (msg is null) return;

        var when = msg.Ts > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(msg.Ts).ToLocalTime().ToString("MM-dd HH:mm")
            : DateTimeOffset.Now.ToString("MM-dd HH:mm");

        var from = (msg.From ?? "").Trim();
        MetaText.Text = from.Length > 0 ? from + "　" + when : when;
    }

    // ── 工具条 ────────────────────────────────────────────────

    private void PinButton_Click(object? sender, RoutedEventArgs e)
    {
        Topmost = PinButton.IsChecked == true;
        if (Topmost) HardenTopmost();
    }

    private void CloseButton_Click(object? sender, RoutedEventArgs e)
    {
        try { Close(); } catch { }
    }

    // ── 拖动（系统模态循环，避免 Win7 捕获丢失）──────────────

    private void DragBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(DragBar);
        if (!point.Properties.IsLeftButtonPressed) return;

        // 工具条上的按钮要让它们自己收点击，不然按「置顶 / 关闭」会顺手把窗口拖走
        if (HitsButton(e.Source)) return;

        e.Handled = true;

        if (_hidden) ExpandIfHidden();

        try
        {
            _docking = true;
            BeginMoveDrag(e);            // 阻塞到松手（系统移动循环）
        }
        catch (Exception ex)
        {
            AppLog.Catch("announce", "拖动喊话便签", ex, LogLevel.Debug);
        }
        finally
        {
            _docking = false;
            DockIfTouchingEdge();
        }
    }

    private static bool HitsButton(object? source)
    {
        var visual = source as Visual;
        while (visual is not null)
        {
            // Avalonia 里 ToggleButton 继承自 Button，一次判断即可
            if (visual is Button) return true;
            visual = visual.GetVisualParent();
        }
        return false;
    }

    // ── 缩放（右下角把手，交系统缩放循环）────────────────────

    private void ResizeGrip_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(ResizeGrip).Properties.IsLeftButtonPressed) return;

        e.Handled = true;
        try
        {
            BeginResizeDrag(WindowEdge.SouthEast, e);
        }
        catch (Exception ex)
        {
            AppLog.Catch("announce", "缩放喊话便签", ex, LogLevel.Debug);
        }
    }

    // ── 贴边隐藏 ──────────────────────────────────────────────

    private void DockIfTouchingEdge()
    {
        if (_docking) return;

        var work = WorkArea();
        if (work is not { } area) return;

        var pos = Position;
        var scale = Scale();
        var pxW = (int)Math.Round(ClientSize.Width * scale);

        var right = area.X + area.Width;

        if (pos.X + pxW >= right - DockThreshold)
        {
            _expandedPos = new PixelPoint(right - pxW - EdgeGap, pos.Y);
            HideToEdge(right - PeekWidth, pos.Y);
        }
        else if (pos.X <= area.X + DockThreshold)
        {
            _expandedPos = new PixelPoint(area.X + EdgeGap, pos.Y);
            // ⚠️ 上游左侧隐藏写的是 area.X（窗口贴左边、其实还完整露着）；这里补齐「挪出左边只留 PeekWidth」
            HideToEdge(area.X - pxW + PeekWidth, pos.Y);
        }
        else
        {
            _hidden = false;
        }
    }

    private void HideToEdge(int x, int y)
    {
        _hidden = true;
        Position = new PixelPoint(x, y);
    }

    private void ExpandIfHidden()
    {
        if (!_hidden) return;

        _hidden = false;
        Position = _expandedPos;
    }
}
