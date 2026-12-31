using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace GenshinMulti;

/// <summary>
/// 独立多游戏串行编排服务（无 UI 依赖）：
/// 统一承接账号筛选合并、跨零点批次状态、重试/补跑预算、单号超时与跳过/暂停/停止控制、
/// 300s 优雅收尾超时强制清理、跨游戏清场及分游戏/汇总 QQ 上报。
/// </summary>
public sealed class MultiGameQueueCoordinator
{
    /// <summary>对齐单号优雅收尾最坏耗时：PsEngine(5s) + GracefulExit(30s+180s) + BGI(60s) + 余量(25s) = 300s。</summary>
    public static readonly TimeSpan DefaultCleanupGraceTimeout = TimeSpan.FromSeconds(120);

    private static readonly string[] KnownStopReasons =
    {
        "游戏或助手未安全退出", "游戏或助手仍在运行", "登录间隔不足", "星铁小助手仍未退出",
        "账号已移除或停用", "星铁任务选择已变化", "请先退出原神", "原神报告异常或已中止",
        "星铁启动失败", "日期已变化", "计划已变更", "星铁名单已变化", "定时原神名单已变化",
        "星铁清单或任务同步超时", "有中断的队列", "星铁联跑名单已变化", "请检查星铁实例绑定",
        "请先配置并启用原神账号", "存在重复账号", "没有可执行的账号"
    };

    private readonly IReadOnlyList<IGameTaskRunner> _runners;
    private readonly IQueueRuntimeHost _host;
    private readonly TimeSpan _cleanupGraceTimeout;

    // 仅保护内存状态位、信号引用与不可变快照交换；锁内严禁 await / 文件 IO / 触发外部事件。
    private readonly object _stateLock = new();
    private QueueSnapshot _snapshot = QueueSnapshot.CreateInitial();
    private CancellationTokenSource? _stopCts;
    private TaskCompletionSource<bool>? _stopSignal;
    private TaskCompletionSource<bool>? _pauseSignal;
    private TaskCompletionSource<bool>? _skipSignal;
    private TaskCompletionSource<bool>? _resumeSignal;
    private TaskCompletionSource<bool>? _runCompletion;
    private bool _running;
    private bool _stopping;
    private bool _paused;
    private bool _pausing;
    private bool _skipRequested;
    private bool _controlsEnabled;

    public MultiGameQueueCoordinator(
        IReadOnlyList<IGameTaskRunner> runners,
        IQueueRuntimeHost host,
        TimeSpan? cleanupGraceTimeout = null)
    {
        _runners = runners ?? throw new ArgumentNullException(nameof(runners));
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _cleanupGraceTimeout = cleanupGraceTimeout ?? DefaultCleanupGraceTimeout;
    }

    public QueueSnapshot Snapshot => Volatile.Read(ref _snapshot);

    public bool IsRunning
    {
        get
        {
            lock (_stateLock) return _running;
        }
    }

    public Task WaitForIdleAsync()
    {
        lock (_stateLock)
        {
            if (!_running) return Task.CompletedTask;
            return _runCompletion?.Task ?? Task.CompletedTask;
        }
    }

    /// <summary>快照变更事件（可能在后台线程触发；UI 订阅方必须经 DispatcherQueue 投递）。</summary>
    public event Action<QueueSnapshot>? SnapshotChanged;

    public static string FormatStopReason(string reason, Func<string, string> sanitize)
    {
        if (reason.StartsWith("星铁安全中止", StringComparison.Ordinal))
            return sanitize(reason);
        foreach (var known in KnownStopReasons)
        {
            if (reason.Contains(known, StringComparison.Ordinal))
                return known + "，请在桌面端检查";
        }
        return "运行异常，请在电脑端查看本次运行日志";
    }

    /// <summary>
    /// 启动队列执行：
    /// 同步段（首个 await 前）在锁内原子完成入参预检、互斥占位与 RunId 轮换，
    /// 随后切到后台线程池执行全部 IO 与编排，不阻塞 UI 线程。
    /// </summary>
    public Task<QueueRunResult> RunAsync(QueueStartRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var isScheduled = request.SchedulePlan != null;
        if (request.SchedulePlan == null &&
            request.Mode != QueueRunMode.Resume &&
            (request.RequestedItems == null ||
             request.RequestedItems.Count == 0 ||
             request.RequestedItems.Select(x => x.Key).Distinct(StringComparer.Ordinal).Count() != request.RequestedItems.Count))
        {
            return Task.FromResult(new QueueRunResult(1, "请先选择本次账号，不会自动运行全部账号"));
        }

        if (!_host.CanStartNewQueue(isScheduled))
            return Task.FromResult(new QueueRunResult(1, "已有任务，请等待结束"));

        var batchDate = DateTime.Today;
        var startedAt = DateTime.Now;
        var source = BuildSourceLabel(request);

        CancellationTokenSource stopCts;
        TaskCompletionSource<bool> stopSignal;
        QueueSnapshot initialSnapshot;
        lock (_stateLock)
        {
            if (_running)
                return Task.FromResult(new QueueRunResult(1, "已有任务，请等待结束"));

            _running = true;
            _runCompletion = NewSignal();
            _stopping = false;
            _paused = false;
            _pausing = false;
            _skipRequested = false;
            _controlsEnabled = true;

            stopCts = new CancellationTokenSource();
            stopSignal = NewSignal();
            _stopCts = stopCts;
            _stopSignal = stopSignal;
            _pauseSignal = null;
            _skipSignal = null;
            _resumeSignal = null;

            initialSnapshot = new QueueSnapshot(
                State: QueueLifecycleState.Preparing,
                RunId: Guid.NewGuid().ToString("N"),
                Source: source,
                BatchDate: batchDate,
                CrossedMidnight: false,
                StartedAt: startedAt,
                AccountStartedAt: null,
                ActiveItemKey: "",
                ActiveGameId: "",
                CurrentBanner: "",
                PhaseLabel: "",
                StageText: "准备账号与任务",
                HintText: "准备账号与任务",
                LastResultMessage: "",
                CurrentIndex: 0,
                TotalCount: 0,
                IsPaused: false,
                IsPausing: false,
                IsSkipRequested: false,
                CanPause: false,
                CanSkip: false,
                CanStop: true,
                ActiveItems: Array.Empty<WorkItem>());
            Volatile.Write(ref _snapshot, initialSnapshot);
        }

        PublishSnapshot(initialSnapshot);
        _host.ReportWebTrace("", "准备账号与任务");

        return Task.Run(() => ExecuteQueueCoreAsync(request, batchDate, startedAt, source, stopCts, stopSignal));
    }

    public QueueControlResult RequestStop(string? expectedRunId = null)
    {
        CancellationTokenSource? cts;
        TaskCompletionSource<bool>? stopSig;
        TaskCompletionSource<bool>? resumeSig;
        QueueSnapshot next;

        lock (_stateLock)
        {
            if (!_running || _stopping)
                return new QueueControlResult(false, "队列已变化，请刷新");
            if (expectedRunId != null && !string.Equals(expectedRunId, _snapshot.RunId, StringComparison.Ordinal))
                return new QueueControlResult(false, "队列已变化，请刷新");

            _stopping = true;
            _controlsEnabled = false;
            cts = _stopCts;
            stopSig = _stopSignal;
            resumeSig = _resumeSignal;
            _pauseSignal = null;

            next = _snapshot with
            {
                State = QueueLifecycleState.Stopping,
                CanStop = false,
                CanPause = false,
                CanSkip = false,
                HintText = "正在停止，等待当前步骤收尾…"
            };
            Volatile.Write(ref _snapshot, next);
        }

        stopSig?.TrySetResult(true);
        resumeSig?.TrySetResult(true);
        try { cts?.Cancel(); } catch { /* 忽略重复取消 */ }

        PublishSnapshot(next);
        _host.ReportLog(new LogEvent("INFO", "[双游] 正在停止，等待当前步骤收尾…"));
        return new QueueControlResult(true, "已请求停止队列");
    }

    public QueueControlResult RequestSkip(string? expectedRunId = null)
    {
        TaskCompletionSource<bool>? skipSig;
        TaskCompletionSource<bool>? resumeSig = null;
        string activeKey;
        QueueSnapshot next;

        lock (_stateLock)
        {
            if (!_running || _stopping)
                return new QueueControlResult(false, "队列已变化，请刷新");
            if (expectedRunId != null && !string.Equals(expectedRunId, _snapshot.RunId, StringComparison.Ordinal))
                return new QueueControlResult(false, "队列已变化，请刷新");
            if (_pausing || _skipRequested || string.IsNullOrEmpty(_snapshot.ActiveItemKey))
                return new QueueControlResult(false, "暂无可跳过的账号");

            if (_paused)
            {
                _paused = false;
                resumeSig = _resumeSignal;
                _resumeSignal = null;
            }

            _skipRequested = true;
            skipSig = _skipSignal;
            activeKey = _snapshot.ActiveItemKey;

            next = _snapshot with
            {
                IsPaused = false,
                IsSkipRequested = true,
                CanPause = false,
                CanSkip = false,
                StageText = "已请求跳过当前账号"
            };
            Volatile.Write(ref _snapshot, next);
        }

        resumeSig?.TrySetResult(true);
        skipSig?.TrySetResult(true);
        PublishSnapshot(next);
        _host.ReportWebTrace(activeKey, "已请求跳过当前账号");
        return new QueueControlResult(true, "已请求跳过");
    }

    public QueueControlResult RequestPause(string? expectedRunId = null)
    {
        TaskCompletionSource<bool>? pauseSig = null;
        string activeKey;
        string stageText;
        string banner;
        QueueSnapshot next;

        lock (_stateLock)
        {
            if (!_running || _stopping)
                return new QueueControlResult(false, "队列已变化，请刷新");
            if (expectedRunId != null && !string.Equals(expectedRunId, _snapshot.RunId, StringComparison.Ordinal))
                return new QueueControlResult(false, "队列已变化，请刷新");
            if (!CanPauseLocked())
                return new QueueControlResult(false, _pausing ? "正在安全退出，请稍候" : "当前阶段不可暂停");
            if (_paused)
                return new QueueControlResult(true, "已暂停");

            _paused = true;
            if (_pauseSignal != null)
            {
                _pausing = true;
                _controlsEnabled = false;
                pauseSig = _pauseSignal;
            }

            activeKey = _snapshot.ActiveItemKey;
            banner = _snapshot.CurrentBanner;
            stageText = _pausing ? "正在暂停 · 等待当前账号安全退出" : "已暂停 · 等待继续";

            next = _snapshot with
            {
                State = _pausing ? QueueLifecycleState.Pausing : QueueLifecycleState.Paused,
                IsPaused = true,
                IsPausing = _pausing,
                CanPause = CanPauseLocked(),
                CanSkip = CanSkipLocked(),
                StageText = stageText,
                HintText = string.IsNullOrEmpty(banner) ? stageText : banner + " · " + stageText
            };
            Volatile.Write(ref _snapshot, next);
        }

        pauseSig?.TrySetResult(true);
        PublishSnapshot(next);
        _host.ReportWebTrace(activeKey, stageText);
        _host.ReportLog(new LogEvent("INFO", "[双游] " + next.HintText));
        return new QueueControlResult(true, next.IsPausing ? "已请求暂停当前账号" : "已暂停");
    }

    public QueueControlResult RequestResume(string? expectedRunId = null)
    {
        TaskCompletionSource<bool>? resumeSig;
        string activeKey;
        string banner;
        QueueSnapshot next;

        lock (_stateLock)
        {
            if (!_running || _stopping)
                return new QueueControlResult(false, "队列已变化，请刷新");
            if (expectedRunId != null && !string.Equals(expectedRunId, _snapshot.RunId, StringComparison.Ordinal))
                return new QueueControlResult(false, "队列已变化，请刷新");
            if (!CanPauseLocked())
                return new QueueControlResult(false, _pausing ? "正在安全退出，请稍候" : "当前阶段不可暂停");
            if (!_paused)
                return new QueueControlResult(true, "队列已继续");

            _paused = false;
            resumeSig = _resumeSignal;
            _resumeSignal = null;
            activeKey = _snapshot.ActiveItemKey;
            banner = _snapshot.CurrentBanner;

            next = _snapshot with
            {
                State = QueueLifecycleState.Running,
                IsPaused = false,
                CanPause = CanPauseLocked(),
                CanSkip = CanSkipLocked(),
                StageText = "已继续",
                HintText = string.IsNullOrEmpty(banner) ? "已继续" : banner + " · 已继续"
            };
            Volatile.Write(ref _snapshot, next);
        }

        resumeSig?.TrySetResult(true);
        PublishSnapshot(next);
        _host.ReportWebTrace(activeKey, "已继续");
        _host.ReportLog(new LogEvent("INFO", "[双游] " + next.HintText));
        return new QueueControlResult(true, "队列已继续");
    }

    public QueueControlResult TogglePause()
    {
        bool currentlyPaused;
        lock (_stateLock)
        {
            if (!CanPauseLocked())
                return new QueueControlResult(false, _pausing ? "正在安全退出，请稍候" : "当前阶段不可暂停");
            currentlyPaused = _paused;
        }
        return currentlyPaused ? RequestResume() : RequestPause();
    }

    // ── 核心编排主循环（后台线程执行）────────────────────────────────────────

    private async Task<QueueRunResult> ExecuteQueueCoreAsync(
        QueueStartRequest request,
        DateTime batchDate,
        DateTime startedAt,
        string source,
        CancellationTokenSource stopCts,
        TaskCompletionSource<bool> stopSignal)
    {
        var root = request.ProjectRoot;
        var token = stopCts.Token;
        var file = DayRun.FileName(root, batchDate);
        var resume = request.Mode == QueueRunMode.Resume;
        var recovery = request.Mode == QueueRunMode.Recovery;
        var manual = recovery || request.Mode == QueueRunMode.RetryFailed;
        var force = request.Mode == QueueRunMode.Force;
        var skipGap = request.SkipInterAccountGap;
        var plan = request.SchedulePlan;

        var sessions = new Dictionary<string, IGameRunSession>(StringComparer.Ordinal);
        DayRun? day = null;
        Automation automation = new();
        bool started = false;
        bool sentFinal = false;
        bool crossedMidnight = false;
        int code = 1;
        int power = 0;
        string summary = "";

        Trace(source);

        try
        {
            automation = Automation.Load(root);
            day = DayRun.Load(root, batchDate);

            if (plan!=null) LoginHolds.Load(root); // Before consuming the scheduled slot.
            if (day.Active && !resume)
                throw new InvalidOperationException("有中断的队列，请先在总览续跑或结束记录");
            if (resume && !day.Active)
                throw new InvalidOperationException("没有待恢复的队列");
            if (!resume && plan != null && day.Fired.Contains(plan.WindowStart))
            {
                code = 0;
                summary = "该计划今天已执行";
                return new QueueRunResult(code, summary);
            }

            await _host.PrepareUiForQueueAsync(token).ConfigureAwait(false);

            try
            {
                await _host.EnsureVaultReadyAsync(root, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            {
                throw new InvalidOperationException("无法自动解锁，请在全局设置 → 凭证库中初始化或重新授权。");
            }

            // 短期预检跨进程文件锁后立即释放，交由各游戏底层引擎自行持有，避免与 RunHost / RailPanel 自锁冲突。
            using (var lease = _host.TryAcquireGameLock(root, out var lockError))
            {
                if (lease == null) throw new InvalidOperationException(lockError);
                foreach (var runner in _runners)
                {
                    if (runner.Descriptor.GameId == "genshin" && runner.IsGameOrHostBusy())
                        throw new InvalidOperationException("请先退出原神和 BetterGI");
                }
            }

            var settings = AppSettingsService.Load(root, out var readError).Schedule;
            if (readError != null) throw new InvalidOperationException(readError);

            if (resume)
            {
                recovery = day.Recovery;
                manual = day.Manual || recovery;
                force = day.Force;
                skipGap = day.SkipGap;
            }
            if (resume && day.Scheduled)
            {
                plan = automation.Plans(settings).FirstOrDefault(x => x.WindowStart == day.Slot && settings.Enabled)
                    ?? throw new InvalidOperationException("原定时计划已移除");
            }

            bool scheduled = plan != null;
            void CheckPlan()
            {
                token.ThrowIfCancellationRequested();
                if (!scheduled) return;
                var latest = AppSettingsService.Load(root, out var err).Schedule;
                if (err != null || !latest.Enabled ||
                    !Automation.Load(root).Plans(latest).Any(x => JsonSerializer.Serialize(x) == JsonSerializer.Serialize(plan)))
                {
                    throw new InvalidOperationException("计划已变更，停止后续任务");
                }
            }

            CheckPlan();

            var saved = resume ? day.Items : request.RequestedItems;
            if (request.FromWeb && (force || recovery))
                throw new InvalidOperationException("强制执行和凭证验证只能在桌面恢复");
            if (recovery && (request.FromWeb || scheduled || saved?.Count != 1))
                throw new InvalidOperationException("登录验证仅允许桌面单账号操作");
            if (!recovery && manual && saved!.Any(x => day.Rows.GetValueOrDefault(x.Key)?.Failed != true))
                throw new InvalidOperationException("补跑名单已变化，请重新选择");
            if (saved is { Count: 0 })
            {
                code = 0;
                summary = "今天没有要补跑的账号";
                return new QueueRunResult(code, summary);
            }

            // 1) 按游戏分发准备与账号筛选
            var candidateRunners = ResolveParticipatingRunners(saved, plan);
            var preparedItems = new List<WorkItem>();
            string primaryTaskId = "";

            foreach (var runner in candidateRunners)
            {
                var explicitForGame = saved?.Where(x => runner.OwnsKey(x.Key)).ToList();
                var prepReq = new GamePrepareRequest(
                    ProjectRoot: root,
                    Mode: resume ? QueueRunMode.Resume : request.Mode,
                    SchedulePlan: plan,
                    ExplicitItems: explicitForGame,
                    Automation: automation,
                    DayLedger: day,
                    IsScheduled: scheduled,
                    HasOtherGamesParticipating: candidateRunners.Count > 1,
                    PreferredTaskId: resume ? day.TaskId : request.PreferredStarRailTaskId,
                    SkipInterAccountGap: skipGap);

                var prep = await runner.PrepareAsync(prepReq, token).ConfigureAwait(false);
                if (!prep.Participating)
                    continue;

                if (prep.Session != null)
                    sessions[runner.Descriptor.GameId] = prep.Session;
                if (!string.IsNullOrEmpty(prep.TaskId))
                    primaryTaskId = prep.TaskId;
                preparedItems.AddRange(prep.Items);
            }

            // 2) 多游戏全局排序、排除过滤与显式名单严格对齐
            var gameOrder = BuildGamePrefixOrder(plan, request.PreferredGamePrefixes);
            int PrefixRank(string key)
            {
                var prefix = WorkItem.KeyPrefixOf(key);
                for (int i = 0; i < gameOrder.Count; i++)
                {
                    if (string.Equals(gameOrder[i], prefix, StringComparison.Ordinal))
                        return i;
                }
                return int.MaxValue;
            }
            int OrderRank(IReadOnlyList<string> list, string key)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (string.Equals(list[i], key, StringComparison.Ordinal))
                        return i;
                }
                return int.MaxValue;
            }

            var items = preparedItems
                .Where(x => !scheduled || !automation.Excluded.Contains(x.Key))
                .OrderBy(x => PrefixRank(x.Key))
                .ThenBy(x => OrderRank(automation.Order, x.Key))
                .ToList();

            if (items.Select(x => x.Key).Distinct(StringComparer.Ordinal).Count() != items.Count)
                throw new InvalidOperationException("存在重复账号");

            if (saved != null)
            {
                items = saved.Select(x =>
                    items.SingleOrDefault(y => string.Equals(y.Key, x.Key, StringComparison.Ordinal))
                    ?? throw new InvalidOperationException("账号已移除或停用，请检查清单")).ToList();

                if (!items.Select(x => x.Key).SequenceEqual(saved.Select(x => x.Key), StringComparer.Ordinal))
                    throw new InvalidOperationException("执行名单与勾选不符，已阻止启动");
            }

            if (items.Count == 0)
                throw new InvalidOperationException("没有可执行的账号");

            // 3) 初始化/恢复当日账本（DayRun）
            if (!resume)
            {
                day.Items = items;
                day.Track(source, false);
                day.Manual = manual;
                day.Recovery = recovery;
                day.VerificationKeys = force && !request.FromWeb && !scheduled && saved!=null
                    ? items.Where(x=>LoginHolds.Held(root,x.Key)).Select(x=>x.Key).ToList() : new();
                day.Force = force;
                day.SkipGap = skipGap;
                day.Scheduled = scheduled;
                day.Slot = plan?.WindowStart ?? "";
                day.TaskId = primaryTaskId;
                day.RunBgi = plan?.RunBgi != false;
                if (scheduled) { LoginHolds.CheckSchedule(root,items.Select(i=>i.Key)); day.Fired.Add(day.Slot); }

                foreach (var x in items)
                {
                    if (!force && !manual && day.Rows.TryGetValue(x.Key, out var done) && done.State == "成功")
                        continue;

                    var runner = ResolveRunner(x.Key);
                    var session = sessions.GetValueOrDefault(runner.Descriptor.GameId);
                    var legacySkip = session?.CheckLegacySkipReason(x, batchDate, scheduled);
                    if (!string.IsNullOrEmpty(legacySkip))
                    {
                        var old = day.Rows[x.Key] = day.Rows.GetValueOrDefault(x.Key)?.Next() ?? new Outcome();
                        old.State = "跳过";
                        old.Detail = legacySkip;
                        old.Record(day, "旧版", DateTime.Now);
                        continue;
                    }

                    day.Rows[x.Key] = day.Rows.GetValueOrDefault(x.Key)?.Next() ?? new Outcome();
                }
            }
            else
            {
                foreach (var (key,row) in day.Rows.Where(y => y.Value.State == "运行中"))
                {
                    row.State = "中止";
                    row.Detail = "上次中断，结果未确认";
                    row.Record(day, "意外中断", row.Began == default ? row.Updated : row.Began);
                    row.State = "等待";
                    if(day.Recovery || day.VerificationSpent(key,row,false)){row.Blocked=true;row.State="失败";row.Detail="验证已中断，请人工确认";}
                    else if(row.Repairs>0) row.State="失败";
                    else row.Attempts = Math.Max(0, row.Attempts - 1);
                }
                day.Track(source, true);
            }

            day.Active = true;
            Automation.Save(file, day);
            started = true;

            UpdateSnapshot(s => s with
            {
                State = QueueLifecycleState.Running,
                TotalCount = items.Count,
                ActiveItems = items.AsReadOnly()
            });
            Trace($"本轮共 {items.Count} 个账号");

            if (items.All(x => day.Rows[x.Key].State is "成功" or "跳过"))
            {
                code = 0;
                summary = "今天已完成，未重复执行";
                return new QueueRunResult(code, summary);
            }

            var gameSequence = string.Join(" → ",
                items.Select(x => ResolveRunner(x.Key).Descriptor.ShortName).Distinct(StringComparer.Ordinal));
            await _host.NotifyQqAsync(
                QqNotifyCategory.QueueStart,
                $"【开始】{source} · {items.Count} 个账号 · {gameSequence}",
                token).ConfigureAwait(false);

            int GameOrdinalOf(WorkItem item, IGameTaskRunner runner) =>
                items.Where(x => runner.OwnsKey(x.Key)).ToList().IndexOf(item) + 1;

            string? previousGameId = null;
            int launched = 0;

            // 4) 主循环：常规轮 + 失败补跑轮
            foreach (bool repair in new[] { false, true })
            {
                if (repair && (!automation.Makeup || manual)) break;

                for (int itemIdx = 0; itemIdx < items.Count; itemIdx++)
                {
                    var x = items[itemIdx];
                    var runner = ResolveRunner(x.Key);
                    var session = sessions[runner.Descriptor.GameId];
                    var alias = runner.FormatWebAlias(x);
                    var row = day.Rows[x.Key];
                    var hold = LoginHolds.Load(root).GetValueOrDefault(x.Key);
                    if (day.VerificationSpent(x.Key,row,repair)) continue;
                    if (recovery && hold is not { Pending:true })
                        throw new InvalidOperationException("凭证未登记或状态已变化，请刷新");
                    bool explicitCheck = force && !resume && !request.FromWeb && !scheduled && saved!=null &&
                        hold is {RestoredAt:null} && (hold.Pending || hold.Candidate==null);
                    if (repair && explicitCheck) continue;
                    if (!recovery && row.State != "成功" && hold is {RestoredAt:null} && !explicitCheck)
                        {
                            if (!row.Blocked || row.State != LoginHolds.Status)
                            {
                                row.Blocked = true;
                                row.State = LoginHolds.Status;
                                row.Detail = LoginHolds.Guidance;
                                row.Updated = DateTime.Now;
                                Automation.Save(file, day);
                                Trace(alias + " · 待手动登录，跳过", x.Key);
                            }
                            continue;
                        }
                        var limit = DayRun.Budget(automation, repair, manual);

                    while (DayRun.Eligible(row, repair, limit))
                    {
                        var phase = repair ? "补跑 1/1" : row.Attempts > 0 ? $"重试 {row.Attempts}/{automation.Retries}" : "首次执行";
                        var banner = $"{itemIdx + 1}/{items.Count} · {x.Label} · " +
                                     (repair ? "补跑 1/1" : row.Attempts > 0 ? $"重试 {row.Attempts}/{automation.Retries}" : "执行");

                        BeginAttemptSnapshot(x.Key, runner.Descriptor.GameId, banner, phase, itemIdx + 1);
                        Trace(alias + " · " + phase, x.Key);
                        ShowHint(banner);

                        // 账号间隔与重试冷却（跳过账号间隔时跳过常规等待，保留重试/补跑 15s 安全冷却）
                        var delay = skipGap ? TimeSpan.Zero : session.GetInterAccountDelay(previousGameId, x);
                        if ((row.Attempts > 0 || repair) && delay < TimeSpan.FromSeconds(15))
                            delay = TimeSpan.FromSeconds(15);

                        if (delay > TimeSpan.Zero)
                        {
                            var until = DateTime.Now + delay;
                            if (until > DateTime.Now)
                            {
                                UpdateSnapshot(s => s with { State = QueueLifecycleState.WaitingGap });
                                Trace($"账号间隔 · 等待至 {until:HH:mm:ss}", x.Key);
                            }
                            while (DateTime.Now < until && !IsSkipRequested())
                            {
                                await WaitReadyAsync(token).ConfigureAwait(false);
                                UpdateHintOnly($"{banner} · 等待至 {until:HH:mm:ss}");
                                await Task.Delay(500, token).ConfigureAwait(false);
                            }
                            UpdateSnapshot(s => s with { State = QueueLifecycleState.Running });
                        }

                        var minutes = automation.MinutesFor(x.Key);
                        DateTimeOffset? interruptedLogin = null;
                        bool restarting = false;

                        // 仅重入当前这一次尝试（用户暂停后恢复不消耗重试与补跑额度）
                        while (true)
                        {
                            await WaitReadyAsync(token).ConfigureAwait(false);
                            if (!IsSkipRequested())
                                await session.ValidateBeforeAttemptAsync(x, token).ConfigureAwait(false);
                            await WaitReadyAsync(token).ConfigureAwait(false);
                            CheckPlan();

                            if (!crossedMidnight && DateTime.Today != batchDate)
                            {
                                crossedMidnight = true;
                                UpdateSnapshot(s => s with { CrossedMidnight = true });
                                _host.ReportLog(new LogEvent("INFO",
                                    $"[双游] 运行已跨零点（批次日期 {batchDate:yyyy-MM-dd} → 当前 {DateTime.Today:yyyy-MM-dd}），沿用批次日期 {batchDate:yyyy-MM-dd} 继续剩余账号"));
                                Trace($"已跨零点 · 沿用批次日期 {batchDate:yyyy-MM-dd} 继续剩余账号", x.Key);
                            }

                            if (IsSkipRequested())
                            {
                                row.State = "跳过";
                                row.Detail = "手动跳过";
                                row.Record(day, phase, DateTime.Now);
                                Automation.Save(file, day);
                                Trace(alias + " · 手动跳过", x.Key);
                                ClearActiveKeySnapshot();
                                break;
                            }

                            if (AnyRunnerHardBusy())
                                throw new InvalidOperationException("游戏或助手仍在运行，停止队列");

                            var drainingRunner = _runners.FirstOrDefault(r => r.IsHelperDraining());
                            if (drainingRunner != null)
                            {
                                Trace($"等待{drainingRunner.Descriptor.ShortName}小助手安全退出", x.Key);
                                await ClearAllGamesAsync(token).ConfigureAwait(false);
                                await WaitReadyAsync(token).ConfigureAwait(false);
                                CheckPlan();
                                if (IsSkipRequested()) continue;
                            }

                            var began = DateTimeOffset.Now;
                            if (restarting)
                            {
                                phase = "暂停后重跑";
                                RotateRunIdForPauseRestart(began.LocalDateTime, phase);
                            }
                            else
                            {
                                UpdateSnapshot(s => s with { AccountStartedAt = began.LocalDateTime });
                            }

                            Trace(alias + (restarting ? " · 暂停后重跑" : " · 启动中"), x.Key);

                            if(explicitCheck && !day.VerificationKeys.Contains(x.Key)) day.VerificationKeys.Add(x.Key);
                            var prior = row;
                            row = day.Rows[x.Key] = row.Copy();
                            bool interrupted = false;
                            bool timed = false;
                            bool cleanupTimedOut = false;
                            bool singleAccountCancelled = false;
                            bool forceCleaned = false;
                            Task<GameRunOutcome>? activeAccountTask = null;
                            Task? stopping=null;
                            async Task RequestStop(GameStopReason reason)
                            {
                                try {
                                    await BoundedStop(ct=>session.RequestGracefulStopAsync(reason,ct),
                                        TimeSpan.FromSeconds(30),work=>stopping=work).ConfigureAwait(false);
                                }
                                catch(Exception ex) when(ex is TimeoutException or OperationCanceledException) {
                                    Trace("停止请求未按时返回，仍保留正常收尾时间", x.Key);
                                }
                            }
                            async Task ConfirmStopped()
                            {
                                if(stopping==null) return;
                                try { await stopping.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                                catch(OperationCanceledException) when(stopping.IsCompleted) {}
                                catch(TimeoutException) when(stopping.IsFaulted) {
                                    if(runner.IsBusyOrResidualRunning() && !forceCleaned){
                                        await runner.ForceKillResidualProcessesAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                                        forceCleaned=true;
                                    }
                                    await ClearAllGamesAsync(token).ConfigureAwait(false);
                                }
                                catch(Exception ex){throw new InvalidOperationException("停止操作未安全结束，禁止切号",ex);}
                            }

                            var pauseSig = NewSignal();
                            var skipSig = NewSignal();
                            lock (_stateLock)
                            {
                                _pauseSignal = pauseSig;
                                _skipSignal = skipSig;
                                _controlsEnabled = true;
                            }
                            RefreshControlFlags();

                            DayRun.Begin(row, repair);
                            Automation.Save(file, day);

                            var deadline = DateTime.UtcNow.AddMinutes(minutes);
                            previousGameId = runner.Descriptor.GameId;
                            launched++;

                            var runReq = new GameRunRequest(
                                Item: x,
                                GameOrdinal: GameOrdinalOf(x, runner),
                                QueueIndex: itemIdx + 1,
                                QueueTotal: items.Count,
                                TimeoutMinutes: minutes,
                                Mode: recovery ? QueueRunMode.Recovery : resume ? (manual ? QueueRunMode.RetryFailed : force ? QueueRunMode.Force : QueueRunMode.Normal) : request.Mode,
                                IsScheduled: scheduled,
                                IsRepair: repair,
                                IsRetry: row.Attempts > 1,
                                IsPauseRestart: restarting,
                                RunBgi: day.RunBgi,
                                PhaseLabel: phase,
                                AttemptStartedAt: began,
                                OwnLoginAt: row.OwnLogin,
                                InterruptedLoginAt: interruptedLogin);

                            string? stageTimeout = null;
                            var progressSink = new InlineProgress<GameRunProgress>(p =>
                            {
                                if (p.TimeoutReason != null) Interlocked.CompareExchange(ref stageTimeout, p.TimeoutReason, null);
                                if (!string.IsNullOrEmpty(p.WebStageText))
                                    Trace(p.WebStageText, p.ItemKey, p.PersistWebTrace);
                                if (!string.IsNullOrEmpty(p.HintText))
                                    UpdateHintOnly($"{banner} · {p.HintText}");
                            });

                            GameRunOutcome? outcome = null;
                            try
                            {
                                activeAccountTask = session.RunAccountAsync(runReq, progressSink, token);

                                // Watchdog 循环：实时响应 队列停止 / 暂停 / 跳过 / 单号超时
                                while (!activeAccountTask.IsCompleted)
                                {
                                    await Task.WhenAny(
                                        activeAccountTask,
                                        stopSignal.Task,
                                        pauseSig.Task,
                                        skipSig.Task,
                                        Task.Delay(500)).ConfigureAwait(false);

                                    if (token.IsCancellationRequested)
                                    {
                                        DisablePauseSignal();
                                        await RequestStop(GameStopReason.QueueStop).ConfigureAwait(false);
                                        try
                                        {
                                            await activeAccountTask.WaitAsync(_cleanupGraceTimeout).ConfigureAwait(false);
                                        }
                                        catch (TimeoutException)
                                        {
                                            _host.ReportLog(new LogEvent("WARN",
                                                $"[双游] 队列停止后等待 {alias} 收尾超时（{(int)_cleanupGraceTimeout.TotalSeconds}s），执行强制进程清理"));
                                            await runner.ForceKillResidualProcessesAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                                            await ObserveAndWaitAfterForceKillAsync(activeAccountTask).ConfigureAwait(false);
                                        }
                                        catch (OperationCanceledException) { }
                                        await ConfirmStopped().ConfigureAwait(false);
                                        token.ThrowIfCancellationRequested();
                                        break;
                                    }

                                    if (pauseSig.Task.IsCompleted && !activeAccountTask.IsCompleted)
                                    {
                                        interrupted = true;
                                        await RequestStop(GameStopReason.Pause).ConfigureAwait(false);
                                            await activeAccountTask.WaitAsync(_cleanupGraceTimeout).ConfigureAwait(false);
                                        break;
                                    }

                                    if (activeAccountTask.IsCompleted)
                                        break;

                                    var skipNow = IsSkipRequested();
                                    if (DateTime.UtcNow >= deadline || skipNow || Volatile.Read(ref stageTimeout) != null)
                                    {
                                        DisablePauseSignal();
                                        timed = !skipNow;
                                        ShowHint(banner + (timed ? " · 超时，等待安全收尾" : " · 正在跳过"));
                                        await RequestStop( timed ? GameStopReason.Timeout : GameStopReason.Skip).ConfigureAwait(false);
                                        await activeAccountTask.WaitAsync(_cleanupGraceTimeout).ConfigureAwait(false);
                                        break;
                                    }
                                }

                                outcome = await activeAccountTask.ConfigureAwait(false);
                                token.ThrowIfCancellationRequested();

                                // 竞态处理：若账号在暂停信号生效前已干净完成，保留结果而不重跑
                                if (outcome.CompletedCleanly)
                                    interrupted = false;

                                if (interrupted && outcome.InterruptedLoginAt.HasValue)
                                    interruptedLogin = outcome.InterruptedLoginAt;

                                if (!interrupted && !timed && !IsSkipRequested())
                                {
                                    if (outcome.Kind == GameOutcomeKind.Cancelled)
                                    {
                                        singleAccountCancelled = true;
                                        _host.ReportLog(new LogEvent("WARN",
                                            $"[双游] {alias} 单号执行被取消，检查残留进程并继续后续账号"));
                                    }
                                    else if (outcome.Kind == GameOutcomeKind.FatalAbort)
                                    {
                                        if (outcome.RecordAbortedRowBeforeThrow)
                                        {
                                            row.State = "中止";
                                            row.Detail = outcome.Detail;
                                            row.Record(day, phase, DateTime.Now);
                                        }
                                        throw new InvalidOperationException(outcome.FatalAbortReason ?? outcome.Detail);
                                    }
                                    else
                                    {
                                        if (outcome.OwnLoginAt.HasValue) row.OwnLogin = outcome.OwnLoginAt;
                                        row.State = outcome.StateText;
                                        row.Detail = outcome.Detail;
                                        if (row.Failed && row.Detail?.Contains("每日奖励 未领取") == true)
                                        {
                                            row.Detail = string.Join("\n", row.Detail.Split('\n')
                                                .Where(line => !(line.StartsWith("游戏提前退出") && line.Contains("退出码 0 ("))));
                                        }
                                    }
                                }
                            }
                            catch (TimeoutException)
                            {
                                cleanupTimedOut = true;
                                interrupted = false;
                                _host.ReportLog(new LogEvent("WARN",
                                    $"[双游] {alias} 停止请求或优雅收尾超时，执行清理并复核残留"));
                                ShowHint(banner + " · 收尾超时，正在强制清理进程…");
                                await runner.ForceKillResidualProcessesAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                                forceCleaned = true;
                                if (activeAccountTask != null)
                                    await ObserveAndWaitAfterForceKillAsync(activeAccountTask).ConfigureAwait(false);
                                token.ThrowIfCancellationRequested();
                            }
                            catch (OperationCanceledException) when (!token.IsCancellationRequested)
                            {
                                singleAccountCancelled = true;
                                interrupted = false;
                                _host.ReportLog(new LogEvent("WARN",
                                    $"[双游] {alias} 单号执行被取消，检查残留进程并继续后续账号"));
                                if (activeAccountTask != null)
                                    await ObserveAndWaitAfterForceKillAsync(activeAccountTask).ConfigureAwait(false);
                            }
                            finally
                            {
                                lock (_stateLock)
                                {
                                    _pauseSignal = null;
                                    _skipSignal = null;
                                }
                            }

                            await ConfirmStopped().ConfigureAwait(false);
                            if ((interrupted || singleAccountCancelled || timed || cleanupTimedOut || IsSkipRequested()) && (explicitCheck || recovery || day.VerificationSpent(x.Key,row,false)))
                            {
                                interrupted=false;
                                row.State="失败";
                                row.Blocked=true;
                                row.Detail="凭证验证被暂停，禁止自动重跑，请人工确认";
                                await ClearAllGamesAsync(token).ConfigureAwait(false);
                            }
                            if (interrupted)
                            {
                                row.State = "暂停";
                                row.Detail = "暂停后重跑，不扣次数";
                                row.Record(day, phase, DateTime.Now);
                                prior.RunSeconds = row.RunSeconds;
                                prior.Seconds = row.Seconds;
                                row = day.Rows[x.Key] = prior;
                                UpdateSnapshot(s => s with { AccountStartedAt = null });
                                Automation.Save(file, day);

                                await DrainPauseAsync(banner, token).ConfigureAwait(false);
                                restarting = true;
                                continue;
                            }

                            // 完成赢了暂停竞态：保留本次结果，将暂停态延续到下一个账号之前
                            bool finishWonPauseRace;
                            lock (_stateLock)
                            {
                                finishWonPauseRace = _pausing;
                                if (_pausing) _pausing = false;
                                _controlsEnabled = false;
                            }
                            if (finishWonPauseRace)
                            {
                                UpdateSnapshot(s => s with
                                {
                                    State = QueueLifecycleState.Paused,
                                    IsPausing = false,
                                    ActiveItemKey = "",
                                    CanPause = false,
                                    CanSkip = false,
                                    StageText = "当前账号已结束，后续任务已暂停"
                                });
                                Trace("当前账号已结束，后续任务已暂停", x.Key);
                            }
                            else
                            {
                                ClearActiveKeySnapshot();
                            }

                            var skipEnd = IsSkipRequested();
                            if (skipEnd || timed || cleanupTimedOut || singleAccountCancelled)
                            {
                                if (skipEnd)
                                {
                                    row.State = "跳过";
                                    row.Detail = alias + (cleanupTimedOut
                                        ? " · 手动跳过（优雅收尾超时，已强制清理进程）"
                                        : " · 手动跳过");
                                }
                                else if (timed || cleanupTimedOut)
                                {
                                    row.State = "超时";
                                    row.Detail = alias + (cleanupTimedOut
                                        ? $" · 超过 {minutes} 分钟且优雅收尾超时，已强制清理进程"
                                        : $" · 超过 {minutes} 分钟，已请求停止");
                                }
                                else
                                {
                                    row.State = "失败";
                                    row.Detail = alias + " · 单号已取消，继续后续账号";
                                }
                            }

                            if (timed && !skipEnd && stageTimeout != null)
                                row.Detail = alias + " · " + stageTimeout + (cleanupTimedOut ? "，已强制清理" : "");
                            bool notify = true;
                            if (row.State == LoginHolds.Status)
                            {
                                row.Blocked = true;
                                try { notify = outcome?.ExpiryAlertNeeded ?? LoginHolds.MarkExpired(root, x.Key); }
                                catch (Exception) { Trace("掉线记录写入失败，本轮仍跳过，请检查目录权限", x.Key); }
                            }
                            row.Updated = DateTime.Now;
                            row.Record(day, phase, DateTime.Now);
                            UpdateSnapshot(s => s with { AccountStartedAt = null, ActiveItemKey = "" });
                            Trace(WithFailureReason(alias + " · " + row.State, row), x.Key);
                            Automation.Save(file, day);

                            if (row.Failed && notify)
                            {
                                try
                                {
                                    var brief = session.FormatBriefLine(x, row);
                                    await _host.NotifyQqAsync(
                                        QqNotifyCategory.FailureAlert,
                                        runner.Descriptor.AlertTitle + brief + " · " + phase + "\n原因 · " + FailureReason(_host.SanitizeDetail(row.Detail ?? "")),
                                        token).ConfigureAwait(false);
                                }
                                catch (Exception) when (row.State == LoginHolds.Status && !token.IsCancellationRequested)
                                {
                                    Trace("掉线提醒未发送，继续队列", x.Key);
                                }
                            }

                            if ((skipEnd || timed || cleanupTimedOut || singleAccountCancelled) && !forceCleaned)
                            {
                                if (runner.IsBusyOrResidualRunning())
                                {
                                    _host.ReportLog(new LogEvent("WARN",
                                        $"[双游] {alias} 优雅收尾后仍有残留进程，执行强制清理以保障后续账号继续执行"));
                                    await runner.ForceKillResidualProcessesAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                                    forceCleaned = true;
                                }
                            }

                            await ClearAllGamesAsync(token).ConfigureAwait(false);
                            break;
                        }

                        SetControlsEnabled(false);
                        if (!row.Failed || repair || manual || row.Blocked || explicitCheck) break;
                    }
                }
            }

            // 5) 分游戏报告与最终汇总
            summary = day.Totals(items);
            string FormatDetailBlock(WorkItem item)
            {
                var entry = day.Rows[item.Key];
                var r = ResolveRunner(item.Key);
                var brief = sessions.TryGetValue(r.Descriptor.GameId, out var s)
                    ? s.FormatBriefLine(item, entry)
                    : r.FormatBriefLine(root, item, entry);
                var elapsed = GroupReport.Duration(entry.Seconds);
                return (entry.State is "超时" or "跳过" ? brief + "\n" : "") +
                       entry.Detail + "\n本轮累计 " + (elapsed.Length > 0 ? elapsed : "不足 1 秒") +
                       $" · 尝试 {entry.Attempts} 次 · 补跑 {entry.Repairs} 次";
            }

            string FormatBriefForItem(WorkItem item)
            {
                var r = ResolveRunner(item.Key);
                var entry = day.Rows[item.Key];
                var brief = sessions.TryGetValue(r.Descriptor.GameId, out var s)
                    ? s.FormatBriefLine(item, entry)
                    : r.FormatBriefLine(root, item, entry);
                return WithFailureReason(brief, entry);
            }

            foreach (var group in items.GroupBy(x => ResolveRunner(x.Key).Descriptor.GameId))
            {
                try
                {
                    var desc = ResolveRunner(group.First().Key).Descriptor;
                    var header = desc.ReportTitle + day.Totals(group) + "\n" + GroupReport.Window(startedAt, DateTime.Now);
                    var blocks = group
                        .Where(x => automation.Details || day.Rows[x.Key].Failed)
                        .OrderByDescending(x => day.Rows[x.Key].Failed)
                        .Select(FormatDetailBlock).ToList();
                    await _host.NotifyQqAsync(QqNotifyCategory.PerGameReport, GroupReport.Join(header, blocks), token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { _host.ReportLog(new LogEvent("WARN", $"[双游] 收尾通知异常（已隔离）：{ex.Message}")); }
            }

            try
            {
                var perGameTotals = string.Join("\n",
                    items.GroupBy(x => ResolveRunner(x.Key).Descriptor.GameId)
                         .Select(g => ResolveRunner(g.First().Key).Descriptor.ShortName + " " + day.Totals(g)));
                var summaryHeader = "【队列结束】" + source + "\n" + summary + "\n" +
                                    GroupReport.Window(startedAt, DateTime.Now) + "\n" + perGameTotals;
                var summaryBlocks = items
                    .Where(x => automation.Details || day.Rows[x.Key].Failed)
                    .OrderByDescending(x => day.Rows[x.Key].Failed)
                    .Select(FormatBriefForItem).ToList();
                await _host.NotifyQqAsync(QqNotifyCategory.DualQueueSummary, GroupReport.Join(summaryHeader, summaryBlocks), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { _host.ReportLog(new LogEvent("WARN", $"[双游] 收尾通知异常（已隔离）：{ex.Message}")); }

            sentFinal = true;
            token.ThrowIfCancellationRequested();
            code = items.Any(x => day.Rows[x.Key].State is not ("成功" or "跳过")) ? 2 : 0;

            if (code == 0 && launched > 0 && items.All(x => day.Rows[x.Key].State == "成功") &&
                automation.After != 0 && request.Mode == QueueRunMode.Normal)
            {
                day.Active = false;
                Automation.Save(file, day);
                UpdateSnapshot(s => s with { State = QueueLifecycleState.PostActionCountdown });
                await _host.RunPostActionCountdownAsync(automation.After, UpdateHintOnly, token).ConfigureAwait(false);
                power = automation.After;
            }
        }
        catch (OperationCanceledException)
        {
            summary = "队列已停止";
            code = 3;
        }
        catch (Exception ex)
        {
            summary = ex.Message;
            code = 1;
            _host.ReportLog(new LogEvent("WARN", "[双游] 队列异常 · " + _host.SanitizeDetail(summary)));
        }
        finally
        {
            try
            {
                var lastPhase = Snapshot.PhaseLabel;
                if (started && day != null)
                {
                    foreach (var row in day.Rows.Values.Where(y => y.State == "运行中"))
                    {
                        row.State = "中止";
                        row.Detail = code == 3 ? "用户停止" : FormatStopReason(summary, _host.SanitizeDetail);
                        row.Record(day, lastPhase, DateTime.Now);
                    }
                    foreach (var row in day.Rows.Values.Where(y => y.State == "等待" && y.History.Count > 0))
                    {
                        var prev = row.History.LastOrDefault(v => v.State is "失败" or "部分完成" or "超时" or "成功");
                        if (prev != null)
                        {
                            row.State = prev.State;
                            row.Detail = "本轮未执行，上次结果 · " + prev.Detail;
                            row.Updated = prev.Start;
                        }
                    }
                    day.Active = false;
                    try { Automation.Save(file, day); }
                    catch { summary += " · 无法保存进度"; code = 1; }

                    if (!sentFinal && (code is 1 or 3))
                    {
                        try
                        {
                            var reason = code == 3 ? "用户停止" : FormatStopReason(summary, _host.SanitizeDetail);
                            var title = "【队列中止 · 最终汇总】" + source + "\n" + reason + "\n" +
                                        day.Totals(day.Items) + "\n" + GroupReport.Window(startedAt, DateTime.Now);
                            var blocks = day.Items
                                .Where(x => automation.Details || (day.Rows.TryGetValue(x.Key, out var r) && r.State != "成功"))
                                .Select(x =>
                                {
                                    var runner = TryResolveRunner(x.Key);
                                    var entry = day.Rows.GetValueOrDefault(x.Key) ?? new Outcome();
                                    if (runner != null)
                                    {
                                        var brief = sessions.TryGetValue(runner.Descriptor.GameId, out var s)
                                            ? s.FormatBriefLine(x, entry)
                                            : runner.FormatBriefLine(root, x, entry);
                                        return WithFailureReason(brief, entry);
                                    }
                                    return x.Label + " · " + entry.State;
                                })
                                .ToList();
                            await _host.NotifyQqAsync(
                                QqNotifyCategoryInfo.ForQueueAbort(code),
                                GroupReport.Join(title, blocks),
                                CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception ex) { _host.ReportLog(new LogEvent("WARN", $"[双游] 中止汇总通知异常（已隔离）：{ex.Message}")); }
                    }
                }

                if (!started && (code is 1 or 3))
                {
                    try
                    {
                        var reason = code == 3 ? "用户停止" : FormatStopReason(summary, _host.SanitizeDetail);
                        await _host.NotifyQqAsync(
                            QqNotifyCategoryInfo.ForQueueAbort(code),
                            "【队列未启动】" + source + "\n" + reason,
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex) { _host.ReportLog(new LogEvent("WARN", $"[双游] 未启动中止通知异常（已隔离）：{ex.Message}")); }
                }
            }
            finally
            {
                foreach (var session in sessions.Values)
                {
                    try { await session.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception ex)
                    {
                        _host.ReportLog(new LogEvent("WARN", $"[双游] 释放游戏会话异常（{session.Descriptor.ShortName}）：{ex.Message}"));
                    }
                }

                var webResult = code switch
                {
                    0 => "本轮已完成或今日已执行",
                    2 => "部分账号未完成",
                    3 => "队列已停止",
                    _ => "运行异常，请查看桌面日志"
                };

                QueueSnapshot idleSnapshot;
                TaskCompletionSource<bool>? runCompletion;
                lock (_stateLock)
                {
                    _running = false;
                    _stopping = false;
                    _paused = false;
                    _pausing = false;
                    _skipRequested = false;
                    _controlsEnabled = false;
                    _pauseSignal = null;
                    _skipSignal = null;
                    _resumeSignal = null;
                    _stopSignal = null;
                    _stopCts = null;
                    runCompletion = _runCompletion;
                    _runCompletion = null;

                    idleSnapshot = new QueueSnapshot(
                        State: QueueLifecycleState.Idle,
                        RunId: Guid.NewGuid().ToString("N"),
                        Source: _snapshot.Source,
                        BatchDate: DateTime.Today,
                        CrossedMidnight: false,
                        StartedAt: null,
                        AccountStartedAt: null,
                        ActiveItemKey: "",
                        ActiveGameId: "",
                        CurrentBanner: "",
                        PhaseLabel: "",
                        StageText: webResult,
                        HintText: summary,
                        LastResultMessage: webResult,
                        CurrentIndex: 0,
                        TotalCount: 0,
                        IsPaused: false,
                        IsPausing: false,
                        IsSkipRequested: false,
                        CanPause: false,
                        CanSkip: false,
                        CanStop: false,
                        ActiveItems: Array.Empty<WorkItem>());
                    Volatile.Write(ref _snapshot, idleSnapshot);
                }

                stopCts.Dispose();
                PublishSnapshot(idleSnapshot);
                try { _host.ReportWebTrace("", webResult); } catch { }
                runCompletion?.TrySetResult(true);
            }
        }

        return new QueueRunResult(code, summary, code == 0 ? power : 0);
    }

    // ── 内部辅助 ──────────────────────────────────────────────────────────────

    private sealed class InlineProgress<T> : IProgress<T>
    {
        private readonly Action<T> _handler;
        public InlineProgress(Action<T> handler) => _handler = handler;
        public void Report(T value) => _handler(value);
    }

    private static TaskCompletionSource<bool> NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static string BuildSourceLabel(QueueStartRequest request)
    {
        var origin = request.FromWeb ? "Web · " : request.SchedulePlan != null ? "定时 · " : "桌面 · ";
        var detail = request.Mode switch
        {
            QueueRunMode.Resume => "恢复队列",
            QueueRunMode.Recovery => "验证凭证并单独补跑",
        QueueRunMode.RetryFailed => "补跑失败",
            QueueRunMode.Force => "强制联跑",
            _ => request.SchedulePlan?.WindowStart ?? (request.RequestedItems != null ? "选账号联跑" : "全部联跑")
        };
        return origin + detail;
    }

    private List<IGameTaskRunner> ResolveParticipatingRunners(
        IReadOnlyList<WorkItem>? saved,
        ScheduleSettings? plan)
    {
        var list = new List<IGameTaskRunner>();
        foreach (var runner in _runners)
        {
            bool participate;
            if (saved != null)
            {
                participate = saved.Any(x => runner.OwnsKey(x.Key));
            }
            else if (plan != null)
            {
                participate = runner.Descriptor.GameId switch
                {
                    "genshin" => !plan.RailOnly,
                    "starrail" => plan.RailOnly || plan.BothGames,
                    _ => false
                };
            }
            else
            {
                participate = true;
            }
            if (participate) list.Add(runner);
        }
        return list;
    }

    private List<string> BuildGamePrefixOrder(ScheduleSettings? plan, IReadOnlyList<string> preferredPrefixes)
    {
        var order = new List<string>();
        if (plan != null)
        {
            if (plan.RailFirst)
            {
                order.Add("R:");
                order.Add("G:");
            }
            else
            {
                order.Add("G:");
                order.Add("R:");
            }
        }
        else if (preferredPrefixes.Count > 0)
        {
            foreach (var p in preferredPrefixes)
                if (!order.Contains(p, StringComparer.Ordinal)) order.Add(p);
        }

        foreach (var r in _runners)
            if (!order.Contains(r.Descriptor.KeyPrefix, StringComparer.Ordinal))
                order.Add(r.Descriptor.KeyPrefix);

        return order;
    }

    private IGameTaskRunner ResolveRunner(string key) =>
        TryResolveRunner(key) ?? throw new InvalidOperationException($"未注册对应游戏执行器：{key}");

    private IGameTaskRunner? TryResolveRunner(string key)
    {
        for (int i = 0; i < _runners.Count; i++)
        {
            if (_runners[i].OwnsKey(key)) return _runners[i];
        }
        return null;
    }

    private bool AnyRunnerHardBusy()
    {
        for (int i = 0; i < _runners.Count; i++)
            if (_runners[i].IsGameOrHostBusy()) return true;
        return false;
    }

    private bool AnyRunnerBusy()
    {
        for (int i = 0; i < _runners.Count; i++)
            if (_runners[i].IsBusyOrResidualRunning()) return true;
        return false;
    }

    private bool IsSkipRequested()
    {
        lock (_stateLock) return _skipRequested;
    }

    private bool CanPauseLocked() =>
        _running && !_stopping && !_pausing && !_skipRequested &&
        !string.IsNullOrEmpty(_snapshot.ActiveItemKey) && _controlsEnabled;

    private bool CanSkipLocked() =>
        _running && !_stopping && !_pausing && !_skipRequested &&
        !string.IsNullOrEmpty(_snapshot.ActiveItemKey) && _controlsEnabled;

    private async Task WaitReadyAsync(CancellationToken token)
    {
        while (true)
        {
            Task? waitTask = null;
            lock (_stateLock)
            {
                if (!_paused) break;
                _resumeSignal ??= NewSignal();
                waitTask = _resumeSignal.Task;
            }
            if (waitTask != null)
                await Task.WhenAny(waitTask, Task.Delay(300, token)).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        token.ThrowIfCancellationRequested();
    }

    private async Task DrainPauseAsync(string banner, CancellationToken token)
    {
        await ClearAllGamesAsync(token).ConfigureAwait(false);

        QueueSnapshot next;
        lock (_stateLock)
        {
            _pausing = false;
            _controlsEnabled = true;
            next = _snapshot with
            {
                State = QueueLifecycleState.Paused,
                IsPausing = false,
                CanPause = CanPauseLocked(),
                CanSkip = CanSkipLocked(),
                StageText = "已暂停 · 继续时重跑当前账号",
                HintText = banner + " · 已暂停 · 继续时重跑当前账号"
            };
            Volatile.Write(ref _snapshot, next);
        }

        PublishSnapshot(next);
        _host.ReportWebTrace(next.ActiveItemKey, "已暂停 · 继续时重跑当前账号");
        _host.ReportLog(new LogEvent("INFO", "[双游] " + next.HintText));
        await WaitReadyAsync(token).ConfigureAwait(false);
    }

    internal static async Task BoundedStop(Func<CancellationToken,Task> stop,TimeSpan timeout,Action<Task>? track=null)
    {
        using var bound = new CancellationTokenSource(timeout);
        var ct=bound.Token;
        var work=Task.Run(()=>stop(ct));
        track?.Invoke(work);
        try { await work.WaitAsync(timeout).ConfigureAwait(false); }
        catch(OperationCanceledException) when(bound.IsCancellationRequested) { throw new TimeoutException("停止请求超时"); }
        catch(TimeoutException)
        {
            _=bound.CancelAsync();
            _=work.ContinueWith(t=>_ = t.Exception,TaskContinuationOptions.OnlyOnFaulted);
            throw;
        }
    }

    private async Task ClearAllGamesAsync(CancellationToken token)
    {
        int clear = 0;
        for (int i = 0; i < 120 && clear < 4; i++)
        {
            await Task.Delay(500, token).ConfigureAwait(false);
            clear = AnyRunnerBusy() ? 0 : clear + 1;
        }
        if (clear < 4)
            throw new InvalidOperationException("游戏或助手未安全退出，已停止后续任务");
    }

    private async Task ObserveAndWaitAfterForceKillAsync(Task task)
    {
        if (task.IsCompleted)
        {
            if (task.IsFaulted) _ = task.Exception;
            return;
        }
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _host.ReportLog(new LogEvent("WARN", "[双游] 强制清理后任务在 30 秒内仍未结束，禁止继续切号"));
            _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw new InvalidOperationException("上一个账号的执行器仍未退出，请确认游戏和助手状态");
        }
        catch (OperationCanceledException)
        {
            // 预期单号取消收尾
        }
        catch (Exception ex)
        {
            _host.ReportLog(new LogEvent("WARN", $"[双游] 强制清理后任务收尾异常（已隔离）：{ex.Message}"));
        }
    }

    private void BeginAttemptSnapshot(string itemKey, string gameId, string banner, string phase, int index)
    {
        QueueSnapshot next;
        lock (_stateLock)
        {
            _skipRequested = false;
            _controlsEnabled = true;
            next = _snapshot with
            {
                State = _paused ? QueueLifecycleState.Paused : QueueLifecycleState.Running,
                RunId = Guid.NewGuid().ToString("N"),
                ActiveItemKey = itemKey,
                ActiveGameId = gameId,
                CurrentBanner = banner,
                PhaseLabel = phase,
                CurrentIndex = index,
                AccountStartedAt = null,
                IsSkipRequested = false,
                CanPause = false,
                CanSkip = false
            };
            Volatile.Write(ref _snapshot, next);
            next = next with { CanPause = CanPauseLocked(), CanSkip = CanSkipLocked() };
            Volatile.Write(ref _snapshot, next);
        }
        PublishSnapshot(next);
    }

    private void RotateRunIdForPauseRestart(DateTime accountStart, string phase)
    {
        UpdateSnapshot(s => s with
        {
            RunId = Guid.NewGuid().ToString("N"),
            AccountStartedAt = accountStart,
            PhaseLabel = phase,
            State = QueueLifecycleState.Running
        });
    }

    private void DisablePauseSignal()
    {
        QueueSnapshot next;
        lock (_stateLock)
        {
            _pauseSignal = null;
            next = _snapshot with { CanPause = false };
            Volatile.Write(ref _snapshot, next);
        }
        PublishSnapshot(next);
    }

    private void ClearActiveKeySnapshot()
    {
        QueueSnapshot next;
        lock (_stateLock)
        {
            _controlsEnabled = false;
            next = _snapshot with
            {
                ActiveItemKey = "",
                CanPause = false,
                CanSkip = false
            };
            Volatile.Write(ref _snapshot, next);
        }
        PublishSnapshot(next);
    }

    private void SetControlsEnabled(bool enabled)
    {
        QueueSnapshot next;
        lock (_stateLock)
        {
            _controlsEnabled = enabled;
            next = _snapshot with
            {
                CanPause = CanPauseLocked(),
                CanSkip = CanSkipLocked()
            };
            Volatile.Write(ref _snapshot, next);
        }
        PublishSnapshot(next);
    }

    private void RefreshControlFlags()
    {
        QueueSnapshot next;
        lock (_stateLock)
        {
            next = _snapshot with
            {
                CanPause = CanPauseLocked(),
                CanSkip = CanSkipLocked()
            };
            Volatile.Write(ref _snapshot, next);
        }
        PublishSnapshot(next);
    }

    private void ShowHint(string text)
    {
        UpdateSnapshot(s => s with { HintText = text });
        _host.ReportLog(new LogEvent("INFO", "[双游] " + text));
    }

    private void UpdateHintOnly(string text)
    {
        UpdateSnapshot(s => s with { HintText = text });
    }

    // Detail 是本次单号报告。复用已脱敏的判定和委托记录，避免把收尾状态当成失败原因。
    private string WithFailureReason(string label, Outcome row)
    {
        if (!row.Failed && row.State != "中止") return label;
        return label + " · " + FailureReason(_host.SanitizeDetail(row.Detail ?? ""));
    }

    internal static string FailureReason(string safeDetail)
    {
        var lines = safeDetail
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var facts = new List<string>();
        foreach (var line in lines)
        {
            if (line.StartsWith("BetterGI ") && line.Contains(" · 凭证")) continue;
            if (line.StartsWith("凭证 · ") || line.StartsWith("游戏提前退出 · PID ")) continue;
            if (line.StartsWith("❌") || line.StartsWith("⚠"))
            {
                if (line.Contains("每日奖励"))
                {
                    if (line.Contains("每日奖励 未领取")) facts.Add("每日奖励未领取");
                }
                else
                {
                    // 星铁报告的首行以实际失败原因结尾。
                    var uid = line.IndexOf("UID …", StringComparison.Ordinal);
                    var index = line.IndexOf(" · ", Math.Max(0, uid), StringComparison.Ordinal);
                    if (index >= 0) facts.Add(line[(index + 3)..]);
                }
                continue;
            }
            if (line.StartsWith("游戏提前退出") && line.Contains("退出码 0 (") && safeDetail.Contains("每日奖励 未领取")) continue;
            facts.Add(line);
        }
        return facts.Count == 0 ? "未记录具体原因，请查看单号日志" : string.Join(" · ", facts);

    }

    private void Trace(string text, string? itemKey = null, bool persist = true)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var key = itemKey ?? Snapshot.ActiveItemKey;
        UpdateSnapshot(s => s with { StageText = text });
        _host.ReportWebTrace(key, text, persist);
    }

    private void UpdateSnapshot(Func<QueueSnapshot, QueueSnapshot> mutator)
    {
        QueueSnapshot next;
        lock (_stateLock)
        {
            next = mutator(_snapshot);
            Volatile.Write(ref _snapshot, next);
        }
        PublishSnapshot(next);
    }

    private void PublishSnapshot(QueueSnapshot snapshot)
    {
        var handler = SnapshotChanged;
        if (handler == null) return;
        try { handler(snapshot); }
        catch { /* 订阅方异常不得破坏编排主流程 */ }
    }
}
