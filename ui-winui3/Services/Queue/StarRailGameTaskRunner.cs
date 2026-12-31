using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using StarRailHandoff.App;

namespace GenshinMulti.App.Services;

/// <summary>
/// 星穹铁道薄适配器：实现核心多游戏契约，经 DispatcherQueue 直接委托既有 RailPanel
/// （底层仍走独立提权 pwsh / Run-AllAccounts.ps1 / StepRunner），不重写任何脚本与面板内部逻辑。
/// </summary>
internal sealed class StarRailGameTaskRunner : IGameTaskRunner
{
    private static readonly string[] AssistantProcessNames =
    {
        "m7a", "March7th Assistant", "March7th Launcher", "March7thAssistant", "March7th Updater"
    };

    private static readonly string[] AllProcessNames =
    {
        "m7a", "March7th Assistant", "March7th Launcher", "March7thAssistant", "March7th Updater", "StarRail"
    };

    private readonly DispatcherQueue _uiQueue;
    private readonly Func<string[], string, Task<RailPanel>> _mountRailPanelAsync;
    private readonly Func<Task> _activateRailTabAsync;
    private readonly Action<string> _reportHint;

    public StarRailGameTaskRunner(
        DispatcherQueue uiQueue,
        Func<string[], string, Task<RailPanel>> mountRailPanelAsync,
        Func<Task> activateRailTabAsync,
        Action<string> reportHint)
    {
        _uiQueue = uiQueue ?? throw new ArgumentNullException(nameof(uiQueue));
        _mountRailPanelAsync = mountRailPanelAsync ?? throw new ArgumentNullException(nameof(mountRailPanelAsync));
        _activateRailTabAsync = activateRailTabAsync ?? throw new ArgumentNullException(nameof(activateRailTabAsync));
        _reportHint = reportHint ?? throw new ArgumentNullException(nameof(reportHint));
    }

    public GameDescriptor Descriptor { get; } = new(
        GameId: "starrail",
        KeyPrefix: "R:",
        ShortName: "星铁",
        ReportTitle: "【崩坏：星穹铁道】",
        AlertTitle: "【星铁异常】");

    public bool IsGameOrHostBusy() => GameGate.RailOpen;

    public bool IsHelperDraining() => IsAssistantBusy();

    internal static bool IsAssistantBusy() => GameGate.Running(AssistantProcessNames);

    public Task ForceKillResidualProcessesAsync(CancellationToken ct = default) =>
        Task.Run(() => OwnedProcesses.StopKnown(AllProcessNames, _ticketDir), CancellationToken.None);

    public string FormatWebAlias(WorkItem item) =>
        "星铁" + GroupReport.Tail(item.Key.Length > 2 ? item.Key[2..] : item.Key);

    public string FormatBriefLine(string projectRoot, WorkItem item, Outcome row)
    {
        var notes = AccountNotes.ForGroup(projectRoot, true);
        return FormatBriefWithNotes(item, row, notes);
    }

    private static Dictionary<string, bool> LoadRailEnabledMap(string projectRoot)
    {
        var map = new Dictionary<string, bool>(StringComparer.Ordinal);
        var path = Path.Combine(projectRoot, "StarRail", "accounts.json");
        if (!File.Exists(path)) return map;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(fs);
            if (!doc.RootElement.TryGetProperty("accounts", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return map;
            foreach (var row in arr.EnumerateArray())
            {
                if (!row.TryGetProperty("uid", out var uidEl)) continue;
                var uid = uidEl.ToString().Trim();
                if (uid.Length == 0) continue;
                var enabled = !row.TryGetProperty("enabled", out var en) || en.ValueKind != JsonValueKind.False;
                map[uid] = enabled;
            }
        }
        catch (Exception ex)
        {
            App.ReportEvent(new LogEvent("WARN", $"[双游] 读取星铁账号启用状态失败：{ex.Message}"));
        }
        return map;
    }

    public async Task<GamePrepareResult> PrepareAsync(GamePrepareRequest request, CancellationToken ct)
    {
        var railMap = LoadRailEnabledMap(request.ProjectRoot);
        var resume = request.Mode == QueueRunMode.Resume;
        string[]? ids;

        if (request.ExplicitItems != null)
        {
            ids = request.ExplicitItems.Select(x => x.Key[2..]).ToArray();
            if (ids.Length == 0 ||
                ids.Distinct(StringComparer.Ordinal).Count() != ids.Length ||
                (request.SchedulePlan != null && ids.Except(request.SchedulePlan.RailUids, StringComparer.Ordinal).Any()))
            {
                throw new InvalidOperationException("星铁名单已变化或为空");
            }
            if (railMap.Count > 0 && ids.Any(uid => !railMap.TryGetValue(uid, out var en) || !en))
            {
                throw new InvalidOperationException("账号已移除或停用，请检查清单");
            }
        }
        else if (request.SchedulePlan != null)
        {
            var raw = request.SchedulePlan.RailUids;
            if (raw.Length == 0 || raw.Distinct(StringComparer.Ordinal).Count() != raw.Length)
                throw new InvalidOperationException("星铁名单已变化或为空");

            if (railMap.Count > 0)
            {
                var resolved = request.SchedulePlan.ResolveRailAccounts(railMap);
                if (!resume && resolved.MissingUids.Count > 0)
                    throw new InvalidOperationException("定时星铁名单已变化，请重新应用");

                if (resolved.DisabledUids.Count > 0)
                {
                    var disabledText = string.Join("、", resolved.DisabledUids);
                    App.ReportEvent(new LogEvent("WARN", $"[双游] 定时星铁名单中以下账号已禁用，本轮自动跳过：{disabledText}"));
                }

                ids = resolved.SelectedUids.ToArray();
                if (ids.Length == 0)
                {
                    if (!resume && resolved.DisabledUids.Count > 0 && request.HasOtherGamesParticipating)
                    {
                        App.ReportEvent(new LogEvent("WARN", "[双游] 定时星铁名单中的账号已全部禁用，本轮跳过星铁阶段，继续执行原神"));
                        return GamePrepareResult.NotParticipating;
                    }
                    throw new InvalidOperationException("没有可执行的星铁账号");
                }
            }
            else
            {
                ids = raw;
            }
        }
        else
        {
            throw new InvalidOperationException("星铁执行名单为空");
        }

        var taskId = request.Mode == QueueRunMode.Resume
            ? request.DayLedger.TaskId
            : request.ExplicitItems != null && request.Mode is (QueueRunMode.Normal or QueueRunMode.Force or QueueRunMode.Recovery)
                ? (string.IsNullOrWhiteSpace(request.PreferredTaskId) ? "main" : request.PreferredTaskId)
                : "main";

        var panel = await _mountRailPanelAsync(ids, taskId).ConfigureAwait(false);
        _reportHint("同步星铁账号与任务…");

        var selection = await UiDispatch.RunFuncAsync(_uiQueue, () => panel.PrepareQueueAsync(ct)).ConfigureAwait(false);
        var parts = selection.Split('|');
        if (request.Mode == QueueRunMode.Resume && parts[0] != request.DayLedger.TaskId)
            throw new InvalidOperationException("请恢复原星铁任务选择");

        var items = parts[1]
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(id => new WorkItem("R:" + id, "星铁" + GroupReport.Tail(id)))
            .ToList();

        var notes = AccountNotes.ForGroup(request.ProjectRoot, true);
        var session = new StarRailRunSession(
            this,
            _uiQueue,
            request.ProjectRoot,
            panel,
            selection,
            notes,
            _activateRailTabAsync,
            request.SkipInterAccountGap);

        return new GamePrepareResult(true, items, parts[0], session);
    }

    private string FormatBriefWithNotes(WorkItem item, Outcome row, IReadOnlyDictionary<string, string>? notes)
    {
        var uid = item.Key.Length > 2 ? item.Key[2..] : item.Key;
        var name = AccountNotes.Label(notes, uid);
        return FormatWebAlias(item) + name + " · " + row.State +
               (row.Seconds > 0 ? " · " + GroupReport.Duration(row.Seconds) : "");
    }

    private volatile string? _ticketDir;

    private sealed class StarRailRunSession : IGameRunSession
    {
        private readonly StarRailGameTaskRunner _owner;
        private readonly DispatcherQueue _uiQueue;
        private readonly string _root;
        private readonly RailPanel _panel;
        private readonly string _selection;
        private readonly IReadOnlyDictionary<string, string>? _notes;
        private readonly Func<Task> _activateTabAsync;
        private readonly bool _skipGap;
        private readonly DateTime _sessionDate;
        private readonly object _stopLock = new();
        private GameStopReason? _stopReason;
        private volatile string? _attemptId;

        public StarRailRunSession(
            StarRailGameTaskRunner owner,
            DispatcherQueue uiQueue,
            string root,
            RailPanel panel,
            string selection,
            IReadOnlyDictionary<string, string>? notes,
            Func<Task> activateTabAsync,
            bool skipGap = false)
        {
            _owner = owner;
            _uiQueue = uiQueue;
            _root = root;
            _panel = panel;
            _selection = selection;
            _notes = notes;
            _activateTabAsync = activateTabAsync;
            _skipGap = skipGap;
            _sessionDate = DateTime.Today;
        }

        public GameDescriptor Descriptor => _owner.Descriptor;

        public TimeSpan GetInterAccountDelay(string? previousGameId, WorkItem nextItem)
        {
            // 双游联跑由外层编排器统一执行账号间等待；RailPanel 队列模式固定传 0 给脚本，杜绝双重等待。
            if (_skipGap || !string.Equals(previousGameId, Descriptor.GameId, StringComparison.Ordinal))
                return TimeSpan.Zero;

            var (min, max) = StarRailState.ResolveGapRange(_root);
            if (max <= 0) return TimeSpan.Zero;
            return TimeSpan.FromMinutes(Random.Shared.Next(min, max + 1));
        }

        public string? CheckLegacySkipReason(WorkItem item, DateTime batchDate, bool isScheduled)
        {
            if (!isScheduled) return null;
            var marker = Path.Combine(_root, "out", "scheduled-rail-" + batchDate.ToString("yyyyMMdd") + ".done");
            return File.Exists(marker) ? _owner.FormatWebAlias(item) + " · 旧版今日已完成" : null;
        }

        public async Task ValidateBeforeAttemptAsync(WorkItem item, CancellationToken ct)
        {
            var latest = await UiDispatch.RunFuncAsync(_uiQueue, () => _panel.PrepareQueueAsync(ct)).ConfigureAwait(false);
            if (!string.Equals(_selection, latest, StringComparison.Ordinal))
                throw new InvalidOperationException("星铁任务选择已变化");
        }

        public async Task<GameRunOutcome> RunAccountAsync(
            GameRunRequest request,
            IProgress<GameRunProgress> progress,
            CancellationToken ct)
        {
            OwnedProcesses.BeginAttempt();
            _owner._ticketDir = null;
            _attemptId = null;
            lock (_stopLock) _stopReason = null;

            var uid = request.Item.Key.Length > 2 ? request.Item.Key[2..] : request.Item.Key;
            var force = request.Mode == QueueRunMode.Force;
            var manual = request.Mode is QueueRunMode.RetryFailed or QueueRunMode.Recovery;
            var hold = LoginHolds.Load(_root).GetValueOrDefault(request.Item.Key);
            var validating = (force || request.Mode == QueueRunMode.Recovery) && hold is { Pending: true };
            var originalCheck = force && hold is { RestoredAt: null, Candidate: null };
            if (hold is { RestoredAt: null } && !validating && !originalCheck)
                return new GameRunOutcome(GameOutcomeKind.LoginExpired, LoginHolds.Status, LoginHolds.Guidance, true);
            var idle = TimeSpan.FromMinutes(Automation.Load(_root).RailIdle);
            var loginHist = LoginHistoryService.Load(_root, out var histErr);
            var loginChk = StarRailState.CheckLoginInterval(loginHist, uid, DateTimeOffset.Now);
            var sameLogin = request.InterruptedLoginAt.HasValue && loginChk.LastAt == request.InterruptedLoginAt;
            var ignoreToday = force || sameLogin || manual || request.IsRepair || request.IsRetry;

            // 1) 若星铁独立批跑已在今日完成该账号，非强制/非重试模式自动跳过（对齐原神 DailyRunner.BuildPlan）
            if (!ignoreToday)
            {
                var doneToday = StarRailState.ReadDoneState(_root, _sessionDate.ToString("yyyyMMdd"));
                if (doneToday.Contains(uid, StringComparer.Ordinal))
                {
                    return new GameRunOutcome(
                        Kind: GameOutcomeKind.Skipped,
                        StateText: "跳过",
                        Detail: "今天已跑过",
                        CompletedCleanly: true);
                }
            }

            // 2) 同账号最小登录间隔检查（仅 Force 或本轮自有重试/暂停重跑放行）
            var retryLogin = sameLogin
                ? request.InterruptedLoginAt
                : (request.IsRepair || request.IsRetry ? request.OwnLoginAt : null);
            if (!force && !loginChk.Ok && !(histErr == null && DayRun.OwnsLogin(retryLogin, loginChk.LastAt)))
            {
                return new GameRunOutcome(
                    Kind: GameOutcomeKind.Skipped,
                    StateText: "跳过",
                    Detail: $"登录间隔不足：{loginChk.Message}",
                    CompletedCleanly: true);
            }

            await _activateTabAsync().ConfigureAwait(false);
            var loginSource = request.IsScheduled ? "scheduled" : "gui";
            await UiDispatch.RunFuncAsync(_uiQueue, async () =>
            {
                if (validating && !_panel.MatchesCandidate(uid, hold!.Candidate!))
                    throw new InvalidOperationException("候选快照与当前登记不符，请刷新账号清单");
                var launch = _panel.StartQueueAsync(uid, request.TimeoutMinutes, loginSource, validating ? hold!.Candidate : originalCheck ? "original" : null);
                _attemptId = _panel.QueueId;
                if (_attemptId is string id)
                    _owner._ticketDir = Path.Combine(_root, "StarRail", "out", "full-run-ui", id + ".ownership");
                await launch;
                return true;
            }).ConfigureAwait(false);

            // 轮询 BatchActive 直至 RailPanel 完成收尾（不传入 queue ct，由编排器 Watch + 优雅收尾超时控制）。
            var timer = Stopwatch.StartNew();
            var watch = new ActivityWatch();
            while (true)
            {
                var poll = await ReadOnUiAsync(() => (_panel.BatchActive, _panel.WebStage, _panel.ProgressText, _panel.AssistantStep))
                    .ConfigureAwait(false);
                if (!poll.BatchActive) break;

                progress.Report(new GameRunProgress(
                    GameId: Descriptor.GameId,
                    ItemKey: request.Item.Key,
                    HintText: poll.ProgressText,
                    WebStageText: poll.WebStage,
                    PersistWebTrace: true,
                    TimeoutReason: poll.AssistantStep != null && watch.Stalled(timer.Elapsed, poll.AssistantStep, idle)
                        ? $"三月七小助手 {idle.TotalMinutes} 分钟无任务进展" : null));

                await Task.Delay(400).ConfigureAwait(false);
            }

            var terminal = await ReadOnUiAsync(() => (
                _panel.QueueComplete,
                _panel.QueueFailed,
                _panel.QueueProblem,
                _panel.LastDetail,
                _panel.QueueLoginExpired,
                _panel.LastQueueLoginAt,
                _panel.QueueVerified)).ConfigureAwait(false);

            GameStopReason? stopReason;
            lock (_stopLock) stopReason = _stopReason;

            var compact = terminal.LastDetail.Split("\n\n", 2);
            var detail = compact.Last().Replace("第 1 个账号", $"第 {request.GameOrdinal} 个账号", StringComparison.Ordinal);

            if (terminal.QueueComplete)
            {
                var failed = terminal.QueueFailed > 0;
                if (failed && terminal.QueueLoginExpired && stopReason == null)
                    return new GameRunOutcome(GameOutcomeKind.LoginExpired, LoginHolds.Status, LoginHolds.Guidance, CompletedCleanly: true);
                if (stopReason == null && (validating || originalCheck))
                {
                    if (!terminal.QueueVerified) return new GameRunOutcome(GameOutcomeKind.Failed, "失败", "缺少本轮身份验证证据，仍暂停", true);
                    bool verified = validating ? LoginHolds.Verified(_root, request.Item.Key, hold!.Candidate!)
                        : LoginHolds.VerifyOriginal(_root, request.Item.Key, hold!);
                    if (!verified) return new GameRunOutcome(GameOutcomeKind.Failed, "失败", "凭证状态已变化，请检查掉线记录", true);
                }
                if (!failed)
                    StarRailState.AddDoneState(_root, _sessionDate.ToString("yyyyMMdd"), uid);
                return new GameRunOutcome(
                    Kind: failed ? GameOutcomeKind.Failed : GameOutcomeKind.Succeeded,
                    StateText: failed ? "失败" : "成功",
                    Detail: detail,
                    CompletedCleanly: true,
                    OwnLoginAt: terminal.LastQueueLoginAt);
            }

            if (stopReason == GameStopReason.Pause)
            {
                var lastAt = terminal.LastQueueLoginAt
                    ?? StarRailState.CheckLoginInterval(LoginHistoryService.Load(_root), uid, DateTimeOffset.Now).LastAt;
                DateTimeOffset? interruptedLogin =
                    lastAt >= request.AttemptStartedAt && lastAt <= DateTimeOffset.Now ? lastAt : null;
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
                    Detail: detail,
                    CompletedCleanly: false);
            }

            var abortMessage = "星铁安全中止 · " + terminal.QueueProblem;
            return new GameRunOutcome(
                Kind: GameOutcomeKind.FatalAbort,
                StateText: "中止",
                Detail: detail + "\n" + abortMessage,
                CompletedCleanly: false,
                FatalAbortReason: abortMessage,
                RecordAbortedRowBeforeThrow: true);
        }

        public async Task RequestGracefulStopAsync(GameStopReason reason, CancellationToken ct = default)
        {
            var expected = _attemptId;
            lock (_stopLock) _stopReason = reason;
            await UiDispatch.RunFuncAsync(_uiQueue, async () =>
            {
                if (!ct.IsCancellationRequested && _panel.BatchActive && expected != null && _panel.QueueId == expected)
                    await _panel.CancelQueueAsync(pause: reason == GameStopReason.Pause);
                return true;
            }).ConfigureAwait(false);
        }

        public string FormatBriefLine(WorkItem item, Outcome row) =>
            _owner.FormatBriefWithNotes(item, row, _notes);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private async Task<T> ReadOnUiAsync<T>(Func<T> getter)
        {
            T value = default!;
            await UiDispatch.RunAsync(_uiQueue, () => value = getter()).ConfigureAwait(false);
            return value;
        }
    }
}
