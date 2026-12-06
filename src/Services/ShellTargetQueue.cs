using System;
using System.Globalization;
using System.IO;
using System.Text;
using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// 第二实例（例如右键菜单又启动一次）把「要打开什么」交给正在运行的实例。
///
/// <para>
/// 走一个临时文件传一次，30 秒内有效，与 <see cref="AppLinks"/> 的链接队列同一个套路
/// （自上游 dv1.2.4 移植）。之前本地只转交 <c>csh://</c> 链接，应用已运行时
/// 右键打开 zip / md / 图片的目标会被丢掉 —— 这里补齐文件目标的传递。
/// </para>
/// </summary>
internal static class ShellTargetQueue
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(30);

    private static string QueueFile => Path.Combine(AppPaths.DataDir, "pending-shell.txt");

    /// <summary>
    /// 把右键目标留给运行中的实例：第一行时间戳、第二行 kind、第三行路径。
    /// 写失败不是致命问题：退化成「只是把主窗口叫出来」，不会丢窗口。
    /// </summary>
    internal static void Write(string kind, string path)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);

            var text = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)
                       + Environment.NewLine + kind
                       + Environment.NewLine + path;

            // 对方可能正在读 → 用临时文件 + 替换，读的进程要么看到旧的、要么看到完整新的
            var tmp = QueueFile + ".tmp";
            File.WriteAllText(tmp, text, new UTF8Encoding(false));
            File.Move(tmp, QueueFile, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLog.Warn("shell", "转交右键目标失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 取走待处理的右键目标（取到就删文件）。没有、已过期、内容坏了都返回 <c>null</c>。
    /// </summary>
    internal static (string Kind, string Path)? TryTake()
    {
        try
        {
            if (!File.Exists(QueueFile)) return null;

            string text;
            try
            {
                text = File.ReadAllText(QueueFile, Encoding.UTF8);
            }
            catch (IOException)
            {
                // 对方正在写：这一拍读不到就算了，下一次叫醒还会来
                return null;
            }

            File.Delete(QueueFile);

            var lines = text.Replace("\r\n", "\n").Split('\n');
            if (lines.Length < 3) return null;

            if (!long.TryParse(lines[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var stamp))
                return null;

            var age = DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(stamp);
            if (age < TimeSpan.Zero || age > MaxAge)
            {
                AppLog.Info("shell", $"待处理右键目标已丢弃｜原因=超过有效期｜留存={age.TotalSeconds:0} 秒");
                return null;
            }

            var kind = lines[1].Trim();
            var path = lines[2].Trim();

            return kind.Length > 0 && path.Length > 0 ? (kind, path) : null;
        }
        catch (Exception ex)
        {
            AppLog.Warn("shell", "读取待处理右键目标失败：" + ex.Message);
            return null;
        }
    }
}
