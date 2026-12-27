using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace GenshinMulti.App.Services;

/// <summary>
/// 原神薄适配器：实现核心多游戏契约，直接委托既有 RunHost / DailyRunner / Orchestrator / PsEngine，
/// 不重写任何底层逻辑与 PowerShell 脚本。
/// </summary>
internal sealed class GenshinGameTaskRunner : IGameTaskRunner
{
    private static readonly string[] ProcessNames = { "BetterGI", "YuanShen", "GenshinImpact" };

    private readonly Func<Task> _activateGenshinTabAsync;
    private readonly Action<string, string, bool> _reportWebTrace;

    public GenshinGameTaskRunner(
        Func<Task> activateGenshinTabAsync,
        Action<string, string, bool> reportWebTrace)
    {
        _activateGenshinTabAsync = activateGenshinTabAsync ?? throw new ArgumentNullException(nameof(activateGenshinTabAsync));
        _reportWebTrace = reportWebTrace ?? throw new ArgumentNullException(nameof(reportWebTrace));
    }

    public GameDescriptor Descriptor { get; } = new(
        GameId: "genshin",
        KeyPrefix: "G:",
        ShortName: "原神",
        ReportTitle: "【原神日常】",
        AlertTitle: "【原神异常】");

    public bool IsGameOrHostBusy() =>
        GameGate.GenshinOpen || RunHost.Instance.IsBusy || RunHost.Instance.IsStopping;

    public Task ForceKillResidualProcessesAsync(CancellationToken ct = default) =>
        Task.Run(() => ForceKillProcesses(ProcessNames), CancellationToken.None);

    public string FormatWebAlias(WorkItem item) =>
        "原神" + GroupReport.Tail(item.Key.Length > 2 ? item.Key[2..] : item.Key);

    public string FormatBriefLine(string projectRoot, WorkItem item, Outcome row)
    {
        var notes = AccountNotes.ForGroup(projectRoot, false);
        return FormatBriefWithNotes(item, row, notes);
    }

    public async Task<GamePrepareResult> PrepareAsync(GamePrepareRequest request, CancellationToken ct)
    {
        var svc = new AccountService();
        var cfg = svc.LoadConfig(request.ProjectRoot);
        GenshinPath.Require(cfg.Game);

        ScheduleSettings.AccountSelection? planSelection = null;
        if (request.SchedulePlan != null)
        {
            planSelection = request.SchedulePlan.ResolveAccounts(cfg);
            cfg.Accounts = new List<AccountConfig>(planSelection.Value.Selected);
        }

        if (request.ExplicitItems != null)
        {
            foreach (var pick in request.ExplicitItems)
            {
                var selected = cfg.Accounts.SingleOrDefault(x => string.Equals(KeyOf(x), pick.Key, StringComparison.Ordinal));
                if (selected == null || !selected.Enabled)
                    throw new InvalidOperationException("账号已移除或停用，请检查清单");
            }
        }

        var enabledAccounts = cfg.Accounts.Where(x => x.Enabled).ToList();
        var resume = request.Mode == QueueRunMode.Resume;

        if (!resume && request.SchedulePlan?.AccountIds != null && planSelection is { } sel)
        {
            if (request.SchedulePlan.AccountIds.Length == 0 || sel.HasDuplicates || sel.MissingIds.Length > 0)
                throw new InvalidOperationException("定时原神名单已变化，请重新应用");

            if (sel.DisabledIds.Length > 0)
            {
                var disabledText = string.Join("、", sel.DisabledIds);
                App.ReportEvent(new LogEvent("WARN", $"[双游] 定时原神名单中以下账号已禁用，本轮自动跳过：{disabledText}"));
                _reportWebTrace("", "跳过已禁用原神账号 · " + disabledText, true);
            }

            if (sel.UnlistedEnabledIds.Length > 0)
            {
                var unlistedText = string.Join("、", sel.UnlistedEnabledIds);
                App.ReportEvent(new LogEvent("INFO",
                    $"[双游] 定时任务使用固定原神名单，以下已启用账号未在名单内（如需包含请在定时页重新应用）：{unlistedText}"));
            }
        }

        if (enabledAccounts.Count == 0)
        {
            if (!resume && planSelection is { DisabledIds.Length: > 0 } && request.HasOtherGamesParticipating)
            {
                App.ReportEvent(new LogEvent("WARN", "[双游] 定时原神名单中的账号已全部禁用，本轮跳过原神阶段，继续执行星铁"));
                _reportWebTrace("", "定时原神账号已全部禁用 · 跳过原神，继续星铁", true);
                return GamePrepareResult.NotParticipating;
            }

            throw new InvalidOperationException(
                !resume && planSelection is { DisabledIds.Length: > 0 }
                    ? "没有可执行的账号"
                    : "请先配置并启用原神账号");
        }

        var policy = cfg.Policy;
        var items = enabledAccounts.Select(x => new WorkItem(KeyOf(x), x.Id)).ToList();
        if (policy.UseAccountOrder && policy.AccountOrder != null)
        {
            items = items.OrderBy(x => RankOf(policy.AccountOrder, x.Label)).ToList();
        }
        else if (policy.RandomizeOrder)
        {
            Random.Shared.Shuffle(CollectionsMarshal.AsSpan(items));
        }

        RunHost.EnsureModules();
        var snapshots = await Task.Run(() => svc.LoadSnapshots(request.ProjectRoot), ct).ConfigureAwait(false);
        var statuses = svc.BuildStatusList(cfg, snapshots);
        var notes = AccountNotes.ForGroup(request.ProjectRoot, false);

        var session = new GenshinRunSession(
            this,
            request.ProjectRoot,
            cfg,
            statuses,
            notes,
            _activateGenshinTabAsync,
            request.SkipInterAccountGap);

        return new GamePrepareResult(true, items, null, session);
    }

    internal static string KeyOf(AccountConfig ac) =>
        "G:" + (string.IsNullOrEmpty(ac.Uid) ? ac.Id : ac.Uid);

    private string FormatBriefWithNotes(WorkItem item, Outcome row, IReadOnlyDictionary<string, string>? notes)
    {
        var name = AccountNotes.Label(notes, item.Label);
        return FormatWebAlias(item) + name + " · " + row.State +
               (row.Seconds > 0 ? " · " + GroupReport.Duration(row.Seconds) : "");
    }

    private static int RankOf(IReadOnlyList<string> order, string id)
    {
        for (int i = 0; i < order.Count; i++)
            if (string.Equals(order[i], id, StringComparison.Ordinal)) return i;
        return int.MaxValue;
    }

    private static void ForceKillProcesses(string[] names)
    {
        foreach (var name in names)
        {
            var procs = Process.GetProcessesByName(name);
            foreach (var p in procs)
            {
                try
                {
                    App.ReportEvent(new LogEvent("WARN", $"[双游] 强制清理残留进程：{name} (PID={p.Id})"));
                    p.Kill(entireProcessTree: true);
                }
                catch (Exception ex)
                {
                    App.ReportEvent(new LogEvent("WARN", $"[双游] 强制清理进程失败：{name} (PID={p.Id}) · {ex.Message}"));
                }
                finally
                {
                    p.Dispose();
                }
            }
        }
    }

    private sealed class GenshinRunSession : IGameRunSession
    {
        private readonly GenshinGameTaskRunner _owner;
        private readonly string _root;
        private readonly AppConfig _cfg;
        private readonly IReadOnlyList<AccountStatus> _accounts;
        private readonly IReadOnlyDictionary<string, string>? _notes;
        private readonly Func<Task> _activateTabAsync;
        private readonly bool _skipGap;
        private readonly object _stopLock = new();
        private GameStopReason? _stopReason;

        public GenshinRunSession(
            GenshinGameTaskRunner owner,
            string root,
            AppConfig cfg,
            IReadOnlyList<AccountStatus> accounts,
            IReadOnlyDictionary<string, string>? notes,
            Func<Task> activateTabAsync,
            bool skipGap = false)
        {
            _owner = owner;
            _root = root;
            _cfg = cfg;
            _accounts = accounts;
            _notes = notes;
            _activateTabAsync = activateTabAsync;
            _skipGap = skipGap;
        }

        public GameDescriptor Descriptor => _owner.Descriptor;

        public TimeSpan GetInterAccountDelay(string? previousGameId, WorkItem nextItem)
        {
            if (_skipGap || !string.Equals(previousGameId, Descriptor.GameId, StringComparison.Ordinal))
                return TimeSpan.Zero;

            var min = Math.Max(0, _cfg.Policy.EffectiveGapMin);
            var max = Math.Max(min, _cfg.Policy.EffectiveGapMax);
            return TimeSpan.FromMinutes(Random.Shared.Next(min, max + 1));
        }

        public async Task<GameRunOutcome> RunAccountAsync(
            GameRunRequest request,
            IProgress<GameRunProgress> progress,
            CancellationToken ct)
        {
            lock (_stopLock) _stopReason = null;

            await _activateTabAsync().ConfigureAwait(false);

            var host = RunHost.Instance;
            bool attemptEnded = false;
            void OnProgress(RunHostProgress p)
            {
                if (Volatile.Read(ref attemptEnded)) return;
                if (!string.IsNullOrEmpty(p.StageText))
                    progress.Report(new GameRunProgress(Descriptor.GameId, request.Item.Key, p.StageText));
            }

            host.ProgressChanged += OnProgress;
            BatchReport? batch;
            try
            {
                // 仅当本次暂停尝试本身写下过登录记录时，才允许恢复重跑绕过登录间隔硬约束。
                var sameLogin = request.InterruptedLoginAt.HasValue &&
                    LoginHistoryService.Check(LoginHistoryService.Load(_root), request.Item.Label, DateTimeOffset.Now).LastAt ==
                    request.InterruptedLoginAt;

                var force = request.Mode == QueueRunMode.Force;
                var manual = request.Mode == QueueRunMode.RetryFailed;
                var opts = new BatchOptions(
                    RandomizeOrder: false,
                    GapMinutesMin: 0,
                    GapMinutesMax: 0,
                    Seed: 0,
                    IgnoreTodayState: force || sameLogin || manual || request.IsRepair || request.IsRetry,
                    MaxGapOverride: null,
                    SkipBetterGi: !request.RunBgi,
                    ForceLoginInterval: force,
                    LoginSource: request.IsScheduled ? "scheduled" : "gui",
                    RetryLogin: sameLogin
                        ? request.InterruptedLoginAt
                        : (request.IsRepair || request.IsRetry ? request.OwnLoginAt : null),
                    AccountTimeoutMinutes: request.TimeoutMinutes);

                var target = _accounts.Single(z => string.Equals(z.Id, request.Item.Label, StringComparison.Ordinal));
                batch = await host.RunBatchAsync(new[] { target }, _cfg, _root, opts).ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref attemptEnded, true);
                host.ProgressChanged -= OnProgress;
            }

            GameStopReason? stopReason;
            lock (_stopLock) stopReason = _stopReason;

            var completedCleanly = GameGate.CanContinue(batch, 1);
            if (completedCleanly)
            {
                if (request.IsScheduled)
                    CliModes.WriteLastRunBatch(batch!, AppPaths.BaseDirectory);

                var result = batch!.Reports.Single();
                var detail = QqNotifyBuilder.BuildAccountLine(
                    result,
                    request.GameOrdinal,
                    AccountNotes.ForGroup(_root, false));
                if (result.ExitDiagnostic != null)
                    detail += "\n" + result.ExitDiagnostic;

                var state = result.Result == "skipped" ? "跳过" : QqNotifyBuilder.ResultText(result.Result);
                var kind = state switch
                {
                    "成功" => GameOutcomeKind.Succeeded,
                    "部分完成" => GameOutcomeKind.Partial,
                    "跳过" => GameOutcomeKind.Skipped,
                    _ => GameOutcomeKind.Failed
                };

                return new GameRunOutcome(
                    Kind: kind,
                    StateText: state,
                    Detail: detail,
                    CompletedCleanly: true,
                    OwnLoginAt: result.LoggedInAt);
            }

            if (stopReason == GameStopReason.Pause)
            {
                var last = LoginHistoryService.Check(LoginHistoryService.Load(_root), request.Item.Label, DateTimeOffset.Now).LastAt;
                DateTimeOffset? interruptedLogin =
                    last >= request.AttemptStartedAt && last <= DateTimeOffset.Now ? last : null;
                return new GameRunOutcome(
                    Kind: GameOutcomeKind.Paused,
                    StateText: "暂停",
                    Detail: "暂停后重跑，不扣次数",
                    CompletedCleanly: false,
                    InterruptedLoginAt: interruptedLogin);
            }

            if (stopReason is GameStopReason.Skip or GameStopReason.Timeout or GameStopReason.QueueStop)
            {
                return new GameRunOutcome(
                    Kind: GameOutcomeKind.Cancelled,
                    StateText: "中止",
                    Detail: "",
                    CompletedCleanly: false);
            }

            if (batch is { Cancelled: true } or { CancelledCount: > 0 })
            {
                return new GameRunOutcome(
                    Kind: GameOutcomeKind.Cancelled,
                    StateText: "失败",
                    Detail: "",
                    CompletedCleanly: false);
            }

            return new GameRunOutcome(
                Kind: GameOutcomeKind.FatalAbort,
                StateText: "中止",
                Detail: "原神报告异常或已中止",
                CompletedCleanly: false,
                FatalAbortReason: "原神报告异常或已中止");
        }

        public Task RequestGracefulStopAsync(GameStopReason reason, CancellationToken ct = default)
        {
            lock (_stopLock) _stopReason = reason;
            RunHost.Instance.RequestStop();
            return Task.CompletedTask;
        }

        public string FormatBriefLine(WorkItem item, Outcome row) =>
            _owner.FormatBriefWithNotes(item, row, _notes);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
