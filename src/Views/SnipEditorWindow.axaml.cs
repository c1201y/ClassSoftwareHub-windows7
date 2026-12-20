using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Controls.Shapes;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// 截图编辑窗：截完一块就弹这个，简单编辑 + 三个动作（复制 / 保存 / 钉图）。
///
/// 固定规则（均为验证过的技术约束）：
///   · 图片**一律 1:1**（原始像素），窗口装不下就让 ScrollViewer 滚，绝不缩放、绝不铺满；
///   · 导出统一走 PNG（RenderTargetBitmap）：剪贴板 / 保存 / 钉图都用它，
///     省得自己折腾 BMP 和预乘 alpha；
///   · 撤销/重做 = 增删 InkLayer 上的元素（不原地改，天生好回滚）。
///
/// ⚠️ 移植说明（WinUI → Avalonia）：
///   · KeyboardAccelerators（Avalonia 没有）→ 窗口 KeyDown 手判 Ctrl+Z/Y/C/S（见 Editor_KeyDown）；
///   · RenderTargetBitmap + BitmapEncoder → Avalonia RenderTargetBitmap（Render 同步、Save 出 PNG）；
///   · 「复制到剪贴板」：原版 WinUI 剪贴板吃 PNG；本移植版的 ScreenCapture.CopyToClipboardAsync
///     写 Win32 CF_DIB（要 BMP 字节），所以复制路径多一步「PNG → BMP」（GDI+ 解码重编，见 Copy_Click）；
///   · FileSavePicker → IStorageProvider.SaveFilePickerAsync；
///   · 标题栏方案沿用 MainWindow 的 UseExtendedTitleBar：Win7 保留系统标题栏；
///     系统按钮配色（UpdateCaptionColors）砍掉了 —— Avalonia 没有对应 API；
///   · StickerWindow.Pin 是 views-b2 负责的 StickerWindow 的公开契约（原样调用）。
/// </summary>
public sealed partial class SnipEditorWindow : Window
{
    /// <summary>Win7 上保留系统标题栏（理由见 MainWindow.ConfigureTitleBar 的长注释，两边同一套）。</summary>
    private static readonly bool UseExtendedTitleBar = !OsInfo.IsWindows7;

    /// <summary>Win7 路线的自绘窗口框架（<see cref="AttachSelfDrawnFrame"/>）。⚠️ 别叫 _frame —— 那是 ScreenFrame。</summary>
    private SelfDrawnFrame? _frameNc;

    private enum Tool
    {
        Pen,
        Marker,
        Arrow,
        Rect,
        Ellipse,
        Text,
        Number,          // 序号（上游 2026-12-06 新增）：单击落一个数字，自动递增
        Mosaic,
    }

    private ScreenFrame? _frame;
    private int _cropX;
    private int _cropY;
    private int _pxW;
    private int _pxH;
    private int _shotX;
    private int _shotY;
    private byte[]? _bmp;

    private double _scale = 1.0;
    private double _dipW;
    private double _dipH;

    private Tool _tool = Tool.Pen;
    private Color _color = Color.FromArgb(255, 232, 17, 35);
    private readonly List<Color> _palette = new();
    private double _thickness = 6;                       // DIP
    private int _thicknessStep = 1;                      // 0=细 1=中 2=粗

    /// <summary>序号工具的下一个编号（上游 2026-12-06）。撤销后会按剩下的最大号重算。</summary>
    private int _numberNext = 1;

    /// <summary>常驻一句话提示（长截屏用，上游 2026-12-06）：不被「已自动保存」顶掉，留 7 秒自己消失。</summary>
    private string _stickyNote = "";

    private readonly List<Control> _items = new();
    private readonly List<Control> _redo = new();

    // 当前这一笔
    private bool _drawing;
    private Point _start;
    private Polyline? _stroke;
    private Shape? _shape;
    private bool _textPending;

    private DispatcherTimer? _statusTimer;

    private SnipEditorWindow()
    {
        InitializeComponent();

        InkLayer.PointerPressed += Ink_PointerPressed;
        InkLayer.PointerMoved += Ink_PointerMoved;
        InkLayer.PointerReleased += Ink_PointerReleased;
        InkLayer.PointerCaptureLost += (_, _) => _drawing = false;

        // 快捷键（原版 KeyboardAccelerators：Ctrl+Z/Y/C/S，Avalonia 没有，手判）
        KeyDown += Editor_KeyDown;

        // 工具栏按窗口宽度换密度（自上游 2026-12-06 移植，2026-12-19）：宽窗带文字，窄窗只留
        // 图标，保证右边三个动作（复制/保存/钉图）与粗细标签不会被挤出可视区。
        RootGrid.SizeChanged += (_, _) => UpdateToolbarDensity();
        RootGrid.Loaded += (_, _) => UpdateToolbarDensity();

        // ⚠️ 状态字定时器 2.5 秒一跳，Tick 委托把窗口吊住：关窗时必须停，
        //    否则每次截图都留一个活着的定时器 + 一整个窗口对象。
        Closed += (_, _) =>
        {
            _statusTimer?.Stop();
            _statusTimer = null;
        };
    }

    /// <summary>截完一块 → 打开编辑窗（必须在 UI 线程调用）。</summary>
    /// <param name="note">
    /// 打开后显示在状态栏的一句话（长截屏的"拼了几屏"就写这儿，上游 2026-12-06）。
    /// 留空就是不提示，跟原来一样。
    /// </param>
    public static SnipEditorWindow? Open(ScreenFrame frame, int cropX, int cropY, int cropW, int cropH,
                                         string? note = null)
    {
        try
        {
            var w = new SnipEditorWindow();
            w.Setup(frame, cropX, cropY, cropW, cropH);
            if (!string.IsNullOrWhiteSpace(note)) w.ShowNote(note);
            w.Show();                                     // Avalonia：先 Show 才拿得到 HWND / 真实缩放
            w.PostShow();
            _ = w.AutoSaveAsync();                        // 自动存一份原图（设置里能关/能换目录）
            ScreenCapture.Log($"编辑窗打开｜区域={cropW}x{cropH}");
            return w;
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("snip", ex, $"打开编辑窗｜区域={cropW}x{cropH}");
            return null;
        }
    }

    /// <summary>
    /// 常驻一句话提示（长截屏用，上游 2026-12-06）。
    ///
    /// <para>
    /// 和普通 <see cref="Status"/> 的区别：这个**不被自动保存那条消息顶掉**，
    /// 留 7 秒再自己消失 —— 长截屏的"拼了几屏 / 到没到上限"比"已自动保存"重要。
    /// </para>
    /// </summary>
    private void ShowNote(string text)
    {
        try
        {
            _stickyNote = text;
            StatusText.Text = text;
            ToolTip.SetTip(StatusText, text);
            _statusTimer?.Stop();
            if (_statusTimer is not null)
            {
                _statusTimer.Interval = TimeSpan.FromSeconds(7);
                _statusTimer.Tick += StickyNoteTick;
                _statusTimer.Start();
            }
        }
        catch { }
    }

    private void StickyNoteTick(object? sender, EventArgs e)
    {
        try
        {
            _stickyNote = "";
            if (_statusTimer is not null) _statusTimer.Tick -= StickyNoteTick;
        }
        catch { }
    }

    /// <summary>
    /// 四角圆角（最大化时退回直角）。为什么要手动设、为什么不能拿 RemoveBorder 顶上，
    /// 见 Core/WindowChrome.SetRounded 的说明 —— 这里和主窗口是同一个坑。
    /// </summary>
    private void ApplyRounded()
    {
        try
        {
            WindowChrome.SetRounded(Backdrop.TryGetHwnd(this), WindowState != WindowState.Maximized);
        }
        catch { }
    }

    /// <summary>
    /// Win7 路线：接管非客户区 —— 和主窗 / ToolPaletteWindow 同一个方案（见 Core/SelfDrawnFrame）：
    /// 一个字节的窗口样式都不改，原生标题栏/边框不再绘制，系统缩放与拖动照旧。
    /// </summary>
    private void AttachSelfDrawnFrame()
    {
        try
        {
            _frameNc = SelfDrawnFrame.Attach(this);
            _frameNc.TitleBarHeight = 32;                      // 32dip 以内返回 HTCAPTION，拖动交给系统
            _frameNc.InteractiveRegions = TitleBarInteractiveRegions;
            _frameNc.EraseColorProvider = SelfDrawnFrame.EraseColorFrom(RootGrid);
            ScreenCapture.Log("编辑窗外观｜阶段=挂载自绘框架｜结果=已接管非客户区｜标题栏高度=32dip｜原生边框=不绘制");
        }
        catch (Exception ex)
        {
            _frameNc = null;
            CaptionCloseButton.IsVisible = false;              // 挂载失败退回原生标题栏：系统有 ✕，自绘的撤掉
            Core.AppLog.Catch("snip", "挂载编辑窗自绘框架（已退回原生标题栏）", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>标题栏里「点了不该拖动窗口」的区域 —— 目前只有自绘关闭按钮一颗。</summary>
    private System.Collections.Generic.IReadOnlyList<Rect> TitleBarInteractiveRegions()
    {
        var list = new System.Collections.Generic.List<Rect>(1);
        try
        {
            if (CaptionCloseButton.IsVisible &&
                CaptionCloseButton.Bounds.Width > 0 && CaptionCloseButton.Bounds.Height > 0 &&
                CaptionCloseButton.TranslatePoint(new Point(0, 0), this) is { } p)
            {
                list.Add(new Rect(p.X, p.Y, CaptionCloseButton.Bounds.Width, CaptionCloseButton.Bounds.Height));
            }
        }
        catch { }
        return list;
    }

    private void CaptionClose_Click(object? sender, RoutedEventArgs e) => Close();

    /// <summary>窗口内容与状态（在 Show 之前做：不碰 HWND）。</summary>
    private void Setup(ScreenFrame frame, int cropX, int cropY, int cropW, int cropH)
    {
        _frame = frame;
        _cropX = cropX;
        _cropY = cropY;
        _pxW = Math.Max(1, cropW);
        _pxH = Math.Max(1, cropH);
        _shotX = frame.X + cropX;
        _shotY = frame.Y + cropY;
        _bmp = ScreenCapture.ToBmp(frame, cropX, cropY, _pxW, _pxH);

        BuildPalette();
        SelectTool(Tool.Pen);

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _statusTimer.Tick += (_, _) =>
        {
            try
            {
                // 长截屏的说明优先：别让"已自动保存"把它顶掉（上游 2026-12-06）
                if (!string.IsNullOrEmpty(_stickyNote)) return;
                StatusText.Text = "";
            }
            catch { }
        };

        _ = LoadAsync();
    }

    /// <summary>窗口外观 / 几何（在 Show 之后做：拿得到 HWND 与真实缩放）。</summary>
    private void PostShow()
    {
        Title = $"截图编辑　{_pxW} × {_pxH}";
        Topmost = true;                                  // 上课时别被别的窗口压下去

        // 自绘标题栏：外观我们自己的（跟应用里「常用工具」窗一个套路），拖动/阴影/圆角还是系统的。
        // 注意：根元素必须有**不透明底色**，否则窗口内容岛不铺满会露黑底（之前就是一团黑的）。
        try
        {
            if (UseExtendedTitleBar)
            {
                ExtendClientAreaToDecorationsHint = true;
                ExtendClientAreaChromeHints = Avalonia.Platform.ExtendClientAreaChromeHints.PreferSystemChrome;
                ExtendClientAreaTitleBarHeightHint = 32;   // 32px，跟 AppTitleBar 一样高
            }
            else
            {
                // Win7 下同样不保留系统标题栏：ExtendClientArea=false 且不挂任何边框时，
                // 会完整留下 Win7 原生边框。此处与主窗 / ToolPaletteWindow 使用同一套 SelfDrawnFrame：
                // 不绘制原生边框、32dip 标题栏归拖动区、保留系统缩放/吸附；
                // 关闭按钮用自绘 CaptionCloseButton（axaml 中默认隐藏，仅此路线显示）。
                ExtendClientAreaToDecorationsHint = false;
                AttachSelfDrawnFrame();
                CaptionCloseButton.IsVisible = true;
            }

            // 标题栏整条可拖（原版 SetTitleBar(AppTitleBar) 的等价物）
            AppTitleBar.PointerPressed += (_, e) =>
            {
                try { if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e); } catch { }
            };

            TitleText.Text = $"截图编辑　{_pxW} × {_pxH}";

            // 扩展客户区会把窗口圆角偏好重置为 Default（Win11 上渲染为直角）。
            // 必须显式指定 ROUND；窗口最大化时退回直角（贴边窗口不削角）。
            ApplyRounded();
            PropertyChanged += (_, e) =>
            {
                if (e.Property == Window.WindowStateProperty) ApplyRounded();
            };
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("snip", "定制编辑窗标题栏", ex, Core.LogLevel.Debug);
        }

        // 系统背景（云母 / 亚克力，跟着「设置」里主窗口那个选择走）：根底置空让背景透出来，
        // 工具条那行透明、图片区是 in-app 亚克力——不支持就退纯色（Backdrop 管）。
        BackdropTheme.Apply(this, RootGrid);
        ThemeCompat.Apply(RootGrid);                     // 深浅色跟「设置」走（不只是跟系统走）

        _scale = DpiScale();
        _dipW = _pxW / _scale;
        _dipH = _pxH / _scale;

        BaseImage.Width = _dipW;
        BaseImage.Height = _dipH;
        InkLayer.Width = _dipW;
        InkLayer.Height = _dipH;
        CanvasHost.Width = _dipW;
        CanvasHost.Height = _dipH;

        // 窗口：能装下就 1:1 摆开，装不下就按工作区开 + 里面滚（图片本身永远不缩放）
        var work = WorkArea();
        var chromeDip = 96;                              // 标题栏 + 工具栏
        var maxW = Math.Max(360, work.Width / _scale - 40);
        var maxH = Math.Max(260, work.Height / _scale - chromeDip - 40);
        var winW = Math.Min(Math.Max(_dipW + 24, 720), maxW);
        var winH = Math.Min(_dipH, maxH) + chromeDip;
        ClientSize = new Size(winW, winH);
        var x = work.X + Math.Max(0, (int)(work.Width - winW * _scale) / 2);
        var y = work.Y + Math.Max(0, (int)((work.Height - winH * _scale) / 4));
        Position = new PixelPoint(x, y);
    }

    private PixelRect WorkArea()
    {
        try { return Screens.Primary.WorkingArea; }
        catch { return new PixelRect(0, 0, 1920, 1040); }
    }

    /// <summary>截完自动存一份原图（设置 → 常用工具里能关、能改目录，默认桌面）。</summary>
    private async Task AutoSaveAsync()
    {
        try
        {
            if (_frame is null || _bmp is null) return;
            if (!App.Settings.Current.ShotAutoSave) return;

            var path = await ShotSaver.SaveFrameAsync(_frame, _cropX, _cropY, _pxW, _pxH);
            if (string.IsNullOrEmpty(path)) return;

            var name = System.IO.Path.GetFileName(path);
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    Status("已自动保存：" + name);
                    ToolTip.SetTip(StatusText, path);   // 悬停看完整路径
                }
                catch { }
            });
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("snip", "编辑窗自动保存原图", ex);
        }
    }

    private async Task LoadAsync()
    {
        try
        {
            if (_bmp is null) return;
            var img = await ScreenCapture.ToImageAsync(_bmp);
            if (img is not null) BaseImage.Source = img;
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("snip", ex, "编辑窗载入底图");
        }
    }

    private double DpiScale()
    {
        try
        {
            if (RenderScaling > 0) return RenderScaling;
        }
        catch { }
        return 1.0;
    }

    // ── 工具栏 ───────────────────────────────────────────────

    /// <summary>原版 KeyboardAccelerators 的等价物：Ctrl+Z/Y/C/S 直连对应按钮。</summary>
    private void Editor_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.Control) return;
        switch (e.Key)
        {
            case Key.Z: Undo_Click(BtUndo, e!); e.Handled = true; break;
            case Key.Y: Redo_Click(BtRedo, e!); e.Handled = true; break;
            case Key.C: Copy_Click(BtCopy, e!); e.Handled = true; break;
            case Key.S: Save_Click(BtSave, e!); e.Handled = true; break;
        }
    }

    /// <summary>
    /// 工具栏按窗口宽度换密度（自上游 2026-12-06 移植）：宽了就带文字，窄了只留图标，
    /// 保证右边三个动作永远不会被推出可视区。820 是上游实测出来的分界：不带文字时工具条约 705 DIP，
    /// 加上三个二字标签约 795 DIP。
    /// </summary>
    private void UpdateToolbarDensity()
    {
        try
        {
            var width = RootGrid.Bounds.Width;
            var showLabels = width >= 820;
            var visible = showLabels ? true : false;
            TxtCopy.IsVisible = visible;
            TxtSave.IsVisible = visible;
            TxtPin.IsVisible = visible;

            // 粗细那颗的「细/中/粗」一并在窄窗收起：只留图标 + 悬停提示，
            // 否则 720 的最小窗宽下最后一个图标会被挤出可视区（上游 2026-12-06 实测）。
            ThicknessText.IsVisible = visible;
        }
        catch { /* 尺寸还没算好，下次再调 */ }
    }

    private void Tool_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string tag) return;
        SelectTool(tag switch
        {
            "marker" => Tool.Marker,
            "arrow" => Tool.Arrow,
            "rect" => Tool.Rect,
            "ellipse" => Tool.Ellipse,
            "text" => Tool.Text,
            "number" => Tool.Number,
            "mosaic" => Tool.Mosaic,
            _ => Tool.Pen,
        });
    }

    private void SelectTool(Tool t)
    {
        _tool = t;
        var sel = new SolidColorBrush(Color.FromArgb(60, 0, 120, 212));
        var none = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));

        foreach (var (btn, own) in new (Button, Tool)[]
        {
            (BtPen, Tool.Pen), (BtMarker, Tool.Marker), (BtArrow, Tool.Arrow),
            (BtRect, Tool.Rect), (BtEllipse, Tool.Ellipse), (BtText, Tool.Text),
            (BtNumber, Tool.Number), (BtMosaic, Tool.Mosaic),
        })
        {
            var on = own == t;
            btn.Background = on ? sel : none;
            btn.BorderBrush = new SolidColorBrush(on ? Color.FromArgb(255, 0, 120, 212) : Color.FromArgb(0, 0, 0, 0));
            btn.BorderThickness = new Thickness(1);
        }

        try
        {
            // 工具条上那颗小色块随时显示当前颜色，不用打开面板也知道用的哪支（上游 2026-12-06）
            ColorDot.Background = new SolidColorBrush(_color);
            NumberBadge.BorderBrush = new SolidColorBrush(_color);
            NumberBadgeText.Foreground = new SolidColorBrush(_color);
        }
        catch { }
    }

    private void BuildPalette()
    {
        _palette.Clear();
        _palette.Add(Color.FromArgb(255, 232, 17, 35));    // 红
        _palette.Add(Color.FromArgb(255, 255, 140, 0));    // 橙
        _palette.Add(Color.FromArgb(255, 255, 214, 10));   // 黄
        _palette.Add(Color.FromArgb(255, 16, 185, 129));   // 绿
        _palette.Add(Color.FromArgb(255, 0, 120, 212));    // 蓝
        _palette.Add(Color.FromArgb(255, 255, 255, 255));  // 白
        _palette.Add(Color.FromArgb(255, 0, 0, 0));        // 黑

        // 上游 2026-12-06：色块从 22 放大到 34 —— 塞进弹出面板后空间够，手指也按得准；
        // 面板换成 4 列网格（上游 WinUI 的 Grid.SetColumn/SetRow 布局）。
        // ⚠️ Avalonia 的 Grid 没有 RowSpacing/ColumnSpacing（WinUI 才有），间距由色块 Margin 顶上。
        ColorStrip.Children.Clear();
        for (var i = 0; i < _palette.Count; i++)
        {
            var c = _palette[i];
            var swatch = new Border
            {
                Width = 34,
                Height = 34,
                Margin = new Thickness(3),
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(c),
                BorderThickness = new Thickness(2),
                BorderBrush = new SolidColorBrush(SwatchLine()),
                Tag = c,
            };
            Grid.SetColumn(swatch, i % 4);
            Grid.SetRow(swatch, i / 4);
            swatch.Tapped += (s, _) =>
            {
                if (s is Border sb && sb.Tag is Color cc)
                {
                    _color = cc;
                    PaintPalette();
                    try { BtColor.Flyout?.Hide(); } catch { }
                }
            };
            ColorStrip.Children.Add(swatch);
        }

        PaintPalette();
    }

    /// <summary>调色板小方块的描边：浅色底用黑、深色底用白，不然深色下看不见边。</summary>
    private Color SwatchLine()
        => RootGrid.ActualThemeVariant == ThemeVariant.Dark
            ? Color.FromArgb(70, 255, 255, 255)
            : Color.FromArgb(60, 0, 0, 0);

    private void PaintPalette()
    {
        foreach (var child in ColorStrip.Children)
        {
            if (child is not Border b || b.Tag is not Color c) continue;
            var isSel = c == _color;
            b.BorderThickness = new Thickness(isSel ? 3 : 2);
            b.BorderBrush = new SolidColorBrush(isSel ? Color.FromArgb(255, 0, 120, 212) : SwatchLine());
        }
    }

    private void Thickness_Click(object? sender, RoutedEventArgs e)
    {
        _thicknessStep = (_thicknessStep + 1) % 3;
        (_thickness, ThicknessText.Text) = _thicknessStep switch
        {
            0 => (3.0, "细"),
            2 => (11.0, "粗"),
            _ => (6.0, "中"),
        };
    }

    // ── 画 ──────────────────────────────────────────────────

    private void Ink_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_drawing || _textPending) return;
        var pt = e.GetPosition(InkLayer);

        if (_tool == Tool.Text)
        {
            _ = PromptTextAsync(pt);
            return;
        }

        // 序号：单击就落一个数字，不进入拖拽（上游 2026-12-06）。触屏点一下也成立。
        if (_tool == Tool.Number)
        {
            AddNumberBadge(pt);
            e.Handled = true;
            return;
        }

        _drawing = true;
        _start = pt;
        try { e.Pointer.Capture(InkLayer); } catch { }

        var brush = new SolidColorBrush(_color);

        switch (_tool)
        {
            case Tool.Pen:
            case Tool.Marker:
                // ⚠️ WinUI 的 StrokeLineJoin/StrokeStartLineCap/StrokeEndLineCap：Avalonia 的 Shape.Stroke
                //    只接受 IBrush，圆头线帽没有对应属性（Pen 的 cap/join 无法回灌进 Shape 渲染管线）。
                //    降级：仅保留颜色与粗细，笔迹端点为方头（视觉差异极小）。
                _stroke = new Polyline
                {
                    Stroke = brush,
                    StrokeThickness = _tool == Tool.Marker ? _thickness * 3 : _thickness,
                    Opacity = _tool == Tool.Marker ? 0.32 : 1.0,
                };
                _stroke.Points.Add(pt);
                InkLayer.Children.Add(_stroke);
                break;

            case Tool.Arrow:
                //（同上：线帽/连接方式无对应属性，仅保留颜色与粗细）
                _stroke = new Polyline
                {
                    Stroke = brush,
                    StrokeThickness = _thickness,
                };
                _stroke.Points.Add(pt);
                _stroke.Points.Add(pt);
                InkLayer.Children.Add(_stroke);
                break;

            case Tool.Rect:
                _shape = new Rectangle { Stroke = brush, StrokeThickness = _thickness, Fill = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)) };
                InkLayer.Children.Add(_shape);
                break;

            case Tool.Ellipse:
                _shape = new Ellipse { Stroke = brush, StrokeThickness = _thickness, Fill = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)) };
                InkLayer.Children.Add(_shape);
                break;

            case Tool.Mosaic:
                _shape = new Rectangle
                {
                    Stroke = new SolidColorBrush(Color.FromArgb(255, 80, 80, 80)),
                    StrokeThickness = 1,
                    // ⚠️ Avalonia 没有 DoubleCollection，工程统一用 AvaloniaList<double>（见 ImageColorToolPage）
                    StrokeDashArray = new Avalonia.Collections.AvaloniaList<double> { 4, 3 },
                    Fill = new SolidColorBrush(Color.FromArgb(56, 0, 0, 0)),
                };
                InkLayer.Children.Add(_shape);
                break;
        }

        e.Handled = true;
    }

    private void Ink_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_drawing) return;
        var pt = e.GetPosition(InkLayer);

        if (_stroke is not null)
        {
            if (_tool == Tool.Arrow)
            {
                UpdateArrow(_stroke, _start, pt);
            }
            else
            {
                _stroke.Points.Add(pt);
            }
        }
        else if (_shape is not null)
        {
            PlaceRect(_shape, new Rect(
                Math.Min(_start.X, pt.X), Math.Min(_start.Y, pt.Y),
                Math.Abs(pt.X - _start.X), Math.Abs(pt.Y - _start.Y)));
        }

        e.Handled = true;
    }

    private void Ink_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_drawing) return;
        _drawing = false;
        try { e.Pointer.Capture(null); } catch { }

        var end = e.GetPosition(InkLayer);
        var moved = Math.Abs(end.X - _start.X) + Math.Abs(end.Y - _start.Y);

        if (_stroke is not null)
        {
            // 点一下没动 → 不要这一笔
            if (moved < 3) InkLayer.Children.Remove(_stroke);
            else Commit(_stroke);
            _stroke = null;
        }
        else if (_shape is not null)
        {
            var rect = new Rect(
                Math.Min(_start.X, end.X), Math.Min(_start.Y, end.Y),
                Math.Abs(end.X - _start.X), Math.Abs(end.Y - _start.Y));

            if (rect.Width < 3 || rect.Height < 3 || moved < 3)
            {
                InkLayer.Children.Remove(_shape);
            }
            else if (_tool == Tool.Mosaic)
            {
                InkLayer.Children.Remove(_shape);        // 换成一格一格的颜色块
                AddMosaic(rect);
            }
            else
            {
                Commit(_shape);
            }

            _shape = null;
        }

        e.Handled = true;
    }

    private void Commit(Control el)
    {
        _items.Add(el);
        _redo.Clear();
    }

    private static void UpdateArrow(Polyline line, Point a, Point b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var len = Math.Sqrt(dx * dx + dy * dy);
        line.Points.Clear();
        if (len < 1)
        {
            line.Points.Add(a);
            line.Points.Add(b);
            return;
        }

        var ux = dx / len;
        var uy = dy / len;
        var head = Math.Clamp(len * 0.22, 9, 26);
        var hx = b.X - ux * head;
        var hy = b.Y - uy * head;
        var px = -uy * head * 0.45;
        var py = ux * head * 0.45;

        line.Points.Add(a);
        line.Points.Add(b);
        line.Points.Add(new Point(hx + px, hy + py));
        line.Points.Add(b);
        line.Points.Add(new Point(hx - px, hy - py));
    }

    private static void PlaceRect(Shape shape, Rect r)
    {
        Canvas.SetLeft(shape, r.X);
        Canvas.SetTop(shape, r.Y);
        shape.Width = Math.Max(0, r.Width);
        shape.Height = Math.Max(0, r.Height);
    }

    /// <summary>马赛克：按"截图原始像素"取色，一格一格铺（格数封顶，别造出几万个元素）。</summary>
    private void AddMosaic(Rect rDip)
    {
        var frame = _frame;
        if (frame is null) return;

        var x0 = Math.Clamp((int)Math.Round(rDip.X * _scale), 0, _pxW);
        var y0 = Math.Clamp((int)Math.Round(rDip.Y * _scale), 0, _pxH);
        var x1 = Math.Clamp((int)Math.Round((rDip.X + rDip.Width) * _scale), 0, _pxW);
        var y1 = Math.Clamp((int)Math.Round((rDip.Y + rDip.Height) * _scale), 0, _pxH);

        var w = x1 - x0;
        var h = y1 - y0;
        if (w < 4 || h < 4) return;

        var block = 10;
        while ((long)(w / block + 1) * (h / block + 1) > 1200 && block < 80) block *= 2;

        var group = new Canvas();
        var stride = frame.Width * 4;

        for (var by = y0; by < y1; by += block)
        {
            for (var bx = x0; bx < x1; bx += block)
            {
                var bw = Math.Min(block, x1 - bx);
                var bh = Math.Min(block, y1 - by);

                long r = 0, g = 0, bl = 0;
                var n = 0;
                for (var y = by; y < by + bh; y++)
                {
                    for (var x = bx; x < bx + bw; x++)
                    {
                        var i = (_cropY + y) * stride + (_cropX + x) * 4;
                        if (i < 0 || i + 2 >= frame.Bgra.Length) continue;
                        bl += frame.Bgra[i];
                        g += frame.Bgra[i + 1];
                        r += frame.Bgra[i + 2];
                        n++;
                    }
                }

                if (n == 0) continue;
                var col = Color.FromArgb(255, (byte)(r / n), (byte)(g / n), (byte)(bl / n));
                var cell = new Rectangle { Width = bw / _scale, Height = bh / _scale, Fill = new SolidColorBrush(col) };
                Canvas.SetLeft(cell, bx / _scale);
                Canvas.SetTop(cell, by / _scale);
                group.Children.Add(cell);
            }
        }

        InkLayer.Children.Add(group);
        Commit(group);
    }

    /// <summary>
    /// 序号工具：落一个带数字的圆点，编号自动递增（上游 2026-12-06）。
    /// 讲题时最常用的就是"第一步圈这里、第二步圈那里"，比自己写 1、2、3 快。
    /// ⚠️ 序号存在元素的 <c>Tag</c> 上，撤销之后要重算下一个号，否则会出现 1、2、4 这种断号。
    /// </summary>
    private void AddNumberBadge(Point at)
    {
        const double diameter = 26;
        var badge = new Border
        {
            Width = diameter,
            Height = diameter,
            CornerRadius = new CornerRadius(diameter / 2),
            Background = new SolidColorBrush(_color),
            BorderThickness = new Thickness(1.5),
            BorderBrush = new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)),
            Tag = _numberNext,
            Child = new TextBlock
            {
                Text = _numberNext.ToString(),
                Foreground = new SolidColorBrush(Luminance(_color) > 0.6 ? Colors.Black : Colors.White),
                FontSize = 14,
                FontWeight = FontWeight.SemiBold,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            },
        };

        Canvas.SetLeft(badge, Math.Clamp(at.X - diameter / 2, 0, Math.Max(0, _dipW - diameter)));
        Canvas.SetTop(badge, Math.Clamp(at.Y - diameter / 2, 0, Math.Max(0, _dipH - diameter)));
        InkLayer.Children.Add(badge);
        Commit(badge);

        _numberNext++;
    }

    /// <summary>选中色的亮度（0–1），决定序号里的数字用黑还是白 —— 黄色底上白字看不清。</summary>
    private static double Luminance(Color c)
        => (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;

    /// <summary>撤销 / 清除之后重算下一个编号，避免 1、2、4 断号（上游 2026-12-06）。</summary>
    private void RecountNumbers()
    {
        var max = 0;
        foreach (var el in _items)
            if (el is Border { Tag: int n }) max = Math.Max(max, n);

        _numberNext = max + 1;
    }

    private async Task PromptTextAsync(Point at)
    {
        _textPending = true;
        try
        {
            var box = new TextBox { Watermark = "输入文字", Width = 260 };
            var dlg = new ContentDialog
            {
                Title = "添加文字",
                Content = box,
                PrimaryButtonText = "添加",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
            };

            var res = await dlg.ShowAsync(this);
            var text = box.Text?.Trim();
            if (res != ContentDialogResult.Primary || string.IsNullOrEmpty(text)) return;

            var tb = new TextBlock
            {
                Text = text,
                Foreground = new SolidColorBrush(_color),
                FontSize = 10 + _thickness * 1.6,
                FontWeight = FontWeight.SemiBold,
            };
            Canvas.SetLeft(tb, at.X);
            Canvas.SetTop(tb, Math.Max(0, at.Y - 12));
            InkLayer.Children.Add(tb);
            Commit(tb);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("snip", "编辑窗文字工具", ex);
        }
        finally
        {
            _textPending = false;
        }
    }

    // ── 撤销 / 重做 / 清除 ────────────────────────────────────

    private void Undo_Click(object? sender, RoutedEventArgs e)
    {
        if (_items.Count == 0) return;
        var last = _items[^1];
        _items.RemoveAt(_items.Count - 1);
        InkLayer.Children.Remove(last);
        _redo.Add(last);
        RecountNumbers();
    }

    private void Redo_Click(object? sender, RoutedEventArgs e)
    {
        if (_redo.Count == 0) return;
        var el = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        InkLayer.Children.Add(el);
        _items.Add(el);
    }

    private void Clear_Click(object? sender, RoutedEventArgs e)
    {
        InkLayer.Children.Clear();
        _items.Clear();
        _redo.Clear();
        _numberNext = 1;
        Status("已清除所有标注");
    }

    // ── 三个动作 ─────────────────────────────────────────────

    private async void Copy_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var png = await ComposeAsync();
            if (png is null) { Status("合成失败"); return; }

            // ⚠️ 原版剪贴板吃 PNG（WinUI DataPackage）；本移植版的 CopyToClipboardAsync 写
            //    Win32 CF_DIB，要 BMP 字节 —— 这里用 GDI+ 把 PNG 解码重编成 BMP（含文件头，
            //    服务端自己剥掉 14 字节文件头换 DIB）。
            using var pngStream = new MemoryStream(png);
            using var img = System.Drawing.Image.FromStream(pngStream);
            using var gdiBmp = new System.Drawing.Bitmap(img);
            using var bmpStream = new MemoryStream();
            gdiBmp.Save(bmpStream, System.Drawing.Imaging.ImageFormat.Bmp);
            await ScreenCapture.CopyToClipboardAsync(bmpStream.ToArray());

            Status("已复制到剪贴板");
            ScreenCapture.Log($"剪贴板写入｜来源=编辑窗｜尺寸={_pxW}x{_pxH}｜结果=成功");
        }
        catch (Exception ex)
        {
            Status("复制失败");
            Core.AppLog.Catch("snip", "写入剪贴板", ex);
        }
    }

    private async void Save_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var png = await ComposeAsync();
            if (png is null) { Status("合成失败"); return; }

            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;

            // 原版 FileSavePicker（PicturesLibrary + .png 过滤）的等价物
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                SuggestedFileName = $"截图_{DateTime.Now:yyyyMMdd_HHmmss}",
                DefaultExtension = "png",
                FileTypeChoices = new List<FilePickerFileType>
                {
                    new("PNG 图片") { Patterns = new[] { "*.png" } },
                },
            });
            if (file is null) return;

            await using (var s = await file.OpenWriteAsync())
            {
                await s.WriteAsync(png, 0, png.Length);
            }
            Status("已保存：" + file.Name);
            ScreenCapture.Log($"保存截图｜路径={file.Path}｜尺寸={_pxW}x{_pxH}｜结果=成功");
        }
        catch (Exception ex)
        {
            Status("保存失败");
            Core.AppLog.Catch("snip", "保存截图", ex);
        }
    }

    private async void Pin_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var png = await ComposeAsync();
            if (png is null) { Status("合成失败"); return; }
            StickerWindow.Pin(png, _shotX, _shotY, _pxW, _pxH);
            ScreenCapture.Log($"钉图窗口创建｜尺寸={_pxW}x{_pxH}｜结果=成功");
            Close();
        }
        catch (Exception ex)
        {
            Status("钉图失败");
            Core.AppLog.Catch("snip", "创建钉图窗口", ex);
        }
    }

    /// <summary>把「底图 + 标注」合成成 PNG（按物理像素输出）。
    /// ⚠️ 原版 RenderAsync 是异步的；Avalonia 的 Render 同步，语义一致（当帧渲染）。</summary>
    private Task<byte[]?> ComposeAsync()
    {
        try
        {
            var status = StatusText.Text;
            StatusText.Text = "";                        // 别把状态字也照进去

            var w = Math.Max(1, (int)Math.Ceiling(_dipW * _scale));
            var h = Math.Max(1, (int)Math.Ceiling(_dipH * _scale));

            // ⚠️ 必须 using：RenderTargetBitmap 背后是一整张 GPU/CPU 位图，
            //    每次截图/剪贴板都 new 一个而不 Dispose，连着截十几次就是几百 MB。
            using var rtb = new RenderTargetBitmap(new PixelSize(w, h), new Vector(96 * _scale, 96 * _scale));
            rtb.Render(CanvasHost);

            StatusText.Text = status;

            using var ms = new MemoryStream();
            rtb.Save(ms);                                // Avalonia 的 Save 默认就编 PNG
            return Task.FromResult<byte[]?>(ms.ToArray());
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("snip", ex, $"合成输出图｜尺寸={_pxW}x{_pxH}");
            return Task.FromResult<byte[]?>(null);
        }
    }

    private void Status(string text)
    {
        try
        {
            StatusText.Text = text;
            _statusTimer?.Stop();
            _statusTimer?.Start();
        }
        catch { }
    }
}
