using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Views
{
    /// <summary>
    /// ClassIsland 环境下的「课件续页」小组件（2026-11-29）。
    /// 用户要求：检测到 CI 时，课件续页的悬浮窗/整块面板都不给，只给这么一个小挂件。
    /// 非激活窗口（点它不抢焦点），可拖动，右上角关闭。
    /// </summary>
    public sealed class PptResumeWidgetWindow : Window
    {
        private static PptResumeWidgetWindow? _open;
        private readonly TextBlock _title;
        private readonly TextBlock _state;

        public static bool IsOpen => _open is not null;

        private static string Title(ClassSoftwareHub.Desktop.SlideSync.CardState st)
        {
            if (!string.IsNullOrWhiteSpace(st.Context)) return st.Context;
            if (!string.IsNullOrWhiteSpace(st.FileName)) return System.IO.Path.GetFileNameWithoutExtension(st.FileName);
            return "课件续页";
        }

        public static void Toggle()
        {
            if (_open is not null) { _open.Close(); return; }
            var w = new PptResumeWidgetWindow();
            _open = w;
            w.Closed += (_, _) => _open = null;
            w.Show();
        }

        public PptResumeWidgetWindow()
        {
            SystemDecorations = SystemDecorations.None;
            CanResize = false;
            Topmost = true;
            ShowInTaskbar = false;
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
            Background = Brushes.Transparent;
            Width = 300;
            Height = 118;

            var state = PptResumeService.Current.CurrentStateSnapshot();

            _title = new TextBlock
            {
                Text = Title(state),
                FontSize = 15,
                FontWeight = FontWeight.SemiBold,
            };
            _state = new TextBlock
            {
                Text = state.Showing ? "放映中" : "等待放映",
                FontSize = 12,
                Opacity = 0.65,
                Margin = new Thickness(0, 2, 0, 0),
            };

            var text = new StackPanel { Spacing = 0 };
            text.Children.Add(_title);
            text.Children.Add(_state);

            var close = new Button
            {
                Content = new Avalonia.Controls.Shapes.Path(),
                Width = 22, Height = 22, Padding = new Thickness(0),
                Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Opacity = 0.6,
            };
            close.Click += (_, _) => Close();
            ToolTip.SetTip(close, "关闭");

            var resume = new Button { Content = "续页", Padding = new Thickness(14, 6, 14, 6) };
            resume.Click += (_, _) => { try { PptResumeService.Current.ResumeCurrent(); } catch { } };
            var open = new Button { Content = "打开面板", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(8, 0, 0, 0) };
            open.Click += (_, _) => { try { PptResumeService.Current.OpenPanel(forceFull: true); } catch { } };

            var bar = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 0,
                Margin = new Thickness(0, 10, 0, 0),
                Children = { resume, open },
            };

            var root = new DockPanel { Margin = new Thickness(14, 10, 14, 12) };
            DockPanel.SetDock(close, Dock.Right);
            root.Children.Add(close);
            DockPanel.SetDock(text, Dock.Top);
            root.Children.Add(text);
            root.Children.Add(bar);

            Content = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x1E, 0x1E, 0x1E)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Child = root,
            };

            Position = new PixelPoint(
                Math.Max(0, (int)(Screens.Primary?.WorkingArea.Right - Width - 40 ?? 1200)),
                Math.Max(0, (int)(Screens.Primary?.WorkingArea.Bottom - Height - 120 ?? 700)));

            // 拖动整窗
            var dragging = false;
            Point start = default;
            PixelPoint origin = default;
            this.PointerPressed += (_, e) => { dragging = true; start = e.GetPosition(this); origin = Position; };
            this.PointerReleased += (_, _) => dragging = false;
            this.PointerMoved += (_, e) =>
            {
                if (!dragging) return;
                var p = e.GetPosition(this);
                Position = new PixelPoint((int)(origin.X + p.X - start.X), (int)(origin.Y + p.Y - start.Y));
            };

            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
            timer.Tick += (_, _) =>
            {
                try
                {
                    var st = PptResumeService.Current.CurrentStateSnapshot();
                    _title.Text = Title(st);
                    _state.Text = st.Showing ? "放映中" : "等待放映";
                }
                catch { }
            };
            timer.Start();
        }
    }
}
