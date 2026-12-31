using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

using GenshinMulti;
namespace StarRailHandoff.App;

// ═══════════════════════════════════════════════════════════════════════════
// 「一键运行全部账号」批跑进度解析与状态判定 —— 全部是**纯函数**（不碰 UI、
// 不起进程、不读磁盘），输入只有行文本 / JSON 文本 / 布尔判定输入，输出是
// 结构化结果。MainWindow 只负责「喂行进来 + 显示结果」。
//
// 解析对象是 core\Run-AllAccounts.ps1 的 Write-Run 输出（run.log 每行带
// `[yyyy-MM-dd HH:mm:ss] ` 前缀；launcher.log 每行带 `[HH:mm:ss] ` 前缀，
// 两者都按「去掉行首 [时间戳] 」处理后匹配标记）：
//   ==== 全账号完整流程批跑开始 runId=<id> 管理员=<bool> 任务=<task> ====
//   ######## [<n>/<total>] <name>（UID=<uid>）实例=<inst> ########
//   ① 切号结束 exit=<n>   / ② 进游戏结束 exit=<n>
//   ③ 交棒开始（任务=<task>）→ … / ③ 交棒结束 exit=<n> 结论=<code>（<text>）
//   [停止] …   /   ==== 批跑汇总 ====   /   [收尾] …   / [收尾续期] …
//   <i>. <name>（<uid>）实例=<inst> 步骤=<step> exit=<n> 结果=<result>
//   ==== 批跑结束 runId=<id>（日志目录 <dir>）====
// ═══════════════════════════════════════════════════════════════════════════

/// <summary>run.log 里单个账号的进度（全部来自日志行，不做任何业务推断）。</summary>
public sealed class RunAllAccountProgress
{
    /// <summary>1 起的账号序号（`######## [n/total]` 里的 n）。</summary>
    public int Index { get; init; }
    /// <summary>本轮总账号数（`######## [n/total]` 里的 total）。</summary>
    public int Total { get; init; }
    public string Name { get; init; } = "";
    public string Uid { get; init; } = "";
    public string Instance { get; init; } = "";
    /// <summary>① 切号结束 的 exit= 值（没跑到该行时为 null）。</summary>
    public DateTime? Began { get; set; }
    public DateTime? Finished { get; set; }
    public bool LoginExpired { get; set; }
    public string? Milestone { get; set; }
    public string? Problem { get; set; }
    public string? SwitchExit { get; set; }
    /// <summary>② 进游戏结束 的 exit= 值。</summary>
    public string? EnterExit { get; set; }
    /// <summary>② 进游戏结束 exit=0 的日志时间戳（本地时间）。</summary>
    public DateTime? EnterAt { get; set; }
    /// <summary>是否已出现 ③ 交棒开始（小助手任务已启动）。</summary>
    public bool HandoffStarted { get; set; }
    /// <summary>③ 交棒结束 的 exit= 值。</summary>
    public string? HandoffExit { get; set; }
    /// <summary>③ 交棒结束 的结论码（SUCCESS / TASK_FAILED / …，可能为空）。</summary>
    public string? HandoffVerdict { get; set; }

    /// <summary>完成口径：出现「③ 交棒结束」即算完成（与进度条口径一致）。</summary>
    public bool Completed => HandoffExit is not null;
}

/// <summary>summary.json 的一行（也兼容 run.log「批跑汇总」段落里的行）。</summary>
public sealed class RunAllSummaryRow
{
    public int Index { get; init; }
    public string Uid { get; init; } = "";
    public string Name { get; init; } = "";
    public string Instance { get; init; } = "";
    /// <summary>失败发生在哪一步：快照 / 切号 / 进游戏 / 交棒。</summary>
    public string Step { get; init; } = "";
    public int Exit { get; init; }
    public DateTime? EnterAt {get;init;}
    public string CredentialStatus { get; init; } = "";
    public string CredentialText => CredentialStatus switch
    {
        "VERIFIED" => "身份已核验，保留登记快照",
        "UPDATED" => "已更新",
        "LOGIN_EXPIRED" => "登录失效，保留旧凭证",
        "INDEX_FAILED" => "已保存，账号清单刷新失败",
        "BLOCKED" => "校验未通过，未更新",
        "FAILED" => "更新失败",
        "DISABLED" => "按设置跳过",
        "NOT_ATTEMPTED" => "未尝试",
        _ => "未记录"
    };
    public string Result { get; init; } = "";

    /// <summary>失败口径：exit 非 0，或结果以「失败」开头。</summary>
    public bool Failed => Exit != 0 || Result.StartsWith("失败", StringComparison.Ordinal);
}

/// <summary>整份 run.log 增量解析出来的结构化状态。</summary>
public sealed class RunAllLogState
{
    /// <summary>「批跑开始」行里的 runId。</summary>
    public string? RunId { get; set; }
    /// <summary>「批跑开始」行里的任务。</summary>
    public string? TaskId { get; set; }
    public List<RunAllAccountProgress> Accounts { get; } = new();
    /// <summary>「批跑汇总」段落解析出的行（summary.json 缺失时的回退来源）。</summary>
    public List<RunAllSummaryRow> SummaryRows { get; } = new();
    public bool SummarySeen { get; set; }
    /// <summary>是否出现过 [停止] 行（任一步失败即停）。</summary>
    public bool Stopped { get; set; }
    /// <summary>最后一条 [停止] 行的内容。</summary>
    public string? StopText { get; set; }
    /// <summary>当前账号间随机等待提示（[间隔] 行；进入下个账号或结束时清空）。</summary>
    public string? GapText { get; set; }
    /// <summary>是否出现「==== 批跑结束 runId=…」行。</summary>
    public bool Ended { get; set; }
    public string? EndRunId { get; set; }
    /// <summary>「批跑结束」行里的日志目录。</summary>
    public string? EndDir { get; set; }

    /// <summary>总账号数（账号行 [n/total] 的 total；没有账号行时退回汇总行数）。</summary>
    public int Total => Accounts.Count > 0 ? Accounts[0].Total
        : SummaryRows.Count > 0 ? SummaryRows.Count : 0;
    /// <summary>正在跑的账号（最后一个账号行）。</summary>
    public RunAllAccountProgress? CurrentAccount => Accounts.Count > 0 ? Accounts[^1] : null;
    /// <summary>已完成账号数（出现 ③ 交棒结束 的账号数）。</summary>
    public int CompletedCount => Accounts.Count(a => a.Completed);
}

/// <summary>run.log 标记行解析与最终结果推导（纯函数集合）。</summary>
public static class RunAllLogParser
{
    public static void ReplayRecent(string root,DateTime now,Action<string> warn,Func<string,string[]>? enumerate=null)
    {
        var parent=Path.Combine(root,"StarRail","out","full-run");
        if(!Directory.Exists(parent)) return;
        string[] dirs;
        try { dirs=(enumerate??Directory.GetDirectories)(parent); }
        catch(Exception ex){warn("历史目录不可访问 "+ex.GetType().Name);return;}
        foreach(var dir in dirs.OrderDescending())
        {
            if(!DateTime.TryParseExact(Path.GetFileName(dir),"yyyyMMdd-HHmmss",CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal,out var start) || start>now || start<now.AddDays(-7)) continue;
            try
            {
                if(File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)) continue;
                var log=Path.Combine(dir,"run.log");
                var summary=Path.Combine(dir,"summary.json");
                RunAllLogState parsed;
                try { parsed=ParseLines(File.Exists(log)?File.ReadLines(log):Array.Empty<string>()); }
                catch(Exception ex) { warn("批跑日志不可读 "+ex.GetType().Name); parsed=ParseLines(Array.Empty<string>()); }
                IReadOnlyList<RunAllSummaryRow> rows=parsed.SummaryRows;
                try { if(File.Exists(summary)) {
                    var saved=TryParseSummaryJson(File.ReadAllText(summary));
                    if(saved.Count>0) rows=saved;
                } } catch(Exception ex){warn("汇总不可读 "+ex.GetType().Name);}
                var expired=rows.Where(r=>r.CredentialStatus=="LOGIN_EXPIRED").Select(r=>r.Uid)
                    .Concat(parsed.Accounts.Where(a=>a.LoginExpired).Select(a=>a.Uid)).ToHashSet();
                foreach(var uid in expired) LoginHolds.ReplayRailExpiry(root,uid,start);
                var entered=parsed.Accounts.Where(a=>a.EnterAt.HasValue || a.HandoffExit=="0").Select(a=>a.Uid)
                    .Concat(rows.Where(r=>r.Step=="交棒" && r.Exit is 0 or 1).Select(r=>r.Uid));
                foreach(var uid in entered.Distinct().Except(expired))
                {
                    if(!Regex.IsMatch(uid,@"\A[0-9]{1,20}\z")) continue;
                    var time=parsed.Accounts.Where(a=>a.Uid==uid).Max(a=>a.EnterAt) ?? rows.Where(r=>r.Uid==uid).Max(r=>r.EnterAt) ?? start;
                    if(time>=start && time<=now) StarRailState.RecordLogin(root,uid,new DateTimeOffset(time),"gui");
                }
            }
            catch(Exception ex){warn($"批跑历史恢复失败 {Path.GetFileName(dir)} {ex.GetType().Name}");}
        }
    }

    // 行首 [时间戳] ：run.log 是 `[yyyy-MM-dd HH:mm:ss] `，launcher.log 是 `[HH:mm:ss] `
    private static readonly Regex TimestampRe = new(@"^\[(?:\d{4}-\d{2}-\d{2}\s+)?\d{1,2}:\d{2}:\d{2}(?:\.\d+)?\]\s*", RegexOptions.Compiled);
    private static readonly Regex StartRe = new(
        @"^==== 全账号完整流程批跑开始 runId=(\S+)\s+管理员=\S+\s+任务=(\S+)\s+====$", RegexOptions.Compiled);
    private static readonly Regex AccountHeaderRe = new(
        @"^######## \[(\d+)/(\d+)\] (.+?)（UID=(.+?)）实例=(.*?) ########$", RegexOptions.Compiled);
    private static readonly Regex SwitchEndRe = new(@"^① 切号结束 exit=(-?\d+)$", RegexOptions.Compiled);
    private static readonly Regex EnterEndRe = new(@"^② 进游戏结束 exit=(-?\d+)$", RegexOptions.Compiled);
    private static readonly Regex HandoffStartRe = new(@"^③ 交棒开始（任务=(.*?)）", RegexOptions.Compiled);
    private static readonly Regex HandoffEndRe = new(
        @"^③ 交棒结束 exit=(-?\d+) 结论=(\S*)（(.*)）$", RegexOptions.Compiled);
    private static readonly Regex StopRe = new(@"^\[停止\]\s*(.*)$", RegexOptions.Compiled);
    private static readonly Regex SummaryHeaderRe = new(@"^==== 批跑汇总 ====$", RegexOptions.Compiled);
    private static readonly Regex SummaryRowRe = new(
        @"^(\d+)\. (.+?)（(\d+)）实例=(.*?) 步骤=(\S+) exit=(-?\d+) 结果=(.*)$", RegexOptions.Compiled);
    private static readonly Regex RunEndRe = new(
        @"^==== 批跑结束 runId=(\S+)（日志目录 (.+)）====$", RegexOptions.Compiled);

    /// <summary>去掉行首 [时间戳] 前缀；没有前缀原样返回。</summary>
    public static string StripTimestamp(string line) => TimestampRe.Replace(line ?? "", "", 1);

    /// <summary>解析账号开始行：`######## [n/total] name（UID=uid）实例=inst ########`。</summary>
    public static RunAllAccountProgress? TryParseAccountHeader(string line)
    {
        var m = AccountHeaderRe.Match(StripTimestamp(line).TrimStart());
        if (!m.Success) return null;
        return new RunAllAccountProgress
        {
            Index = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
            Total = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
            Name = m.Groups[3].Value,
            Uid = m.Groups[4].Value,
            Instance = m.Groups[5].Value,
        };
    }

    /// <summary>解析步骤结束行：返回（步骤名 ①=切号 ②=进游戏 ③=交棒，exit 值，结论码）。</summary>
    public static (string Step, int Exit, string Verdict)? TryParseStepEnd(string line)
    {
        var s = StripTimestamp(line).TrimStart();
        var m = SwitchEndRe.Match(s);
        if (m.Success) return ("切号", int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), "");
        m = EnterEndRe.Match(s);
        if (m.Success) return ("进游戏", int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), "");
        m = HandoffEndRe.Match(s);
        if (m.Success) return ("交棒", int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), m.Groups[2].Value);
        return null;
    }

    /// <summary>解析 [停止] 行，返回其内容（非停止行返回 null）。</summary>
    public static string? TryParseStop(string line)
    {
        var m = StopRe.Match(StripTimestamp(line).TrimStart());
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>解析「==== 批跑结束 runId=…（日志目录 …）====」，返回（runId，日志目录）。</summary>
    public static (string RunId, string Dir)? TryParseRunEnd(string line)
    {
        var m = RunEndRe.Match(StripTimestamp(line).TrimStart());
        return m.Success ? (m.Groups[1].Value, m.Groups[2].Value) : null;
    }

    /// <summary>是否是「==== 批跑汇总 ====" 行。</summary>
    public static bool IsSummaryHeader(string line)
        => SummaryHeaderRe.IsMatch(StripTimestamp(line).TrimStart());

    /// <summary>是否是收尾行（[收尾] … / [收尾续期] …）。注意排除子步骤里的「  [交棒] [收尾] …」。</summary>
    public static bool IsTailLine(string line)
        => StripTimestamp(line).TrimStart().StartsWith("[收尾", StringComparison.Ordinal);

    /// <summary>解析汇总行：`i. name（uid）实例=inst 步骤=step exit=n 结果=result`。</summary>
    public static RunAllSummaryRow? TryParseSummaryRow(string line)
    {
        var m = SummaryRowRe.Match(StripTimestamp(line).TrimStart());
        if (!m.Success) return null;
        var fields = m.Groups[7].Value.Split(" 凭证=", 2);
        return new RunAllSummaryRow
        {
            Index = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
            Name = m.Groups[2].Value,
            Uid = m.Groups[3].Value,
            Instance = m.Groups[4].Value,
            Step = m.Groups[5].Value,
            Exit = int.Parse(m.Groups[6].Value, CultureInfo.InvariantCulture),
            Result = fields[0],
            CredentialStatus = fields.Length == 2 ? fields[1] : "",
        };
    }

    /// <summary>增量解析一行（幂等安全：同一行重复喂不影响已记录的结构化事实之外的状态）。</summary>
    public static void ParseLine(RunAllLogState state, string line)
    {
        if (state is null || string.IsNullOrEmpty(line)) return;
        var s = StripTimestamp(line).TrimStart();

        var start = StartRe.Match(s);
        if (start.Success)
        {
            state.RunId ??= start.Groups[1].Value;
            state.TaskId ??= start.Groups[2].Value;
            return;
        }

        DateTime? stamp = line.Length >= 21 && DateTime.TryParseExact(line.Substring(1,19),
            "yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture,DateTimeStyles.None,out var dt) ? dt : null;
        if (s.StartsWith("[间隔]", StringComparison.Ordinal))
        {
            state.GapText = s;
            return;
        }

        var acct = TryParseAccountHeader(line);
        if (acct is not null)
        {
            state.GapText = null;
            acct.Began = stamp;
            state.Accounts.Add(acct);
            return;
        }

        if (state.CurrentAccount is { } current)
        {
            if(s.StartsWith("[跳过]") || s.StartsWith("[停止]")) current.Finished ??= stamp;
            if(s.StartsWith("[交棒]") || s.StartsWith("[进游戏]"))
            {
                if (GenshinMulti.LoginSignals.Rail(s))
                {
                    current.LoginExpired = true;
                    current.Problem = GenshinMulti.LoginHolds.Guidance;
                }
                current.Milestone = ActivityWatch.Step(s) ?? current.Milestone;
                if(s.Contains("游戏进程已退出") || s.Contains("游戏窗口已关闭"))
                    current.Problem="游戏窗口意外关闭，请检查游戏崩溃记录或关服提示";
                else if(s.Contains("视野调整超时")) current.Problem="视野调整超时，请检查游戏画面";
                else if(s.Contains("截图失败") && current.Problem==null) current.Problem="无法读取游戏窗口，请检查窗口状态";
                else if(s.Contains("网络连接失败") || s.Contains("网络连接超时")) current.Problem="网络连接异常，请检查网络";
            }
        }
        if (HandoffStartRe.IsMatch(s))
        {
            if (state.CurrentAccount is { } cur) cur.HandoffStarted = true;
            return;
        }

        var step = TryParseStepEnd(line);
        if (step is not null && state.CurrentAccount is { } a)
        {
            switch (step.Value.Step)
            {
                case "切号": a.SwitchExit = step.Value.Exit.ToString(CultureInfo.InvariantCulture); break;
                case "进游戏":
                    a.EnterExit = step.Value.Exit.ToString(CultureInfo.InvariantCulture);
                    if (step.Value.Exit == 0) a.EnterAt = stamp;
                    break;
                case "交棒":
                    a.Finished = stamp;
                    a.HandoffExit = step.Value.Exit.ToString(CultureInfo.InvariantCulture);
                    a.HandoffVerdict = step.Value.Verdict;
                    break;
            }
            return;
        }

        var stop = TryParseStop(line);
        if (stop is not null)
        {
            state.GapText = null;
            state.Stopped = true;
            state.StopText = stop;
            return;
        }

        if (IsSummaryHeader(line)) { state.GapText = null; state.SummarySeen = true; return; }

        var row = TryParseSummaryRow(line);
        if (row is not null) { state.SummaryRows.Add(row); return; }

        var end = TryParseRunEnd(line);
        if (end is not null)
        {
            state.GapText = null;
            state.Ended = true;
            state.EndRunId = end.Value.RunId;
            state.EndDir = end.Value.Dir;
        }
    }

    /// <summary>整份日志解析（ParseLine 的批处理版本）。</summary>
    public static RunAllLogState ParseLines(IEnumerable<string> lines)
    {
        var state = new RunAllLogState();
        foreach (var line in lines) ParseLine(state, line);
        return state;
    }

    /// <summary>
    /// 最终结果文字（进度文本用）：
    /// 「全部 N 个账号成功」/「第 k 个账号失败，已停止：&lt;步骤&gt;」/「第 k 个账号未完成，批跑中断」。
    /// 汇总行（summary.json 或批跑汇总段落）优先，其次按账号步骤行推导。
    /// </summary>
    public static string BuildFinalResultText(RunAllLogState state)
    {
        if (state.SummaryRows.Count > 0) return BuildFinalResultFromSummary(state.SummaryRows);
        if (state.Accounts.Count == 0) return "批跑结束（清单里没有账号）";

        foreach (var a in state.Accounts)
        {
            var step = FailureStep(state, a);
            if (step is not null) return $"第 {a.Index} 个账号失败，已停止：{step}";
        }
        var total = state.Total;
        if (total > 0 && state.CompletedCount == total && !state.Stopped)
            return $"全部 {total} 个账号成功";
        var firstIncomplete = state.Accounts.FirstOrDefault(a => !a.Completed);
        return firstIncomplete is not null
            ? $"第 {firstIncomplete.Index} 个账号未完成，批跑中断"
            : "批跑结束（结果未知）";
    }

    /// <summary>从汇总行推导最终结果文字（成功=「全部 N 个账号成功」）。</summary>
    public static bool CanFinish(IReadOnlyList<RunAllSummaryRow> rows, string[] expected,
        bool ended, bool stopped, bool gameOpen) =>
        !gameOpen && ReportComplete(rows,expected,ended,stopped);
    public static bool ReportComplete(IReadOnlyList<RunAllSummaryRow> rows,string[] expected,bool ended,bool stopped) =>
        ended && !stopped && expected.Length > 0 &&
        rows.Select(r => r.Uid).SequenceEqual(expected) &&
        rows.All(r => (r.Failed && r.Exit > 0) || (!r.Failed && r.Step == "交棒"));

    public static string Detail(string step,int exit) => (step,exit) switch {
        (_,-1) => "步骤超时或异常退出，请检查后台进程",
        ("进游戏",7) => "需要重新登录，检测到登录页，请核对画面并手动登录后更新凭证",
        ("进游戏",3) => "启动后 90 秒未出现游戏窗口，请检查启动器",
        ("进游戏",4) => "未确认进入游戏世界，请检查加载或弹窗",
        ("进游戏",6) => "游戏未在前台或画面尺寸不符合要求，请检查窗口和分辨率",
        ("切号",4) => "切号后回读的登录数据不一致，请检查账号快照",
        ("切号",3) => "快照 UID 与目标账号不一致，请检查绑定",
        ("进游戏",5) or ("切号",5) or ("交棒",3 or 10 or 11) => "身份或一致性校验未通过，请核对账号、UID 和凭证",
        ("切号",2) or ("进游戏",2) or ("交棒",4 or 14) => "游戏或小助手仍被占用，请先结束冲突任务",
        ("快照",_) => "缺少凭证快照，请重新捕获",
        ("任务配置",_) or ("交棒",16 or 12 or 2) => "任务或实例不可用，请检查绑定并刷新任务列表",
        ("交棒",6) => "手动停止",
        ("交棒",5) => "小助手尚未完成首次使用确认",
        ("交棒",7) => "小助手没有管理员权限",
        ("交棒",13) => "无法查询小助手状态，请检查实例是否可用",
        ("交棒",15) => "小助手内部异常，请检查本次运行日志",
        ("交棒",17) => "小助手长时间没有输出，请检查运行状态",
        ("交棒",1) => "小助手报告任务失败，具体原因请查看该账号运行日志",
        _ => "未确认具体原因，请查看该步骤日志"
    };

    public static string QqBatch(IReadOnlyList<RunAllSummaryRow> rows, int total, bool ended, bool matched,
        RunAllLogState? state=null, DateTime started=default, DateTime finished=default, IReadOnlyDictionary<string,string>? notes=null)
    {
        int ok = rows.Count(r => !r.Failed && r.Step == "交棒");
        int failed = rows.Count(r => r.Failed);
        total = Math.Max(total, rows.Count);
        string status = !ended ? "异常中断" : !matched || rows.Count < total ? "批次未完成" :
            failed > 0 ? "有账号需检查" : total > 0 && ok == total ? "全部完成" : "结果待核对";
        string window=GroupReport.Window(started,finished);
        string header=$"【崩坏：星穹铁道】{status} · {total} 个账号\n";
        if(window.Length>0) header+=$"{window} · 耗时 {GroupReport.Duration((finished-started).TotalSeconds)}\n";
        header+=$"成功 {ok} / 失败 {failed} / 未确认 {total-ok-failed}";
        if(state!=null) header+=$"\n切号成功 {state.Accounts.Count(x=>x.SwitchExit=="0")} · 进入游戏 {state.Accounts.Count(x=>x.EnterExit=="0")} · 小助手完成 {ok}";
        string Line(RunAllSummaryRow r)
        {
            var progress=state?.Accounts.FirstOrDefault(x=>x.Index==r.Index && x.Uid==r.Uid);
            string elapsed=progress?.Began is DateTime t && progress.Finished is DateTime e ? GroupReport.Duration((e-t).TotalSeconds) : "";
            string step=r.Step is "进游戏" or "快照" or "任务配置" or "切号" or "交棒" ? r.Step : "任务";
            string detail=r.CredentialStatus=="LOGIN_EXPIRED" && r.Exit is 1 or 10 ? LoginHolds.Guidance : r.Failed ? (step=="交棒" && r.Exit==1 || step=="进游戏" && r.Exit==4 ? progress?.Problem ?? Detail(step,r.Exit) : Detail(step,r.Exit)) : step=="交棒" ? "完成" : "未完成";
            string line=$"{(r.Failed?"❌":"✅")} 第 {r.Index} 个账号{AccountNotes.Label(notes,r.Uid)}{GroupReport.Tail(r.Uid)} · {detail}";
            if(r.Failed) line+=$"\n失败步骤 · {(step=="交棒"?"小助手任务":step)}（退出码 {r.Exit}）";
            return line+(elapsed.Length>0 ? " · "+elapsed : "")+$"\n凭证 · {r.CredentialText}";
        }
        return GroupReport.Join(header,rows.OrderByDescending(r=>r.Failed).Select(Line));
    }

    public static string BuildFinalResultFromSummary(IReadOnlyList<RunAllSummaryRow> rows)
    {
        if (rows is null || rows.Count == 0) return "批跑结束（无汇总数据）";
        int failed = rows.Count(r => r.Failed);
        var tasks = failed == 0 ? $"全部 {rows.Count} 个账号成功" : $"成功 {rows.Count-failed}，失败 {failed} · 第 {string.Join("、", rows.Where(r=>r.Failed).Select(r=>r.Index))} 个账号失败";
        var credentials = rows.Count == 1 ? rows[0].CredentialText : string.Join("，", rows.GroupBy(r => r.CredentialText).Select(g => $"{g.Key} {g.Count()}"));
        return $"任务 · {tasks}\n凭证 · {credentials}";
    }

    /// <summary>单个账号失败发生在哪一步（成功账号返回 null）。</summary>
    private static string? FailureStep(RunAllLogState state, RunAllAccountProgress a)
    {
        if (a.SwitchExit is not null && a.SwitchExit != "0") return "切号";
        if (a.EnterExit is not null && a.EnterExit != "0") return "进游戏";
        if (a.HandoffExit is not null && a.HandoffExit != "0") return "交棒";
        if (state.Stopped && !a.Completed)
        {
            var t = state.StopText ?? "";
            if (t.Contains("快照", StringComparison.Ordinal)) return "快照";
            if (t.Contains("切号", StringComparison.Ordinal)) return "切号";
            if (t.Contains("进游戏", StringComparison.Ordinal)) return "进游戏";
            if (t.Contains("交棒", StringComparison.Ordinal)) return "交棒";
            return "未知步骤";
        }
        return null;
    }

    /// <summary>
    /// 解析 summary.json。兼容三种形态（core\Run-AllAccounts.ps1 用 `$summary | ConvertTo-Json` 落盘）：
    /// 空清单 → 空文件；1 个账号 → 单个对象；≥2 个账号 → 数组。解析失败返回空表。
    /// </summary>
    public static List<RunAllSummaryRow> TryParseSummaryJson(string? json)
    {
        var rows = new List<RunAllSummaryRow>();
        if (string.IsNullOrWhiteSpace(json)) return rows;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var items = root.ValueKind switch
            {
                JsonValueKind.Array => root.EnumerateArray().ToList(),
                JsonValueKind.Object => new List<JsonElement> { root },
                _ => new List<JsonElement>(),
            };
            foreach (var it in items)
            {
                int Int(string n) => it.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number
                    && v.TryGetInt32(out var i) ? i : 0;
                string Str(string n) => it.TryGetProperty(n, out var v) && v.ValueKind != JsonValueKind.Null
                    ? v.ToString() : "";
                rows.Add(new RunAllSummaryRow
                {
                    Index = Int("Index"),
                    Uid = Str("Uid"),
                    Name = Str("Name"),
                    Instance = Str("Instance"),
                    Step = Str("Step"),
                    Exit = Int("Exit"),
                    Result = Str("Result"),
                    CredentialStatus = Str("CredentialStatus"),
                    EnterAt=DateTimeOffset.TryParse(Str("EnterAt"),out var at)?at.LocalDateTime:null,
                });
            }
        }
        catch { /* 损坏/缺失一律当作没有汇总数据 */ }
        return rows;
    }
}

/// <summary>批跑状态文件（out\full-run-ui\state.json）判定结果。</summary>
public enum RunAllPresence
{
    /// <summary>没有可识别的状态文件（不存在 / 损坏）。</summary>
    None,
    /// <summary>批跑进程仍在运行（PID 存活且启动时刻一致）。</summary>
    Running,
    /// <summary>上一轮已正常结束（已标记 finished，或日志里有「批跑结束」标记）。</summary>
    Finished,
    /// <summary>上一轮异常中断（进程不在且日志没有结束标记）。</summary>
    Aborted,
}

/// <summary>out\full-run-ui\state.json 的结构化内容。</summary>
public sealed class RunAllStateInfo
{
    public int Pid { get; init; }
    public DateTime StartedAtUtc { get; init; }
    /// <summary>批跑进程的 Process.StartTime（UTC）；读不到时为 null（无法做防 PID 复用校验）。</summary>
    public DateTime? ProcessStartUtc { get; init; }
    /// <summary>本轮 out\full-run\&lt;runId&gt; 目录（启动后定位到再回填）。</summary>
    public string? RunDir { get; init; }
    public string Task { get; init; } = "main";
    public double Timeout { get; init; }
    /// <summary>界面检测到批跑结束后标记为 true。</summary>
    public bool Finished { get; init; }
    /// <summary>独立批跑安全停止信号文件路径（旧版状态文件缺失时为 null）。</summary>
    public string? StopFile { get; init; }
}

/// <summary>状态文件的序列化 / 容错解析 / 运行判定（纯函数）。</summary>
public static class RunAllStateFile
{
    public static string Serialize(RunAllStateInfo info) => JsonSerializer.Serialize(new
    {
        pid = info.Pid,
        startedAtUtc = info.StartedAtUtc.ToString("o", CultureInfo.InvariantCulture),
        processStartUtc = info.ProcessStartUtc?.ToString("o", CultureInfo.InvariantCulture),
        runDir = info.RunDir,
        task = info.Task,
        timeout = info.Timeout,
        finished = info.Finished,
        stopFile = info.StopFile,
    });

    /// <summary>容错解析：缺失 / 损坏 / 字段不合法一律返回 null（当作没有运行中的批跑）。</summary>
    public static RunAllStateInfo? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            if (!r.TryGetProperty("pid", out var pidV) || !pidV.TryGetInt32(out var pid) || pid <= 0) return null;

            static DateTime? ParseTime(JsonElement e, string name)
            {
                if (!e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String) return null;
                return DateTime.TryParse(v.GetString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var t) ? t.ToUniversalTime() : null;
            }
            var startedAtUtc = ParseTime(r, "startedAtUtc");
            if (startedAtUtc is null) return null;

            string? Str(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() : null;
            var timeout = r.TryGetProperty("timeout", out var tv) && tv.ValueKind == JsonValueKind.Number
                ? tv.GetDouble() : 0;

            return new RunAllStateInfo
            {
                Pid = pid,
                StartedAtUtc = startedAtUtc.Value,
                ProcessStartUtc = ParseTime(r, "processStartUtc"),
                RunDir = Str("runDir"),
                Task = Str("task") ?? "main",
                Timeout = timeout,
                Finished = r.TryGetProperty("finished", out var fv) && fv.ValueKind == JsonValueKind.True,
                StopFile = Str("stopFile"),
            };
        }
        catch { return null; }
    }

    /// <summary>
    /// 「现在有没有批跑在运行 / 上一轮是什么结果」判定（纯函数）：
    /// 状态损坏或不存在 → None；已标记结束 → Finished；
    /// 进程存活**且**启动时刻与记录一致（防 PID 复用）→ Running；
    /// 否则按 run.log 有无「批跑结束」标记区分 Finished / Aborted。
    /// </summary>
    public static RunAllPresence Judge(RunAllStateInfo? state, bool processAlive,
        bool startTimeMatches, bool logHasEndMarker)
    {
        if (state is null) return RunAllPresence.None;
        if (state.Finished) return RunAllPresence.Finished;
        if (processAlive && startTimeMatches) return RunAllPresence.Running;
        return logHasEndMarker ? RunAllPresence.Finished : RunAllPresence.Aborted;
    }

    /// <summary>启动时刻一致性（防 PID 复用）：两边任一读不到则放行（读不到启动时刻时降级为只看存活）。</summary>
    public static bool StartTimesMatch(DateTime? recordedUtc, DateTime? actualUtc, double toleranceSeconds = 5)
    {
        if (recordedUtc is null || actualUtc is null) return true;
        return Math.Abs((recordedUtc.Value - actualUtc.Value).TotalSeconds) <= toleranceSeconds;
    }

    /// <summary>纯判定：检查磁盘状态文件是否对应一个存活、时刻匹配且无结束标记的活动批跑。</summary>
    public static bool HasActiveBatchFile(
        string stateJsonPath,
        Func<int, (bool Alive, DateTime? StartUtc)> probeProcess,
        Func<string, bool> hasEndMarker,
        out RunAllStateInfo? activeInfo)
    {
        activeInfo = null;
        if (string.IsNullOrWhiteSpace(stateJsonPath) || probeProcess is null || hasEndMarker is null)
            return false;
        try
        {
            if (!File.Exists(stateJsonPath)) return false;
            var info = TryParse(File.ReadAllText(stateJsonPath));
            if (info is null) return false;

            var (alive, startUtc) = probeProcess(info.Pid);
            var startTimeMatches = StartTimesMatch(info.ProcessStartUtc ?? info.StartedAtUtc, startUtc);
            var logHasEndMarker = !string.IsNullOrWhiteSpace(info.RunDir) && hasEndMarker(info.RunDir);
            var presence = Judge(info, alive, startTimeMatches, logHasEndMarker);
            if (presence != RunAllPresence.Running || logHasEndMarker) return false;

            activeInfo = info;
            return true;
        }
        catch
        {
            activeInfo = null;
            return false;
        }
    }
}
