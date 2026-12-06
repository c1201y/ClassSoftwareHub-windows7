using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// 星海窗口（自上游 dv1.2.3-insider1.1 移植）。
///
/// <para>
/// 关于页的「应用信息卡」改为连续点击后出现的弹层：分层星点 + 流星 + 中心星球，
/// 点星球五次显示版本信息。上游 595 行 WinUI 代码，这里按 Avalonia 重写同一交互。
/// </para>
///
/// <para>
/// ⚠️ 星点在 <see cref="Canvas"/> 里以 <see cref="Ellipse"/> 呈现，逐帧只改 Margin / Opacity，
/// 不重建控件树 —— 480 个点每帧重建会卡死 UI 线程（上游同样按"只更新不重建"写）。
/// </para>
/// </summary>
public sealed partial class AboutAmbientWindow : Window
{
    private const int StarCount = 260;
    private const int MeteorIntervalMs = 3200;
    private const int ClickWindowMs = 560;
    private const int ClickTarget = 5;

    private static AboutAmbientWindow? _instance;

    // TransformGroup 子项不生成命名字段，变换对象在代码里建
    private readonly ScaleTransform _sceneScale = new();
    private readonly TranslateTransform _sceneShift = new();
    private readonly TransformGroup _sceneTransform = new();

    private readonly Random _random = new();
    private readonly List<Ellipse> _stars = new();
    private readonly List<double> _starDepth = new();
    private readonly List<double> _starPhase = new();

    private DispatcherTimer? _renderTimer;
    private DispatcherTimer? _meteorTimer;
    private DispatcherTimer? _clickTimer;

    private int _planetClicks;
    private long _animStartMs;

    private double _scale = 1;
    private double _tx;
    private double _ty;
    private bool _dragging;
    private Point _lastPoint;
    private long _lastClickMs;
    private Point _lastClickPos;

    private AboutAmbientWindow()
    {
        InitializeComponent();

        _sceneTransform.Children.Add(_sceneScale);
        _sceneTransform.Children.Add(_sceneShift);
        SceneHost.RenderTransform = _sceneTransform;

        VersionText.Text = $"{ShellConfig.DisplayTag}　·　{ShellConfig.SiteVersionTarget}";

        Loaded += (_, _) => StartScene();
        Closed += (_, _) => Teardown();
    }

    public static new void Show()
    {
        try
        {
            _instance ??= new AboutAmbientWindow();
            if (!_instance.IsVisible) _instance.ShowWindowCore();
            _instance.Activate();
            _instance.Focus();
        }
        catch (Exception ex)
        {
            AppLog.Exception("ambient", ex, "打开星海窗口");
        }
    }

    private void ShowWindowCore() => base.Show();

    public static void CloseForExit()
    {
        var w = _instance;
        _instance = null;
        try { w?.Close(); } catch { }
    }

    private void StartScene()
    {
        if (_renderTimer is not null) return;

        BuildStars();
        RenderStars();

        _animStartMs = Environment.TickCount64;

        _renderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _renderTimer.Tick += (_, _) => RenderStars();
        _renderTimer.Start();

        ScheduleMeteor();
    }

    private void Teardown()
    {
        _renderTimer?.Stop();
        _meteorTimer?.Stop();
        _clickTimer?.Stop();
        _renderTimer = null;
        _meteorTimer = null;
        _clickTimer = null;
        _instance = null;
    }

    private void BuildStars()
    {
        if (_stars.Count > 0) return;

        var palette = new[]
        {
            Color.FromArgb(255, 255, 255, 255),
            Color.FromArgb(255, 198, 220, 255),
            Color.FromArgb(255, 157, 191, 255),
            Color.FromArgb(255, 255, 232, 190),
            Color.FromArgb(255, 188, 238, 255),
        };

        var w = Math.Max(1, SceneHost.Bounds.Width);
        var h = Math.Max(1, SceneHost.Bounds.Height);

        for (var i = 0; i < StarCount; i++)
        {
            var depth = 0.2 + _random.NextDouble() * 0.8;   // 0.2 近 … 1.0 远
            var size = 1.0 + (1.0 - depth) * 2.2;

            var star = new Ellipse
            {
                Width = size,
                Height = size,
                Fill = new SolidColorBrush(palette[_random.Next(palette.Length)]),
                IsHitTestVisible = false,
            };

            var x = _random.NextDouble() * w;
            var y = _random.NextDouble() * h;
            Canvas.SetLeft(star, x);
            Canvas.SetTop(star, y);

            StarCanvas.Children.Add(star);
            _stars.Add(star);
            _starDepth.Add(depth);
            _starPhase.Add(_random.NextDouble() * Math.PI * 2);
        }
    }

    private void RenderStars()
    {
        var w = Math.Max(1, StarCanvas.Bounds.Width);
        var h = Math.Max(1, StarCanvas.Bounds.Height);
        var t = (Environment.TickCount64 - _animStartMs) / 1000.0;

        for (var i = 0; i < _stars.Count; i++)
        {
            var star = _stars[i];
            var depth = _starDepth[i];
            var phase = _starPhase[i];

            // 近的星漂移快、闪烁明显；远的几乎不动
            var drift = (1.0 - depth) * 6.0;
            var x = (Canvas.GetLeft(star) + drift * 0.02 * Math.Sin(t * 0.7 + phase) + w) % w;
            var y = (Canvas.GetTop(star) + drift * 0.01 * Math.Cos(t * 0.5 + phase) + h) % h;

            Canvas.SetLeft(star, x);
            Canvas.SetTop(star, y);
            star.Opacity = 0.35 + 0.45 * (0.5 + 0.5 * Math.Sin(t * (1.2 + depth) + phase));
        }
    }

    private void ScheduleMeteor()
    {
        _meteorTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(MeteorIntervalMs) };
        _meteorTimer.Tick -= MeteorTick;
        _meteorTimer.Tick += MeteorTick;
        _meteorTimer.Start();
    }

    private void MeteorTick(object? sender, EventArgs e)
    {
        _meteorTimer?.Stop();
        SpawnMeteor();
        ScheduleMeteor();
    }

    private void SpawnMeteor()
    {
        try
        {
            var w = Math.Max(1, MeteorCanvas.Bounds.Width);
            var h = Math.Max(1, MeteorCanvas.Bounds.Height);

            var line = new Line
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(120, 90),
                Stroke = new SolidColorBrush(Color.FromArgb(200, 184, 228, 255)),
                StrokeThickness = 1.5,
                IsHitTestVisible = false,
            };

            Canvas.SetLeft(line, _random.NextDouble() * w * 0.8);
            Canvas.SetTop(line, _random.NextDouble() * h * 0.5);
            MeteorCanvas.Children.Add(line);

            var start = Environment.TickCount64;
            DispatcherTimer.RunOnce(() =>
            {
                try { MeteorCanvas.Children.Remove(line); } catch { }
            }, TimeSpan.FromMilliseconds(900));

            _ = start;   // 只占个位：动画由下面的定时回调驱动
        }
        catch
        {
            // 视觉特效失败不影响主功能
        }
    }

    // ── 星球点击：连点五次显示版本 ─────────────────────────────────

    private void Planet_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var now = Environment.TickCount64;
        var pos = e.GetPosition(this);

        if (now - _lastClickMs > ClickWindowMs
            || Math.Abs(pos.X - _lastClickPos.X) > 40
            || Math.Abs(pos.Y - _lastClickPos.Y) > 40)
        {
            _planetClicks = 0;
        }

        _lastClickMs = now;
        _lastClickPos = pos;
        _planetClicks++;

        if (_planetClicks >= ClickTarget)
        {
            _planetClicks = 0;
            InfoPanel.IsVisible = true;
            InfoPanel.Opacity = 1;
        }

        e.Handled = true;
    }

    private void InfoClose_Click(object? sender, RoutedEventArgs e) => InfoPanel.IsVisible = false;

    // ── 场景平移 / 缩放 ─────────────────────────────────────────────

    private void Root_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (InfoPanel.IsVisible) return;

        var pos = e.GetPosition(this);

        // 双击复位
        var now = Environment.TickCount64;
        var dx = pos.X - _lastClickPos.X;
        var dy = pos.Y - _lastClickPos.Y;
        if (now - _lastClickMs <= 380 && dx * dx + dy * dy <= 100)
        {
            _scale = 1;
            _tx = 0;
            _ty = 0;
            ApplyTransform();
        }

        _lastClickMs = now;
        _lastClickPos = pos;

        _dragging = true;
        _lastPoint = pos;
        e.Pointer.Capture(this);
    }

    private void Root_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_dragging) return;

        var pos = e.GetPosition(this);
        _tx += pos.X - _lastPoint.X;
        _ty += pos.Y - _lastPoint.Y;
        _lastPoint = pos;
        ApplyTransform();
    }

    private void Root_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _dragging = false;
        try { e.Pointer.Capture(null); } catch { }
    }

    private void Root_Wheel(object? sender, PointerWheelEventArgs e)
    {
        var target = Math.Clamp(_scale * Math.Pow(1.12, e.Delta.Y), 0.5, 3.0);
        if (Math.Abs(target - _scale) < 1e-6) return;

        var p = e.GetPosition(SceneHost);
        var cx = SceneHost.Bounds.Width / 2;
        var cy = SceneHost.Bounds.Height / 2;

        _tx = p.X - cx - (target / _scale) * (p.X - cx - _tx);
        _ty = p.Y - cy - (target / _scale) * (p.Y - cy - _ty);
        _scale = target;

        ApplyTransform();
        e.Handled = true;
    }

    private void ApplyTransform()
    {
        _sceneScale.ScaleX = _scale;
        _sceneScale.ScaleY = _scale;
        _sceneShift.X = _tx;
        _sceneShift.Y = _ty;
    }

    private void Close_Click(object? sender, RoutedEventArgs e) => Close();

    private void Root_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not Key.Escape) return;

        if (InfoPanel.IsVisible)
        {
            InfoPanel.IsVisible = false;
            e.Handled = true;
            return;
        }

        Close();
        e.Handled = true;
    }
}
