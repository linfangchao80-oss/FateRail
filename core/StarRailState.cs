using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace GenshinMulti;

/// <summary>单条被同账号登录间隔拦截的星铁账号信息。</summary>
public sealed record StarRailIntervalBlock(
    string Uid,
    double HoursSince,
    DateTimeOffset? LastAt,
    DateTimeOffset? EarliestNext,
    string Message);

/// <summary>星铁手动批跑前置过滤结果（与原神 DailyRunner.BuildPlan 语义对齐）。</summary>
public sealed record StarRailBatchFilterResult(
    IReadOnlyList<string> RunnableUids,
    IReadOnlyList<string> SkippedToday,
    IReadOnlyList<StarRailIntervalBlock> SkippedInterval,
    string? LoginHistoryWarning,
    int GapMinutesMin,
    int GapMinutesMax)
{
    public IReadOnlyList<string> SkippedDisabled { get; init; } = Array.Empty<string>();
}

/// <summary>
/// 崩坏：星穹铁道每日已完成状态（StarRail\out\state\yyyyMMdd.json）与登录间隔辅助工具。
/// - 登录历史复用工程根 out\login-history.json，星铁账号统一使用 R:&lt;uid&gt; 键，与原神账号完全隔离；
/// - 每日完成状态独立存储在 StarRail\out\state\yyyyMMdd.json，原子写且纳入 Automation.Cleanup 自动清理。
/// </summary>
public static class StarRailState
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>星铁在 out\login-history.json 中的键（R:&lt;uid&gt;），与 DayRun/Automation 前缀一致。</summary>
    public static string LoginKey(string uid) => "R:" + (uid ?? "").Trim();

    /// <summary>&lt;projectRoot&gt;\StarRail\out\state。</summary>
    public static string StateDirectory(string projectRoot)
        => Path.Combine(projectRoot, "StarRail", "out", "state");

    /// <summary>&lt;projectRoot&gt;\StarRail\out\state\&lt;yyyyMMdd&gt;.json。</summary>
    public static string StateFilePath(string projectRoot, string dayKey)
        => Path.Combine(StateDirectory(projectRoot), $"{dayKey}.json");

    /// <summary>读取星铁当天已完成的 UID 列表（缺失/损坏返回空表，绝不把损坏当成功）。</summary>
    public static List<string> ReadDoneState(string projectRoot, string dayKey)
    {
        try { return ReadDoneFile(StateFilePath(projectRoot, dayKey)); }
        catch { return new List<string>(); }
    }

    private static List<string> ReadDoneFile(string path)
    {
        try
        {
            var json = JsonFile.Read(path).Trim();
            if (json.Length == 0) return new List<string>();
            if (json.StartsWith('"'))
            {
                var single = JsonSerializer.Deserialize<string>(json, ReadOptions);
                return string.IsNullOrEmpty(single) ? new List<string>() : new List<string> { single };
            }
            var list = JsonSerializer.Deserialize<List<string>>(json, ReadOptions);
            return list?.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToList()
                   ?? new List<string>();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return new List<string>();
        }
    }

    /// <summary>原子追加已完成的星铁 UID 到当天状态文件（幂等去重）。</summary>
    public static void AddDoneState(string projectRoot, string dayKey, string uid)
    {
        var clean = (uid ?? "").Trim();
        if (clean.Length == 0 || string.IsNullOrWhiteSpace(dayKey)) return;
        var path = StateFilePath(projectRoot, dayKey);
        JsonFile.Update(path, () =>
        {
            var list = ReadDoneFile(path);
            if (list.Contains(clean, StringComparer.Ordinal)) return;
            list.Add(clean);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            JsonFile.Write(path, list, WriteOptions);
        });
    }

    /// <summary>
    /// 读取指定日期的星铁「已跑成功」UID 集合：
    /// 合并 StarRail\out\state\yyyyMMdd.json 与当日 out\history\yyyyMMdd.json（DayRun 中 R:&lt;uid&gt; 且状态为「成功」），
    /// 纯只读无副作用，确保星铁单页与双游联跑两边防重复判定完全一致。
    /// </summary>
    public static HashSet<string> ReadEffectiveDoneUids(string projectRoot, DateTime date)
    {
        var dayKey = date.ToString("yyyyMMdd");
        var set = new HashSet<string>(ReadDoneState(projectRoot, dayKey), StringComparer.Ordinal);
        try
        {
            var histFile = DayRun.FileName(projectRoot, date);
            if (File.Exists(histFile))
            {
                var day = Automation.Read<DayRun>(histFile);
                foreach (var (key, row) in day.Rows)
                {
                    if (key.StartsWith("R:", StringComparison.Ordinal) &&
                        row is { State: "成功" } &&
                        key.Length > 2)
                    {
                        set.Add(key[2..]);
                    }
                }
            }
        }
        catch
        {
            // history 文件损坏或并发占用时不阻断，继续以 StarRail\out\state 为准
        }
        return set;
    }

    /// <summary>记录星铁账号成功进游时间到工程根 out\login-history.json（键为 R:&lt;uid&gt;）。</summary>
    public static void RecordLogin(string projectRoot, string uid, DateTimeOffset at, string source)
    {
        var clean = (uid ?? "").Trim();
        if (clean.Length == 0) return;
        LoginHistoryService.RecordLogin(projectRoot, LoginKey(clean), at, source);
    }

    /// <summary>检查星铁账号是否满足同账号最小登录间隔。</summary>
    public static (bool Ok, double HoursSince, DateTimeOffset? LastAt, DateTimeOffset? EarliestNext, string Message)
        CheckLoginInterval(LoginHistory history, string uid, DateTimeOffset now)
        => LoginHistoryService.Check(history, LoginKey(uid), now);

    /// <summary>读取与原神共用的「账号之间随机间隔」分钟区间（关闭或配置缺失返回 0, 0）。</summary>
    public static (int MinMinutes, int MaxMinutes) ResolveGapRange(string projectRoot)
    {
        try
        {
            var cfg = new AccountService().LoadConfig(projectRoot);
            var min = Math.Max(0, cfg.Policy.EffectiveGapMin);
            var max = Math.Max(min, cfg.Policy.EffectiveGapMax);
            return (min, max);
        }
        catch
        {
            return (0, 0);
        }
    }

    /// <summary>
    /// 共享读取 StarRail\accounts.json 中 enabled == false 的 UID 集合。
    /// 文件不存在、为空或解析失败时返回空集且不抛错。
    /// </summary>
    public static HashSet<string> ReadDisabledUids(string projectRoot)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var path = Path.Combine(projectRoot, "StarRail", "accounts.json");
            if (!File.Exists(path)) return set;
            var json = JsonFile.Read(path);
            if (string.IsNullOrWhiteSpace(json)) return set;
            var doc = JsonNode.Parse(
                json,
                new JsonNodeOptions { PropertyNameCaseInsensitive = true },
                new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (doc?["accounts"] is not JsonArray accounts) return set;
            foreach (var item in accounts)
            {
                if (item is not JsonObject obj) continue;
                var uid = obj["uid"]?.ToString()?.Trim();
                if (string.IsNullOrEmpty(uid)) continue;
                if (obj["enabled"] is JsonValue val && val.TryGetValue<bool>(out var enabled) && !enabled)
                    set.Add(uid);
            }
        }
        catch
        {
            // 文件不存在或解析失败时返回空集，不阻断调用方
        }
        return set;
    }

    /// <summary>
    /// 按与原神一致的口径过滤星铁手动批跑账号：
    /// - forceToday：仅绕过「今天已跑过」，仍遵守同账号登录间隔与账号间随机等待；
    /// - skipGap（调试总开关）：同时绕过账号间随机等待、同账号登录间隔与「今天已跑过」。
    /// </summary>
    public static StarRailBatchFilterResult FilterBatchAccounts(
        string projectRoot,
        IReadOnlyList<string> uids,
        DateTime date,
        DateTimeOffset now,
        bool forceToday,
        bool skipGap)
    {
        var disabledSet = ReadDisabledUids(projectRoot);
        var ignoreToday = forceToday || skipGap;
        var doneSet = ignoreToday
            ? new HashSet<string>(StringComparer.Ordinal)
            : ReadEffectiveDoneUids(projectRoot, date);

        var candidates = new List<string>();
        var skippedToday = new List<string>();
        var skippedDisabled = new List<string>();
        foreach (var raw in uids)
        {
            var uid = (raw ?? "").Trim();
            if (uid.Length == 0) continue;
            if (disabledSet.Contains(uid))
                skippedDisabled.Add(uid);
            else if (!ignoreToday && doneSet.Contains(uid))
                skippedToday.Add(uid);
            else
                candidates.Add(uid);
        }

        var loginHist = LoginHistoryService.Load(projectRoot, out var loginHistoryError);
        var loginHistoryWarning = loginHistoryError is null
            ? null
            : loginHistoryError + "；同账号登录间隔可能无法准确判断，请检查该文件";

        var runnable = new List<string>();
        var skippedInterval = new List<StarRailIntervalBlock>();
        if (skipGap)
        {
            runnable.AddRange(candidates);
        }
        else
        {
            foreach (var uid in candidates)
            {
                var c = CheckLoginInterval(loginHist, uid, now);
                if (c.Ok)
                    runnable.Add(uid);
                else
                    skippedInterval.Add(new StarRailIntervalBlock(uid, c.HoursSince, c.LastAt, c.EarliestNext, c.Message));
            }
        }

        var (gapMin, gapMax) = skipGap ? (0, 0) : ResolveGapRange(projectRoot);
        return new StarRailBatchFilterResult(
            runnable,
            skippedToday,
            skippedInterval,
            loginHistoryWarning,
            gapMin,
            gapMax)
        {
            SkippedDisabled = skippedDisabled,
        };
    }
}
