using System;
using Avalonia;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.SlideSync;
using ClassSoftwareHub.Desktop.SlideSync.Ui;
using ClassSoftwareHub.Desktop.Views;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// 课件续页「悬浮卡」的接收端（<see cref="ICardSink"/> 实现）：把引擎推来的状态、服务层的显隐命令
/// 转给 Avalonia 的侧边栏悬浮面板 <see cref="SidebarResumePanel"/>。
///
/// <para>
/// 2026-12-20：原来这里是 <c>NativeOverlayCard</c>（Win32 分层窗口 + GDI 自绘，贴在屏幕边上）。
/// 现在改成「贴着 CSH 自带侧边栏长出来的一栏」——窗口壳、主题、圆角、定位全在
/// <see cref="SidebarResumePanel"/> 里用 Avalonia 实现；本类只保留旧卡那一套**显示策略**：
///   · 有课件（正在放映 / 打开了 / 课前预备态）或「预览」时才出现，课件关掉就藏起来（带 8 秒防抖锁存）；
///   · 每份课件打开后只自动展开一次；翻页只改数字，不反复弹开；
///   · 无人操作 <c>AutoHideSeconds</c> 秒 → 收成侧边栏旁的窄条（<see cref="SidebarResumePanel.SetCompact"/>），
///     点窄条再展开；点右上角「收起」= 本次隐藏，直到下一份课件打开或再次从侧边栏点开；
///   · 窄条 / 隐藏不拆引擎：台账照记（和旧卡的 <c>HideForAutomation</c> 语义一致）。
/// </para>
/// <para>
/// 线程约定：<see cref="Apply"/> / <see cref="ShowStatus"/> 可能来自引擎线程或 HTTP 线程，
/// 本类自己切回 UI 线程；事件只在 UI 线程抛出（服务端的处理器本来就在 UI 线程上收）。
/// </para>
/// </summary>
public sealed class SidebarCardSink : ICardSink
{
    private readonly object _gate = new();

    private SidebarResumePanel? _panel;
    private DispatcherTimer? _stateTimer;
    private DispatcherTimer? _followTimer;
    private bool _disposed;

    // ── 设置（Configure 写入）─────────────────────────────────────────────
    private CardAppearance _look = new();
    private bool _autoShow = true;
    private bool _autoHide = true;
    private int _autoHideSeconds = 15;
    private bool _showPanelButton = true;

    // ── 已经同步给面板的外观（变了才调 SetAppearance / SetShowPanelButton）──
    private CardAppearance? _appliedLook;
    private bool _appliedShowPanel;

    // ── 引擎状态 / 显示策略 ────────────────────────────────────────────────
    private CardState? _lastState;
    private int _appliedStateHash = int.MinValue;
    private string _statusText = "";
    private bool _suppressShow;      // 用户点了收起 / 自动化隐藏 / 侧边栏隐藏：本次不再出现
    private bool _manualShow;        // 从侧边栏模块手动点开（没有课件也显示）
    private DateTime _previewUntil = DateTime.MinValue;

    private bool _cardVisible;
    private bool _cardCompact;
    private bool _expandedForDeck;
    private bool _deckWasOpen;
    private DateTime _deckLatchUntil = DateTime.MinValue;
    private string _lastDeckKey = "";
    private DateTime _lastActivity = DateTime.UtcNow;

    // 上一帧的侧边栏锚点（矩形 + 边）：变了才让面板重新定位
    private PixelRect? _lastAnchorRect;
    private string? _lastAnchorEdge;

    // ── ICardSink 事件 ────────────────────────────────────────────────────
    public event Action? JumpRequested;
    public event Action<string, int>? HistoryJumpRequested;
    /// <summary>侧边栏版没有拖动改位置这回事（位置跟着边条走）；保留接口，不再触发。</summary>
    public event Action<bool, int>? PositionChanged;
    public event Action? PanelRequested;
    public event Action<string, int>? OpenDeckRequested;
    public event Action? SwitchToSuiteRequested;

    public Action<string>? Log { get; set; }

    /// <summary>卡片窗口是否已经建出来（首次 <see cref="Start"/> 之后为 true）。</summary>
    public bool IsCreated => _panel != null;

    /// <summary>卡片此刻是否显示在屏幕上。</summary>
    public bool IsPanelVisible => _panel != null && _panel.IsPanelVisible;

    /// <summary>是否被「收起 / 自动化隐藏」压住（不代表引擎停了）。</summary>
    public bool IsHidden { get { lock (_gate) return _suppressShow; } }

    public string Diag()
    {
        CardState? st;
        lock (_gate) st = _lastState;
        return string.Format(
            "sidebar-card visible={0} compact={1} expandedForDeck={2} suppress={3} manual={4} panel={5} deckOpen={6} readyOnly={7} showing={8} file={9}",
            _cardVisible, _cardCompact, _expandedForDeck, _suppressShow, _manualShow,
            _panel != null, st?.DeckOpen ?? false, st?.ReadyOnly ?? false, st?.Showing ?? false, st?.FileName ?? "");
    }

    // ══════════════════════════════════════════════════════════════════
    //  ICardSink
    // ══════════════════════════════════════════════════════════════════

    public void Start()
    {
        Post(() =>
        {
            if (_disposed) return;
            EnsurePanel();
            StartTimers();
            Evaluate();
        });
    }

    public void Configure(CardAppearance appearance, bool showOnStart, bool autoHide, int seconds, bool showPanel = true)
    {
        lock (_gate)
        {
            _look = appearance ?? new CardAppearance();
            _autoShow = showOnStart;
            _autoHide = autoHide;
            _autoHideSeconds = seconds < 5 ? 5 : (seconds > 600 ? 600 : seconds);
            _showPanelButton = showPanel;
        }
        Post(Evaluate);
    }

    public void SetAppearance(CardAppearance appearance)
    {
        if (appearance == null) return;
        lock (_gate) _look = appearance;
        Post(Evaluate);
    }

    public void Apply(CardState state)
    {
        if (state == null) return;
        lock (_gate) _lastState = state;
        Post(Evaluate);
    }

    public void ShowStatus(string text)
    {
        var s = text ?? "";
        lock (_gate) _statusText = s;
        Post(() => { try { _panel?.SetStatus(s); } catch { } });
    }

    /// <summary>设置页「显示卡片（预览）」：不管有没有课件，叫出来看 20 秒。</summary>
    public void Expand()
    {
        lock (_gate)
        {
            _suppressShow = false;
            _previewUntil = DateTime.UtcNow.AddSeconds(20);
        }
        Post(Evaluate);
    }

    /// <summary>收起来（不拆引擎、不停台账）；直到下一份课件打开或再次手动点开才回来。</summary>
    public void HideForAutomation()
    {
        lock (_gate)
        {
            _suppressShow = true;
            _manualShow = false;
        }
        Post(Evaluate);
    }

    void ICardSink.Show() => Expand();
    void ICardSink.Hide() => HideForAutomation();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Post(() =>
        {
            try { _stateTimer?.Stop(); } catch { }
            try { _followTimer?.Stop(); } catch { }
            _stateTimer = null;
            _followTimer = null;

            var p = _panel;
            _panel = null;
            if (p != null)
            {
                try { p.HidePanel(); } catch { }
                try { p.Close(); } catch { }
            }
        });
    }

    // ══════════════════════════════════════════════════════════════════
    //  服务层入口（侧边栏模块 / 侧边栏隐藏）
    // ══════════════════════════════════════════════════════════════════

    /// <summary>
    /// 侧边栏「课件续页」模块被点：没显示就整卡显示出来（没有课件也显示，直到再点一次 / 点收起），
    /// 已显示就收起来。
    /// </summary>
    public void ToggleFromSidebar()
    {
        Post(() =>
        {
            if (_cardVisible && _panel is { IsPanelVisible: true })
            {
                HideForAutomation();
                return;
            }

            lock (_gate)
            {
                _suppressShow = false;
                _manualShow = true;
                _previewUntil = DateTime.MinValue;
            }
            _expandedForDeck = true;      // 手动点开 = 直接展开，不要先给窄条
            _lastActivity = DateTime.UtcNow;
            Evaluate();
        });
    }

    /// <summary>侧边栏被隐藏（「隐藏」按钮 / 托盘收起）：连着卡片一起收，且本次不再自己冒出来。</summary>
    public void HideForSidebar()
    {
        lock (_gate)
        {
            _suppressShow = true;
            _manualShow = false;
        }
        Post(() =>
        {
            try { _panel?.HidePanel(); } catch { }
            _cardVisible = false;
            _cardCompact = false;
            _expandedForDeck = false;
            _lastAnchorRect = null;
            _lastAnchorEdge = null;
        });
    }

    // ══════════════════════════════════════════════════════════════════
    //  面板创建 / 定时器
    // ══════════════════════════════════════════════════════════════════

    private SidebarResumePanel? EnsurePanel()
    {
        if (_disposed) return null;
        if (_panel != null) return _panel;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => EnsurePanel());
            return null;
        }

        try
        {
            var p = new SidebarResumePanel();

            p.JumpRequested += () => Invoke(JumpRequested);
            p.HistoryJumpRequested += (path, slide) =>
            {
                var h = HistoryJumpRequested;
                if (h != null) { try { h(path, slide); } catch (Exception ex) { Catch("历史跳页", ex); } }
            };
            p.OpenDeckRequested += (path, slide) =>
            {
                var h = OpenDeckRequested;
                if (h != null) { try { h(path, slide); } catch (Exception ex) { Catch("打开课件", ex); } }
            };
            p.PanelRequested += () => Invoke(PanelRequested);
            p.SwitchToSuiteRequested += () => Invoke(SwitchToSuiteRequested);
            p.CloseRequested += () =>
            {
                // 右上角「收起」= 本次隐藏；下一份课件打开会重新允许出现。不拆引擎。
                HideForAutomation();
            };
            p.Activity += () =>
            {
                // 卡片里任何按下 / 滚轮都算「有人在用」：自动收起计时器从这一下重新数。
                _lastActivity = DateTime.UtcNow;
            };
            p.ExpandRequested += () =>
            {
                // 点窄条 = 展开；同步 sink 这边记的状态，别让下一拍 Evaluate 又把它压回窄条。
                _lastActivity = DateTime.UtcNow;
                _expandedForDeck = true;
                _cardCompact = false;
                Post(Evaluate);
            };

            CardAppearance look;
            CardState? st;
            bool showPanel;
            lock (_gate)
            {
                look = _look;
                st = _lastState;
                showPanel = _showPanelButton;
            }
            p.Configure(look, st, showPanel);
            _appliedLook = look;
            _appliedShowPanel = showPanel;
            _panel = p;
            Log?.Invoke("panel: created");
            return p;
        }
        catch (Exception ex)
        {
            Catch("创建侧边栏续页卡", ex);
            return null;
        }
    }

    private void StartTimers()
    {
        try
        {
            if (_stateTimer == null)
            {
                _stateTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                _stateTimer.Tick += (_, _) => Evaluate();
            }
            if (!_stateTimer.IsEnabled) _stateTimer.Start();

            if (_followTimer == null)
            {
                _followTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
                _followTimer.Tick += (_, _) => FollowSidebar();
            }
            if (!_followTimer.IsEnabled) _followTimer.Start();
        }
        catch (Exception ex) { Catch("启动侧边栏续页卡计时器", ex); }
    }

    /// <summary>
    /// 跟着侧边栏走：边条换边 / 缩放 / 展开或收起（锚点矩形变了）→ 让面板按新锚点重新定位；
    /// 用户把边条收起来的时候卡片也跟着落位到新锚点旁边，不悬在半空。
    /// </summary>
    private void FollowSidebar()
    {
        if (_disposed) return;
        try
        {
            var p = _panel;
            if (p == null || !_cardVisible || !p.IsPanelVisible) return;

            var rect = ToolSidebarWindow.CurrentRect;
            var edge = ToolSidebarWindow.CurrentEdge;
            if (rect == _lastAnchorRect && string.Equals(edge, _lastAnchorEdge, StringComparison.Ordinal)) return;

            _lastAnchorRect = rect;
            _lastAnchorEdge = edge;
            p.ShowBesideSidebar();
        }
        catch (Exception ex) { Catch("跟随侧边栏定位续页卡", ex); }
    }

    // ══════════════════════════════════════════════════════════════════
    //  显示策略（旧卡 ApplyPending 的等价物）
    // ══════════════════════════════════════════════════════════════════

    private void Evaluate()
    {
        if (_disposed) return;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Evaluate);
            return;
        }

        try
        {
            var p = EnsurePanel();
            if (p == null) return;

            CardAppearance look;
            CardState? st;
            bool suppress;
            bool manual;
            DateTime preview;
            bool showPanel;
            lock (_gate)
            {
                look = _look;
                st = _lastState;
                suppress = _suppressShow;
                manual = _manualShow;
                preview = _previewUntil;
                showPanel = _showPanelButton;
            }

            // 外观 / 齿轮开关同步（值没变就不碰面板，免得白重排）
            if (showPanel != _appliedShowPanel)
            {
                _appliedShowPanel = showPanel;
                p.SetShowPanelButton(showPanel);
            }
            if (!ReferenceEquals(look, _appliedLook))
            {
                _appliedLook = look;
                p.SetAppearance(look);
            }

            // 还没有收到过任何一帧引擎状态：什么都不做（旧卡 pending==null 同义）。
            if (st == null) return;

            // 把状态推给面板（按 Hash 去重：同一帧不重复渲染，但引擎状态一变就会走到 Render）。
            // 以前这里漏了这一步，卡片永远停在初始的「页数未知 / 等待放映」。
            var stateHash = st.Hash();
            if (stateHash != _appliedStateHash)
            {
                _appliedStateHash = stateHash;
                p.Update(st);
            }

            var now = DateTime.UtcNow;

            // 课件「从关到开」的上沿：之前被收起 / 自动化隐藏压住的，这时放行。
            bool deckOpenNow = st.DeckOpen;
            bool deckJustOpened = deckOpenNow && !_deckWasOpen;
            _deckWasOpen = deckOpenNow;

            // 8 秒防抖锁存：识别课件那一两秒 DeckOpen 会抖，别让卡片跟着闪没
            // （用 st.DeckOpen 本身的上沿判定「刚打开」，不能用带锁存的 hasDeck）。
            bool hasDeck = st.DeckOpen || st.ReadyOnly;
            if (hasDeck) _deckLatchUntil = now.AddSeconds(8);
            else if (now < _deckLatchUntil) hasDeck = true;

            if (deckJustOpened && suppress)
            {
                lock (_gate)
                {
                    _suppressShow = false;
                    _manualShow = false;
                }
                suppress = false;
                manual = false;
            }

            bool isPreview = now < preview;
            bool shouldShow = (hasDeck || isPreview || manual) && !suppress;

            if (!shouldShow)
            {
                // 课件关了 / 预览到点：卡片收起来，子面板复位，下一次出现重新来。
                if (p.IsPanelVisible) p.HidePanel();
                _cardVisible = false;
                _cardCompact = false;
                _expandedForDeck = false;
                _lastDeckKey = "";
                _lastAnchorRect = null;
                _lastAnchorEdge = null;
                return;
            }

            // 每份课件只自动展开一次；换了一份（或被同名的另一份顶掉）→ 重新给一次展开机会。
            var deckKey = st.FileName.Length > 0
                ? st.FileName + "|" + st.SlideCount.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : "";
            if (deckKey.Length > 0)
            {
                bool switched = _lastDeckKey.Length > 0 && !string.Equals(deckKey, _lastDeckKey, StringComparison.Ordinal);
                _lastDeckKey = deckKey;
                if (switched) _expandedForDeck = false;
            }
            if (deckJustOpened) _expandedForDeck = false;

            bool wantExpand = _autoShow && (st.Showing || hasDeck || isPreview || manual);

            bool compact = _cardCompact;
            if (!_cardVisible)
            {
                // 刚显示：该展开就展开（一份课件只自动展开一次），否则直接给窄条。
                _lastActivity = now;
                if (wantExpand && !_expandedForDeck)
                {
                    _expandedForDeck = true;
                    compact = false;
                }
                else
                {
                    compact = !_expandedForDeck;
                }
            }
            else if (wantExpand && !_expandedForDeck)
            {
                _expandedForDeck = true;
                compact = false;
                _lastActivity = now;
            }
            else if (!compact && _autoHide && (now - _lastActivity).TotalSeconds >= _autoHideSeconds)
            {
                // 无人操作自动收起 → 侧边栏旁的窄条（点它再展开）
                compact = true;
            }

            if (!p.IsPanelVisible)
            {
                // 先让侧边栏展开（卡片贴着展开后的边条；边条没显示时 ExpandForCard 什么也不做，
                // 面板会退回贴屏幕边）。HoldSidebar 在 ShowBesideSidebar 里调，展开动画期间
                // FollowSidebar 每 250ms 对一次锚点，卡片会跟着落位。
                try { if (ToolSidebarWindow.IsSidebarVisible) ToolSidebarWindow.ExpandForCard(); } catch { }
                p.SetCompact(compact);
                p.ShowBesideSidebar();
                _lastAnchorRect = ToolSidebarWindow.CurrentRect;
                _lastAnchorEdge = ToolSidebarWindow.CurrentEdge;
                Log?.Invoke("panel: show compact=" + compact + " deck=" + hasDeck + " preview=" + isPreview + " manual=" + manual);
            }
            else if (compact != _cardCompact)
            {
                p.SetCompact(compact);   // 面板内部会按新尺寸重新落位
            }
            else
            {
                // 已显示：锚点变了才重定位（边条展开 / 收起 / 换边 / 缩放都走这里）
                var rect = ToolSidebarWindow.CurrentRect;
                var edge = ToolSidebarWindow.CurrentEdge;
                if (rect != _lastAnchorRect || !string.Equals(edge, _lastAnchorEdge, StringComparison.Ordinal))
                {
                    _lastAnchorRect = rect;
                    _lastAnchorEdge = edge;
                    p.ShowBesideSidebar();
                }
            }

            _cardVisible = true;
            _cardCompact = compact;
        }
        catch (Exception ex)
        {
            Catch("更新侧边栏续页卡", ex);
        }
    }

    // ══════════════════════════════════════════════════════════════════
    //  小工具
    // ══════════════════════════════════════════════════════════════════

    private static void Post(Action action)
    {
        try
        {
            if (Dispatcher.UIThread.CheckAccess()) action();
            else Dispatcher.UIThread.Post(action);
        }
        catch (Exception ex)
        {
            try { Core.AppLog.Catch("ppt-resume", "切换侧边栏续页卡到 UI 线程", ex, Core.LogLevel.Debug); } catch { }
        }
    }

    private static void Invoke(Action? handler)
    {
        if (handler == null) return;
        try { handler(); }
        catch (Exception ex)
        {
            try { Core.AppLog.Catch("ppt-resume", "侧边栏续页卡事件", ex, Core.LogLevel.Debug); } catch { }
        }
    }

    private void Catch(string what, Exception ex)
    {
        try { Core.AppLog.Catch("ppt-resume", what, ex, Core.LogLevel.Debug); } catch { }
        try { Log?.Invoke("error: " + what + ": " + ex.Message); } catch { }
    }
}
