using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ClassSoftwareHub.Desktop.Core;

/// <summary>
/// 提权清单的签名校验（2026-12-19 自 Win10/11 上游 <c>Core/ElevationGuard.cs</c> 移植，上游 2026-12-11
/// security hardening 那批）。
///
/// <para>
/// <b>为什么要有。</b>提权助手进程以管理员身份运行，清单路径来自命令行参数。本地各条链
/// （StartupItems / SystemRepair / PageFileService / LeftoverCleaner）已经各有一道
/// 「目录 + 文件名 + 内容白名单」的闸（见 <c>ElevatedArtifact</c> 与各自的 <c>IsOwnManifest</c>），
/// 但清单落在当前用户可写的目录里，普通权限下的任何进程都能在「写清单」到「点 UAC」之间把它换掉。
/// 这里再加一道签名 + 10 分钟时效，和上游一致：
///   <list type="bullet">
///     <item>写入侧：清单写完后立刻 <see cref="Sign"/>，在同目录落一个 <c>&lt;清单&gt;.sig</c>；</item>
///     <item>读取侧（由 <c>App.axaml.cs</c> 在 4 个提权入口最前面调 <see cref="Verify"/>）：
///           签名不符 / 没有签名 / 时间异常 ⇒ 一律拒收，⛔ 不进 <c>ApplyElevated</c>。</item>
///   </list>
/// 两道闸**不是二选一**：这里的 ≤ 只是「清单没被换过、是刚写的」；<c>ElevatedArtifact</c> 的只读句柄、
/// 目录白名单、文件名约束与内容重校验继续保留（D 项，⛔ 不要因为加了签名就删掉）。
/// </para>
///
/// <para>
/// ⚠️ 签的是**文件字节 + 绝对路径**（路径也进 HMAC，防止把同内容的清单挪到别的目录复用）。
/// 时效用清单文件的最后写入时间，比「点 UAC 之前」那个时刻晚一点没关系，10 分钟足够点掉 UAC；
/// 时钟回拨（负年龄）也按异常拒绝，与上游一致。
/// </para>
///
/// <para>
/// ⚠️ Win7 约束：只用 .NET 6 的 <see cref="HMACSHA256"/> 与 <see cref="CryptographicOperations.FixedTimeEquals"/>，
/// 不碰 Win10 才有的 API；key 与上游同一个常量，便于两边排查对得上。
/// </para>
/// </summary>
internal static class ElevationGuard
{
    /// <summary>与上游一致的签名 key（普通常量，不是机密 —— 它防的是「清单被别的普通进程换掉」这件篡改，</summary>
    /// <remarks>不是防逆向；另一道闸仍是 ElevatedArtifact 的只读句柄与内容白名单，这里不做密钥管理那一套）。</remarks>
    private static readonly byte[] Key = Encoding.UTF8.GetBytes("csh-elevate-guard-v1-local-manifest");

    /// <summary>清单从写到用之间允许的最长间隔（分钟）。与上游一致。</summary>
    private const int MaxAgeMinutes = 10;

    /// <summary>给提权清单落签名。清单写完之后立刻调用；失败只记日志（不阻断——另一道闸仍在）。</summary>
    public static void Sign(string manifestPath)
    {
        try
        {
            var full = Path.GetFullPath(manifestPath);
            var bytes = File.ReadAllBytes(full);
            using var hmac = new HMACSHA256(Key);
            hmac.TransformBlock(bytes, 0, bytes.Length, null, 0);
            var tail = Encoding.UTF8.GetBytes("|" + full);
            hmac.TransformFinalBlock(tail, 0, tail.Length);
            File.WriteAllText(full + ".sig", Convert.ToBase64String(hmac.Hash!));
        }
        catch (Exception ex)
        {
            AppLog.Warning("elevate", "清单签名失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 校验提权清单的签名与时效。返回 false 时 <paramref name="reason"/> 是给日志看的原因；
    /// ⛔ 调用方**拿到 false 必须直接退出/返回**，不要放行去读清单。
    /// </summary>
    public static bool Verify(string manifestPath, out string reason)
    {
        reason = "";
        try
        {
            if (string.IsNullOrWhiteSpace(manifestPath))
            {
                reason = "清单路径为空";
                return false;
            }

            var full = Path.GetFullPath(manifestPath);
            if (!File.Exists(full))
            {
                reason = "清单不存在";
                return false;
            }

            var sigPath = full + ".sig";
            if (!File.Exists(sigPath))
            {
                reason = "清单没有签名";
                return false;
            }

            var bytes = File.ReadAllBytes(full);
            using var hmac = new HMACSHA256(Key);
            hmac.TransformBlock(bytes, 0, bytes.Length, null, 0);
            var tail = Encoding.UTF8.GetBytes("|" + full);
            hmac.TransformFinalBlock(tail, 0, tail.Length);

            var want = Convert.ToBase64String(hmac.Hash!);
            var got = File.ReadAllText(sigPath).Trim();
            if (!CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(want), Encoding.UTF8.GetBytes(got)))
            {
                reason = "清单签名不符";
                return false;
            }

            var age = DateTimeOffset.UtcNow - File.GetLastWriteTimeUtc(full);
            if (age > TimeSpan.FromMinutes(MaxAgeMinutes) || age < TimeSpan.FromMinutes(-1))
            {
                reason = "清单时间异常";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }
    }
}
