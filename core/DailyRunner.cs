using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace GenshinMulti;

#region ── 批次选项 / 批次报告 / 计划 ─────────────────────────────────────

/// <summary>一批（全部）账号的运行选项。</summary>
/// <param name="RandomizeOrder">是否用当天种子洗牌（对应 policy.randomizeOrder）。</param>
/// <param name="GapMinutesMin">账号间隔下限（分钟）。</param>
/// <param name="GapMinutesMax">账号间隔上限（分钟）。</param>
/// <param name="Seed">随机种子；0 = 用当天 yyyyMMdd 转 int。</param>
/// <param name="IgnoreTodayState">false = 过滤掉今天已跑过的账号；true = 忽略每日状态全跑。</param>
/// <param name="MaxGapOverride">间隔上限覆盖；null = 用随机间隔，TimeSpan.Zero = 不等待（调试/验证）。</param>
/// <param name="SkipBetterGi">是否跳过 BetterGI 日常（默认 true = 只切号续期，保持第 2 步行为）。</param>
/// <param name="ForceLoginInterval">true = 跳过 同账号登录间隔硬约束。</param>
/// <param name="LoginSource">登录历史记录的来源标记。</param>
public sealed record BatchOptions(
    bool RandomizeOrder,
    int GapMinutesMin,
    int GapMinutesMax,
    int Seed,
    bool IgnoreTodayState,
    TimeSpan? MaxGapOverride,
    bool SkipBetterGi = true,
    bool ForceLoginInterval = false,
    string LoginSource = "gui",
    IReadOnlyList<string>? AccountOrder = null,
    bool UseAccountOrder = false, DateTimeOffset? RetryLogin = null,
    int? AccountTimeoutMinutes = null, bool VerifyCandidate = false);

/// <summary>一批账号跑完后的汇总报告（序列化成 --run all 的 lastrun.json）。</summary>
public sealed class BatchReport
{
    public string RunId { get; set; } = "";
    public List<RunReport> Reports { get; set; } = new();
    public int Success { get; set; }
    public int Partial { get; set; }
    public int Failed { get; set; }
    public int Skipped { get; set; }
    public int CancelledCount { get; set; }
    public double TotalMinutes { get; set; }

    // 以下为附加信息（便于复查；命令行版报告里没有）
    public int Seed { get; set; }
    public string DayKey { get; set; } = "";
    public bool Cancelled { get; set; }
    public string? Note { get; set; }
    public DateTime StartedAt { get; set; } = DateTime.Now;
    public DateTime EndedAt { get; set; } = DateTime.Now;
}

/// <summary>计划里的一个账号（--plan 输出用）。</summary>
public sealed class DailyPlanAccount
{
    public string Id { get; set; } = "";
    public string Uid { get; set; } = "";
    public string Snapshot { get; set; } = "";
    public string CredStatus { get; set; } = "";
    public string AgeHoursText { get; set; } = "";
}

/// <summary>执行计划（纯数据：洗牌后的顺序 + 随机间隔 + 今日已跑过滤结果）。</summary>
public sealed class DailyPlan
{
    public string DayKey { get; set; } = "";
    public int Seed { get; set; }
    public bool SeedFromDate { get; set; }
    public bool RandomizeOrder { get; set; }
    /// <summary>true 表示本计划按 policy.accountOrder 的自定义顺序执行（优先于随机）。</summary>
    public bool UseCustomOrder { get; set; }
    public bool IgnoreTodayState { get; set; }
    public int GapMinutesMin { get; set; }
    public int GapMinutesMax { get; set; }
    /// <summary>间隔上限覆盖（分钟）；-1 表示不覆盖。</summary>
    public int MaxGapMinutes { get; set; } = -1;
    public List<DailyPlanAccount> Accounts { get; set; } = new();
    public List<int> Gaps { get; set; } = new();
    public List<string> SkippedToday { get; set; } = new();
    /// <summary>因 同账号登录间隔不足而被跳过的账号 id。</summary>
    public List<string> SkippedInterval { get; set; } = new();
    /// <summary>
    /// 因 accounts.json 中 enabled=false（已禁用）而被批跑排除的账号 id。
    /// 与 SkippedToday / SkippedInterval 分开记录；显式单账号执行（GUI 单账号按钮 / --run &lt;id&gt;）
    /// 不走本过滤。默认空列表，旧 plan.json 反序列化不受影响。
    /// </summary>
    public List<string> SkippedDisabled { get; set; } = new();
    /// <summary>每账号的 同账号登录间隔检查结果（key = accountId）。</summary>
    public Dictionary<string, IntervalCheckResult> IntervalCheck { get; set; } = new();
    /// <summary>读取登录历史时的非阻断告警；仅用于日志，不改变计划筛选。</summary>
    public string? LoginHistoryWarning { get; set; }
    public string Order { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
}

/// <summary>同账号登录间隔检查结果（供 --plan 输出与 DailyPlan 序列化）。</summary>
public sealed class IntervalCheckResult
{
    public bool Ok { get; set; }
    public double HoursSince { get; set; }
    public DateTimeOffset? LastAt { get; set; }
    public DateTimeOffset? EarliestNext { get; set; }
    public string Message { get; set; } = "";
}

#endregion

/// <summary>
/// 多账号编排（第 2 步）：按随机顺序、随机间隔依次跑多个账号，并给出汇总。
/// 每个账号仍然交给 <see cref="Orchestrator.RunAccountAsync"/>（不复制其代码），
/// 本类只负责「顺序 / 间隔 / 每日一次 / 落盘 / 汇总」。
/// 第 3 步接 BetterGI 时，只需在 Orchestrator 的第 6 步插入实现，这里无需改动。
/// </summary>
public sealed class DailyRunner
{
    private readonly string _projectRoot;

    /// <summary>本轮实际使用的账号顺序（给 UI 显示「第 i/n 个」用）。</summary>
    public IReadOnlyList<string> PlannedOrder { get; private set; } = Array.Empty<string>();

    /// <summary>本轮每个间隔的分钟数（长度 = 账号数 - 1）。</summary>
    public IReadOnlyList<int> PlannedGapMinutes { get; private set; } = Array.Empty<int>();

    /// <summary>本轮使用的随机种子。</summary>
    public int Seed { get; private set; }

    private readonly Action<Action>? _uiDispatch;

    public DailyRunner(string projectRoot, Action<Action>? uiDispatch = null)
    {
        _projectRoot = projectRoot;
        _uiDispatch = uiDispatch;
    }

    private void DispatchUi(Action action)
    {
        if (_uiDispatch is not null) _uiDispatch(action);
        else action();
    }

    // ── 序列化选项：camelCase + 缩进，与命令行版（ConvertTo-Json）报告字段名一致 ──
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    // ── 计划：洗牌 + 间隔 + 过滤今天已跑（纯计算，不执行任何动作） ────────

    /// <summary>
    /// 生成执行计划：种子 → 过滤禁用账号（enabled=false）→ 过滤今天已跑 → Fisher-Yates 洗牌 → 生成 N-1 个随机间隔。
    /// 同一个种子 + 同一份账号列表 ⇒ 完全相同的顺序与间隔（同一天可复现）。
    /// </summary>
    public static DailyPlan BuildPlan(
        string projectRoot,
        IReadOnlyList<AccountStatus> accounts,
        AppConfig cfg,
        BatchOptions options)
    {
        var dayKey = DateTime.Now.ToString("yyyyMMdd");
        var seedFromDate = options.Seed == 0;
        var seed = seedFromDate ? int.Parse(dayKey) : options.Seed;

        // 0) 账号禁用过滤（计划生成前，禁用账号不参与洗牌/N-1 间隔/当日 seed 对应列表）：
        //    accounts.json 里 enabled=false 的账号由所有批跑入口（GUI「全部执行」/ --run all /
        //    --scheduled）共用本入口排除；显式单账号（GUI 单账号按钮 / --run <id>）不走本过滤。
        //    id 对照规则与 RunAllAsync / CLI 的 cfg.Accounts 查找一致（string == 即 Ordinal）；
        //    缺失配置项按 AccountConfig 默认 Enabled=true 处理（与 RunAllAsync 的回退一致）。
        var skippedDisabled = new List<string>();
        var enabledAccounts = new List<AccountStatus>();
        foreach (var a in accounts)
        {
            var acctCfg = cfg.Accounts.FirstOrDefault(x => x.Id == a.Id);
            if (acctCfg is { Enabled: false })
                skippedDisabled.Add(a.Id);
            else
                enabledAccounts.Add(a);
        }

        // 1) 每日只跑一次：读 out\state\<yyyyMMdd>.json（字符串数组）
        var done = options.IgnoreTodayState
            ? new List<string>()
            : ReadDoneState(projectRoot, dayKey);

        var skippedToday = new List<string>();
        var candidates = new List<AccountStatus>();
        foreach (var a in enabledAccounts)
        {
            if (done.Contains(a.Id, StringComparer.Ordinal))
                skippedToday.Add(a.Id);
            else
                candidates.Add(a);
        }

        // 1b) 同账号登录间隔硬约束：--force-today（IgnoreTodayState）不绕过此过滤，两者独立。
        //     结果放入 intervalCheck（覆盖所有账号），供 --plan 输出；
        //     实际过滤只作用于「未被今天已跑过滤掉」的 candidates。
        var loginHist = LoginHistoryService.Load(projectRoot, out var loginHistoryError);
        var loginHistoryWarning = loginHistoryError is null
            ? null
            : loginHistoryError + "；同账号登录间隔可能无法准确判断，请检查该文件";
        var now = DateTimeOffset.Now;
        var intervalCheck = new Dictionary<string, IntervalCheckResult>();
        var intervalSkipped = new List<string>();

        // 先给所有账号算 16h 检查结果（无论是否今天已跑）
        foreach (var a in accounts)
        {
            var c = LoginHistoryService.Check(loginHist, a.Id, now);
            intervalCheck[a.Id] = new IntervalCheckResult
            {
                Ok = options.ForceLoginInterval || c.Ok || (loginHistoryError==null && DayRun.OwnsLogin(options.RetryLogin,c.LastAt)),
                HoursSince = c.HoursSince,
                LastAt = c.LastAt,
                EarliestNext = c.EarliestNext,
                Message = c.Message,
            };
        }

        // 再对 candidates（已过「今天已跑」过滤）施加 16h 过滤
        if (!options.ForceLoginInterval)
        {
            var filtered = new List<AccountStatus>();
            foreach (var a in candidates)
            {
                if (intervalCheck[a.Id].Ok)
                    filtered.Add(a);
                else
                    intervalSkipped.Add(a.Id);
            }
            candidates = filtered;
        }

        // 2) 洗牌（与间隔共用同一个 Random 实例；先洗牌，再生成间隔）
        var rng = new Random(seed);
        if (options.UseAccountOrder && options.AccountOrder is { Count: > 0 })
        {
            // 自定义顺序：按 AccountOrder 中的 id 排列，未列出的保持原相对顺序排在最后
            var index = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < options.AccountOrder.Count; i++) index[options.AccountOrder[i]] = i;
            candidates = candidates
                .Select(a => (a, idx: index.TryGetValue(a.Id, out var v) ? v : int.MaxValue))
                .OrderBy(x => x.idx).Select(x => x.a).ToList();
        }
        else if (options.RandomizeOrder)
        {
            candidates = Shuffle(candidates, rng);
        }

        // 3) 间隔：每个账号之间一个 [min, max] 的随机分钟数
        var gaps = new List<int>();
        for (var i = 0; i < candidates.Count - 1; i++)
            gaps.Add(NextInt(rng, options.GapMinutesMin, options.GapMinutesMax));

        return new DailyPlan
        {
            DayKey = dayKey,
            Seed = seed,
            SeedFromDate = seedFromDate,
            RandomizeOrder = options.RandomizeOrder,
            UseCustomOrder = options.UseAccountOrder && options.AccountOrder is { Count: > 0 },
            IgnoreTodayState = options.IgnoreTodayState,
            GapMinutesMin = options.GapMinutesMin,
            GapMinutesMax = options.GapMinutesMax,
            MaxGapMinutes = options.MaxGapOverride is { } cap ? (int)cap.TotalMinutes : -1,
            Accounts = candidates.Select(a => new DailyPlanAccount
            {
                Id = a.Id,
                Uid = a.Uid,
                Snapshot = a.Snapshot,
                CredStatus = a.ExpiredText,
                AgeHoursText = a.AgeHoursText,
            }).ToList(),
            Gaps = gaps,
            SkippedToday = skippedToday,
            SkippedInterval = intervalSkipped,
            SkippedDisabled = skippedDisabled,
            IntervalCheck = intervalCheck,
            LoginHistoryWarning = loginHistoryWarning,
            Order = string.Join(",", candidates.Select(a => a.Id)),
        };
    }

    /// <summary>把计划写成 JSON（--plan 用）。</summary>
    public static void WritePlanFile(string path, DailyPlan plan)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        JsonFile.Write(path, plan, WriteOptions);
    }

    // ── 主流程：逐账号执行 ────────────────────────────────────────────

    public async Task<BatchReport> RunAllAsync(
        IReadOnlyList<AccountStatus> accounts,
        AppConfig cfg,
        string projectRoot,
        IProgress<LogEvent> progress,
        CancellationToken ct,
        BatchOptions options)
    {
        var sw = Stopwatch.StartNew();
        GenshinPath.Require(cfg.Game);
        var plan = BuildPlan(projectRoot, accounts, cfg, options);
        PlannedOrder = plan.Accounts.Select(a => a.Id).ToList();
        PlannedGapMinutes = plan.Gaps;
        Seed = plan.Seed;

        var batch = new BatchReport
        {
            RunId = DateTime.Now.ToString("yyyyMMdd-HHmmss"),
            Seed = plan.Seed,
            DayKey = plan.DayKey,
            StartedAt = DateTime.Now,
        };
        var runDir = Path.Combine(projectRoot, "out", "runs", batch.RunId);
        var statePath = StateFilePath(projectRoot, plan.DayKey);

        // 整批共用一个 Orchestrator ⇒ 一整批只写一个 logs\gui-*.log
        var orchestrator = new Orchestrator(projectRoot);
        void Log(string level, string msg, string? id = null)
            => orchestrator.Log(progress, level, msg, id);

        try
        {
            // ── 日志：种子 / 顺序 / 今天已跑 ──────────────────────────
            Log("STEP", $"══════ 全部执行开始：{plan.Accounts.Count} 个可跑账号 / " +
                        $"{plan.SkippedDisabled.Count} 个已禁用 / " +
                        $"{plan.SkippedToday.Count} 个今天已跑（运行 ID = {batch.RunId}）══════");

            if (plan.LoginHistoryWarning is not null)
                Log("WARN", plan.LoginHistoryWarning);

            Log("INFO", plan.SeedFromDate
                ? $"随机种子 = {plan.Seed}（由当天日期 {plan.DayKey} 推导，同一天可复现）"
                : $"随机种子 = {plan.Seed}（手动指定）");

            foreach (var id in plan.SkippedDisabled)
            {
                Log("INFO", $"账号 {id} 已禁用（accounts.json 中 enabled=false），批跑跳过", id);
                batch.Reports.Add(new RunReport
                {
                    AccountId = id,
                    Uid = accounts.FirstOrDefault(a => a.Id == id)?.Uid ?? "",
                    Result = "skipped",
                    FailureReason = "账号已禁用",
                });
            }

            foreach (var id in plan.SkippedToday)
            {
                Log("INFO", $"账号 {id} 今天已跑过（{statePath}），跳过", id);
                batch.Reports.Add(new RunReport
                {
                    AccountId = id,
                    Uid = accounts.FirstOrDefault(a => a.Id == id)?.Uid ?? "",
                    Result = "skipped",
                    FailureReason = "今天已跑过",
                });
            }

            foreach (var id in plan.SkippedInterval)
            {
                var msg = plan.IntervalCheck.TryGetValue(id, out var ic) ? ic.Message : "";
                Log("INFO", $"账号 {id} 登录间隔不足，跳过：{msg}", id);
                batch.Reports.Add(new RunReport
                {
                    AccountId = id,
                    Uid = accounts.FirstOrDefault(a => a.Id == id)?.Uid ?? "",
                    Result = "skipped",
                    FailureReason = "登录间隔不足",
                });
            }

            if (plan.Accounts.Count > 0)
            {
                if (plan.UseCustomOrder)
                    Log("INFO", $"已按自定义顺序执行：{plan.Order}");
                else if (plan.RandomizeOrder)
                    Log("INFO", $"已随机打乱账号顺序：{plan.Order}");

                Log("INFO", "计划顺序：" + string.Join(" → ",
                    plan.Accounts.Select(a => $"{a.Id}(UID {a.Uid})")));
                for (var k = 0; k < plan.Gaps.Count; k++)
                    Log("INFO", $"  账号 {plan.Accounts[k].Id} → 间隔 {plan.Gaps[k]} 分钟后 → 账号 {plan.Accounts[k + 1].Id}");
            }
            else
            {
                Log("INFO", "所有选定账号都因「今天已跑过」「登录间隔不足」或「账号已禁用」被跳过，无任务");
                batch.Note = "今天已跑过 / 登录间隔不足 / 账号已禁用，未执行任何账号";
            }

            // ── 逐账号执行 ─────────────────────────────────────────
            var total = plan.Accounts.Count;
            var cancelled = false;

            for (var i = 0; i < total; i++)
            {
                if (ct.IsCancellationRequested)
                {
                    cancelled = true;
                    Log("WARN", "收到取消请求，不再启动后续账号");
                    break;
                }

                // 下个账号开始前：若含 BGI，必须确认上一个 BetterGI 实例已退出（单实例约束）。
                if (!options.SkipBetterGi && IsBetterGiRunning())
                {
                    Log("INFO", "等待上一个 BetterGI 实例退出（最多 30 秒）…");
                    if (!await WaitBetterGiGoneAsync(TimeSpan.FromSeconds(30), ct))
                    {
                        Log("FAIL", "上一个 BetterGI 实例仍在运行，账号 " + plan.Accounts[i].Id + " 失败");
                        batch.Reports.Add(new RunReport
                        {
                            AccountId = plan.Accounts[i].Id,
                            Uid = accounts.FirstOrDefault(a => a.Id == plan.Accounts[i].Id)?.Uid ?? "",
                            Result = "failed",
                            FailureReason = "上一个 BetterGI 实例仍在运行",
                        });
                        continue;
                    }
                    Log("OK", "BetterGI 已退出，可启动下一个账号");
                }

                var item = plan.Accounts[i];
                var status = accounts.FirstOrDefault(a => a.Id == item.Id);
                if (status is not null)
                {
                    var s = status;
                    DispatchUi(() => s.IsRunning = true);
                }

                Log("STEP", $"({i + 1}/{total}) 账号 {item.Id} (UID {item.Uid}) 开始执行", item.Id);

                var acct = cfg.Accounts.FirstOrDefault(a => a.Id == item.Id)
                           ?? new AccountConfig { Id = item.Id, Uid = item.Uid, Snapshot = item.Snapshot };

                // F 节：不带 --skip-bgi 时，对每个账号解析其 BGI 配置并做一条龙前置检查。
                // 任一失败则中止该账号（标 failed，原因写清楚），不进入切号/续期。
                if (!options.SkipBetterGi)
                {
                    var (bgiRoot, oneDragon) = Orchestrator.ResolveBetterGi(acct, cfg);
                    var (ok, reason) = new AccountService().ValidateOneDragon(bgiRoot, oneDragon);
                    if (!ok)
                    {
                        var failReport = new RunReport
                        {
                            AccountId = item.Id,
                            Uid = item.Uid,
                            Result = "failed",
                            FailureReason = reason,
                        };
                        status = accounts.FirstOrDefault(a => a.Id == item.Id);
                        if (status is not null)
                        {
                            var s = status;
                            DispatchUi(() =>
                            {
                                s.IsRunning = false;
                                s.LastResult = "failed";
                            });
                        }
                        batch.Reports.Add(failReport);
                        Log("FAIL", $"账号 {item.Id} BGI 前置检查失败：{reason}", item.Id);
                        try { WriteAccountReport(runDir, failReport); }
                        catch (Exception ex) { Log("WARN", $"写账号报告失败：{ex.Message}", item.Id); }
                        continue;
                    }
                }

                RunReport report;
                try
                {
                    // 第 3 步：接 BetterGI 时 skipBetterGi = !options.SkipBetterGi（即传 false）。
                    report = await orchestrator.RunAccountAsync(acct, cfg, progress, ct,
                        skipBetterGi: options.SkipBetterGi,
                        forceLoginInterval: options.ForceLoginInterval,
                        loginSource: options.LoginSource, retryLogin: options.RetryLogin,
                        bgiTimeoutMinutes: options.AccountTimeoutMinutes, verifyCandidate: options.VerifyCandidate);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    report = new RunReport
                    {
                        AccountId = item.Id,
                        Uid = item.Uid,
                        Result = "cancelled",
                        FailureReason = "用户中止",
                        ElapsedSec = 0,
                    };
                    Log("WARN", $"账号 {item.Id} 被取消，正在收尾退出 BetterGI 与游戏…", item.Id);

                    // 若本轮含 BGI，取消后先关 BetterGI 再关游戏（与 EmergencyStopAsync 同序），
                    // 避免 BGI 自动触发器抢前台干扰游戏 Alt+F4 优雅退出。
                    if (!options.SkipBetterGi)
                    {
                        try
                        {
                            await orchestrator.EnsureBetterGiExitedAsync(progress);
                        }
                        catch (Exception ex)
                        {
                            Log("WARN", $"取消后退出 BetterGI 异常：{ex.Message}", item.Id);
                        }
                    }

                    try
                    {
                        // Orchestrator 内部在 ct 取消后未必走到退出步骤，这里兜底补一次优雅退出
                        await orchestrator.EnsureGameExitedAsync(progress);
                    }
                    catch (Exception ex)
                    {
                        Log("WARN", $"取消后退出游戏异常：{ex.Message}", item.Id);
                    }
                }
                catch (Exception ex)
                {
                    report = new RunReport
                    {
                        AccountId = item.Id,
                        Uid = item.Uid,
                        Result = "failed",
                        FailureReason = ex.Message,
                    };
                    Log("FAIL", $"账号 {item.Id} 执行异常：{ex.Message}", item.Id);
                }

                if (status is not null)
                {
                    var s = status;
                    var res = report.Result;
                    DispatchUi(() =>
                    {
                        s.IsRunning = false;
                        s.LastResult = res;
                    });
                }

                batch.Reports.Add(report);

                // 单账号报告落盘：out\runs\<runId>\<id>.json（camelCase，兼容命令行版）
                try
                {
                    WriteAccountReport(runDir, report);
                }
                catch (Exception ex)
                {
                    Log("WARN", $"写账号报告失败：{ex.Message}", item.Id);
                }

                // 每日只跑一次：仅明确 success 才标记为今天已完成（partial 不得标记为已完成）
                if (report.Result == "success")
                {
                    try
                    {
                        AddDoneState(projectRoot, plan.DayKey, report.AccountId);
                    }
                    catch (Exception ex)
                    {
                        Log("WARN", $"写每日状态失败：{ex.Message}", item.Id);
                    }
                }

                if (cancelled) break;

                // 账号间隔（最后一个不等待）
                if (i < total - 1)
                {
                    var gap = TimeSpan.FromMinutes(plan.Gaps[i]);
                    if (options.MaxGapOverride is { } cap && cap < gap)
                        gap = cap;

                    Log("INFO", $"账号 {item.Id} 完成，间隔 {gap.TotalMinutes:0} 分钟后继续下一账号", item.Id);

                    if (gap > TimeSpan.Zero)
                    {
                        try
                        {
                            await Task.Delay(gap, ct);
                        }
                        catch (OperationCanceledException)
                        {
                            cancelled = true;
                            Log("WARN", "间隔等待被取消，停止后续账号", item.Id);
                            break;
                        }
                    }
                    else if (ct.IsCancellationRequested)
                    {
                        cancelled = true;
                        break;
                    }
                }
            }

            batch.Cancelled = cancelled || ct.IsCancellationRequested;
            if (batch.Cancelled)
                batch.Note = "用户中止";
        }
        finally
        {
            batch.EndedAt = DateTime.Now;
            batch.TotalMinutes = Math.Round(sw.Elapsed.TotalMinutes, 1);
            batch.Success = batch.Reports.Count(r => r.Result == "success");
            batch.Partial = batch.Reports.Count(r => r.Result == "partial");
            batch.Failed = batch.Reports.Count(r => r.Result == "failed");
            batch.Skipped = batch.Reports.Count(r => r.Result is "skipped" or "cancelled");
            batch.CancelledCount = batch.Reports.Count(r => r.Result == "cancelled");

            // 汇总表（格式与命令行版一致：ID UID 结果 切号 备注）
            Log("STEP", "══════ 汇总 ══════");
            Log("INFO", string.Format("{0,-3} {1,-12} {2,-8} {3,-10} {4}",
                "ID", "UID", "结果", "切号", "备注"));
            foreach (var r in batch.Reports)
            {
                Log("INFO", string.Format("{0,-3} {1,-12} {2,-8} {3,-10} {4}",
                    r.AccountId, r.Uid, r.Result,
                    $"W{r.RestoreWritten}/C{r.RestoreChanged}",
                    r.FailureReason ?? ""));
            }
            Log("INFO", $"成功 {batch.Success} / 部分 {batch.Partial} / " +
                        $"失败 {batch.Failed} / 跳过 {batch.Skipped}" +
                        (batch.Cancelled ? "（用户中止）" : "") +
                        $"，总耗时 {batch.TotalMinutes} 分钟");
            Log("INFO", $"运行 ID = {batch.RunId}");

            orchestrator.DisposeLog();
        }

        return batch;
    }

    // ── 落盘 ─────────────────────────────────────────────────────────

    private static void WriteAccountReport(string runDir, RunReport report)
    {
        Directory.CreateDirectory(runDir);
        var path = Path.Combine(runDir, $"{report.AccountId}.json");
        JsonFile.Write(path, report, WriteOptions);
    }

    /// <summary>每日状态文件：&lt;root&gt;\out\state\&lt;yyyyMMdd&gt;.json。</summary>
    public static string StateFilePath(string projectRoot, string dayKey)
        => Path.Combine(projectRoot, "out", "state", $"{dayKey}.json");

    /// <summary>
    /// 读今天已完成的账号 id（文件不存在/损坏时返回空表）。
    /// 兼容旧 Run-MultiDaily.ps1 的裸 JSON 字符串历史格式（"A" 而不是 ["A"]——旧脚本
    /// `$list | ConvertTo-Json` 单元素产物）：按「一个已完成 id」读取；新写入（AddDoneState）
    /// 与旧脚本修复后写入均始终为字符串数组，schema 不变。
    /// 损坏 JSON 维持原有语义：按「没跑过」返回空表，绝不当作全部已完成（勿把损坏当成功）。
    /// </summary>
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
            // 旧 PowerShell 编排器兼容：裸 JSON 字符串 = 一个已完成 id
            if (json.StartsWith('"'))
            {
                var single = JsonSerializer.Deserialize<string>(json, ReadOptions);
                return string.IsNullOrEmpty(single) ? new List<string>() : new List<string> { single };
            }
            var list = JsonSerializer.Deserialize<List<string>>(json, ReadOptions);
            return list ?? new List<string>();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            // 文件缺失或 JSON 损坏时兼容旧行为，其他 I/O 错误不能当作空表写回。
            return new List<string>();
        }
    }

    /// <summary>追加账号 id 到今天的 state 文件（先读、追加、写回）。</summary>
    public static void AddDoneState(string projectRoot, string dayKey, string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId)) return;
        var path = StateFilePath(projectRoot, dayKey);
        JsonFile.Update(path, () =>
        {
            var list = ReadDoneFile(path);
            if (list.Contains(accountId, StringComparer.Ordinal)) return;
            list.Add(accountId);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            JsonFile.Write(path, list, WriteOptions);
        });
    }

    // ── 随机工具（与 Run-MultiDaily.ps1 的 Get-Shuffled / Get-RandomInt 同语义） ──

    /// <summary>Fisher-Yates 洗牌，返回新列表，不改原列表。</summary>
    private static List<T> Shuffle<T>(List<T> items, Random rng)
    {
        var arr = new List<T>(items);
        for (var i = arr.Count - 1; i > 0; i--)
        {
            var j = rng.Next(0, i + 1);
            (arr[i], arr[j]) = (arr[j], arr[i]);
        }
        return arr;
    }

    /// <summary>Get-RandomInt 等价：max &lt;= min 时返回 min，否则 [min, max] 闭区间。</summary>
    private static int NextInt(Random rng, int min, int max)
    {
        if (max <= min) return min;
        return rng.Next(min, max + 1);
    }

    // ── BetterGI 进程辅助（下个账号开始前的单实例检查） ──

    /// <summary>BetterGI 进程当前是否在运行。</summary>
    internal static bool IsBetterGiRunning()
    {
        var procs = Process.GetProcessesByName("BetterGI");
        var running = procs.Length > 0;
        foreach (var p in procs) p.Dispose();
        return running;
    }

    /// <summary>等 BetterGI 进程消失，最多 <paramref name="timeout"/>。</summary>
    private static async Task<bool> WaitBetterGiGoneAsync(TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsBetterGiRunning()) return true;
            await Task.Delay(2000, ct);
        }
        return false;
    }
}

