using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Platform;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages.Tools;

/// <summary>
/// 课堂计时器：倒计时 / 秒表，到点响铃（大字号方便投影）。
///
/// <para>
/// 倒计时的状态**不放在页面里**（自上游 dv1.2.3-insider1.2 移植）：页面切走就被销毁，
/// 原来铃由页面的 Tick 触发、<c>Unloaded</c> 里又停表 ⇒ 切去放 PPT 就再也不响。
/// 现在倒计时跑在 <see cref="Services.ClassroomTimer"/> 上，本页只负责显示与按钮。
/// 秒表仍是本页的即时工具（切走归零，不需要跨页存活）。
/// </para>
/// </summary>
public sealed partial class TimerToolPage : PageBase
{
    private enum Mode { Countdown, Stopwatch }

    private const double BarWidth = 520;

    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _blink;
    private readonly Stopwatch _sw = new();

    private Mode _mode = Mode.Countdown;
    private long _totalMs = 5 * 60 * 1000;
    private long _remainMs = 5 * 60 * 1000;
    private long _baseMs;
    private bool _running;
    private bool _finished;
    private bool _syncingMode;      // SetMode 回写模式卡时挡一下 Checked 回调

    public TimerToolPage()
    {
        InitializeComponent();
        ActualThemeVariantChanged += (_, _) => SyncInputs();   // 主题换了重刷大号数字颜色

        // 分 / 秒任一格被改动 → 重算总时长（两格共用一个处理函数）
        MinBox.ValueChanged += Duration_Changed;
        SecBox.ValueChanged += Duration_Changed;

        // 原版 DispatcherQueue.CreateTimer() + IsRepeating=true；
        // Avalonia 的 DispatcherTimer 天生就是重复计时，没有 IsRepeating 这个属性（语义一致）
        _timer = new DispatcherTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(100);
        _timer.Tick += (_, _) => OnTick();

        // 到点后大数字闪烁（网页版是 0.9s 一次，这里用 450ms 明暗交替）
        _blink = new DispatcherTimer();
        _blink.Interval = TimeSpan.FromMilliseconds(450);
        _blink.Tick += (_, _) => Display.Opacity = Display.Opacity < 0.9 ? 1 : 0.35;

        // 倒计时由 ClassroomTimer 驱动（切页也继续跑、到点也照样响）；
        // 页面只在 Loaded / Unloaded 之间订阅，⛔ 不能常驻订阅 —— 会把页面钉在内存里。
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;

        ApplyTime();
        UpdateDisplay();

        // 初始时长 5 分 00 秒（初值一律在代码里赋，别写在 XAML 上）
        _syncingTime = true;
        MinBox.Value = 5;
        SecBox.Value = 0;
        _syncingTime = false;
        ApplyTime();

        // 初始模式：倒计时（卡片初值一律在代码里赋，不能写在 XAML 上）
        SetMode(Mode.Countdown);

        // 模式那一行右侧那两个控件：铃声按钮文案、时钟背景开关的初值（同样一律在代码里赋）
        SyncAlarmButton();
        _syncingToggles = true;
        // ⚠️ 原版 ToggleSwitch.IsOn → Avalonia 的 ToggleSwitch.IsChecked（bool?），语义一致。
        ClockBgSwitch.IsChecked = App.Settings.Current.TimerUseClockBackground;
        _syncingToggles = false;
    }

    /// <summary>
    /// 进入页面：把倒计时接到全局状态上。
    /// 如果用户上次切走时倒计时还在跑，这里要把它「接回来」显示，而不是从 5 分钟重新开始。
    /// </summary>
    private void OnPageLoaded(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        Services.ClassroomTimer.Tick += OnGlobalTick;
        Services.ClassroomTimer.Reached += OnGlobalReached;

        // 全局状态可能比本页新（切页期间一直在跑）：以它为准回灌本页字段
        AdoptGlobalState();
    }

    private void OnPageUnloaded(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        Services.ClassroomTimer.Tick -= OnGlobalTick;
        Services.ClassroomTimer.Reached -= OnGlobalReached;

        // ⚠️ 只停本页自己的秒表与闪烁，**不停倒计时** —— 停了就不响了，正是这次要修的病。
        //    倒计时的生命周期由 ClassroomTimer 自己管。
        //
        // ⛔ 秒表定时器必须在这里一起停：本页是被 Frame 缓存的，Unloaded 之后如果
        //    _timer 还在 100ms 一拍地跑，UpdateDisplay() 会往**已经脱离可视树**的控件里写，
        //    既白烧 CPU，也可能在控件已释放后触发异常。
        _blink.Stop();
        _timer.Stop();
        Services.TimerAlarm.Stop();
        Display.Opacity = 1;
    }

    /// <summary>切走再回来：把全局倒计时的状态搬回本页字段。</summary>
    private void AdoptGlobalState()
    {
        if (_mode != Mode.Countdown) return;

        _running = Services.ClassroomTimer.Running;
        _finished = Services.ClassroomTimer.Finished;

        if (Services.ClassroomTimer.TotalMs > 0) _totalMs = Services.ClassroomTimer.TotalMs;
        _remainMs = Services.ClassroomTimer.RemainingMs();
        if (_remainMs <= 0 && !_running) _remainMs = _finished ? 0 : _totalMs;

        if (_finished) _blink.Start();
        UpdateDisplay();
        SyncInputs();
    }

    private void OnGlobalTick()
    {
        if (_mode != Mode.Countdown) return;

        _remainMs = Services.ClassroomTimer.RemainingMs();
        _running = Services.ClassroomTimer.Running;
        UpdateDisplay();
    }

    private void OnGlobalReached()
    {
        if (_mode != Mode.Countdown) return;

        _remainMs = 0;
        _running = false;
        _finished = true;
        UpdateDisplay();
        SyncInputs();
        _blink.Start();     // 铃已经在 ClassroomTimer 里响过了，这里只管视觉
    }

    private bool _syncingTime;       // 程序里改分/秒数字框时挡一下事件
    private bool _syncingToggles;    // 程序里回写开关状态时挡一下 Toggled

    /// <summary>把计时器丢到工具浮窗里跑。</summary>
    private void OpenPalette_Click(object? sender, RoutedEventArgs e)
        => Views.ToolPaletteWindow.ShowTool("timer");

    // ══════════ 铃声 / 全屏时钟背景（模式行右侧的两个控件）══════════

    /// <summary>菜单里的「试听当前铃声」：到点响的是什么，先听一遍再说。</summary>
    private void AlarmTest_Click(object? sender, RoutedEventArgs e) => Services.TimerAlarm.Play();

    /// <summary>菜单里的「选择自定义铃声…」。</summary>
    private async void AlarmPick_Click(object? sender, RoutedEventArgs e)
    {
        try { await PickAlarmAsync(); }
        catch (Exception ex) { Core.AppLog.Catch("timer", "选择自定义铃声", ex); }
    }

    /// <summary>菜单里的「恢复默认铃声」。</summary>
    private void AlarmReset_Click(object? sender, RoutedEventArgs e)
    {
        Services.TimerAlarm.CustomPath = string.Empty;
        SyncAlarmButton();
    }

    private async Task PickAlarmAsync()
    {
        try
        {
            // ⚠️ Win7 走 FilePickerCompat 兜底（Avalonia 选择器在「库」里选文件会静默失败），
            //    过滤扩展名照搬 Services.TimerAlarm.Extensions。
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;

            var r = await FilePickerCompat.PickFilesAsync(top, "选择铃声", allowMultiple: false,
                new List<FilePickerFileType>
                {
                    new FilePickerFileType("音频文件")
                    {
                        Patterns = Array.ConvertAll(Services.TimerAlarm.Extensions, ext => "*" + ext),
                    },
                });
            if (r.Error is not null) { Core.AppLog.Warn("timer", $"选择铃声｜结果=被拒绝｜原因={r.Error}"); return; }
            if (r.Files.Count == 0) return;

            Services.TimerAlarm.CustomPath = r.Files[0];
            SyncAlarmButton();
            Services.TimerAlarm.Play();     // 挑完立刻响一下试听，省得还要等一轮倒计时才知道好不好听
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("timer", "选择铃声", ex);
        }
    }

    /// <summary>把按钮文案与提示刷成"当前用的是哪个铃声"。</summary>
    private void SyncAlarmButton()
    {
        var name = Services.TimerAlarm.DisplayName;
        var custom = !string.IsNullOrWhiteSpace(Services.TimerAlarm.CustomPath);

        // 文件名可能很长：按钮上只留一截，全名放提示里
        AlarmButton.Content = custom
            ? "铃声：" + (name.Length > 12 ? name.Substring(0, 12) + "…" : name)
            : "自定义铃声";

        ToolTip.SetTip(AlarmButton, custom
            ? $"当前铃声：{name}\n单击可以换一个，或恢复默认。"
            : "换一个自己的到点铃声（默认用内置的那段）。");

        // 「恢复默认」只在真用了自定义铃声时可用（原版每次搭菜单时算，这里每次刷新统一给）
        AlarmResetItem.IsEnabled = custom;
    }

    private void ClockBg_Toggled(object? sender, RoutedEventArgs e)
    {
        if (_syncingToggles) return;
        // ⚠️ 原版 ToggleSwitch.IsOn → Avalonia 的 ToggleSwitch.IsChecked（bool?），语义一致。
        App.Settings.Current.TimerUseClockBackground = ClockBgSwitch.IsChecked == true;
        App.Settings.Save();
    }

    /// <summary>
    /// 模式卡被点（Click 而不是 Checked —— 见 axaml 里 2026-10-15 的注释）。
    /// SetMode 是选中状态的唯一权威：先把模式落定，再由它回写两张卡的 IsChecked。
    /// </summary>
    private void Mode_Click(object? sender, RoutedEventArgs e)
    {
        if (_syncingMode) return;
        var mode = sender == BtnStopwatch ? Mode.Stopwatch : Mode.Countdown;
        if (mode == _mode) return;      // 点的就是当前模式：不动计时器
        SetMode(mode);
    }

    private void SetMode(Mode mode)
    {
        _timer.Stop();
        Services.TimerAlarm.Stop();     // 换模式就别让上一轮的铃追着响
        Services.ClassroomTimer.Stop(); // 切到秒表 / 重设倒计时时把全局倒计时一并清掉
        _running = false;
        _finished = false;
        _mode = mode;
        _remainMs = _totalMs;
        _baseMs = 0;
        _sw.Reset();

        // 卡片状态跟着走（从「预设分钟数」按钮进来时也可能要切回倒计时）
        _syncingMode = true;
        BtnCountdown.IsChecked = mode == Mode.Countdown;
        BtnStopwatch.IsChecked = mode == Mode.Stopwatch;
        _syncingMode = false;

        // 设定时长那一栏：倒计时显示输入框，秒表显示说明 —— 两种模式共用同一个位置，
        // 不再是一边有内容、另一边留一大块空白（原来秒表模式下整块 Collapsed）。
        var countdown = mode == Mode.Countdown;
        SetupTitle.Text = countdown ? "设定时长" : "秒表模式";
        SetRow.IsVisible = countdown;
        StopwatchHint.IsVisible = !countdown;

        // 全屏按钮两种模式都显示，文案与动作跟着模式走
        FullscreenButton.Content = countdown ? "全屏倒计时" : "全屏秒表";
        ToolTip.SetTip(FullscreenButton, countdown ? "把倒计时铺满整块屏幕，适合投影" : "把秒表铺满整块屏幕，适合投影或比赛计时");

        _blink.Stop();
        UpdateDisplay();
        SyncInputs();
    }

    private void StartPause_Click(object? sender, RoutedEventArgs e)
    {
        if (_mode == Mode.Countdown)
        {
            StartPauseCountdown();
            return;
        }

        if (_running)
        {
            _baseMs += _sw.ElapsedMilliseconds;
            _sw.Reset();
            _timer.Stop();
            _running = false;
            UpdateDisplay();
            SyncInputs();
            return;
        }

        if (_finished)
        {
            _baseMs = 0;
            _finished = false;
        }

        _blink.Stop();
        Services.TimerAlarm.Stop();      // 重新开始 / 继续：把还在响的铃掐掉
        _sw.Restart();
        _timer.Start();
        _running = true;
        UpdateDisplay();
        SyncInputs();
    }

    /// <summary>
    /// 倒计时的开始 / 暂停。状态全部交给 <see cref="Services.ClassroomTimer"/>，
    /// 本页只跟着刷新显示 —— 这样切页之后它还在跑、到点还会响。
    /// </summary>
    private void StartPauseCountdown()
    {
        if (Services.ClassroomTimer.Running)
        {
            Services.ClassroomTimer.Pause();
            _running = false;
            _remainMs = Services.ClassroomTimer.RemainingMs();
            UpdateDisplay();
            SyncInputs();
            return;
        }

        if (_finished)
        {
            _remainMs = _totalMs;
            _finished = false;
        }

        // 0 分 0 秒：没得跑，直接不理（按钮本来就是灰的，这里兜一手键盘回车）
        if (_totalMs <= 0) return;
        if (_remainMs <= 0) _remainMs = _totalMs;

        _blink.Stop();
        Services.TimerAlarm.Stop();      // 重新开始 / 继续：把还在响的铃掐掉

        Services.ClassroomTimer.Start(_totalMs, _remainMs);
        _running = true;
        UpdateDisplay();
        SyncInputs();
    }

    private void Reset_Click(object? sender, RoutedEventArgs e)
    {
        _timer.Stop();
        _blink.Stop();
        Services.TimerAlarm.Stop();

        // 倒计时交给全局层复位，页面自己的开关一并清掉
        Services.ClassroomTimer.Reset();

        _running = false;
        _finished = false;
        _remainMs = _totalMs;
        _baseMs = 0;
        _sw.Reset();
        UpdateDisplay();
        SyncInputs();
    }

    private void Preset_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string tag || !int.TryParse(tag, out var minutes)) return;
        SetMode(Mode.Countdown);
        _syncingTime = true;
        MinBox.Value = minutes;
        SecBox.Value = 0;
        _syncingTime = false;
        ApplyTime();
    }

    /// <summary>全屏投影：倒计时开全屏倒计时、秒表开全屏秒表（都是只读投影，跟着本页一起走）。</summary>
    private void Fullscreen_Click(object? sender, RoutedEventArgs e)
    {
        if (_mode == Mode.Countdown)
            Views.TimerFullscreenWindow.Show(() => _remainMs, () => _totalMs, () => _running);
        else
            Views.StopwatchFullscreenWindow.Show(() => StopwatchElapsedMs, () => _running);
    }

    /// <summary>分 / 秒任一格被改动 → 重算总时长（两格共用一个处理函数）。</summary>
    private void Duration_Changed(object? sender, EventArgs e) => ApplyTime();

    private void ApplyTime()
    {
        if (_syncingTime) return;

        var minutes = MinBox.Value;
        var seconds = SecBox.Value;

        _totalMs = Math.Max(0, (minutes * 60L + seconds) * 1000L);
        // 0 分 0 秒 ⇒ 就显示 00:00（旧版硬抬成 1 秒，输入是 0 显示却是 00:01，看着像秒没生效）。
        // 这时「开始」会被 SyncInputs 置灰，不会真的跑一个 0 秒倒计时。
        if (!_running)
        {
            _remainMs = _totalMs;
            _finished = false;

            // 时长同时交给全局层，切页回来 / 全屏窗口读到的都是这个值
            Services.ClassroomTimer.Configure(_totalMs);

            UpdateDisplay();
            SyncInputs();       // 0 分 0 秒 ⇒ 顺手把「开始」置灰／恢复
        }
    }

    /// <summary>秒表已计毫秒（全屏窗口读的就是这个）。</summary>
    private long StopwatchElapsedMs => _baseMs + (_running ? _sw.ElapsedMilliseconds : 0);

    private void OnTick()
    {
        // 倒计时改由 ClassroomTimer 驱动（OnGlobalTick），这里的定时器只服务秒表
        UpdateDisplay();
    }

    private void Finish()
    {
        _timer.Stop();
        _running = false;
        _finished = true;
        UpdateDisplay();
        SyncInputs();
        _blink.Start();
        // 铃声：以前是 kernel32!Beep(880) 响三下（蜂鸣器音色，投影时后排听不见），
        // 2026-10-04 换成真录音 —— 默认是内嵌那段，用户也能在页顶挑自己的文件。
        // 细节见 Services/TimerAlarm.cs。
        Services.TimerAlarm.Play();
    }

    /// <summary>运行时锁定时长设置与预设（对齐网页版），并同步"到点"的配色。</summary>
    private void SyncInputs()
    {
        MinBox.IsEnabled = !_running;
        SecBox.IsEnabled = !_running;
        foreach (var child in PresetRow.Children)
            if (child is Button b) b.IsEnabled = !_running;

        // 0 分 0 秒时没得跑：把「开始」置灰（跑起来之后要留着当「暂停」，所以只在未运行时判）
        if (!_running) StartButton.IsEnabled = !(_mode == Mode.Countdown && _totalMs <= 0);

        Display.Opacity = 1;
        if (_finished) Display.Foreground = Services.ThemeBrush.AccentText(this);
        else Display.ClearValue(TextBlock.ForegroundProperty);
    }

    private void UpdateDisplay()
    {
        long ms;
        if (_mode == Mode.Countdown) ms = _running ? Math.Max(0, _remainMs) : _remainMs;
        else ms = _baseMs + (_running ? _sw.ElapsedMilliseconds : 0);

        var total = Math.Max(0, (long)Math.Round(ms / 1000.0));
        var h = total / 3600;
        var m = total % 3600 / 60;
        var s = total % 60;
        Display.Text = h > 0 ? $"{h}:{m:00}:{s:00}" : $"{m:00}:{s:00}";

        StartButton.Content = _running ? "暂停" : (_finished ? "重新开始" : "开始");

        var pct = _mode == Mode.Countdown && _totalMs > 0
            ? Math.Clamp((double)_remainMs / _totalMs, 0, 1)
            : 0;
        ProgressFill.Width = BarWidth * pct;
    }
}
