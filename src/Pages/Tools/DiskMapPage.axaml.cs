using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Pages.Tools;

/// <summary>
/// 磁盘空间可视化：squarified treemap（见 <see cref="TreemapLayout"/>）+ 逐层下钻。
/// （自上游 dv1.2.5-insider1.1 对齐重做，2026-12-13 上游；WinUI → Avalonia。）
///
/// <para>
/// 表2-2 重做（2026-12-13）参考图吧工具箱 CE 的「空间清理」：
/// <b>精华</b>是「面积代表人占用、右键就地处理、切换有过渡」；
/// <b>糟粕</b>是「只有色块、看不到准确数字、想处理还得自己去翻路径」。
/// 所以这一页变成 <b>左列表 + 右树图</b>：列表给准确数字与占比条（能读、能右键），
/// 树图给整体直觉（能一眼看出谁最大）。⛔ 不做「右键直接删文件夹」—— 教室机器上误删代价太大，
/// 删除交给资源管理器（有回收站、有系统确认）。
/// </para>
/// <para>
/// ⛔ 扫描一律在后台线程跑，并且**可取消** —— 全盘几十万文件，扫到一半又不想等了是很正常的操作。
/// ⛔ 树图上的方块最多画 90 个，其余并成「其他」：再多既点不中也刷不动。
/// </para>
/// <para>
/// ⭐ 下钻不再重新扫描（2026-11-08 改）：一次扫描就把整棵目录树数完留在内存里，
/// 点方块、点面包屑、返回上一级全是查树，0 读取。
/// </para>
/// </summary>
public partial class DiskMapPage : Platform.PageBase
{
    /// <summary>一次最多画多少块（超过就并成「其他」）。</summary>
    private const int MaxTiles = 90;

    private CancellationTokenSource? _cts;
    private DiskNode? _root;        // 本次扫描的树根
    private DiskNode? _current;     // 当前停留的目录
    private List<DiskRow> _rows = new();
    private string _scanPath = "";
    private bool _initialized;

    /// <summary>上一次点击的项与时刻，用来吃掉双击的第二下（见 EntryList_Tapped）。</summary>
    private string _lastClickPath = "";
    private DateTime _lastClickUtc;

    /// <summary>
    /// 右键弹出菜单的时刻。Tapped 手势在某些指针状态下也会跟着来一发，
    /// 紧接着它就会把「右键看菜单」变成「进到下一层」—— 这个窗口内直接吃掉。
    /// </summary>
    private DateTime _rightClickUtc;

    public DiskMapPage()
    {
        InitializeComponent();

        AttachedToVisualTree += (_, _) =>
        {
            if (_initialized) return;

            // ⚠️ 顺序很重要：FillDrives 里会设置 SelectedIndex，若先把 _initialized 置真，
            //    SelectionChanged 会再起一次扫描，紧接着下面又起一次 —— 两次扫描互相取消，
            //    前一次的 catch/finally 还会把后一次的"正在统计"状态冲掉。
            FillDrives();
            _initialized = true;
        };

        // 离开页面就把扫描停掉，别让后台线程继续啃硬盘
        DetachedFromVisualTree += (_, _) => _cts?.Cancel();

        // ⚠️ 列表的单击 / 右键都走 AddHandler（handledEventsToo: true）：
        //    列表项容器自己会处理指针事件，XAML 上的 Tapped/PointerPressed 有可能收不到。
        //    上游是 WinUI 的 ListView.ItemClick + RightTapped，Avalonia 用 Tapped 手势替代。
        EntryList.AddHandler(InputElement.TappedEvent,
            new EventHandler<TappedEventArgs>((_, e) => EntryList_Tapped(e)),
            RoutingStrategies.Bubble, handledEventsToo: true);
        EntryList.AddHandler(InputElement.PointerPressedEvent,
            new EventHandler<PointerPressedEventArgs>((_, e) => EntryList_PointerPressed(e)),
            RoutingStrategies.Bubble, handledEventsToo: true);
    }

    // ══════════════════════════════════════════════════════
    //  启动
    // ══════════════════════════════════════════════════════

    private void FillDrives()
    {
        var drives = DiskUsage.FixedDrives();
        if (drives.Count == 0)
        {
            StatusText.Text = "没有可扫描的磁盘。";
            return;
        }

        foreach (var drive in drives)
        {
            var total = drive.TotalSize > 0 ? DiskUsage.FormatBytes(drive.TotalSize) : "未知";
            var free = drive.AvailableFreeSpace > 0 ? DiskUsage.FormatBytes(drive.AvailableFreeSpace) : "未知";

            DriveBox.Items.Add(new ComboBoxItem
            {
                Content = $"{drive.Name.TrimEnd('\\')}　可用 {free} / 共 {total}",
                Tag = drive.RootDirectory.FullName,
            });
        }

        // 默认从**当前用户的目录**开始：一上来就扫整个 C:\ 要等很久，
        // 而绝大多数人想找的就是自己目录里的大文件
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var homeRoot = Path.GetPathRoot(home) ?? "";
        var index = 0;

        for (var i = 0; i < DriveBox.Items.Count; i++)
        {
            if (DriveBox.Items[i] is ComboBoxItem item
                && string.Equals(item.Tag as string, homeRoot, StringComparison.OrdinalIgnoreCase))
            {
                index = i;
                break;
            }
        }

        DriveBox.SelectedIndex = index;

        var start = Directory.Exists(home) ? home : drives[0].RootDirectory.FullName;
        _ = ScanAsync(start);
    }

    private void DriveBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_initialized) return;
        if (DriveBox.SelectedItem is not ComboBoxItem item || item.Tag is not string root) return;

        // ⚠️ 换盘 / 手动选目录是「用户明确要重看这个位置」—— 强制真扫，别拿旧树里可能已过期的结果糊弄
        _ = ScanAsync(root, force: true);
    }

    // ══════════════════════════════════════════════════════
    //  扫描（只在这里读磁盘）
    // ══════════════════════════════════════════════════════

    /// <summary>
    /// 若当前已扫描的树里包含 <paramref name="path"/> 这一层，直接用树里的节点重画并返回 true。
    /// （本地既有的「下钻不重扫」入口；上游用 <see cref="DiskUsage.Find"/> 完成同一件事。）
    /// </summary>
    private bool TryRenderFromTree(string path)
    {
        if (_root is null) return false;

        try
        {
            var node = DiskUsage.Find(_root, path);
            if (node is null) return false;

            NavigateTo(node);
            return true;
        }
        catch
        {
            // 找树失败就当没命中，走完整扫描 —— 功能不能因此不可用
            return false;
        }
    }

    private async Task ScanAsync(string path, bool force = false)
    {
        // 树里已经有这一层就**直接画**，不再碰磁盘（自上游 dv1.2.1 移植，2026-11-14）。
        // 以前进每一层都要重扫，深一点的路径要点好几次、每次等一遍磁盘；
        // 现在首次扫描已把整棵树建好，这里只是把节点取出来。
        // ⚠️ force = 用户明确点了「重新扫描」：此时必须真的重读盘，否则按钮会变成摆设。
        if (!force && TryRenderFromTree(path)) return;

        // ⚠️ 上一轮的 CTS 只 Cancel 不 Dispose：此刻它可能还挂在某个 await 上，
        //    立刻 Dispose 会让取消回调抛 ObjectDisposedException；由它自己的 finally 释放。
        _cts?.Cancel();

        var cts = new CancellationTokenSource();
        _cts = cts;
        var token = cts.Token;

        // 被新一轮扫描接替后，这一轮就只是"退出"，不许再碰任何 UI ——
        // 否则它的 catch/finally 会把新一轮的转圈和按钮状态复位掉（审计 P2 #29）。
        bool IsCurrent() => ReferenceEquals(_cts, cts);

        _scanPath = path;
        SetBusy(true);
        BusyRing.IsActive = true;
        ScanButton.Content = "取消";
        StatusText.Text = "正在统计…（大目录可能要十几秒）";
        EmptyText.IsVisible = false;
        MapCanvas.Children.Clear();
        CrumbBar.Children.Clear();
        EntryList.ItemsSource = null;
        _rows = new List<DiskRow>();

        try
        {
            var result = await DiskUsage.ScanAsync(path, token, (dir, bytes, files) =>
            {
                // 进度来自后台线程 ⇒ 回 UI 线程再改文字
                if (!Dispatcher.UIThread.CheckAccess())
                {
                    Dispatcher.UIThread.Post(() => ShowProgress(dir, bytes, files));
                    return;
                }

                ShowProgress(dir, bytes, files);
            });

            if (token.IsCancellationRequested || !IsCurrent()) return;

            _root = result.RootNode;
            if (_root is null)
            {
                StatusText.Text = "这个位置没有可统计的内容。";
                return;
            }

            _current = _root;
            UpdateCrumb();
            RenderNode(_root, result);
        }
        catch (OperationCanceledException)
        {
            if (IsCurrent()) StatusText.Text = "已取消。";
        }
        catch (Exception ex)
        {
            if (!IsCurrent()) return;

            AppLog.Exception("diskmap", ex, "扫描目录占用");
            StatusText.Text = "读取这个位置失败：" + ex.Message;
            EmptyText.Text = "读取失败：可能没有访问权限。\r\n可以选择别的目录，或用管理员身份运行。";
            EmptyText.IsVisible = true;
        }
        finally
        {
            if (IsCurrent())
            {
                SetBusy(false);
                BusyRing.IsActive = false;
                ScanButton.Content = "重新扫描";
                _cts = null;
            }

            cts.Dispose();
        }
    }

    /// <summary>扫描中的进度：当前正在数哪个目录、已经数到多少。</summary>
    private void ShowProgress(string dir, long bytes, int files)
    {
        BusyRing.IsActive = true;
        StatusText.Text = $"正在统计 {DiskUsage.FormatBytes(bytes)}（{files:N0} 个文件）　{Shorten(dir)}";
    }

    private static string Shorten(string path)
    {
        const int max = 64;
        if (path.Length <= max) return path;
        return "…" + path[^max..];
    }

    private void Scan_Click(object? sender, RoutedEventArgs e)
    {
        // 扫描中再点一次 = 取消
        if (_cts is { IsCancellationRequested: false } && BusyRing.IsActive)
        {
            _cts.Cancel();
            StatusText.Text = "正在停止…";
            return;
        }

        if (_scanPath.Length > 0) _ = ScanAsync(_scanPath, force: true);
    }

    private async void Pick_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;

            var picked = await FilePickerCompat.PickFolderAsync(top, "选择要统计的文件夹");
            if (picked.Files.Count == 0) return;

            _ = ScanAsync(picked.Files[0], force: true);
        }
        catch (Exception ex)
        {
            AppLog.Exception("diskmap", ex, "选择文件夹");
            StatusText.Text = "无法打开文件夹选择器。";
        }
    }

    // ══════════════════════════════════════════════════════
    //  容量条（当前这块盘满没满）
    // ══════════════════════════════════════════════════════

    private void UpdateCapacity(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root))
            {
                ClearCapacity();
                return;
            }

            var drive = new DriveInfo(root);
            if (!drive.IsReady)
            {
                ClearCapacity();
                return;
            }

            var total = drive.TotalSize;
            var free = drive.AvailableFreeSpace;
            var used = total - free;

            CapacityProgress.Value = total > 0 ? used * 100.0 / total : 0;
            CapacityText.Text = $"已用 {DiskUsage.FormatBytes(used)} / 共 {DiskUsage.FormatBytes(total)}";
            CapacityFreeText.Text = $"可用 {DiskUsage.FormatBytes(free)}";
        }
        catch
        {
            // 网络位置、已拔出的盘符都会在这里抛，不是错误，静默清空即可
            ClearCapacity();
        }
    }

    private void ClearCapacity()
    {
        CapacityProgress.Value = 0;
        CapacityText.Text = "";
        CapacityFreeText.Text = "";
    }

    // ══════════════════════════════════════════════════════
    //  下钻（只查树，不读磁盘）
    // ══════════════════════════════════════════════════════

    /// <summary>进入某一层。数据已在树里，纯内存操作。</summary>
    private void NavigateTo(DiskNode node)
    {
        _current = node;
        _scanPath = node.FullPath;
        UpdateCrumb();
        RenderNode(node);
    }

    // ══════════════════════════════════════════════════════
    //  渲染
    // ══════════════════════════════════════════════════════

    /// <param name="scanned">刚扫描完时传结果（用来显示耗时与跳过数），下钻时传 null。</param>
    private void RenderNode(DiskNode node, DiskScanResult? scanned = null)
    {
        if (scanned is not null)
        {
            var skipped = scanned.SkippedDirectories > 0
                ? $"，{scanned.SkippedDirectories} 个目录无权限已跳过"
                : "";
            var cut = scanned.Truncated ? "，已达时间或数量上限，结果为部分目录" : "";

            StatusText.Text =
                $"{DiskUsage.FormatBytes(scanned.TotalBytes)}　·　{scanned.FileCount:N0} 个文件" +
                $"　·　{scanned.Elapsed.TotalSeconds:0.0} 秒{skipped}{cut}";
        }
        else
        {
            StatusText.Text =
                $"{DiskUsage.FormatBytes(node.Bytes)}　·　{node.FileCount:N0} 个文件　·　本次统计的结果，未重新读取";
        }

        // 目录项要能点进下一层，所以先按路径把节点对回来，避免每次都翻一遍 Children
        var byPath = new Dictionary<string, DiskNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var child in node.Children) byPath[child.FullPath] = child;

        _rows = DiskUsage.ToEntries(node).Select(entry => new DiskRow
        {
            Name = entry.Name,
            FullPath = entry.FullPath,
            Bytes = entry.Bytes,
            Glyph = entry.IsDirectory ? "\uE8B7" : "\uE8A5",
            SizeText = DiskUsage.FormatBytes(entry.Bytes),
            Percent = node.Bytes > 0 ? entry.Bytes * 100.0 / node.Bytes : 0,
            IsDirectory = entry.IsDirectory,

            // 「其他 N 个文件」这一行是合成的，路径就是当前目录，不能拿去 explorer /select
            CanReveal = !entry.IsDirectory
                        && !string.Equals(entry.FullPath, node.FullPath, StringComparison.OrdinalIgnoreCase),

            Node = entry.IsDirectory && byPath.TryGetValue(entry.FullPath, out var child) ? child : null,
        }).ToList();

        EntryList.ItemsSource = _rows;

        FolderTitle.Text = string.IsNullOrEmpty(node.Name)
            ? node.FullPath.TrimEnd('\\')
            : node.Name;
        FolderPath.Text = node.FullPath;
        UpdateCapacity(node.FullPath);

        if (_rows.Count == 0)
        {
            EmptyText.Text = "这个位置没有可统计的内容（空目录，或全部没有访问权限）。";
            EmptyText.IsVisible = true;
            MapCanvas.Children.Clear();
            return;
        }

        EmptyText.IsVisible = false;
        DrawTreemap();
    }

    private void DrawTreemap()
    {
        MapCanvas.Children.Clear();

        var width = MapCanvas.Bounds.Width;
        var height = MapCanvas.Bounds.Height;
        if (width < 20 || height < 20) return;
        if (_rows.Count == 0) return;

        // 超过 MaxTiles 就并成「其他」：再多既点不中也刷不动
        var items = _rows.ToList();
        var others = new List<DiskRow>();

        if (items.Count > MaxTiles)
        {
            others = items.Skip(MaxTiles - 1).ToList();
            items = items.Take(MaxTiles - 1).ToList();
        }

        var weights = items.Select(i => (double)i.Bytes).ToList();
        if (others.Count > 0)
            weights.Add(others.Sum(o => (double)o.Bytes));

        var tiles = TreemapLayout.Squarify(weights, 0, 0, width - 4, height - 4);

        for (var i = 0; i < tiles.Count; i++)
        {
            var tile = tiles[i];
            if (tile.Width < 3 || tile.Height < 3) continue;

            var isOther = i == items.Count;
            var row = isOther ? null : items[i];

            MapCanvas.Children.Add(BuildTile(tile, row, isOther, others));
        }

        // 换层时整块淡入一次（图吧那边的「动画做得很好」就是这个意思，但别做成逐块飞入）
        FadeIn(MapCanvas);
    }

    private Border BuildTile(TreemapLayout.Tile tile, DiskRow? row, bool isOther, List<DiskRow> others)
    {
        var seed = row?.FullPath ?? "其他";
        var color = TileColor(Math.Abs(seed.GetHashCode()) % 360);

        var border = new Border
        {
            Width = Math.Max(2, tile.Width - 2),
            Height = Math.Max(2, tile.Height - 2),
            CornerRadius = new CornerRadius(3),
            Background = new SolidColorBrush(color),
        };

        Canvas.SetLeft(border, tile.X + 1);
        Canvas.SetTop(border, tile.Y + 1);

        var name = isOther ? $"其他 {others.Count} 项" : row!.Name;
        var bytes = isOther ? others.Sum(o => o.Bytes) : row!.Bytes;

        // 方块太小就只上色，不塞文字（塞了也是被裁一半的残字）
        if (tile.Width > 62 && tile.Height > 30)
        {
            var panel = new StackPanel { Margin = new Thickness(7, 5, 7, 5), Spacing = 1 };

            panel.Children.Add(new TextBlock
            {
                Text = name,
                FontSize = 12,
                Foreground = Brushes.White,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
            });

            if (tile.Height > 46)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = DiskUsage.FormatBytes(bytes),
                    FontSize = 10.5,
                    Foreground = new SolidColorBrush(Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF)),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxLines = 1,
                });
            }

            border.Child = panel;
        }

        ToolTip.SetTip(border, isOther
            ? $"其余 {others.Count} 项，合计 {DiskUsage.FormatBytes(bytes)}"
            : $"{row!.FullPath}\r\n{DiskUsage.FormatBytes(bytes)}　{(row.IsDirectory ? "文件夹" : "文件")}" +
              (row.Node is not null ? "\r\n单击进入下一层" : ""));

        if (row?.Node is { } node)
        {
            TapActivate.Bind(border, () => NavigateTo(node));

            border.PointerEntered += (_, _) => border.Opacity = 0.82;
            border.PointerExited += (_, _) => border.Opacity = 1;
        }

        return border;
    }

    /// <summary>
    /// 换层时整块淡入 200ms（对应上游 Storyboard + DoubleAnimation）。
    /// ⚠️ Avalonia 的动画跑完会回到**基准值** —— 所以先把基准值写成终值 1，再从 0 补间到 1。
    /// </summary>
    private static void FadeIn(Canvas target)
    {
        try
        {
            target.Opacity = 1;

            var anim = new Animation
            {
                Duration = TimeSpan.FromMilliseconds(200),
                Easing = new CubicEaseOut(),
                Children =
                {
                    new KeyFrame { Cue = new Cue(0d), Setters = { new Setter(Visual.OpacityProperty, 0d) } },
                    new KeyFrame { Cue = new Cue(1d), Setters = { new Setter(Visual.OpacityProperty, 1d) } },
                }
            };

            _ = anim.RunAsync(target);
        }
        catch
        {
            // 动画只是点缀，失败就保持不透明
            target.Opacity = 1;
        }
    }

    /// <summary>按色相给方块上色：同一目录下颜色各不相同，深浅统一，深色主题上也压得住。</summary>
    private static Color TileColor(int hue)
    {
        var h = hue % 360;
        const double s = 0.42;
        const double v = 0.62;

        var c = v * s;
        var x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
        var m = v - c;

        (double r, double g, double b) = h switch
        {
            < 60 => (c, x, 0d),
            < 120 => (x, c, 0d),
            < 180 => (0d, c, x),
            < 240 => (0d, x, c),
            < 300 => (x, 0d, c),
            _ => (c, 0d, x),
        };

        return Color.FromArgb(0xE6,
            (byte)Math.Round((r + m) * 255),
            (byte)Math.Round((g + m) * 255),
            (byte)Math.Round((b + m) * 255));
    }

    // ══════════════════════════════════════════════════════
    //  列表操作
    // ══════════════════════════════════════════════════════

    /// <summary>
    /// 单击列表项：文件夹进入下一层，文件在资源管理器里定位。
    /// ⚠️ 上游是 WinUI 的 <c>ListView.ItemClick</c> + <c>IsItemClickEnabled</c>；
    ///    Avalonia 的 ListBox 没有 ItemClick，用 Tapped 手势（同 MachineCheckPage 的整卡可点做法）。
    /// </summary>
    private void EntryList_Tapped(TappedEventArgs e)
    {
        // 刚弹过右键菜单：这次 Tapped 是紧接着来的，别把它当成「进入下一层」
        if ((DateTime.UtcNow - _rightClickUtc).TotalMilliseconds < 500) return;

        if (RowOf(e.Source) is not { } row) return;

        // ⛔ 双击会连发两次：第一下已经进到下一层，第二下会落到新列表的**别的行**上，
        //    表现就是「一顿连穿两层」。同一行 400ms 内的重复点击直接吃掉。
        if (row.FullPath == _lastClickPath
            && (DateTime.UtcNow - _lastClickUtc).TotalMilliseconds < 400)
        {
            return;
        }

        _lastClickPath = row.FullPath;
        _lastClickUtc = DateTime.UtcNow;

        // 单击文件夹 = 进入下一层；单击文件 = 在资源管理器里定位到它
        if (row.Node is { } node)
        {
            NavigateTo(node);
            return;
        }

        if (row.CanReveal) RevealInExplorer(row.FullPath);
    }

    /// <summary>
    /// 列表项右键 → 弹出操作菜单。
    /// ⚠️ 上游是 <c>ListView.RightTapped</c>；Avalonia 没有 <c>RightTapped</c> 这个 CLR 事件，
    ///    照 HubAiPage 的做法走 <see cref="PointerPressedEventArgs"/> 的右键分支 +
    ///    <c>MenuFlyout.ShowAt(anchor, showAtPointer: true)</c>。
    /// ⚠️ 右键菜单不要挂在 DataTemplate 元素上 —— 列表项会吞掉它，右键毫无反应。
    /// </summary>
    private void EntryList_PointerPressed(PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(EntryList).Properties.IsRightButtonPressed) return;
        if (RowOf(e.Source) is not { } row) return;

        _rightClickUtc = DateTime.UtcNow;

        var menu = new MenuFlyout();

        if (row.Node is { } node)
        {
            var enter = new MenuItem { Header = "打开此文件夹" };
            enter.Click += (_, _) => NavigateTo(node);
            menu.Items.Add(enter);
        }

        var reveal = new MenuItem { Header = "在资源管理器中打开" };
        reveal.Click += (_, _) => RevealInExplorer(row.FullPath);
        menu.Items.Add(reveal);

        var copy = new MenuItem { Header = "复制路径" };
        copy.Click += (_, _) => _ = CopyPathAsync(row.FullPath);
        menu.Items.Add(copy);

        menu.ShowAt(EntryList, true);
        e.Handled = true;
    }

    /// <summary>从被点中的元素往上找它属于哪一行（点在文字上时 DataContext 在祖先上）。</summary>
    private static DiskRow? RowOf(object? source)
    {
        var element = source as Control;

        while (element is not null)
        {
            if (element.DataContext is DiskRow row) return row;
            element = element.GetVisualParent() as Control;
        }

        return null;
    }

    private void OpenFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (_current is null) return;

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_current.FullPath}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            AppLog.Exception("diskmap", ex, "打开当前文件夹");
        }
    }

    /// <summary>在资源管理器中打开并选中该项目（文件夹会打开父目录并选中它本身）。</summary>
    private void RevealInExplorer(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            AppLog.Exception("diskmap", ex, "在资源管理器中定位");
        }
    }

    /// <summary>
    /// 复制路径到剪贴板。
    /// ⚠️ 移植：WinRT 的 <c>DataPackage + Clipboard.SetContent</c>（含 <c>Flush()</c>）→
    ///    Avalonia 的 <c>TopLevel.Clipboard.SetTextAsync</c>（只认文本，没有 Flush）。
    /// ⚠️ 剪贴板在 Win7 上**会抛**：OpenClipboard 被别的程序占着就失败 —— 必须 try/catch。
    /// </summary>
    private async Task CopyPathAsync(string path)
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top?.Clipboard is { } clipboard)
                await clipboard.SetTextAsync(path);
        }
        catch (Exception ex)
        {
            AppLog.Exception("diskmap", ex, "复制路径");
        }
    }

    // ══════════════════════════════════════════════════════
    //  面包屑
    // ══════════════════════════════════════════════════════

    private void UpdateCrumb()
    {
        CrumbBar.Children.Clear();

        if (_scanPath.Length == 0) return;

        var root = Path.GetPathRoot(_scanPath) ?? _scanPath;
        var rest = _scanPath.Length > root.Length ? _scanPath[root.Length..] : "";
        var parts = rest.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);

        var accumulated = root;
        CrumbBar.Children.Add(CrumbButton(root.TrimEnd('\\'), root, parts.Length == 0));

        foreach (var part in parts)
        {
            accumulated = Path.Combine(accumulated, part);
            CrumbBar.Children.Add(Chevron());
            CrumbBar.Children.Add(CrumbButton(part, accumulated, part == parts[^1]));
        }
    }

    private Button CrumbButton(string text, string path, bool isCurrent)
    {
        var button = new Button
        {
            Content = new TextBlock
            {
                Text = text,
                FontSize = 12.5,
                FontWeight = isCurrent ? FontWeight.SemiBold : FontWeight.Normal,
            },
            Padding = new Thickness(6, 2, 6, 2),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            Tag = path,
        };

        if (!isCurrent)
        {
            button.Click += (sender, args) =>
            {
                if ((sender as Button)?.Tag is not string target) return;

                // 优先在已有树里找：上钻同样是 0 读取
                var node = _root is null ? null : DiskUsage.Find(_root, target);
                if (node is not null)
                {
                    NavigateTo(node);
                    return;
                }

                // 树里没有（扫描被截断、或中途换过根），只能真扫
                _ = ScanAsync(target);
            };
        }

        return button;
    }

    private static TextBlock Chevron() => new()
    {
        Text = "›",
        FontSize = 12.5,
        Opacity = 0.4,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private void MapCanvas_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        // 窗口尺寸变了要重画：树图是按像素铺的，不重排就会留白或溢出
        if (_rows.Count > 0 && !BusyRing.IsActive) DrawTreemap();
    }

    /// <summary>扫描期间把下钻入口挡住，避免在旧树与新结果之间来回跳。</summary>
    private void SetBusy(bool busy)
    {
        CrumbBar.IsHitTestVisible = !busy;
        MapCanvas.IsHitTestVisible = !busy;
        EntryList.IsHitTestVisible = !busy;
    }
}

/// <summary>
/// 左侧列表的一行。x:Bind 只读，所以不需要通知机制 —— 每次重建列表都是全新的对象。
/// </summary>
public sealed class DiskRow
{
    public string Name { get; init; } = "";
    public string FullPath { get; init; } = "";
    public string Glyph { get; init; } = "";
    public string SizeText { get; init; } = "";
    public long Bytes { get; init; }

    /// <summary>占当前目录总量的百分比（0–100），直接给占比条用。</summary>
    public double Percent { get; init; }

    public bool IsDirectory { get; init; }

    /// <summary>能不能拿路径去资源管理器里定位（「其他 N 个文件」这种合成行不行）。</summary>
    public bool CanReveal { get; init; }

    /// <summary>对应树里的节点；文件夹才有，文件为 <c>null</c>。</summary>
    public DiskNode? Node { get; init; }
}
