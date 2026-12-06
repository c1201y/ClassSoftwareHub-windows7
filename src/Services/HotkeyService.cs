using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>可绑定的全局快捷键动作。</summary>
public enum HotkeyAction
{
    ShowMain = 0,
    Announce = 1,
    Timer = 2,
    PptTouch = 3,
    FileSearch = 4,

    /// <summary>
    /// 启动一条快捷应用（本地补齐：上游 1.2.4 只把 <c>SidebarAppHotkeys</c>（应用 Id → 组合键）
    /// 存在设置里、没接进注册循环，见上游 <c>Services/SettingsStore.cs:663</c> 与
    /// <c>Services/PinnedAppLauncher.cs:86</c>（移除时清账）——字段有、动作没有。
    /// 具体是哪一条由 <see cref="HotkeyService"/> 内部的 id ↔ 应用 Id 映射记着，
    /// 触发时按它找到 <see cref="PinnedApp"/> 启动。
    /// </summary>
    PinnedApp = 5,
}

/// <summary>
/// 一个组合键：修饰键位 + 虚拟键码（自上游 dv1.2.3-insider1.2 移植）。
/// 解析 / 拼写全部在这一层，界面只存字符串。
/// </summary>
public readonly record struct HotkeyCombo(uint Modifiers, uint VirtualKey)
{
    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModWin = 0x0008;

    /// <summary>按住不放时不重复触发（RegisterHotKey 的 MOD_NOREPEAT）。</summary>
    internal const uint ModNoRepeat = 0x4000;

    private static readonly (string Name, uint Vk)[] NamedKeys =
    {
        ("Space", 0x20), ("Enter", 0x0D), ("Tab", 0x09), ("Backspace", 0x08),
        ("Delete", 0x2E), ("Insert", 0x2D), ("Home", 0x24), ("End", 0x23),
        ("PageUp", 0x21), ("PageDown", 0x22),
        ("Left", 0x25), ("Up", 0x26), ("Right", 0x27), ("Down", 0x28),
        ("Esc", 0x1B), ("Escape", 0x1B),
    };

    /// <summary>把 <c>Ctrl+Alt+4</c> 这类文本解析成组合键。失败时 <paramref name="error"/> 是给用户看的一句话。</summary>
    public static bool TryParse(string? text, out HotkeyCombo combo, out string? error)
    {
        combo = default;
        error = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            error = "还没有设置组合键";
            return false;
        }

        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
        {
            error = "至少要有一个修饰键（Ctrl / Alt / Shift / Win）";
            return false;
        }

        uint mods = 0;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    mods |= ModControl;
                    break;
                case "alt":
                    mods |= ModAlt;
                    break;
                case "shift":
                    mods |= ModShift;
                    break;
                case "win":
                case "windows":
                    mods |= ModWin;
                    break;
                default:
                    error = $"无法识别修饰键「{parts[i]}」";
                    return false;
            }
        }

        if (mods == 0)
        {
            error = "至少要有一个修饰键（Ctrl / Alt / Shift / Win）";
            return false;
        }

        if (!TryParseKey(parts[^1], out var vk))
        {
            error = $"无法识别按键「{parts[^1]}」";
            return false;
        }

        combo = new HotkeyCombo(mods, vk);
        return true;
    }

    /// <summary>录制到一组按键后拼成文本。不支持单独按修饰键。</summary>
    public static bool TryBuild(uint modifiers, uint virtualKey, out string text, out string? error)
    {
        text = string.Empty;
        error = null;

        if (modifiers == 0)
        {
            error = "要按住 Ctrl / Alt / Shift / Win 中的至少一个";
            return false;
        }

        if (!IsSupportedKey(virtualKey))
        {
            error = "该键不受支持（可用字母、数字、F1~F24 与方向 / 翻页等常用键）";
            return false;
        }

        text = ToText(modifiers, virtualKey);
        return true;
    }

    public static bool IsModifierKey(uint virtualKey)
        => virtualKey is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C;

    public static bool IsSupportedKey(uint virtualKey)
        => (virtualKey >= 0x30 && virtualKey <= 0x39)      // 0-9
           || (virtualKey >= 0x41 && virtualKey <= 0x5A)   // A-Z
           || (virtualKey >= 0x70 && virtualKey <= 0x87)   // F1-F24
           || NamedKeys.Any(k => k.Vk == virtualKey);

    public static string ToText(uint modifiers, uint virtualKey)
        => string.Join('+',
            new[]
            {
                (modifiers & ModControl) != 0 ? "Ctrl" : null,
                (modifiers & ModAlt) != 0 ? "Alt" : null,
                (modifiers & ModShift) != 0 ? "Shift" : null,
                (modifiers & ModWin) != 0 ? "Win" : null,
                KeyName(virtualKey),
            }.OfType<string>());

    private static bool TryParseKey(string name, out uint vk)
    {
        vk = 0;

        if (name.Length == 1)
        {
            var c = char.ToUpperInvariant(name[0]);
            if (c >= 'A' && c <= 'Z')
            {
                vk = (uint)c;
                return true;
            }

            if (c >= '0' && c <= '9')
            {
                vk = (uint)c;
                return true;
            }
        }

        if (name.Length is 2 or 3 && (name[0] == 'F' || name[0] == 'f')
            && int.TryParse(name[1..], out var fn) && fn is >= 1 and <= 24)
        {
            vk = (uint)(0x70 + fn - 1);
            return true;
        }

        foreach (var (keyName, keyVk) in NamedKeys)
        {
            if (string.Equals(keyName, name, StringComparison.OrdinalIgnoreCase))
            {
                vk = keyVk;
                return true;
            }
        }

        return false;
    }

    private static string KeyName(uint vk)
    {
        if (vk >= 0x30 && vk <= 0x39) return ((char)vk).ToString();
        if (vk >= 0x41 && vk <= 0x5A) return ((char)vk).ToString();
        if (vk >= 0x70 && vk <= 0x87) return $"F{vk - 0x70 + 1}";

        foreach (var (name, keyVk) in NamedKeys)
            if (keyVk == vk)
                return name;

        return $"VK{vk:X2}";
    }
}

/// <summary>
/// 全局快捷键（自上游 dv1.2.3-insider1.2 移植）。
///
/// <para>
/// 走 <c>RegisterHotKey</c> 挂到主窗口句柄上，再用 <c>SetWindowSubclass</c> 截 <c>WM_HOTKEY</c>。
/// ⛔ 不要改成低级键盘钩子（WH_KEYBOARD_LL）：那需要常驻钩子回调、会被安全软件盯上，
/// 而且我们要的只是「按住某组键」这一件事，RegisterHotKey 就够，还自带冲突检测。
/// </para>
///
/// <para>
/// 注册失败（组合键被别的程序占用）不抛异常，收进 <see cref="Conflicts"/> 交给界面显示 ——
/// 用户需要知道是哪一项没生效、为什么。
/// </para>
/// </summary>
public sealed class HotkeyService : IDisposable
{
    private const uint WmHotkey = 0x0312;
    private const int IdBase = 0x4C00;
    /// <summary>快捷应用热键的 id 段：从动作枚举那段之后另起（动作段只有 0~5 几个，不会撞上）。</summary>
    private const int IdPinnedBase = 0x4C10;
    private const int ErrorHotkeyAlreadyRegistered = 1409;
    private const uint SubclassId = 1;

    private readonly IntPtr _hwnd;
    private readonly Action<HotkeyAction> _handler;
    private readonly Dictionary<int, HotkeyAction> _bound = new();
    /// <summary>快捷应用热键：注册 id → <c>PinnedApp.Id</c>（触发时按它找应用启动）。</summary>
    private readonly Dictionary<int, string> _pinnedBound = new();
    private readonly List<string> _conflicts = new();

    private IntPtr _refData;
    private bool _subclassed;
    private bool _disposed;

    public HotkeyService(Window window, Action<HotkeyAction> handler)
    {
        _handler = handler;

        _hwnd = Platform.Backdrop.TryGetHwnd(window);
        if (_hwnd == IntPtr.Zero)
        {
            AppLog.Warn("hotkey", "取不到主窗口句柄，全局快捷键不可用");
            return;
        }

        // 把 this 固定住交给窗口过程，回调时再取回来
        _refData = GCHandle.ToIntPtr(GCHandle.Alloc(this));

        _subclassed = SetWindowSubclass(_hwnd, SubclassProc, (UIntPtr)SubclassId, _refData);
        if (!_subclassed)
        {
            GCHandle.FromIntPtr(_refData).Free();
            _refData = IntPtr.Zero;
            AppLog.Warn("hotkey", "主窗口子类化失败，全局快捷键不可用");
        }
    }

    /// <summary>没注册上的项：<c>组合键（动作）原因</c>。界面用来逐项说明。</summary>
    public IReadOnlyList<string> Conflicts => _conflicts;

    /// <summary>按设置重新注册全部组合键（先注销旧的，幂等）。</summary>
    public void Apply(AppSettings settings)
    {
        if (_disposed || !_subclassed) return;

        UnregisterAll();
        _conflicts.Clear();

        if (!settings.HotkeysEnabled)
        {
            AppLog.Info("hotkey", "总开关关闭，未注册任何组合键");
            return;
        }

        Bind(HotkeyAction.ShowMain, settings.HotkeyShow);
        Bind(HotkeyAction.Announce, settings.HotkeyAnnounce);
        Bind(HotkeyAction.Timer, settings.HotkeyTimer);
        Bind(HotkeyAction.PptTouch, settings.HotkeyPptTouch);
        Bind(HotkeyAction.FileSearch, settings.HotkeyFileSearch);

        // 快捷应用热键（本地补齐，见 HotkeyAction.PinnedApp 的注释）：
        // 遍历 SidebarAppHotkeys（应用 Id → 组合键），逐条注册；应用已删的条目跳过。
        // 复用 HotkeyCombo.TryParse 解析；id 段与动作段分开，互不占用。
        var pinnedApps = App.Settings.Current.PinnedApps;
        if (pinnedApps is { Count: > 0 } && settings.SidebarAppHotkeys is { Count: > 0 })
        {
            var slot = 0;
            foreach (var (appId, comboText) in settings.SidebarAppHotkeys)
            {
                if (string.IsNullOrWhiteSpace(comboText)) continue;
                if (pinnedApps.All(a => a.Id != appId)) continue;   // 应用已移除，热键条目成了死账：跳过

                if (!HotkeyCombo.TryParse(comboText, out var combo, out var error))
                {
                    _conflicts.Add($"快捷应用：{error}");
                    continue;
                }

                var id = IdPinnedBase + slot++;
                if (!RegisterHotKey(_hwnd, id, combo.Modifiers | HotkeyCombo.ModNoRepeat, combo.VirtualKey))
                {
                    var code = Marshal.GetLastWin32Error();
                    var reason = code == ErrorHotkeyAlreadyRegistered ? "已被其他程序占用" : $"系统拒绝注册（错误码 {code}）";
                    _conflicts.Add($"{HotkeyCombo.ToText(combo.Modifiers, combo.VirtualKey)}（快捷应用）{reason}");
                    AppLog.Warn("hotkey", $"快捷应用（appId={appId}）注册失败：{reason}");
                    continue;
                }

                _pinnedBound[id] = appId;
                AppLog.Info("hotkey", $"快捷应用（appId={appId}）→ {HotkeyCombo.ToText(combo.Modifiers, combo.VirtualKey)} 已注册");
            }
        }
    }

    private void Bind(HotkeyAction action, string? text)
    {
        if (!HotkeyCombo.TryParse(text, out var combo, out var error))
        {
            _conflicts.Add($"{ActionName(action)}：{error}");
            return;
        }

        var id = IdBase + (int)action;
        if (!RegisterHotKey(_hwnd, id, combo.Modifiers | HotkeyCombo.ModNoRepeat, combo.VirtualKey))
        {
            var code = Marshal.GetLastWin32Error();
            var reason = code == ErrorHotkeyAlreadyRegistered ? "已被其他程序占用" : $"系统拒绝注册（错误码 {code}）";
            _conflicts.Add($"{HotkeyCombo.ToText(combo.Modifiers, combo.VirtualKey)}（{ActionName(action)}）{reason}");
            AppLog.Warn("hotkey", $"{ActionName(action)} 注册失败：{reason}");
            return;
        }

        _bound[id] = action;
        AppLog.Info("hotkey", $"{ActionName(action)} → {HotkeyCombo.ToText(combo.Modifiers, combo.VirtualKey)} 已注册");
    }

    /// <summary>录制新组合键之前临时注销全部组合键 —— 否则按下的那组键会被自己截走。</summary>
    public void Suspend()
    {
        if (_disposed) return;

        UnregisterAll();
        _conflicts.Clear();
        AppLog.Info("hotkey", "录制中：已临时注销全部组合键");
    }

    private void UnregisterAll()
    {
        foreach (var id in _bound.Keys)
        {
            if (!UnregisterHotKey(_hwnd, id))
                AppLog.Warn("hotkey", $"注销热键失败（id={id}，错误码 {Marshal.GetLastWin32Error()}）");
        }

        // 快捷应用那段一并撤下
        foreach (var id in _pinnedBound.Keys)
        {
            if (!UnregisterHotKey(_hwnd, id))
                AppLog.Warn("hotkey", $"注销快捷应用热键失败（id={id}，错误码 {Marshal.GetLastWin32Error()}）");
        }

        _bound.Clear();
        _pinnedBound.Clear();
    }

    internal static string ActionName(HotkeyAction action) => action switch
    {
        HotkeyAction.ShowMain => "显示主界面",
        HotkeyAction.Announce => "教室喊话",
        HotkeyAction.Timer => "课堂计时器",
        HotkeyAction.PptTouch => "PPT 触控",
        HotkeyAction.FileSearch => "文件快搜",
        HotkeyAction.PinnedApp => "快捷应用",
        _ => action.ToString(),
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        UnregisterAll();

        if (_subclassed)
        {
            try { RemoveWindowSubclass(_hwnd, SubclassProc, (UIntPtr)SubclassId); }
            catch (Exception ex) { AppLog.Warn("hotkey", "还原窗口过程失败：" + ex.Message); }
            _subclassed = false;
        }

        if (_refData != IntPtr.Zero)
        {
            GCHandle.FromIntPtr(_refData).Free();
            _refData = IntPtr.Zero;
        }
    }

    // ── 窗口子类化 ───────────────────────────────────────────────────────

    private delegate IntPtr SubclassProcDelegate(
        IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr idSubclass, IntPtr refData);

    /// <summary>静态字段持有委托：交给系统的函数指针不能被 GC 收走。</summary>
    private static readonly SubclassProcDelegate SubclassProc = SubclassProcCore;

    private static IntPtr SubclassProcCore(
        IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr idSubclass, IntPtr refData)
    {
        if (msg == WmHotkey && refData != IntPtr.Zero)
        {
            HotkeyService? service = null;
            try { service = GCHandle.FromIntPtr(refData).Target as HotkeyService; }
            catch (InvalidOperationException) { }

            if (service is not null)
            {
                // 快捷应用热键：服务内部消化（构造函数的 handler 只收 HotkeyAction，
                // 没法带出应用 Id —— 见 HotkeyAction.PinnedApp 注释），按映射找到应用启动。
                // 启动失败没有界面通道可借（这里是全局热键，不在侧边栏 / 主窗口里），
                //    原因写日志，与应用内「打开」按钮的失败提示互为补充。
                if (service._pinnedBound.TryGetValue(wParam.ToInt32(), out var appId))
                {
                    void RunPinned()
                    {
                        try
                        {
                            var app = PinnedAppLauncher.FindById(appId);
                            if (app is null)
                            {
                                AppLog.Warn("hotkey", $"快捷应用热键触发，但应用已不存在（appId={appId}）");
                                return;
                            }

                            if (PinnedAppLauncher.Launch(app) is { } error)
                                AppLog.Warn("hotkey", $"快捷应用「{PinnedAppLauncher.DisplayName(app)}」启动失败：{error}");
                            else
                                AppLog.Info("hotkey", $"快捷键触发｜动作=启动快捷应用｜应用={PinnedAppLauncher.DisplayName(app)}");
                        }
                        catch (Exception ex)
                        {
                            Core.AppLog.Exception("hotkey", ex, "快捷应用热键启动");
                        }
                    }

                    if (Dispatcher.UIThread.CheckAccess()) RunPinned();
                    else Dispatcher.UIThread.Post(RunPinned);

                    return IntPtr.Zero;
                }

                if (service._bound.TryGetValue(wParam.ToInt32(), out var action))
                {
                    var handler = service._handler;

                    // 窗口消息在 UI 线程上，但保险起见按 UI 线程派发（动作会开关窗口）
                    if (Dispatcher.UIThread.CheckAccess()) handler(action);
                    else Dispatcher.UIThread.Post(() => handler(action));

                    return IntPtr.Zero;
                }
            }
        }

        return DefSubclassProc(hWnd, msg, wParam, lParam);
    }

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(
        IntPtr hWnd, SubclassProcDelegate pfnSubclass, UIntPtr idSubclass, IntPtr refData);

    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(
        IntPtr hWnd, SubclassProcDelegate pfnSubclass, UIntPtr idSubclass);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
