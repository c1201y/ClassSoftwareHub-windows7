using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// 系统修复：预设任务卡，选中一张 → 二次确认 → 提权执行 → 实时输出。
/// 提权与输出落盘的机制见 <see cref="SystemRepair"/> 的类注释。
/// （2026-10-18 自上游 1.2.0 移植到 Avalonia。）
/// </summary>
public partial class SystemRepairPage : Platform.PageBase
{
    /// <summary>输出保留上限。超了从头砍 —— sfc / DISM 的输出能到几百 KB，不能无限堆。</summary>
    private const int MaxOutputChars = 200 * 1024;

    /// <summary>助手进程刚起来那两秒还没有心跳，别拿 IsAlive 判死（见 Poll）。</summary>
    private static readonly TimeSpan AliveGrace = TimeSpan.FromSeconds(15);

    private readonly StringBuilder _output = new();

    private DispatcherTimer? _timer;
    private RepairSession? _session;
    private bool _stopRequested;
    private bool _dialogOpen;
    private string _statusLine = "";

    public SystemRepairPage()
    {
        InitializeComponent();

        // 两列布局（照首页「快速开始」）：偶数序号进左列、奇数进右列
        BuildCards();

        CountLine.Text = $"共 {SystemRepair.Tasks.Count} 项任务　·　全部需要管理员授权　·　执行前会再确认一次";

        AttachedToVisualTree += (_, _) => OnLoaded();

        // ⚠️ 轮询器是 300ms 一次的 UI 线程定时器：页面切走后它照跑，等于在已脱离视觉树的
        //    控件上一直改文本、一直占调度。离开就停，回来由 OnLoaded 重新起。
        DetachedFromVisualTree += (_, _) => StopTimer();
    }

    private void BuildCards()
    {
        CardColumnLeft.Children.Clear();
        CardColumnRight.Children.Clear();

        for (var i = 0; i < SystemRepair.Tasks.Count; i++)
        {
            var card = BuildCard(SystemRepair.Tasks[i]);
            (i % 2 == 0 ? CardColumnLeft : CardColumnRight).Children.Add(card);
        }
    }

    /// <summary>一张任务卡（照首页「快速开始」那套外观，只是多一行灰色元信息）。</summary>
    private Control BuildCard(RepairTask task)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.Children.Add(new FontIcon
        {
            Glyph = task.Glyph, FontSize = 20, VerticalAlignment = VerticalAlignment.Center,
        });

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 3 };
        Grid.SetColumn(text, 1);
        text.Margin = new Thickness(16, 0, 0, 0);
        text.Children.Add(new TextBlock
        {
            Text = task.Name, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis,
        });
        text.Children.Add(new TextBlock
        {
            Text = task.Desc, FontSize = 12, Opacity = 0.78,
            MaxLines = 2, TextWrapping = TextWrapping.Wrap,
        });
        text.Children.Add(new TextBlock
        {
            Text = task.Meta, FontSize = 11, Opacity = 0.55,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        grid.Children.Add(text);

        var chevron = new FontIcon
        {
            Glyph = "\uE8A7", FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(chevron, 2);
        grid.Children.Add(chevron);

        var border = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16, 14, 16, 14),
            Background = ThemeBrush.Get(this, "CardBackgroundFillColorDefaultBrush"),
            BorderBrush = ThemeBrush.Get(this, "CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            Child = grid,
            Tag = task,
        };

        // 悬停反馈（容器 chrome 已关掉）
        border.PointerEntered += (_, _) => border.Opacity = 0.88;
        border.PointerExited += (_, _) => border.Opacity = 1.0;
        // ⛔ 不能用 PointerPressed：触屏滑列表时手指先落在卡片上，按下就会把任务启动起来
        TapActivate.Bind(border, () => _ = StartTaskAsync(task));

        ToolTip.SetTip(border, task.Meta);
        return border;
    }

    private void OnLoaded()
    {
        if (_session is not null)
        {
            // 页面离开时轮询器会停（见 DetachedFromVisualTree），回来时任务若还在跑就接着轮询。
            // 输出一直攒在 RepairSession 里，停期间不会丢。
            _timer ??= CreateTimer();
            _timer.Start();
            return;
        }

        SystemRepair.CleanupOldRuns();

        // 上一轮页面被切走时任务还在跑 —— 回来就把它接上（不然用户会以为任务没了）
        var unfinished = SystemRepair.FindUnfinished();
        if (unfinished is null) return;

        AppLog.Info("repair", $"恢复未收尾的任务｜任务={unfinished.Task.Name}");
        EnterRun(unfinished);
    }

    // ── 选卡 → 确认 → 起任务 ──────────────────────────────────────────

    private async Task StartTaskAsync(RepairTask task)
    {
        if (_session is not null || _dialogOpen) return;

        if (!await ConfirmAsync(task)) return;

        var session = await SystemRepair.StartAsync(task, CancellationToken.None);
        if (session is null)
        {
            // ⚠️ StartAsync 返回 null ⇒ 进程根本没起来，所以"没有任何改动"是成立的
            await ShowMessageAsync("任务未开始",
                "已取消管理员授权，或提权进程未能启动。没有对系统做任何改动。");
            return;
        }

        EnterRun(session);
    }

    /// <summary>
    /// ⛔⛔ 这道确认框是**唯一的安全闸**（不建还原点，改成执行前二次确认）。
    /// 所以它不能只问一句"确定吗" —— 具体命令、会发生什么、耗时、要不要授权全摆在同一屏，
    /// 高风险任务还把默认焦点放在「取消」上，免得顺手一个回车就跑起来。
    /// </summary>
    private async Task<bool> ConfirmAsync(RepairTask task)
    {
        var panel = new StackPanel { Spacing = 12 };

        panel.Children.Add(Section("将要执行的命令", task.Command, mono: true));
        panel.Children.Add(Section("会发生什么", task.Effect));

        if (task.Caution.Length > 0)
        {
            panel.Children.Add(new InfoBar
            {
                Severity = InfoBarSeverity.Warning,
                IsOpen = true,
                IsClosable = false,
                Title = "特别注意",
                Message = task.Caution,
            });
        }

        panel.Children.Add(new TextBlock
        {
            Text = $"预计耗时{task.TimeHint}　·　{task.RiskText}　·　执行时会弹出一次管理员授权",
            FontSize = 12, Opacity = 0.6, TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new TextBlock
        {
            Text = "中途可以随时中止；中止只是停下命令，不保证把已经做出的改动回滚。",
            FontSize = 12, Opacity = 0.6, TextWrapping = TextWrapping.Wrap,
        });

        var high = task.Risk == RepairRisk.High;
        var dialog = new ContentDialog
        {
            Title = task.Name,
            Content = new ScrollViewer { Content = panel, MaxHeight = 420 },
            PrimaryButtonText = high ? $"确认{task.Name}" : "确认执行",
            CloseButtonText = "取消",
            // 高风险任务的默认按钮是「取消」—— 回车不会误触发
            DefaultButton = high ? ContentDialogButton.Close : ContentDialogButton.Primary,
        };

        return await ShowDialogAsync(dialog) == ContentDialogResult.Primary;
    }

    private static Control Section(string title, string body, bool mono = false)
    {
        var block = new StackPanel { Spacing = 4 };
        block.Children.Add(new TextBlock { Text = title, FontSize = 13 });
        block.Children.Add(new TextBlock
        {
            Text = body,
            FontSize = mono ? 12 : 12.5,
            FontFamily = mono ? new FontFamily("Consolas") : FontFamily.Default,
            Opacity = 0.75,
            TextWrapping = TextWrapping.Wrap,
        });
        return block;
    }

    // ── 运行中的界面切换 ──────────────────────────────────────────────

    private void EnterRun(RepairSession session)
    {
        _session = session;
        _stopRequested = false;
        _statusLine = "";
        _output.Clear();

        RunIcon.Glyph = session.Task.Glyph;
        RunTitle.Text = session.Task.Name;
        RunCommand.Text = session.Task.Command;
        OutputBox.Text = "";

        ResultBar.IsOpen = false;
        RunProgress.Value = 0;
        RunProgress.IsIndeterminate = true;

        StopButton.IsEnabled = true;
        StopButton.Content = "中止任务";
        BackButton.IsEnabled = false;

        CardArea.IsVisible = false;
        RunArea.IsVisible = true;

        UpdateStatus(session, DateTime.Now - session.StartedAt);

        _timer ??= CreateTimer();
        _timer.Start();
    }

    private DispatcherTimer CreateTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        timer.Tick += (_, _) => Poll();
        return timer;
    }

    private void StopTimer()
    {
        _timer?.Stop();
    }

    private void Poll()
    {
        var session = _session;
        if (session is null)
        {
            StopTimer();
            return;
        }

        var chunk = session.ReadNewOutput();
        if (chunk.Length > 0) AppendOutput(chunk);

        var percent = session.ReadPercent();
        if (percent >= 0)
        {
            if (RunProgress.IsIndeterminate) RunProgress.IsIndeterminate = false;
            RunProgress.Value = percent;
        }

        UpdateStatus(session, DateTime.Now - session.StartedAt);

        var outcome = session.ReadOutcome();
        if (outcome is not null)
        {
            Finish(session, outcome);
            return;
        }

        // 请求中止之后助手没留下结局就消失了 ⇒ 按"已中止"收场，别让界面永远停在"正在中止…"。
        if (_stopRequested && DateTime.Now - session.StartedAt > AliveGrace && !session.IsAlive)
        {
            Finish(session, new RepairOutcome(true, -1, "已中止"));
        }
    }

    private void AppendOutput(string chunk)
    {
        _output.Append(chunk);

        if (_output.Length > MaxOutputChars)
        {
            var text = _output.ToString();
            var keepFrom = text.Length - MaxOutputChars;
            var cut = text.IndexOf('\n', keepFrom);
            _output.Clear();
            _output.Append(cut >= 0
                ? "……（前段输出已省略）\n" + text[(cut + 1)..]
                : text[keepFrom..]);
        }

        OutputBox.Text = _output.ToString();

        // 给只读 TextBox 设光标位置会把那一行带进视野 —— 这就是"自动滚到底"
        var end = (OutputBox.Text ?? "").Length;
        OutputBox.SelectionStart = end;
        OutputBox.SelectionEnd = end;
    }

    private void UpdateStatus(RepairSession session, TimeSpan elapsed)
    {
        var line = _stopRequested
            ? $"正在中止…　·　已运行 {Format(elapsed)}"
            : $"正在执行　·　已运行 {Format(elapsed)}";

        if (line == _statusLine) return;

        _statusLine = line;
        RunStatus.Text = line;
    }

    private static string Format(TimeSpan span)
        => span.TotalHours >= 1
            ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}"
            : $"{span.Minutes:00}:{span.Seconds:00}";

    private void Finish(RepairSession session, RepairOutcome outcome)
    {
        StopTimer();

        StopButton.IsEnabled = false;
        BackButton.IsEnabled = true;

        // ⚠️ 用时以**助手自己记录的起止时刻**为准（老版本助手没写就退回会话时间）。
        //    界面和日志用同一个数，另外把墙上时间（时:分:秒–时:分:秒）也摆出来，
        //    方便用户拿系统日志 / CBS.log 里的一行对账 —— 这就是"时间和日志对不上"的解法。
        var started = outcome.StartedAtTicks > 0
            ? new DateTime(outcome.StartedAtTicks, DateTimeKind.Utc).ToLocalTime()
            : session.StartedAt;
        var ended = outcome.EndedAtTicks > 0
            ? new DateTime(outcome.EndedAtTicks, DateTimeKind.Utc).ToLocalTime()
            : DateTime.Now;
        var elapsed = ended - started;
        var span = $"{started:HH:mm:ss}–{ended:HH:mm:ss}";

        RunProgress.IsIndeterminate = false;
        if (!outcome.Cancelled) RunProgress.Value = 100;

        // 自上游 dv1.2.5-insider1.1 对齐（2026-12-19）：结果三态（成功 / 失败 / 未知）——
        // 命令「正常结束」不等于真修好了，优先信助手按 Win7 输出给出的 Verdict。
        var headline = outcome.Cancelled
            ? "已中止"
            : outcome.Verdict switch
            {
                RepairVerdict.Succeeded => "已完成（已确认结果）",
                RepairVerdict.FoundButUnrepaired => "已发现问题，未修复",
                RepairVerdict.Failed => "执行失败",
                _ => outcome.ExitCode == 0 ? "命令正常结束" : $"已结束（返回代码 {outcome.ExitCode}）",
            };
        RunStatus.Text = $"{headline}　·　用时 {Format(elapsed)}　·　{span}";

        if (outcome.Cancelled)
        {
            ResultBar.Severity = InfoBarSeverity.Warning;
            ResultBar.Title = "任务已中止";
            ResultBar.Message = "命令在中途被结束，系统可能停在一个中间状态。"
                                + "如果不确定，把同一个任务重新执行一次即可。";
        }
        else if (outcome.Verdict is RepairVerdict.Succeeded or RepairVerdict.FoundButUnrepaired or RepairVerdict.Failed
                 && outcome.VerdictText.Length > 0)
        {
            ResultBar.Severity = outcome.Verdict switch
            {
                RepairVerdict.Succeeded => InfoBarSeverity.Success,
                RepairVerdict.FoundButUnrepaired => InfoBarSeverity.Warning,
                _ => InfoBarSeverity.Error,
            };
            ResultBar.Title = outcome.Verdict switch
            {
                RepairVerdict.Succeeded => "修复结果已确认",
                RepairVerdict.FoundButUnrepaired => "已发现问题，尚未修复",
                _ => "修复执行失败",
            };
            ResultBar.Message = outcome.VerdictText;
        }
        else if (outcome.ExitCode == 0)
        {
            ResultBar.Severity = InfoBarSeverity.Success;
            ResultBar.Title = "命令正常结束";
            ResultBar.Message = "返回代码 0，过程中没有报错。具体结论见上面的输出。";
        }
        else if (outcome.ExitCode == 3 && session.Task.Id == "chkdsk-scan")
        {
            // chkdsk 的退出码 3 = 「未能检查该卷」。系统盘正在使用、拿不到独占访问时就会这样，
            // Win7 的只读检查尤其容易撞上；这不等于磁盘有错误，别让用户误以为磁盘坏了。
            ResultBar.Severity = InfoBarSeverity.Warning;
            ResultBar.Title = "磁盘检查未能完成（返回代码 3）";
            ResultBar.Message = "chkdsk 报告「未能检查该卷」。系统盘正在使用、拿不到独占访问时就会出现这个结果，"
                                + "本身不代表磁盘有错误。如果上面没有任何输出，说明 chkdsk 在开始扫描前就退出了。";
        }
        else
        {
            ResultBar.Severity = InfoBarSeverity.Error;
            ResultBar.Title = $"命令返回代码 {outcome.ExitCode}";
            ResultBar.Message = "过程中出现了错误，具体信息见上面的输出。"
                                + "反复失败可在「反馈中心」提交，把上面的输出一并附上。";
        }

        ResultBar.IsOpen = true;
        AppLog.Info("repair",
            $"任务收尾｜任务={session.Task.Name}｜已中止={outcome.Cancelled}｜退出码={outcome.ExitCode}"
            + $"｜用时={Format(elapsed)}｜时间跨度={span}");
    }

    private void Stop_Click(object? sender, RoutedEventArgs e)
    {
        var session = _session;
        if (session is null || _stopRequested) return;

        _stopRequested = true;
        _statusLine = "";
        StopButton.IsEnabled = false;
        RunStatus.Text = "正在中止…";

        // ⛔ 这里只能写哨兵：普通权限杀不掉提权进程，真正杀子进程树的是助手那边
        session.RequestCancel();
    }

    private void Back_Click(object? sender, RoutedEventArgs e)
    {
        StopTimer();
        _session = null;
        _stopRequested = false;
        _statusLine = "";

        RunArea.IsVisible = false;
        CardArea.IsVisible = true;
    }

    // ── 说明 ──────────────────────────────────────────────────────────

    private async void About_Click(object? sender, RoutedEventArgs e)
    {
        try { await About_ClickAsync(sender, e); }
        catch (Exception ex) { AppLog.Catch("repair", "显示系统修复说明", ex); }
    }

    private async Task About_ClickAsync(object? sender, RoutedEventArgs e)
    {
        var panel = new StackPanel { Spacing = 14 };

        void Item(string title, string body)
        {
            var block = new StackPanel { Spacing = 4 };
            block.Children.Add(new TextBlock { Text = title, FontSize = 13 });
            block.Children.Add(new TextBlock
            {
                Text = body, FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap,
            });
            panel.Children.Add(block);
        }

        Item("这些任务都是 Windows 自带的命令",
             "sfc、DISM、chkdsk、netsh 都是系统自带的组件，没有引入任何第三方工具。"
             + "确认框里会把即将执行的命令原样列出来，执行过程也全程可见。");

        Item("为什么只能选，不能自己敲命令",
             "这一页的定位是「系统出毛病了修一下」，不是「给一个终端」。"
             + "放开命令输入等于把判断风险的责任整个推给使用者，所以刻意没有做输入框。");

        Item("为什么全部都要管理员授权",
             "要改的是系统文件、组件存储、网络协议栈和系统服务，普通权限改不动。"
             + "每条任务按下之后会弹一次系统授权确认，取消就不会开始。");

        Item("确认框为什么写得那么细",
             "这一页不做系统还原点 —— 所以在正式执行前，会把「将要执行的命令」「会发生什么」"
             + "「耗时」「风险等级」全部摆出来让你再确认一次。这一道确认就是这里唯一的安全闸。");

        Item("中止不等于回滚",
             "运行中的「中止任务」只是把命令停下来，不会把已经做出的改动恢复回去。"
             + "停止之后系统可能停在一个中间状态，重新执行一次同一任务比停在中间更稳妥。");

        Item("离开这一页不会中止任务",
             "切到别的页面之后任务会继续跑完，回到这一页会自动接上下面的进度和输出。"
             + "之所以不让它跟着页面一起停：sfc 和 DISM 中途被打断是更糟的结果。");

        var dialog = new ContentDialog
        {
            Title = "系统修复：这些任务是怎么定的",
            Content = new ScrollViewer { Content = panel, MaxHeight = 460 },
            CloseButtonText = "关闭",
        };

        await ShowDialogAsync(dialog);
    }

    // ── 弹窗（ContentDialog 同时只能开一个，统一走这两个入口） ──────────

    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        if (_dialogOpen) return ContentDialogResult.None;

        _dialogOpen = true;
        try
        {
            return await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            AppLog.Warn("repair", $"确认对话框未能显示｜原因={ex.GetType().Name}");
            return ContentDialogResult.None;
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    private Task ShowMessageAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock
            {
                Text = message, FontSize = 13, TextWrapping = TextWrapping.Wrap,
            },
            CloseButtonText = "关闭",
        };

        return ShowDialogAsync(dialog);
    }
}
