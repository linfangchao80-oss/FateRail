using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GenshinMulti;

/// <summary>
/// BetterGI「领取每日奖励」（BGI 日志里叫「前往冒险家协会领取奖励」）的判定结果。
/// </summary>
public enum DailyRewardState
{
    /// <summary>检查每日奖励结果："今日奖励已领取"。</summary>
    Completed,

    /// <summary>检查每日奖励结果："未领取"，请手动检查！</summary>
    NotClaimed,

    /// <summary>「前往冒险家协会领取奖励执行异常：…」。</summary>
    Error,

    /// <summary>一条龙里没启用「领取每日奖励」，或该任务本次根本没执行。</summary>
    Skipped,

    /// <summary>配置里启用了、也确实跑了，但整段日志没打出判定行，无法确认。</summary>
    Unknown,
}

/// <summary>一次运行里「领取每日奖励」的检测结果。</summary>
public sealed class DailyRewardResult
{
    /// <summary>判定状态（落盘成字符串而不是数字，方便人工看 lastrun.json）。</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public DailyRewardState State { get; set; }

    /// <summary>一条龙配置里「领取每日奖励」是否启用（TaskEnabled 的判定结果）。</summary>
    public bool TaskEnabled { get; set; }

    /// <summary>原始日志行（判定行）或原因（Skipped/Unknown 时是原因说明）。</summary>
    public string Detail { get; set; } = "";

    /// <summary>原始日志消息行（未截取），没有日志行时为空串。</summary>
    public string RawMessage { get; set; } = "";

    /// <summary>人读文本：已领取 / 未领取 / 报错：xxx / 跳过（xxx）/ 无法确认。</summary>
    public string Text => State switch
    {
        DailyRewardState.Completed => "已领取",
        DailyRewardState.NotClaimed => "未领取",
        DailyRewardState.Error => string.IsNullOrEmpty(Detail) ? "报错" : $"报错：{Detail}",
        DailyRewardState.Skipped => $"跳过（{Detail}）",
        DailyRewardState.Unknown => "无法确认",
        _ => "未知",
    };

    /// <summary>RunReport / 推送里用的人读文本（null = 本轮没跑 BGI、未做判定）。</summary>
    public static string Describe(DailyRewardResult? result) => result is null ? "未执行" : result.Text;

    public override string ToString() => $"{State} {Text}";
}

/// <summary>每日奖励判定 → 账号级结果的映射规则（纯函数，供 Orchestrator 与测试共用）。</summary>
public static class DailyRewardRules
{
    /// <summary>
    /// 把每日奖励判定映射成「账号结果增量」：
    /// <list type="bullet">
    /// <item>Completed → (null, null)：不改变既有结果（BGI 正常结束时即 success）；</item>
    /// <item>Error / NotClaimed / Skipped → ("failed", 原因)：账号一律 failed；</item>
    /// <item>Unknown → ("partial", "无法确认每日奖励结果")。</item>
    /// </list>
    /// 与既有结果合并时：failed 优先于 partial 优先于 success；
    /// 既有失败结果绝不因本判定而降级（见 Orchestrator.Finish）。
    /// </summary>
    public static (string? Result, string? FailureReason) Evaluate(DailyRewardResult? result)
    {
        if (result is null) return (null, null);

        return result.State switch
        {
            DailyRewardState.Completed => (null, null),
            DailyRewardState.Error => ("failed",
                string.IsNullOrEmpty(result.Detail)
                    ? "每日奖励未完成：执行异常"
                    : $"每日奖励未完成：{result.Detail}"),
            DailyRewardState.NotClaimed => ("failed",
                "每日奖励未领取（BGI 日志：未领取，请手动检查）"),
            DailyRewardState.Skipped => ("failed",
                $"每日奖励任务被跳过：{result.Detail}"),
            DailyRewardState.Unknown => ("partial", "无法确认每日奖励结果"),
            _ => (null, null),
        };
    }

    /// <summary>
    /// 把每日奖励判定合并进「既有账号结果」（Orchestrator.Finish 的核心规则，纯函数便于测试）：
    /// <list type="bullet">
    /// <item>未判定（dr == null）→ 原样返回（skipBetterGi / BGI 启动失败 / 仅切换账号）；</item>
    /// <item>Error/NotClaimed/Skipped → 一律 failed，失败原因与既有原因合并（两者都保留）；</item>
    /// <item>Unknown → partial，但既有 failed 结果不降级（只补原因）；</item>
    /// <item>Completed → 不改变既有结果。</item>
    /// </list>
    /// </summary>
    public static (string Result, string? FailureReason) Combine(string result, string? failureReason, DailyRewardResult? dr)
    {
        if (dr is null) return (result, failureReason);

        var (drResult, drReason) = Evaluate(dr);
        if (drResult == "failed")
            return ("failed", JoinReasons(failureReason, drReason));

        if (drResult == "partial")
        {
            // Unknown：补原因；既有 failed 不降级（只在 success/partial 上变 partial）。
            var merged = result == "failed" ? "failed" : "partial";
            return (merged, JoinReasons(failureReason, drReason));
        }

        return (result, failureReason);
    }

    /// <summary>合并两段失败原因（去空、去重，用「；」连接）。</summary>
    public static string JoinReasons(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a)) return b ?? "";
        if (string.IsNullOrWhiteSpace(b)) return a;
        return a == b ? a : $"{a}；{b}";
    }
}

/// <summary>
/// 从 BetterGI 日志里检测「领取每日奖励」是否真的成功。
/// 只对**本次运行新增的日志行**判定（由调用方用 LogCursor 增量读取后传入），
/// 绝不整份重读日志——多账号连跑时重读会把上一个账号的判定行误判给当前账号。
/// 日志真实格式（UTF-8，消息正文在表头行的下一行，本检测按整行子串匹配，两种都兼容）：
/// <code>
/// [15:57:21.686] [INF] [Primary:...] BetterGenshinImpact.GameTask.Common.TaskControl
/// 检查每日奖励结果："今日奖励已领取"        ← 成功
/// 检查每日奖励结果："未领取"，请手动检查！   ← 未领取（=失败）
/// 前往冒险家协会领取奖励执行异常：与凯瑟琳对话失败 ← 执行异常（=失败）
/// → "前往冒险家协会领取奖励" 开始 / 结束    ← 任务区间标记
/// 一条龙和配置组任务结束                    ← 一条龙整体结束
/// </code>
/// </summary>
public static class DailyRewardDetector
{
    /// <summary>一条龙配置里该任务的名字（TaskDefinitions 的值 / 旧版 TaskEnabledList 的键）。</summary>
    public const string TaskName = "领取每日奖励";

    /// <summary>BGI 日志里该任务的作业名。</summary>
    public const string JobName = "前往冒险家协会领取奖励";

    private const string CheckPrefix = "检查每日奖励结果";
    private const string ClaimedMark = "今日奖励已领取";
    private const string NotClaimedMark = "未领取";
    private const string ErrorMark = "执行异常";

    /// <summary>
    /// 读 <c>&lt;bgiRoot&gt;\User\OneDragon\&lt;oneDragonName&gt;.json</c> 判定「领取每日奖励」是否启用。
    /// 同时兼容两种真实存在的格式：
    /// <list type="bullet">
    /// <item>新版（uuid 键）：TaskDefinitions uuid→任务名 + TaskEnabledList uuid→bool + TaskOrder uuid[]；</item>
    /// <item>旧版（名字键）：TaskEnabledList 直接用任务名做键，无 TaskOrder/TaskDefinitions。</item>
    /// </list>
    /// 文件缺失 / 解析失败一律容错返回 false 并给出原因，绝不抛异常打断整批任务。
    /// </summary>
    /// <returns>(是否启用, 未启用/无法判定的原因；启用时为 null)。</returns>
    public static (bool Enabled, string? Reason) TaskEnabled(string bgiRoot, string oneDragonName)
    {
        if (string.IsNullOrWhiteSpace(bgiRoot) || string.IsNullOrWhiteSpace(oneDragonName))
            return (false, "一条龙配置路径为空（BetterGI 根目录或配置名未设置）");

        var path = Path.Combine(bgiRoot, "User", "OneDragon", oneDragonName + ".json");
        if (!File.Exists(path))
            return (false, $"找不到一条龙配置：{path}");

        try
        {
            // 共享读：BGI 可能正在回写该文件。
            string json;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var sr = new StreamReader(fs))
            {
                json = sr.ReadToEnd();
            }

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            // 1) 找「领取每日奖励」对应的键：新版是 uuid（TaskDefinitions 值命中），旧版是任务名本身。
            string? key = null;
            if (root.TryGetProperty("TaskDefinitions", out var defs) && defs.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in defs.EnumerateObject())
                {
                    if (p.Value.ValueKind == JsonValueKind.String &&
                        string.Equals(p.Value.GetString(), TaskName, StringComparison.Ordinal))
                    {
                        key = p.Name;
                        break;
                    }
                }
            }

            if (key is null &&
                root.TryGetProperty("TaskEnabledList", out var listByName) &&
                listByName.ValueKind == JsonValueKind.Object &&
                listByName.TryGetProperty(TaskName, out _))
            {
                key = TaskName;
            }

            if (key is null)
                return (false, $"一条龙「{oneDragonName}」里没有「{TaskName}」任务");

            // 2) TaskEnabledList[key] 是否为 true。
            var enabled = false;
            if (root.TryGetProperty("TaskEnabledList", out var enabledEl) &&
                enabledEl.ValueKind == JsonValueKind.Object &&
                enabledEl.TryGetProperty(key, out var v))
            {
                enabled = v.ValueKind == JsonValueKind.True;
            }

            if (!enabled)
                return (false, $"一条龙「{oneDragonName}」未启用「{TaskName}」");

            // 3) TaskOrder（uuid 列表；旧版没有该字段则不约束）：任务必须仍在执行顺序里。
            if (root.TryGetProperty("TaskOrder", out var order) && order.ValueKind == JsonValueKind.Array)
            {
                var inOrder = false;
                foreach (var item in order.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && string.Equals(item.GetString(), key, StringComparison.Ordinal))
                    {
                        inOrder = true;
                        break;
                    }
                }
                if (!inOrder)
                    return (false, $"一条龙「{oneDragonName}」的执行顺序里没有「{TaskName}」");
            }

            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, $"读取一条龙配置失败：{path}（{ex.Message}）");
        }
    }

    /// <summary>
    /// 对「本次运行新增的日志行」做每日奖励判定。
    /// 按日志先后顺序以最终有效结果为准（后续确认「今日奖励已领取」覆盖前序未领取或已恢复异常）；整段没有任何相关行时，
    /// 结合一条龙配置给出 Skipped（未启用/没跑）或 Unknown（启用了但没打出判定行）。
    /// 本方法不抛异常（配置读取也走 TaskEnabled 的容错路径）。
    /// </summary>
    public static DailyRewardResult ScanLines(string bgiRoot, string oneDragonName, IEnumerable<string>? newLogLines)
    {
        var (enabled, taskReason) = TaskEnabled(bgiRoot, oneDragonName);

        DailyRewardState? latestState = null;
        string? latestDetail = null;
        string? latestRaw = null;
        var jobSeen = false; // 是否见过「→ "前往冒险家协会领取奖励" 开始/结束」

        if (newLogLines is not null)
        {
            foreach (var raw in newLogLines)
            {
                if (string.IsNullOrEmpty(raw)) continue;
                var line = raw.Trim();
                if (line.Length == 0) continue;

                if (!jobSeen && line.Contains(JobName, StringComparison.Ordinal) &&
                    (line.Contains("开始", StringComparison.Ordinal) || line.Contains("结束", StringComparison.Ordinal)))
                {
                    jobSeen = true;
                }

                // 判定行：检查每日奖励结果："…"（成功 / 未领取）
                if (line.Contains(CheckPrefix, StringComparison.Ordinal))
                {
                    if (line.Contains(ClaimedMark, StringComparison.Ordinal))
                    {
                        latestState = DailyRewardState.Completed;
                        latestDetail = "今日奖励已领取";
                        latestRaw = line;
                    }
                    else if (line.Contains(NotClaimedMark, StringComparison.Ordinal))
                    {
                        // 此前若刚发生执行异常且尚未被「已领取」恢复，保留 Error 及具体根因；其余更新为 NotClaimed
                        if (latestState != DailyRewardState.Error)
                        {
                            latestState = DailyRewardState.NotClaimed;
                            latestDetail = "未领取，请手动检查";
                            latestRaw = line;
                        }
                    }
                }

                // 异常行：「前往冒险家协会领取奖励执行异常：<原因>」
                if (line.Contains(ErrorMark, StringComparison.Ordinal) &&
                    (line.Contains(JobName, StringComparison.Ordinal) || line.Contains(TaskName, StringComparison.Ordinal)))
                {
                    latestState = DailyRewardState.Error;
                    latestRaw = line;
                    latestDetail = ExtractAfter(line, ErrorMark + "：")
                                   ?? ExtractAfter(line, ErrorMark + ":")
                                   ?? line;
                }
            }
        }

        // 按日志先后顺序以最终有效结果为准
        if (latestState is { } finalState)
        {
            return new DailyRewardResult
            {
                State = finalState,
                TaskEnabled = enabled,
                Detail = latestDetail ?? "",
                RawMessage = latestRaw ?? "",
            };
        }

        // 整段没有任何每日奖励相关行
        if (!enabled)
        {
            return new DailyRewardResult
            {
                State = DailyRewardState.Skipped,
                TaskEnabled = false,
                Detail = taskReason ?? $"一条龙「{oneDragonName}」未启用「{TaskName}」",
                RawMessage = "",
            };
        }

        return new DailyRewardResult
        {
            State = DailyRewardState.Unknown,
            TaskEnabled = true,
            Detail = jobSeen ? "任务已执行但日志里没有每日奖励判定行" : "本次运行日志里没有每日奖励判定行",
            RawMessage = "",
        };
    }

    /// <summary>取 <paramref name="marker"/> 之后的子串（找不到返回 null），并去掉首尾空白。</summary>
    private static string? ExtractAfter(string line, string marker)
    {
        var idx = line.IndexOf(marker, StringComparison.Ordinal);
        if (idx < 0) return null;
        var rest = line[(idx + marker.Length)..].Trim();
        return rest.Length == 0 ? null : rest;
    }
}
