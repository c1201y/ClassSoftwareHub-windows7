using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// 更新日志窗 —— 独立窗口（自上游 Views/ChangelogWindow.xaml.cs 移植，2026-12-18）。
///
/// <para>
/// 上游 dv1.3 表2-6：原更新日志是应用内导航页，「不引人注目」，改为专门窗口。
/// 本窗只负责外壳与单例生命周期，内容仍是 <see cref="Pages.ChangelogPage"/>
/// （左版本列表 / 右文档式正文）；那页不依赖 ShellPage / App.MainWindow，
/// 可像学科工具窗那样直接放进 Frame。
/// </para>
///
/// <para>
/// ⚠️ 单例：重复点「更新日志」只把已开的窗调到前面，不再叠第二扇。
/// ⚠️ 关掉 = 真销毁：日志窗没有「留着复用」的价值，真关掉最省事，也免得退出链路上
///    有没关掉的窗口把进程吊住（与 LogDetailWindow / 条款窗同一口径）。
/// ⚠️ 留在任务栏 / Alt+Tab：用户可能一边看日志一边操作应用。
/// </para>
///
/// <para>
/// 移植说明（WinUI 3 AppWindow → Avalonia）：
/// <list type="bullet">
/// <item>AppWindow / OverlappedPresenter / DisplayArea / GetDpiForWindow → Avalonia 的 Window 属性 +
///   Screens 工作区；尺寸一律 DIP，在 <see cref="ApplySize"/> 里按屏幕夹一遍（照 LogDetailWindow）。</item>
/// <item>自绘标题栏（ExtendsContentIntoTitleBar + SetTitleBar + ModernWindow.ApplyTitleBar）→
///   按本仓库既有约定保留系统标题栏，标题用 XAML 的 Title="更新日志"。</item>
/// <item>Activate/ShowWindow(SW_SHOW)/SetForegroundWindow → <see cref="Window.Activate"/>。</item>
/// <item>内容承载用 FluentAvalonia 的 Frame（与 SubjectToolsWindow 同一写法），
///   且必须先 <see cref="Navigation.Attach"/> 再 Navigate，否则 ChangelogPage.OnNavigatedTo 不触发。</item>
/// </list>
/// </para>
/// </summary>
public sealed partial class ChangelogWindow : Window
{
    private const int DefaultWidthDip = 1040;
    private const int DefaultHeightDip = 780;

    private static ChangelogWindow? _instance;

    private ChangelogWindow()
    {
        InitializeComponent();
        Configure();

        // ⚠️ 必须在第一次 Navigate 之前挂上导航生命周期（见 Platform/Navigation 的注释）。
        Navigation.Attach(ContentFrame);
        ContentFrame.Navigate(typeof(Pages.ChangelogPage));
    }

    // ── 对外 ─────────────────────────────────────────────────────────────

    /// <summary>
    /// 摊开这扇窗；已经开着就把它调到前面。
    /// ⚠️ 这个名字与 <see cref="Window.Show"/> 撞名（上游就是 <c>Show()</c>），所以显式用 <c>new</c> 隐藏：
    ///    静态无参 <c>Show()</c> 就是「打开更新日志窗」；窗内自己要显示时一律写 <c>base.Show()</c>，
    ///    别写成 `Show()`（那会解析到这个静态方法、无限递归）。
    /// </summary>
    public static new void Show()
    {
        try
        {
            _instance ??= new ChangelogWindow();
            _instance.BringUp();
        }
        catch (Exception ex)
        {
            AppLog.Warning("changelog", "打开更新日志窗口失败：" + ex.Message);
        }
    }

    /// <summary>退出应用时真正销毁（见 <c>MainWindow</c> 的 FinishExit）。</summary>
    public static void CloseForExit()
    {
        var w = _instance;
        _instance = null;
        try { w?.Close(); } catch { }
        AppLog.Info("exit", "更新日志窗口实例已请求 Close");
    }

    // ── 窗口本身 ─────────────────────────────────────────────────────────

    private void Configure()
    {
        try
        {
            // 上游：IsResizable / IsMaximizable / IsMinimizable 全 true；
            // Avalonia 保留系统边框，CanResize=true 即可（最大/最小化由系统标题栏给）。
            CanResize = true;

            // 主题跟主界面走（main 作用域），不能用 external：见 LogDetailWindow.ApplyThemeNow 的注释。
            ThemeCompat.Apply(Root);
            BackdropTheme.Apply(this, Root, App.Settings.Current.Backdrop);

            ApplySize();

            // Esc 关窗。⚠️ 走 Tunnel + handledEventsToo：焦点多半在里层 ListBox 上，普通订阅收不到。
            Root.AddHandler(Avalonia.Input.InputElement.KeyDownEvent,
                new EventHandler<Avalonia.Input.KeyEventArgs>((_, e) =>
                {
                    if (e.Key == Avalonia.Input.Key.Escape) Close();
                }), Avalonia.Interactivity.RoutingStrategies.Tunnel, true);

            // 真关掉 ⇒ 清掉单例，下次 Show 重新建（重新拉发布说明）。
            Closed += (_, _) => { _instance = null; };
        }
        catch (Exception ex)
        {
            AppLog.Warning("changelog", "更新日志窗口初始化失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 按逻辑像素（dip）定客户区大小，并夹进当前屏幕（小屏教室机 1366×768 别长出屏幕外）。
    /// ⚠️ 移植：上游走 AppWindow.ResizeClient + DisplayArea + GetDpiForWindow 手算物理像素；
    ///    Avalonia 一律 DIP，用窗口工作区 / RenderScaling 换算。
    /// </summary>
    private void ApplySize()
    {
        try
        {
            var screen = Screens.ScreenFromWindow(this)
                         ?? Screens.All.FirstOrDefault(s => s.IsPrimary)
                         ?? Screens.All.FirstOrDefault();

            if (screen is not null)
            {
                var work = screen.WorkingArea;
                var scale = RenderScaling <= 0 ? 1.0 : RenderScaling;
                var maxW = work.Width / scale - 40;
                var maxH = work.Height / scale - 60;

                Width = Math.Clamp(DefaultWidthDip, 720, Math.Max(720, maxW));
                Height = Math.Clamp(DefaultHeightDip, 480, Math.Max(480, maxH));
            }
        }
        catch (Exception ex)
        {
            AppLog.Catch("changelog", "设置更新日志窗尺寸", ex, LogLevel.Debug);
        }
    }

    /// <summary>
    /// 把窗口调到前面。
    /// ⚠️ 移植：上游 Activate() + ShowWindow(SW_SHOW) + SetForegroundWindow；
    ///    Avalonia 的 <see cref="Window.Activate"/> 自带「从最小化恢复 + 置前」。
    /// </summary>
    private void BringUp()
    {
        try
        {
            // ⚠️ base.Show()：本类的静态 Show() 隐藏了 Window.Show（见其注释），直接写 Show() 会无限递归。
            if (!IsVisible) base.Show();
            Activate();
        }
        catch (Exception ex)
        {
            AppLog.Catch("changelog", "激活更新日志窗", ex);
        }
    }
}
