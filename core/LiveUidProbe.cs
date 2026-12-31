using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace GenshinMulti;

/// <summary>
/// 进世界实时 UID 只读探测与判定辅助（防串号闭环）。
/// 仅执行只读文件/注册表读取，绝不修改注册表、凭证快照或 GameVault。
/// </summary>
internal static class LiveUidProbe
{
    private const string GenshinRegSubKey = @"Software\miHoYo\原神";
    private static readonly Regex UsdNameRegex = new(@"^USD_(\d+)_", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex UidDigitsRegex = new(@"^\d{6,12}$", RegexOptions.Compiled);

    internal sealed record Baseline(
        DateTime LaunchStartUtc,
        DateTime UidInfoMtimeUtc,
        bool UidInfoExistedBefore,
        IReadOnlyDictionary<string, string> UsdFingerprints,
        string UidInfoPath, bool UsdReadable = true);

    internal enum Verdict
    {
        IndependentVerified,
        RegistryOnlyUnconfirmed,
        Mismatch,
        Unknown,
    }

    internal sealed record Evaluation(
        Verdict Verdict,
        string? ObservedUid,
        string Source,
        string Detail);

    internal static string DefaultUidInfoPath() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "AppData", "LocalLow", "miHoYo", "原神", "UidInfo.txt");

    /// <summary>
    /// 在凭证恢复之后、游戏启动之前采集只读基线：
    /// 1) UidInfo.txt 的启动前写入时间；
    /// 2) HKCU\Software\miHoYo\原神 下全部 USD_&lt;uid&gt;_* 的 SHA256 指纹快照。
    /// </summary>
    internal static Baseline CaptureBaseline(string? uidInfoPathOverride = null)
    {
        var path = string.IsNullOrWhiteSpace(uidInfoPathOverride) ? DefaultUidInfoPath() : uidInfoPathOverride;
        var existed = false;
        var mtime = DateTime.MinValue;
        try
        {
            if (File.Exists(path))
            {
                existed = true;
                mtime = File.GetLastWriteTimeUtc(path);
            }
        }
        catch
        {
            existed = false;
            mtime = DateTime.MinValue;
        }

        var usdMap = ReadAllUsdFingerprints(out var readable);
        return new Baseline(DateTime.UtcNow, mtime, existed, usdMap, path, readable);
    }

    /// <summary>
    /// 只读检查 UidInfo.txt 是否在本轮游戏启动后被游戏重新写入；若新鲜且格式合法，返回 UID，否则返回 null。
    /// </summary>
    internal static string? TryReadFreshUidInfo(Baseline baseline)
    {
        try
        {
            if (!File.Exists(baseline.UidInfoPath)) return null;
            var mtime = File.GetLastWriteTimeUtc(baseline.UidInfoPath);

            var isNewerThanBefore = !baseline.UidInfoExistedBefore || mtime > baseline.UidInfoMtimeUtc;
            var isFromThisSession = mtime >= baseline.LaunchStartUtc.AddSeconds(-5);
            if (!isNewerThanBefore || !isFromThisSession) return null;

            using var fs = new FileStream(
                baseline.UidInfoPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var raw = reader.ReadToEnd().Trim();
            return UidDigitsRegex.IsMatch(raw) ? raw : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 只读枚举 HKCU\Software\miHoYo\原神 下所有 USD_&lt;uid&gt;_* 项的 SHA256 指纹（按值名索引）。
    /// </summary>
    internal static Dictionary<string, string> ReadAllUsdFingerprints() => ReadAllUsdFingerprints(out _);
    private static Dictionary<string, string> ReadAllUsdFingerprints(out bool readable)
    {
        readable = true;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(GenshinRegSubKey, writable: false);
            if (key is null) return map;

            foreach (var name in key.GetValueNames())
            {
                if (string.IsNullOrEmpty(name) || !UsdNameRegex.IsMatch(name)) continue;
                var raw = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (raw is null) continue;
                var bytes = raw as byte[] ?? Encoding.UTF8.GetBytes(Convert.ToString(raw) ?? string.Empty);
                map[name] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            }
        }
        catch
        {
            readable = false;
        }
        return map;
    }

    /// <summary>
    /// 只读解析注册表 __LastUid___*（与 GenshinCred.psm1 Get-GenshinLiveUid 语义一致），
    /// 供 BGI 轮询期零锁高频复核。
    /// </summary>
    internal static string? TryReadRegistryLiveUid()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(GenshinRegSubKey, writable: false);
            if (key is null) return null;

            foreach (var name in key.GetValueNames())
            {
                if (!name.StartsWith("__LastUid___", StringComparison.OrdinalIgnoreCase)) continue;
                var raw = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (raw is null) return null;
                if (raw is byte[] bytes)
                {
                    var sb = new StringBuilder(bytes.Length);
                    foreach (var b in bytes)
                    {
                        if (b >= 32 && b < 127) sb.Append((char)b);
                    }
                    var txt = sb.ToString().Trim();
                    return string.IsNullOrEmpty(txt) ? null : txt;
                }
                var str = Convert.ToString(raw)?.Trim();
                return string.IsNullOrEmpty(str) ? null : str;
            }
        }
        catch
        {
            // 忽略，返回 null
        }
        return null;
    }

    /// <summary>
    /// 对比启动前与当前的全部 USD_&lt;uid&gt;_* 指纹：
    /// - targetUsdChanged：目标 UID 的 USD 块新增或指纹发生变化；
    /// - otherChangedUid：任意非目标 UID 的 USD 块新增或指纹发生变化（强串号信号）。
    /// </summary>
    internal static (bool TargetUsdChanged, string? OtherChangedUid) InspectUsdChanges(
        IReadOnlyDictionary<string, string> before,
        IReadOnlyDictionary<string, string> after,
        string targetUid)
    {
        var targetChanged = false;
        string? otherChangedUid = null;

        foreach (var (name, afterHash) in after)
        {
            var match = UsdNameRegex.Match(name);
            if (!match.Success) continue;
            var uid = match.Groups[1].Value;

            var changed = !before.TryGetValue(name, out var beforeHash)
                          || !string.Equals(beforeHash, afterHash, StringComparison.Ordinal);
            if (!changed) continue;

            if (string.Equals(uid, targetUid, StringComparison.Ordinal))
                targetChanged = true;
            else
                otherChangedUid ??= uid;
        }

        return (targetChanged, otherChangedUid);
    }

    /// <summary>
    /// 综合多维只读信号判定实时登录身份（纯函数，便于单测）。
    /// 优先级：显式串号（UidInfo / 非目标 USD / __LastUid___）&gt; 独立实时确认（UidInfo / 目标 USD）&gt;
    /// 仅注册表一致（待继续复核）&gt; UID 未知。
    /// </summary>
    internal static Evaluation Evaluate(
        string targetUid,
        string? freshUidInfoUid,
        bool targetUsdChanged,
        string? otherChangedUsdUid,
        string? registryLiveUid)
    {
        var freshUid = string.IsNullOrWhiteSpace(freshUidInfoUid) ? null : freshUidInfoUid.Trim();
        var regUid = string.IsNullOrWhiteSpace(registryLiveUid) ? null : registryLiveUid.Trim();

        if (string.IsNullOrWhiteSpace(targetUid))
            return new Evaluation(Verdict.IndependentVerified, freshUid ?? regUid, "未指定目标UID", "跳过 UID 约束");

        if (freshUid is not null && !string.Equals(freshUid, targetUid, StringComparison.Ordinal))
        {
            return new Evaluation(
                Verdict.Mismatch,
                freshUid,
                "UidInfo.txt",
                $"游戏实时写入 UidInfo.txt={freshUid} 与目标 {targetUid} 不符");
        }

        if (!string.IsNullOrEmpty(otherChangedUsdUid)
            && !string.Equals(otherChangedUsdUid, targetUid, StringComparison.Ordinal))
        {
            return new Evaluation(
                Verdict.Mismatch,
                otherChangedUsdUid,
                "USD_<otherUid>",
                $"检测到非目标账号 USD_{otherChangedUsdUid}_* 被游戏写入（期望 {targetUid}）");
        }

        if (regUid is not null && !string.Equals(regUid, targetUid, StringComparison.Ordinal))
        {
            return new Evaluation(
                Verdict.Mismatch,
                regUid,
                "__LastUid___",
                $"注册表实时 UID={regUid} 与目标 {targetUid} 不符");
        }

        if (freshUid is not null)
        {
            var src = targetUsdChanged ? "UidInfo.txt+USD" : "UidInfo.txt";
            return new Evaluation(
                Verdict.IndependentVerified,
                freshUid,
                src,
                $"已通过 {src} 独立确认实时 UID={freshUid}");
        }

        if (targetUsdChanged)
        {
            return new Evaluation(
                Verdict.IndependentVerified,
                targetUid,
                "USD",
                $"目标账号 USD_{targetUid}_* 已更新，独立确认实时登录身份");
        }

        if (regUid is not null)
        {
            return new Evaluation(
                Verdict.RegistryOnlyUnconfirmed,
                regUid,
                "__LastUid___",
                $"注册表 __LastUid___={regUid} 与目标一致，但尚未观测到独立实时落盘（UidInfo.txt / USD）");
        }

        return new Evaluation(
            Verdict.Unknown,
            null,
            "无有效信号",
            $"未能读取到有效实时 UID（期望 {targetUid}）");
    }

    /// <summary>执行一次完整的本地实时身份探测（可传入外部已读取的 registryLiveUid）。</summary>
    internal static Evaluation ProbeOnce(Baseline baseline, string targetUid, string? registryLiveUidOverride = null)
    {
        var freshUidInfo = TryReadFreshUidInfo(baseline);
        var usdAfter = ReadAllUsdFingerprints(out var readable);
        var (targetUsdChanged, otherChangedUsdUid) = InspectUsdChanges(baseline.UsdFingerprints, usdAfter, targetUid);
        var regUid = registryLiveUidOverride ?? TryReadRegistryLiveUid();
        return Evaluate(targetUid, freshUidInfo, readable && baseline.UsdReadable && targetUsdChanged,
            baseline.UsdReadable ? otherChangedUsdUid : null, regUid);
    }
}
