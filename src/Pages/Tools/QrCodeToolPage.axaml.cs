using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Pages.Tools;

/// <summary>
/// 「二维码分享」：把链接或本机文件变成二维码，手机扫一下就打开/下载。
///
/// <para>
/// 2026-12-05 自 Win10 版 <c>Pages/Tools/QrCodeToolPage</c> 移植。行为与原版一致：
/// 起一个本机 HTTP 服务（<see cref="QrFileShareServer"/>），二维码里放它的局域网地址，
/// 到期自动失效。原版的取舍保留：⛔ 有效期上限 10 分钟；⛔ 不区分「文件/链接」两种模式，按输入自动识别。
/// </para>
/// <para>
/// WinUI → Avalonia 的差异只有三处：剪贴板走 <c>TopLevel.Clipboard</c>、
/// 选文件/存文件走 <c>FilePickerCompat</c>（Win7 上用系统对话框，与其它页面同一套）、
/// 倒计时用 <see cref="DispatcherTimer"/>。
/// </para>
/// </summary>
public sealed partial class QrCodeToolPage : PageBase
{
    private string? _filePath;
    private QrFileShareServer? _share;
    private DispatcherTimer? _countdown;
    private byte[]? _png;
    private string _payload = "";

    public QrCodeToolPage()
    {
        InitializeComponent();
        ExpiryBox.SelectedIndex = 1;   // 默认 2 分钟
        UpdateDetect();
    }

    /// <summary>
    /// 放进独立小窗时用紧凑版式：窗口标题栏已经写着「二维码分享」，页面里就不再重复一遍大标题，
    /// 上下留白也收掉，让一屏能放下（独立窗 <c>Views/QrShareWindow</c> 用）。
    /// </summary>
    public void UseCompactLayout()
    {
        if (TitleBlock is not null) TitleBlock.IsVisible = false;
        if (PageRoot is not null) PageRoot.Margin = new Avalonia.Thickness(20, 12, 20, 16);
    }

    // ── 输入识别 ────────────────────────────────────────────────────────

    /// <summary>把输入归成「文件 / 链接 / 无法识别」三类，不区分模式。</summary>
    private (bool IsFile, string? Path, string? Link) Classify()
    {
        if (_filePath is { } chosen && File.Exists(chosen)) return (true, chosen, null);

        var raw = InputBox.Text?.Trim() ?? "";
        if (raw.Length == 0) return (false, null, null);

        try { if (File.Exists(raw)) return (true, raw, null); } catch { }

        var link = NormalizeLink(raw);
        return link.Length > 0 ? (false, null, link) : (false, null, null);
    }

    private void UpdateDetect()
    {
        var (isFile, path, link) = Classify();
        if (isFile)
        {
            DetectText.Text = "已识别为文件：" + DescribeFile(path!) + "。生成后手机从本机下载。";
            GenerateButton.IsEnabled = true;
        }
        else if (link is not null)
        {
            DetectText.Text = "已识别为链接：" + link;
            GenerateButton.IsEnabled = true;
        }
        else if ((InputBox.Text?.Trim().Length ?? 0) > 0)
        {
            DetectText.Text = "无法识别，请检查链接格式，或选择一个文件。";
            GenerateButton.IsEnabled = false;
        }
        else
        {
            DetectText.Text = "";
            GenerateButton.IsEnabled = false;
        }
    }

    private void Input_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (InputBox is null) return;
        StopShare();
        ResetPreview();
        UpdateDetect();
    }

    private static string NormalizeLink(string? input)
    {
        var raw = input?.Trim() ?? "";
        if (raw.Length == 0) return "";

        var candidate = raw.Contains("://", StringComparison.Ordinal) ? raw : "https://" + raw;
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)) return "";
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return "";
        return candidate;
    }

    /// <summary>有效期上限 10 分钟，默认 2 分钟（原版口径）。</summary>
    private TimeSpan SelectedLifetime() => ExpiryBox.SelectedIndex switch
    {
        0 => TimeSpan.FromMinutes(1),
        2 => TimeSpan.FromMinutes(5),
        3 => TimeSpan.FromMinutes(10),
        _ => TimeSpan.FromMinutes(2),
    };

    // ── 生成 ────────────────────────────────────────────────────────────

    private async void Generate_Click(object? sender, RoutedEventArgs e)
    {
        var (isFile, path, link) = Classify();
        if (!isFile && link is null)
        {
            StatusText.Text = "请输入链接，或选择一个文件。";
            return;
        }

        GenerateButton.IsEnabled = false;
        StatusText.Text = "正在生成…";

        try
        {
            StopShare();
            var lifetime = SelectedLifetime();
            _share = isFile
                ? QrFileShareServer.Start(path!, lifetime)
                : QrFileShareServer.StartLink(link!, lifetime);

            await RenderAsync(_share.Url);
            StartCountdown();
            StatusText.Text = isFile
                ? "二维码已生成；手机扫描后从本机下载文件。"
                : "二维码已生成；手机扫描后在本机地址有效期内打开链接。";
        }
        catch (Exception ex)
        {
            StatusText.Text = "生成失败：" + FriendlyError(ex);
            Core.AppLog.Catch("qrcode", "生成二维码", ex);
        }
        finally
        {
            UpdateDetect();
        }
    }

    private async Task RenderAsync(string payload)
    {
        var result = QrCodeImage.Render(payload);
        _png = await QrCodeImage.EncodePngAsync(result.Bitmap);
        _payload = payload;

        QrImage.Source = result.Bitmap;
        EmptyBox.IsVisible = false;
        QrPaper.IsVisible = true;
        PayloadText.Text = payload;
        SaveButton.IsEnabled = true;
        CopyButton.IsEnabled = true;
    }

    // ── 倒计时 / 过期 ────────────────────────────────────────────────────

    private void StartCountdown()
    {
        _countdown?.Stop();
        _countdown = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _countdown.Tick += (_, _) => UpdateCountdown();
        _countdown.Start();
        UpdateCountdown();
    }

    private void UpdateCountdown()
    {
        if (_share is null) return;

        if (_share.ExpiresAt is null)
        {
            CountdownText.Text = "内容地址在本次运行期间有效。";
            return;
        }

        if (_share.IsExpired)
        {
            StopShare();
            CountdownText.Text = "内容地址已过期，请重新生成。";
            SaveButton.IsEnabled = false;
            CopyButton.IsEnabled = false;
            StatusText.Text = "二维码已过期，请重新生成。";
            return;
        }

        var left = _share.ExpiresAt.Value - DateTimeOffset.UtcNow;
        var minutes = Math.Max(0, (int)left.TotalMinutes);
        var seconds = Math.Max(0, left.Seconds);
        CountdownText.Text = $"内容地址剩余 {minutes:00}:{seconds:00}。";
    }

    private void StopShare()
    {
        _countdown?.Stop();
        _countdown = null;
        if (_share is not null)
        {
            _share.Dispose();
            _share = null;
        }
    }

    private void ResetPreview()
    {
        _png = null;
        _payload = "";
        QrImage.Source = null;
        QrPaper.IsVisible = false;
        EmptyBox.IsVisible = true;
        PayloadText.Text = "";
        CountdownText.Text = "";
        SaveButton.IsEnabled = false;
        CopyButton.IsEnabled = false;
    }

    // ── 选文件 / 拖放 ───────────────────────────────────────────────────

    private async void PickFile_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;

            var r = await FilePickerCompat.PickFilesAsync(top, "选择要分享的文件", false, null);
            if (r.Error is not null)
            {
                StatusText.Text = "无法打开文件选择器：" + r.Error;
                return;
            }
            if (r.Files.Count == 0) return;
            SetFile(r.Files[0]);
        }
        catch (Exception ex)
        {
            StatusText.Text = "无法读取该文件，请重新选择。";
            Core.AppLog.Catch("qrcode", "选择分享文件", ex);
        }
    }

    /// <summary>独立窗口或右键菜单调用：直接选好一个文件。</summary>
    public void LoadFile(string path) => SetFile(path);

    private void SetFile(string path)
    {
        _filePath = path;
        InputBox.Text = "";
        PickedName.Text = DescribeFile(path);
        DropEmpty.IsVisible = false;
        DropPicked.IsVisible = true;
        StopShare();
        ResetPreview();
        UpdateDetect();
        StatusText.Text = "已选择文件，选择有效期后生成二维码。";
    }

    private void ClearFile_Click(object? sender, RoutedEventArgs e)
    {
        _filePath = null;
        PickedName.Text = "";
        DropPicked.IsVisible = false;
        DropEmpty.IsVisible = true;
        StopShare();
        ResetPreview();
        UpdateDetect();
        StatusText.Text = "";
    }

    private static string DescribeFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return $"{info.Name}  ·  {FormatSize(info.Length)}";
        }
        catch
        {
            return path;
        }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.0") + " KB";
        if (bytes < 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024.0).ToString("0.0") + " MB";
        return (bytes / 1024.0 / 1024.0 / 1024.0).ToString("0.0") + " GB";
    }

    // ── 保存 / 复制 ─────────────────────────────────────────────────────

    /// <summary>
    /// 保存二维码 PNG。
    /// ⚠️ 与原版一致改用 <c>StorageProvider.SaveFilePickerAsync</c>（Win7 上 Avalonia 会用系统对话框），
    ///    与投稿页的「下载提交文件」同一套写法，⛔ 别再另造一套选择器。
    /// </summary>
    private async void Save_Click(object? sender, RoutedEventArgs e)
    {
        if (_png is null) return;

        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null) { StatusText.Text = "保存失败：找不到窗口。"; return; }

            var target = await top.StorageProvider.SaveFilePickerAsync(new Avalonia.Platform.Storage.FilePickerSaveOptions
            {
                SuggestedFileName = "qrcode-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".png",
                FileTypeChoices = new[]
                {
                    new Avalonia.Platform.Storage.FilePickerFileType("PNG 图片")
                    {
                        Patterns = new[] { "*.png" },
                    },
                },
            });
            if (target is null) return;

            await using (var stream = await target.OpenWriteAsync())
            {
                await stream.WriteAsync(_png);
            }

            StatusText.Text = "已保存：" + (target.TryGetLocalPath() ?? target.Name);
        }
        catch (Exception ex)
        {
            StatusText.Text = "保存失败，请换一个位置再试。";
            Core.AppLog.Catch("qrcode", "保存二维码", ex);
        }
    }

    private async void Copy_Click(object? sender, RoutedEventArgs e)
    {
        if (_payload.Length == 0) return;

        // ⛔ 剪贴板在 Win7 上是**会抛**的：OpenClipboard 被别的程序占着就失败
        //    （教室机上输入法、投屏软件、Office 剪贴板管理器都很常见）。
        //    async void 里漏出去没人接，Release 下表现为"点了复制没反应"，
        //    DEBUG 下直接带走进程。兜住并给出提示。
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null) return;

            await clipboard.SetTextAsync(_payload);
            StatusText.Text = "内容已复制到剪贴板。";
        }
        catch (Exception ex)
        {
            AppLog.Catch("qrcode", "复制到剪贴板", ex, LogLevel.Warning);
            StatusText.Text = "复制失败（剪贴板被其它程序占用），请稍后重试。";
        }
    }

    private static string FriendlyError(Exception ex)
    {
        var name = ex.GetType().Name;
        if (name.Contains("DataTooLong", StringComparison.OrdinalIgnoreCase))
            return "内容过长，超出二维码容量；请改用较短的链接。";
        return ex.Message;
    }

    // ── 生命周期 ────────────────────────────────────────────────────────

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        StopShare();
        base.OnDetachedFromVisualTree(e);
    }
}
