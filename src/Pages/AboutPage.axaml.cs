using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// 「关于」页（自上游 dv1.2.2 移植，2026-11-14）。
///
/// <para>
/// 收纳位置对应上游 1.2.2 的导航调整：「回声洞、授权与条款声明移至关于页；
/// 导航栏底部的反馈中心与更新日志不再单列」。本页因此同时承载
/// 应用信息 / 帮助与反馈 / 回声洞 / 条款与声明 / 授权 五组内容。
/// </para>
///
/// <para>
/// ⚠️ 上游在这个页面上画了一条铺满顶部的横幅并做下缘渐隐，实现依赖 WinUI 3 的
/// 合成层遮罩。Avalonia 没有等价 API，而在软件渲染（Win7 默认路径）上模拟渐隐
/// 代价很高，所以**不搬横幅**，直接以标题起头。
/// </para>
///
/// <para>
/// ⚠️ 回声洞那一段是从设置页**整块搬来**的：文案、交互、「先拨 true 再拨 false」
/// 的收折手法、提交自检与兜底链接全部保持一致，只换了宿主页面。
/// 改这块之前先看 <see cref="SettingsPage"/> 里原来的注释。
/// </para>
/// </summary>
public sealed partial class AboutPage : PageBase
{
    public AboutPage()
    {
        InitializeComponent();

        // 与设置页同一个手法：起手把回声洞折起来（模板内层的 Expander 要一起压）。
        AttachedToVisualTree += (_, _) => CollapseEchoCave();
    }

    public override void OnNavigatedTo(object? parameter)
    {
        RenderIdentity();
        RenderLicense();
        CollapseEchoCave();
        LoadAppIcon();
    }

    // ══════════════════════════════════════════════════════════════════
    //  应用信息
    // ══════════════════════════════════════════════════════════════════

    private void RenderIdentity()
    {
        try
        {
            // 界面上一律用 DisplayVersion —— 预览版显示成 1.2.0-Pr1.11，
            // 不给用户看 insider 这个内部术语；版本比较仍走 ShellVersion。
            VersionText.Text = ShellConfig.DisplayTag;

            CopyrightText.Text =
                $"Copyright © {DateTime.Now.Year} ClassSoftwareHub 贡献者。"
                + "本项目以 GPL-3.0 许可发布，按「现状」提供，不附带任何担保。";
        }
        catch (Exception ex)
        {
            AppLog.Catch("about", "渲染应用信息", ex, LogLevel.Debug);
        }
    }

    /// <summary>自上游 1.2.5：应用信息卡用真实 App 图标（内嵌 AppIcon-512.png，单文件发布下也能取到）。</summary>
    private void LoadAppIcon()
    {
        try
        {
            var path = Services.EmbeddedAssets.ExtractToCache("AppIcon-512.png", "about-icon.png");
            if (!string.IsNullOrEmpty(path) && System.IO.File.Exists(path))
                // ⚠️ WinUI BitmapImage(new Uri(path)) { DecodePixelWidth = 64 } → Avalonia Bitmap（按 64 解码即可）。
                AppIcon.Source = new Avalonia.Media.Imaging.Bitmap(path);
        }
        catch
        {
            // 图标取不到就退回空图（卡片仍显示文字）
        }
    }

    private void OpenRepo_Click(object? sender, RoutedEventArgs e)
        => OpenUrl($"https://github.com/{ShellConfig.UpdateRepoOwner}/{ShellConfig.UpdateRepoName}");

    private void OpenSponsor_Click(object? sender, RoutedEventArgs e)
        => OpenUrl("https://ifdian.net/a/TinyNickCSHub");

    /// <summary>作者主页 / 加入群聊（自上游 1.2.5 移植）：与首页快捷入口同源（QuickLinks 内容包可覆盖）。</summary>
    private static string UrlOf(string name)
    {
        try
        {
            return QuickLinks.Build(App.Content.Ui).FirstOrDefault(l => l.Name == name)?.Url ?? "";
        }
        catch { return ""; }
    }

    private void OpenAuthor_Click(object? sender, RoutedEventArgs e) => OpenUrl(UrlOf("作者主页"));

    private void OpenGroup_Click(object? sender, RoutedEventArgs e) => OpenUrl(UrlOf("加入Q群"));

    /// <summary>版权卡内「开源许可」：打开仓库里的 LICENSE.txt。</summary>
    private void OpenLicenseText_Click(object? sender, RoutedEventArgs e)
        => OpenUrl($"https://github.com/{ShellConfig.UpdateRepoOwner}/{ShellConfig.UpdateRepoName}/blob/main/LICENSE.txt");

    /// <summary>版权卡内「隐私政策」：与「条款与声明」里同一份条款页。</summary>
    private void OpenPrivacy_Click(object? sender, RoutedEventArgs e)
    {
        try { Shell()?.NavigateToLegal("privacy"); }
        catch (Exception ex) { AppLog.Catch("about", "打开法律条款｜键=privacy", ex, LogLevel.Debug); }
    }

    // 官网与文档站（2026-12-06 自上游 dv1.2.3-insider1.5 移植）。固定地址，不走 QuickLinks ——
    // 上游理由：那五颗是快捷入口，多塞两项会挤成一排；本地同理，链接卡只放最常用的几颗。
    // 2026-12-19 理顺：原来的「文档站点」（ShellConfig.SiteUrl）与「官网」指向相近又重名，
    // 现只留「官网」= 正式站点（ShellConfig.SiteUrl）、「文档站」= docs.classsoftwarehub.cn。
    private void OpenOfficialSite_Click(object? sender, RoutedEventArgs e)
        => OpenUrl(ShellConfig.SiteUrl);

    private void OpenDocsSite_Click(object? sender, RoutedEventArgs e)
        => OpenUrl("https://docs.classsoftwarehub.cn/");

    /// <summary>
    /// 星海入口（自上游 dv1.2.3-insider1.1 移植）。
    /// 上游先弹一个说明再打开星空窗；这里用 ContentDialog 保持同一节奏，
    /// ⛔ 不要在 PointerPressed 里直接开窗 —— 会和卡片的按下态动画抢焦点。
    /// </summary>
    private async void AmbientCard_PointerPressed(object? sender, Avalonia.Input.PointerPressedEventArgs e)
    {
        e.Handled = true;

        try
        {
            var dialog = new ContentDialog
            {
                Title = "星海",
                Content = "进入应用信息与致谢的星空视图。窗口内可拖动、缩放，连点星球查看版本。",
                PrimaryButtonText = "进入",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
            };

            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            Views.AboutAmbientWindow.Show();
        }
        catch (Exception ex)
        {
            AppLog.Warn("about", "星海入口弹层打开失败：" + ex.Message);
        }
    }

    // ══════════════════════════════════════════════════════════════════
    //  帮助与反馈
    // ══════════════════════════════════════════════════════════════════

    private void OpenFeedback_Click(object? sender, RoutedEventArgs e) => Navigate("feedback");

    private void OpenChangelog_Click(object? sender, RoutedEventArgs e) => Navigate("changelog");

    private void OpenLogs_Click(object? sender, RoutedEventArgs e) => Navigate("log-viewer");

    // ══════════════════════════════════════════════════════════════════
    //  条款与声明
    // ══════════════════════════════════════════════════════════════════

    private void OpenLegal_Click(object? sender, RoutedEventArgs e)
    {
        var key = (sender as Control)?.Tag as string;
        if (string.IsNullOrEmpty(key)) key = "agreement";

        try
        {
            Shell()?.NavigateToLegal(key);
        }
        catch (Exception ex)
        {
            AppLog.Catch("about", "打开法律条款｜键=" + key, ex, LogLevel.Debug);
        }
    }

    // ══════════════════════════════════════════════════════════════════
    //  授权
    // ══════════════════════════════════════════════════════════════════

    private void RenderLicense()
    {
        try
        {
            // 自上游 1.2.5：已激活后也给出「更换激活码」入口（不再把按钮藏掉）——
            // 用户换设备 / 换码时找不到入口。官方包本来就不用激活，仍不摆按钮。
            // ⚠️ 授权状态按上游 dv1.2.4 的语义分四态显示（B4）：原来只看「有没有能用的令牌」，
            //    于是**过期之后**仍显示「已激活的样子」，用户既看不到到期、也找不到续期入口。
            //    本地特色保留：已激活仍显示**激活时间**而不是有效期（ActivatedAtText 的产品决策）。
            var official = BuildIdentity.IsOfficial;
            var state = Services.License.LicenseStore.State;
            LicenseInputButton.Content = state.Kind == Services.License.LicenseStateKind.Active
                ? "更换激活码" : "输入激活码";
            LicenseInputButton.IsVisible = !official;

            if (official && state.Kind is Services.License.LicenseStateKind.None
                                             or Services.License.LicenseStateKind.Active)
            {
                // 官方包本来就能直接用；已激活的官方包照常走 Active 分支展示细节
                if (state.Kind == Services.License.LicenseStateKind.None)
                {
                    LicenseText.Text = "已通过官方激活，永久可用";
                    return;
                }
            }

            switch (state.Kind)
            {
                case Services.License.LicenseStateKind.Active:
                {
                    // 本地特色：显示激活时间（旧凭证没记录则只报已激活）
                    var at = Services.License.LicenseStore.ActivatedAtText;
                    LicenseText.Text = at is null
                        ? $"已激活；设备码 {Services.License.LicenseStore.DeviceCode}"
                        : $"已于 {at} 激活；设备码 {Services.License.LicenseStore.DeviceCode}";

                    // 续期提醒（照上游语义）：距到期 7 天以内加一句
                    if (state.ExpiringSoon && state.ExpiresAt is { } soon)
                        LicenseText.Text += $"授权将在 {soon:yyyy-MM-dd} 到期，请及时续期。";

                    return;
                }

                case Services.License.LicenseStateKind.Expired:
                {
                    LicenseText.Text = state.ExpiresAt is { } expired
                        ? $"授权已于 {expired:yyyy-MM-dd} 到期，在线服务需要重新激活。"
                        : "授权已到期，在线服务需要重新激活。";
                    return;
                }

                case Services.License.LicenseStateKind.DeviceMismatch:
                {
                    LicenseText.Text = "本机保存的激活码由另一台设备签发，需要重新激活。";
                    return;
                }
            }

            LicenseText.Text = "未激活；在线服务需激活后使用";
        }
        catch (Exception ex)
        {
            AppLog.Catch("about", "渲染授权状态", ex, LogLevel.Debug);
            LicenseText.Text = "授权状态未知";
        }
    }

    /// <summary>自上游 1.2.5：直接弹激活对话框（已激活 = 更换激活码），关闭后重读状态。</summary>
    private async void OpenActivation_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            // 用户主动点进来 → 解除「本次运行不再提示」的标记
            Services.License.LicenseGate.ClearDismissed();

            if (await Services.License.ActivationDialog.ShowAsync())
                RenderLicense();
        }
        catch (Exception ex)
        {
            AppLog.Catch("about", "打开激活对话框", ex, LogLevel.Debug);
        }
    }

    // ══════════════════════════════════════════════════════════════════
    //  回声洞（自设置页整块搬来，交互不变）
    // ══════════════════════════════════════════════════════════════════

    private void EchoCave_Click(object? sender, RoutedEventArgs e) => EchoCave.ShowNext();

    /// <summary>
    /// 强制把回声洞折起来。
    /// <para>
    /// 光设 <c>IsExpanded = false</c> 在这个控件上不够稳：只在 IsExpanded **发生变化**时
    /// 才驱动 VisualState。所以先拨到 true 再拨回 false，强制它把「折叠」真的跑一遍。
    /// 外层 SettingsExpander 与模板里那个内层 Expander 都要压 —— 内层才是真身
    /// （模板里绑的是 TwoWay，它起手展开会把 true 反推回外层）。
    /// </para>
    /// </summary>
    private void CollapseEchoCave()
    {
        if (!EchoCaveExpander.IsExpanded) EchoCaveExpander.IsExpanded = true;
        EchoCaveExpander.IsExpanded = false;

        var inner = FindDescendant<Expander>(EchoCaveExpander);
        if (inner is not null)
        {
            if (!inner.IsExpanded) inner.IsExpanded = true;
            inner.IsExpanded = false;
        }
    }

    /// <summary>深度优先找一个后裔控件（模板里的内层控件用；找不到返回 null）。</summary>
    private static T? FindDescendant<T>(Visual root) where T : Visual
    {
        foreach (var child in root.GetVisualChildren())
        {
            if (child is T hit) return hit;
            var deeper = FindDescendant<T>(child);
            if (deeper is not null) return deeper;
        }
        return null;
    }

    /// <summary>
    /// 「投稿」弹层里的提交：走「提交软件」同一套自建服务（令牌在服务端）。
    /// 回执**就留在弹层里** —— 成功时给一句回执、停一下自己收起，失败时留着让用户看。
    /// </summary>
    private async void SubmitEchoCave_Click(object? sender, RoutedEventArgs e)
    {
        var text = EchoSubmitBox.Text?.Trim() ?? "";
        if (text.Length == 0)
        {
            ShowEchoSubmitStatus("还没写内容。");
            return;
        }

        EchoSubmitButton.IsEnabled = false;
        EchoSubmitButton.Content = "正在提交";
        ShowEchoSubmitStatus("正在提交…");

        // ⚠️ async void 里抛出去会直接带走进程；而且按钮会永远停在「正在提交」且不可点。
        //    异常必须在本地收口，复位交给 finally。
        bool ok;
        string message;
        try
        {
            (ok, message) = await Services.EchoCaveService.SubmitAsync(text);
        }
        catch (Exception ex)
        {
            AppLog.Exception("echo-cave", ex, "提交回声洞投稿");
            ok = false;
            message = "提交失败：" + ex.Message;
        }
        finally
        {
            EchoSubmitButton.IsEnabled = true;
            EchoSubmitButton.Content = "提交";
        }

        ShowEchoSubmitStatus(message);
        // 服务端还没接上（或网络被挡）时给条退路：去 GitHub 网页投。成功时不给，免得画蛇添足。
        EchoSubmitFallback.IsVisible = !ok;

        if (ok)
        {
            EchoSubmitBox.Text = "";

            // 回执看一眼够了就自己收（成功才收；失败留着，还能点兜底链接）。
            await Task.Delay(1800);
            if (EchoSubmitStatus.Text == message) EchoSubmitButton.Flyout?.Hide();
        }
    }

    private async void SubmitEchoCaveFallback_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (await EchoCave.OpenSubmitPage()) EchoSubmitButton.Flyout?.Hide();
            else ShowEchoSubmitStatus("无法打开浏览器，请手动访问 GitHub 投稿。");
        }
        catch (Exception ex)
        {
            AppLog.Catch("echo-cave", "打开回声洞网页投稿", ex);
        }
    }

    private void ShowEchoSubmitStatus(string message)
    {
        EchoSubmitStatus.Text = message;
        EchoSubmitStatus.IsVisible = true;
    }

    // ══════════════════════════════════════════════════════════════════
    //  小工具
    // ══════════════════════════════════════════════════════════════════

    /// <summary>取承载本页的外壳窗口（导航、法律条款都由它统一处理）。</summary>
    private ShellPage? Shell() => this.FindAncestorOfType<ShellPage>();

    private void Navigate(string tag)
    {
        try
        {
            Shell()?.NavigateTo(tag);
        }
        catch (Exception ex)
        {
            AppLog.Catch("about", "页面跳转｜目标=" + tag, ex, LogLevel.Debug);
        }
    }

    private static void OpenUrl(string url)
    {
        // 取不到地址（内容包缺项 / 被删）就不开浏览器，免得弹一个空地址的失败。
        if (string.IsNullOrWhiteSpace(url)) return;

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Catch("about", "打开链接｜地址=" + url, ex, LogLevel.Debug);
        }
    }
}
