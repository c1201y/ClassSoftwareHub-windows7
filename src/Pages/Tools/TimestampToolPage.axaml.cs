using System;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Platform;

namespace ClassSoftwareHub.Desktop.Pages.Tools;

/// <summary>
/// 时间戳转换（对齐网页版 tools/TimestampTool.vue，2026-12-05 移植）。
/// 纯本地计算，无网络：当前秒 / 毫秒实时走秒、时间戳↔日期双向转换、相对时间。
/// </summary>
public sealed partial class TimestampToolPage : PageBase
{
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromSeconds(1) };

    // 复制要用「纯数字」，不能直接复制界面文本（界面上毫秒那行带 " ms" 后缀）
    private string _nowSecText = "";
    private string _nowMsText = "";

    public TimestampToolPage()
    {
        InitializeComponent();
        _tick.Tick += (_, _) => RefreshNow();
    }

    // PageBase 的生命周期是 OnNavigatedTo / OnNavigatedFrom（不是 Avalonia 的 Loaded/Unloaded）。
    // 进页面起走秒、离开停掉，免得后台空转。
    public override void OnNavigatedTo(object? parameter)
    {
        base.OnNavigatedTo(parameter);
        RefreshNow();
        _tick.Start();
    }

    public override void OnNavigatedFrom()
    {
        base.OnNavigatedFrom();
        _tick.Stop();
    }

    // ── ① 当前时间戳 ──────────────────────────────────────────
    private void RefreshNow()
    {
        var now = DateTimeOffset.Now;
        var sec = now.ToUnixTimeSeconds();
        var ms = now.ToUnixTimeMilliseconds();
        _nowSecText = sec.ToString(CultureInfo.InvariantCulture);
        _nowMsText = ms.ToString(CultureInfo.InvariantCulture);
        NowSec.Text = _nowSecText;
        NowMs.Text = _nowMsText + " ms";
        NowLocal.Text = "本地时间：" + now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    }

    private async void CopySec_Click(object sender, RoutedEventArgs e) => await CopyAsync(_nowSecText);
    private async void CopyMs_Click(object sender, RoutedEventArgs e) => await CopyAsync(_nowMsText);

    // ── ② 时间戳 → 时间 ───────────────────────────────────────
    private void TsInput_TextChanged(object? sender, TextChangedEventArgs e)
    {
        var raw = (TsInput.Text ?? "").Trim();
        if (raw.Length == 0 || !IsAllDigits(raw))
        {
            TsOut.IsVisible = false;
            TsHint.IsVisible = true;
            return;
        }

        // 10 位以内当秒，超过当毫秒（与网页版口径一致）
        var num = long.Parse(raw, CultureInfo.InvariantCulture);
        var ms = raw.Length <= 10 ? num * 1000 : num;
        DateTimeOffset d;
        try { d = DateTimeOffset.FromUnixTimeMilliseconds(ms); }
        catch { TsOut.IsVisible = false; TsHint.IsVisible = true; return; }

        var local = d.ToLocalTime();
        TsLocal.Text = local.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        TsUtc.Text = d.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC";
        TsIso.Text = d.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
        TsRelative.Text = "距今：" + Relative(ms - DateTimeOffset.Now.ToUnixTimeMilliseconds());
        TsHint.IsVisible = false;
        TsOut.IsVisible = true;
    }

    // ── ③ 时间 → 时间戳 ───────────────────────────────────────
    private void DateInput_TextChanged(object? sender, TextChangedEventArgs e)
    {
        var raw = (DateInput.Text ?? "").Trim();
        if (raw.Length == 0) { DateOut.IsVisible = false; return; }

        // 接受 yyyy-MM-dd HH:mm:ss 或 yyyy-MM-ddTHH:mm:ss（本地时区）
        if (!DateTimeOffset.TryParseExact(raw,
                new[] { "yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd" },
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            DateOut.IsVisible = false;
            return;
        }

        var ms = parsed.ToUnixTimeMilliseconds();
        DateSec.Text = parsed.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        DateMs.Text = ms.ToString(CultureInfo.InvariantCulture);
        DateRelative.Text = "距今：" + Relative(ms - DateTimeOffset.Now.ToUnixTimeMilliseconds());
        DateOut.IsVisible = true;
    }

    private void FillNow_Click(object sender, RoutedEventArgs e)
        => DateInput.Text = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    // ── 共用 ──────────────────────────────────────────────────
    /// <summary>相对时间：把毫秒差翻成"X 秒/分钟/小时/天前/后"。</summary>
    private static string Relative(long diffMs)
    {
        var abs = Math.Abs(diffMs);
        var sign = diffMs >= 0 ? "后" : "前";
        if (abs < 60_000) return $"{Math.Round(abs / 1000.0)} 秒{sign}";
        if (abs < 3_600_000) return $"{Math.Round(abs / 60_000.0)} 分钟{sign}";
        if (abs < 86_400_000) return $"{Math.Round(abs / 3_600_000.0)} 小时{sign}";
        return $"{Math.Round(abs / 86_400_000.0)} 天{sign}";
    }

    private static bool IsAllDigits(string s)
    {
        foreach (var c in s) if (c is < '0' or > '9') return false;
        return s.Length > 0;
    }

    private async System.Threading.Tasks.Task CopyAsync(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var top = TopLevel.GetTopLevel(this);
        if (top?.Clipboard is { } clip)
        {
            await clip.SetTextAsync(text);
            Toast.Text = "已复制。";
        }
    }
}
