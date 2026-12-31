using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dual.Web;
using GenshinMulti.App.Services;
using StarRailHandoff.App;
using Xunit;

namespace GenshinMulti.Tests;

public sealed class Q2ExitAndReconnectTests
{
    private readonly Xunit.Abstractions.ITestOutputHelper? _output;

    public Q2ExitAndReconnectTests(Xunit.Abstractions.ITestOutputHelper? output = null)
    {
        _output = output;
    }

    private void LogBoth(TestSandbox sb, string message)
    {
        sb.Log(message);
        _output?.WriteLine(message);
    }

    private sealed class QuietHost : IQueueRuntimeHost
    {
        private readonly Action<string> _log;
        public QuietHost(Action<string> log) => _log = log;
        public Task EnsureVaultReadyAsync(string projectRoot, CancellationToken ct) => Task.CompletedTask;
        public IDisposable? TryAcquireGameLock(string projectRoot, out string error) { error = ""; return new Noop(); }
        public bool CanStartNewQueue(bool isScheduled) => true;
        public Task PrepareUiForQueueAsync(CancellationToken ct) => Task.CompletedTask;
        public void ReportLog(LogEvent evt) => _log($"[HOST][{evt.Level}] {evt.Message}");
        public void ReportWebTrace(string itemKey, string stageText, bool persist = true) => _log($"[TRACE] {itemKey}: {stageText}");
        public Task NotifyQqAsync(QqNotifyCategory category, string message, CancellationToken ct) => Task.CompletedTask;
        public Task RunPostActionCountdownAsync(int afterActionCode, Action<string> reportHint, CancellationToken ct) => Task.CompletedTask;
        public string SanitizeDetail(string value) => value;
        private sealed class Noop : IDisposable { public void Dispose() { } }
    }

    private sealed class GapStubRunner : IGameTaskRunner
    {
        private readonly Action<string> _log;
        public GameDescriptor Descriptor { get; } = new("genshin", "G:", "原神(桩)", "原神日常(桩)", "原神异常(桩)");
        public bool IsGameOrHostBusy() => false;
        public Task ForceKillResidualProcessesAsync(CancellationToken ct = default) => Task.CompletedTask;
        public GapStubRunner(Action<string> log) => _log = log;
        public Task<GamePrepareResult> PrepareAsync(GamePrepareRequest request, CancellationToken ct)
            => Task.FromResult(new GamePrepareResult(true, request.ExplicitItems ?? Array.Empty<WorkItem>(), "gap-task", new GapSession(Descriptor, _log)));
        public string FormatWebAlias(WorkItem item) => item.Label;
        public string FormatBriefLine(string projectRoot, WorkItem item, Outcome row) => $"{item.Label} · {row.State}";
    }

    private sealed class GapSession : IGameRunSession
    {
        private readonly Action<string> _log;
        public GameDescriptor Descriptor { get; }
        public GapSession(GameDescriptor d, Action<string> log) { Descriptor = d; _log = log; }
        public TimeSpan GetInterAccountDelay(string? previousGameId, WorkItem nextItem)
            => previousGameId == Descriptor.GameId ? TimeSpan.FromMinutes(2) : TimeSpan.Zero;
        public Task<GameRunOutcome> RunAccountAsync(GameRunRequest request, IProgress<GameRunProgress> progress, CancellationToken ct)
        {
            _log($"RUN_ACCOUNT key={request.Item.Key} ordinal={request.GameOrdinal}");
            return Task.FromResult(new GameRunOutcome(GameOutcomeKind.Succeeded, "成功", "模拟成功", CompletedCleanly: true));
        }
        public Task RequestGracefulStopAsync(GameStopReason reason, CancellationToken ct = default) { _log($"GRACEFUL_STOP reason={reason}"); return Task.CompletedTask; }
        public string FormatBriefLine(WorkItem item, Outcome row) => $"{item.Label} · {row.State}";
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ControlledExitRunner : IGameTaskRunner
    {
        private readonly Func<ControlledExitSession> _sessionFactory;
        public GameDescriptor Descriptor { get; } = new("genshin", "G:", "原神(桩)", "原神日常(桩)", "原神异常(桩)");
        public bool IsGameOrHostBusy() => false;
        public Task ForceKillResidualProcessesAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ControlledExitRunner(Func<ControlledExitSession> sessionFactory) => _sessionFactory = sessionFactory;
        public Task<GamePrepareResult> PrepareAsync(GamePrepareRequest request, CancellationToken ct)
            => Task.FromResult(new GamePrepareResult(true, request.ExplicitItems ?? Array.Empty<WorkItem>(), "ctrl-task", _sessionFactory()));
        public string FormatWebAlias(WorkItem item) => item.Label;
        public string FormatBriefLine(string projectRoot, WorkItem item, Outcome row) => $"{item.Label} · {row.State}";
    }

    private sealed class ControlledExitSession : IGameRunSession
    {
        private readonly QueueLifecycleState _targetState;
        private readonly Action<string>? _log;
        private readonly TaskCompletionSource<bool> _enteredRunTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _gracefulStopTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseRunTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool>? _holdStopTcs;

        public GameDescriptor Descriptor { get; } = new("genshin", "G:", "原神(桩)", "原神日常(桩)", "原神异常(桩)");
        public Task EnteredRun => _enteredRunTcs.Task;
        public Task GracefulStopCalled => _gracefulStopTcs.Task;

        public ControlledExitSession(QueueLifecycleState targetState, Action<string>? log = null, bool holdOnQueueStop = false)
        {
            _targetState = targetState;
            _log = log;
            if (holdOnQueueStop)
                _holdStopTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public TimeSpan GetInterAccountDelay(string? previousGameId, WorkItem nextItem)
            => _targetState == QueueLifecycleState.WaitingGap && previousGameId == Descriptor.GameId
                ? TimeSpan.FromMinutes(2)
                : TimeSpan.Zero;

        public async Task<GameRunOutcome> RunAccountAsync(GameRunRequest request, IProgress<GameRunProgress> progress, CancellationToken ct)
        {
            _log?.Invoke($"CTRL_RUN_ACCOUNT target={_targetState} key={request.Item.Key}");
            _enteredRunTcs.TrySetResult(true);

            if (_targetState == QueueLifecycleState.WaitingGap)
                return new GameRunOutcome(GameOutcomeKind.Succeeded, "成功", "模拟成功", CompletedCleanly: true);

            if (_holdStopTcs is not null)
                await _releaseRunTcs.Task;
            else
                await _releaseRunTcs.Task.WaitAsync(ct);

            return new GameRunOutcome(GameOutcomeKind.Cancelled, _targetState == QueueLifecycleState.Paused ? "已暂停" : "已停止", "模拟停止退出", CompletedCleanly: false);
        }

        public async Task RequestGracefulStopAsync(GameStopReason reason, CancellationToken ct = default)
        {
            _log?.Invoke($"CTRL_GRACEFUL_STOP target={_targetState} reason={reason}");
            _gracefulStopTcs.TrySetResult(true);
            if (_targetState == QueueLifecycleState.Paused && reason == GameStopReason.Pause)
                _releaseRunTcs.TrySetResult(true);
            if (_holdStopTcs is not null && reason == GameStopReason.QueueStop)
                await _holdStopTcs.Task;
        }

        public void ReleaseBlockedRun()
        {
            _holdStopTcs?.TrySetResult(true);
            _releaseRunTcs.TrySetResult(true);
        }

        public string FormatBriefLine(WorkItem item, Outcome row) => $"{item.Label} · {row.State}";
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Q2_01_WaitingGap_ConcurrentStopViaLoopbackWebAndHost_ShouldFlushLedgerCleanly()
    {
        using var sb = new TestSandbox("Q2", "Q2-01");
        Automation.Save(Path.Combine(sb.Root, "automation.json"), new Automation { Retries = 0, Timeout = 10 });
        var coordinator = new MultiGameQueueCoordinator(new[] { new GapStubRunner(sb.Log) }, new QuietHost(sb.Log), TimeSpan.FromSeconds(5));
        var reachedGap = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.SnapshotChanged += snap => { if (snap.State == QueueLifecycleState.WaitingGap) reachedGap.TrySetResult(true); };

        var port = TestSandbox.GetFreeLoopbackPort();
        var password = "TestPassword-Q201-Safe";
        await using var server = new PanelServer(WebConfig.Create(true, port, password), (cmd, ct) =>
        {
            sb.Log($"WEB_API action={cmd.action}");
            if (cmd.action == "stop")
            {
                var cr = coordinator.RequestStop();
                sb.Log($"WEB_STOP accepted={cr.Accepted} msg={cr.Message}");
                return Task.FromResult(Reply.Ok(cr.Message));
            }
            return Task.FromResult(Reply.Ok("ok"));
        }, loopback: true);
        await server.StartAsync();

        var runTask = coordinator.RunAsync(new QueueStartRequest(sb.Root, QueueRunMode.Normal, null,
            new[] { new WorkItem("G:fake_1", "虚构号1"), new WorkItem("G:fake_2", "虚构号2") },
            new[] { "G:" }, null, false, false));

        var gapArrived = await Task.WhenAny(reachedGap.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(reachedGap.Task, gapArrived);
        var ledgerMid = DayRun.Load(sb.Root, DateTime.Today);
        sb.Log($"MID_GAP state={coordinator.Snapshot.State} ledger.Active={ledgerMid.Active} isRunning={coordinator.IsRunning}");

        var sw = Stopwatch.StartNew();
        var webStopTask = TestSandbox.SendWebCommandAsync(port, password, new WebCommand("stop"));
        var hostStopRes = coordinator.RequestStop();
        var (webCode, webBody) = await webStopTask;
        var runRes = await runTask.WaitAsync(TimeSpan.FromSeconds(10));
        sw.Stop();

        var swDispose = Stopwatch.StartNew();
        await server.DisposeAsync();
        swDispose.Stop();

        var ledgerAfter = DayRun.Load(sb.Root, DateTime.Today);
        sb.Log($"STOP_DONE webCode={(int)webCode} webBody={webBody} hostAccepted={hostStopRes.Accepted} hostMsg={hostStopRes.Message} runCode={runRes.Code} stopElapsedMs={sw.ElapsedMilliseconds} serverDisposeMs={swDispose.ElapsedMilliseconds} ledgerAfter.Active={ledgerAfter.Active} finalState={coordinator.Snapshot.State}");

        Assert.Equal(HttpStatusCode.OK, webCode);
        Assert.Equal(3, runRes.Code);
        Assert.False(ledgerAfter.Active);
        Assert.Equal(QueueLifecycleState.Idle, coordinator.Snapshot.State);
        Assert.True(swDispose.ElapsedMilliseconds < 1500, $"PanelServer.DisposeAsync 超过 1.5s：{swDispose.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task Q2_02_WaitingGap_SimulateTrayExitSkippingRequestStop_LeavesActiveLedger()
    {
        using var sb = new TestSandbox("Q2", "Q2-02");
        Automation.Save(Path.Combine(sb.Root, "automation.json"), new Automation { Retries = 0, Timeout = 10 });
        var coordinator = new MultiGameQueueCoordinator(new[] { new GapStubRunner(sb.Log) }, new QuietHost(sb.Log), TimeSpan.FromSeconds(5));
        var reachedGap = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.SnapshotChanged += snap => { if (snap.State == QueueLifecycleState.WaitingGap) reachedGap.TrySetResult(true); };

        var runTask = coordinator.RunAsync(new QueueStartRequest(sb.Root, QueueRunMode.Normal, null,
            new[] { new WorkItem("G:fake_1", "虚构号1"), new WorkItem("G:fake_2", "虚构号2") },
            new[] { "G:" }, null, false, false));

        var gapArrived = await Task.WhenAny(reachedGap.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(reachedGap.Task, gapArrived);

        var ledgerPath = Path.Combine(sb.Root, "out", "history", $"{DateTime.Today:yyyyMMdd}.json");
        var ledgerDuringGap = DayRun.Load(sb.Root, DateTime.Today);
        sb.Log($"WAITING_GAP state={coordinator.Snapshot.State} coordinator.IsRunning={coordinator.IsRunning} ledger.Active={ledgerDuringGap.Active} ledgerBytes={TestSandbox.FileLength(ledgerPath)}");
        sb.Log("STATIC_NOTE: MainWindow.Tray.cs:122,249 仅判断 RunHost.Instance.IsBusy，WaitingGap 期间无原神进程在跑，因此跳过确认框与 RequestStop()，强退时磁盘残留 Active=true。");

        coordinator.RequestStop();
        await runTask.WaitAsync(TimeSpan.FromSeconds(10));
        var ledgerCleaned = DayRun.Load(sb.Root, DateTime.Today);
        sb.Log($"AFTER_CLEANUP_STOP ledger.Active={ledgerCleaned.Active}");

        Assert.True(ledgerDuringGap.Active);
        Assert.False(ledgerCleaned.Active);
    }

    [Fact]
    public void Q2_03_StarRailStandaloneBatch_StateJsonReconnectSimulation()
    {
        using var sb = new TestSandbox("Q2", "Q2-03");
        var runDir = Path.Combine(sb.Root, "StarRail", "out", "full-run", "20261229-010000");
        Directory.CreateDirectory(runDir);
        var runLogPath = Path.Combine(runDir, "run.log");
        File.WriteAllLines(runLogPath, new[]
        {
            "[2026-12-29 01:00:00] ==== 全账号完整流程批跑开始 runId=20261229-010000 管理员=False 任务=main ====",
            "[2026-12-29 01:00:01] 执行顺序：虚构星铁号(100000001)",
            "[2026-12-29 01:00:02] ######## [1/1] 虚构星铁号（UID=100000001）实例=虚构实例 ########"
        });

        using var dummyProc = Process.Start(new ProcessStartInfo("pwsh")
        {
            Arguments = "-NoProfile -NonInteractive -Command \"Start-Sleep -Seconds 5\"",
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        try
        {
            var startUtc = dummyProc.StartTime.ToUniversalTime();
            var info = new RunAllStateInfo { Pid = dummyProc.Id, StartedAtUtc = startUtc, ProcessStartUtc = startUtc, RunDir = runDir, Task = "main", Timeout = 60, Finished = false };
            var statePath = Path.Combine(sb.Root, "StarRail", "out", "full-run-ui", "state.json");
            File.WriteAllText(statePath, RunAllStateFile.Serialize(info));
            var parsed = RunAllStateFile.TryParse(File.ReadAllText(statePath));
            Assert.NotNull(parsed);

            var alive = !dummyProc.HasExited;
            var timeMatch = RunAllStateFile.StartTimesMatch(parsed!.ProcessStartUtc, dummyProc.StartTime.ToUniversalTime());
            var logState = new RunAllLogState();
            foreach (var line in File.ReadAllLines(runLogPath)) RunAllLogParser.ParseLine(logState, line);

            var presenceAlive = RunAllStateFile.Judge(parsed, alive, timeMatch, logState.Ended);
            var presenceReused = RunAllStateFile.Judge(parsed, true, startTimeMatches: false, logHasEndMarker: false);
            var presenceDone = RunAllStateFile.Judge(parsed, false, false, logHasEndMarker: true);
            sb.Log($"STATE_RECONNECT pid={parsed.Pid} alive={alive} timeMatch={timeMatch} presenceAlive={presenceAlive} presenceReused={presenceReused} presenceDone={presenceDone} parsedAccounts={logState.Accounts.Count}");

            Assert.Equal(RunAllPresence.Running, presenceAlive);
            Assert.Equal(RunAllPresence.Aborted, presenceReused);
            Assert.Equal(RunAllPresence.Finished, presenceDone);
            Assert.Single(logState.Accounts);
        }
        finally
        {
            try { if (!dummyProc.HasExited) dummyProc.Kill(entireProcessTree: true); } catch { }
            try { dummyProc.WaitForExit(3000); } catch { }
        }
    }

    private async Task RunSingleDualQueueStateExitCaseAsync(QueueLifecycleState targetState, string caseId, bool verifyDuplicateExit)
    {
        using var sb = new TestSandbox("Q2", caseId);
        LogBoth(sb, $"CASE_START state={targetState}");
        Automation.Save(Path.Combine(sb.Root, "automation.json"), new Automation { Retries = 0, Timeout = 10 });

        var holdOnStop = verifyDuplicateExit && targetState == QueueLifecycleState.Running;
        var session = new ControlledExitSession(targetState, m => LogBoth(sb, m), holdOnQueueStop: holdOnStop);
        var coordinator = new MultiGameQueueCoordinator(
            new[] { new ControlledExitRunner(() => session) },
            new QuietHost(m => LogBoth(sb, m)),
            TimeSpan.FromSeconds(5));

        var reachedTarget = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnSnap(QueueSnapshot snap)
        {
            if (snap.State == targetState) reachedTarget.TrySetResult(true);
        }
        coordinator.SnapshotChanged += OnSnap;

        var password = "TestPassword-Q204-Safe";
        var httpPort = TestSandbox.GetFreeLoopbackPort();
        int secondaryPort;
        do { secondaryPort = TestSandbox.GetFreeLoopbackPort(); } while (secondaryPort == httpPort);
        var noopDispatch = (WebCommand cmd, CancellationToken ct) => Task.FromResult(Reply.Ok("ok"));
        var httpServer = new PanelServer(WebConfig.Create(true, httpPort, password), noopDispatch, loopback: true, certificate: null);
        var secondaryServer = new PanelServer(WebConfig.Create(true, secondaryPort, password), noopDispatch, loopback: true, certificate: null);

        Task<QueueRunResult>? runTask = null;
        try
        {
            await httpServer.StartAsync();
            await secondaryServer.StartAsync();
            LogBoth(sb, $"WEB_STARTED httpPort={httpPort} secondaryPort={secondaryPort}");

            WorkItem[] items = targetState == QueueLifecycleState.WaitingGap
                ? new[] { new WorkItem("G:fake_1", "虚构号1"), new WorkItem("G:fake_2", "虚构号2") }
                : new[] { new WorkItem("G:fake_1", "虚构号1") };

            runTask = coordinator.RunAsync(new QueueStartRequest(
                sb.Root, QueueRunMode.Normal, null, items, new[] { "G:" }, null, false, false));

            if (targetState == QueueLifecycleState.Running)
            {
                await session.EnteredRun.WaitAsync(TimeSpan.FromSeconds(10));
            }
            else if (targetState == QueueLifecycleState.Paused)
            {
                await session.EnteredRun.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.True(coordinator.Snapshot.CanPause, "进入账号执行后应可暂停");
                var pauseRes = coordinator.RequestPause();
                Assert.True(pauseRes.Accepted, $"RequestPause 失败：{pauseRes.Message}");
                if (coordinator.Snapshot.State == QueueLifecycleState.Paused) reachedTarget.TrySetResult(true);
                await reachedTarget.Task.WaitAsync(TimeSpan.FromSeconds(15));
            }
            else
            {
                if (coordinator.Snapshot.State == targetState) reachedTarget.TrySetResult(true);
                await reachedTarget.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }

            Assert.Equal(targetState, coordinator.Snapshot.State);
            Assert.True(coordinator.IsRunning);
            Assert.True(DayRun.Load(sb.Root, DateTime.Today).Active);

            var exitFlow = new ExitFlowCoordinator();
            int stopCalls = 0;
            Task<WebDisposeResult> DisposeBothWebAsync() =>
                ExitFlowCoordinator.DisposeServersWithBudgetAsync(httpServer, secondaryServer, TimeSpan.FromMilliseconds(1500));

            var firstExitTask = exitFlow.HandleDualQueueExitAsync(
                confirmed: true,
                requestDualStop: () =>
                {
                    Interlocked.Increment(ref stopCalls);
                    coordinator.RequestStop();
                },
                waitDualIdleAsync: async t =>
                {
                    var idleTask = coordinator.WaitForIdleAsync();
                    return await Task.WhenAny(idleTask, Task.Delay(t)) == idleTask;
                },
                isLedgerActive: () => DayRun.Load(sb.Root, DateTime.Today).Active,
                disposeWebAsync: DisposeBothWebAsync,
                waitTimeout: TimeSpan.FromSeconds(15),
                reportWaiting: msg => LogBoth(sb, $"WAITING: {msg}"));

            ExitExecutionResult result;
            if (holdOnStop)
            {
                await session.GracefulStopCalled.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(1, stopCalls);
                var secondExitTask = exitFlow.HandleDualQueueExitAsync(
                    confirmed: true,
                    requestDualStop: () =>
                    {
                        Interlocked.Increment(ref stopCalls);
                        coordinator.RequestStop();
                    },
                    waitDualIdleAsync: async t =>
                    {
                        var idleTask = coordinator.WaitForIdleAsync();
                        return await Task.WhenAny(idleTask, Task.Delay(t)) == idleTask;
                    },
                    isLedgerActive: () => DayRun.Load(sb.Root, DateTime.Today).Active,
                    disposeWebAsync: DisposeBothWebAsync,
                    waitTimeout: TimeSpan.FromSeconds(15),
                    reportWaiting: msg => LogBoth(sb, $"WAITING2: {msg}"));
                session.ReleaseBlockedRun();
                result = await firstExitTask;
                var result2 = await secondExitTask;
                LogBoth(sb, $"DOUBLE_EXIT state={targetState} stopCalls={stopCalls} firstKind={result.Kind} firstStopCount={result.StopRequestCount} secondKind={result2.Kind} secondStopCount={result2.StopRequestCount} firstQueueWaitMs={result.QueueWaitMs} firstWebDisposeMs={result.WebDisposeMs} secondQueueWaitMs={result2.QueueWaitMs} secondWebDisposeMs={result2.WebDisposeMs}");
                Assert.Equal(1, stopCalls);
                Assert.Equal(ExitOutcomeKind.ProceedToClose, result2.Kind);
                Assert.Equal(1, result2.StopRequestCount);
                Assert.Equal(false, result2.LedgerActiveAfterWait);
                Assert.True(result2.WebDisposeMs < 1500, $"二次退出 WebDisposeMs 超过 1.5s：{result2.WebDisposeMs}ms");
                Assert.False(result2.WebDisposeTimedOut);
            }
            else
            {
                result = await firstExitTask;
            }

            var ledgerAfter = DayRun.Load(sb.Root, DateTime.Today);
            LogBoth(sb, $"EXIT_DONE state={targetState} kind={result.Kind} stopCount={result.StopRequestCount} stopCalls={stopCalls} queueWaitMs={result.QueueWaitMs} webDisposeMs={result.WebDisposeMs} webTimedOut={result.WebDisposeTimedOut} ledgerAfter={result.LedgerActiveAfterWait} diskActive={ledgerAfter.Active}");

            Assert.Equal(ExitOutcomeKind.ProceedToClose, result.Kind);
            Assert.Equal(1, result.StopRequestCount);
            Assert.Equal(false, result.LedgerActiveAfterWait);
            Assert.True(result.WebDisposeMs < 1500, $"WebDisposeMs 超过 1.5s：{result.WebDisposeMs}ms");
            Assert.False(result.WebDisposeTimedOut);
            Assert.False(ledgerAfter.Active);
            Assert.False(coordinator.IsRunning);

            var runRes = await runTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(3, runRes.Code);
        }
        finally
        {
            session.ReleaseBlockedRun();
            if (runTask is not null)
            {
                try
                {
                    if (coordinator.IsRunning) coordinator.RequestStop();
                    await runTask.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch { }
            }
            try { await httpServer.DisposeAsync(); } catch { }
            try { await secondaryServer.DisposeAsync(); } catch { }
        }
    }

    [Fact]
    public async Task Q2_04_DualQueueExit_RunningPausedWaitingGap_SingleStopAndVerifyLedgerAndWebDispose()
    {
        await RunSingleDualQueueStateExitCaseAsync(QueueLifecycleState.Running, "Q2-04-running", verifyDuplicateExit: true);
        await RunSingleDualQueueStateExitCaseAsync(QueueLifecycleState.Paused, "Q2-04-paused", verifyDuplicateExit: false);
        await RunSingleDualQueueStateExitCaseAsync(QueueLifecycleState.WaitingGap, "Q2-04-waiting-gap", verifyDuplicateExit: false);
    }

    [Fact]
    public async Task Q2_05_DualQueueExit_Timeout_ShowsWaitingNoForceKillNoFakeComplete()
    {
        using var sb = new TestSandbox("Q2", "Q2-05");
        Automation.Save(Path.Combine(sb.Root, "automation.json"), new Automation { Retries = 0, Timeout = 10 });

        // 保持 30s 优雅收尾宽限并阻塞优雅停止，确保 150ms waitTimeout 内队列不会结束且磁盘账本保持 Active=true
        var session = new ControlledExitSession(QueueLifecycleState.Running, m => LogBoth(sb, m), holdOnQueueStop: true);
        var coordinator = new MultiGameQueueCoordinator(
            new[] { new ControlledExitRunner(() => session) },
            new QuietHost(m => LogBoth(sb, m)),
            TimeSpan.FromSeconds(30));

        var runTask = coordinator.RunAsync(new QueueStartRequest(
            sb.Root, QueueRunMode.Normal, null,
            new[] { new WorkItem("G:fake_timeout", "虚构超时号") },
            new[] { "G:" }, null, false, false));

        try
        {
            await session.EnteredRun.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(coordinator.IsRunning);
            Assert.True(DayRun.Load(sb.Root, DateTime.Today).Active);

            var exitFlow = new ExitFlowCoordinator();
            int stopCalls = 0;
            int webDisposeCalls = 0;
            var waitingMessages = new List<string>();
            Task<WebDisposeResult> FakeDisposeWeb()
            {
                Interlocked.Increment(ref webDisposeCalls);
                return Task.FromResult(new WebDisposeResult(0, false, null));
            }

            var first = await exitFlow.HandleDualQueueExitAsync(
                confirmed: true,
                requestDualStop: () =>
                {
                    Interlocked.Increment(ref stopCalls);
                    coordinator.RequestStop();
                },
                waitDualIdleAsync: async t =>
                {
                    var idleTask = coordinator.WaitForIdleAsync();
                    return await Task.WhenAny(idleTask, Task.Delay(t)) == idleTask;
                },
                isLedgerActive: () => DayRun.Load(sb.Root, DateTime.Today).Active,
                disposeWebAsync: FakeDisposeWeb,
                waitTimeout: TimeSpan.FromMilliseconds(150),
                reportWaiting: msg =>
                {
                    waitingMessages.Add(msg);
                    LogBoth(sb, $"REPORT_WAITING_1: {msg}");
                });

            var diskAfterFirst = DayRun.Load(sb.Root, DateTime.Today);
            LogBoth(sb, $"FIRST_TIMEOUT kind={first.Kind} stopCount={first.StopRequestCount} stopCalls={stopCalls} waitingCount={waitingMessages.Count} ledgerActive={first.LedgerActiveAfterWait} diskActive={diskAfterFirst.Active} webDisposeCalls={webDisposeCalls}");

            Assert.Equal(ExitOutcomeKind.WaitingTimedOut, first.Kind);
            Assert.Single(waitingMessages);
            Assert.Equal(true, first.LedgerActiveAfterWait);
            Assert.True(diskAfterFirst.Active);
            Assert.Equal(1, first.StopRequestCount);
            Assert.Equal(1, stopCalls);
            Assert.Equal(0, webDisposeCalls);
            Assert.True(coordinator.IsRunning);

            var second = await exitFlow.HandleDualQueueExitAsync(
                confirmed: true,
                requestDualStop: () =>
                {
                    Interlocked.Increment(ref stopCalls);
                    coordinator.RequestStop();
                },
                waitDualIdleAsync: async t =>
                {
                    var idleTask = coordinator.WaitForIdleAsync();
                    return await Task.WhenAny(idleTask, Task.Delay(t)) == idleTask;
                },
                isLedgerActive: () => DayRun.Load(sb.Root, DateTime.Today).Active,
                disposeWebAsync: FakeDisposeWeb,
                waitTimeout: TimeSpan.FromMilliseconds(150),
                reportWaiting: msg =>
                {
                    waitingMessages.Add(msg);
                    LogBoth(sb, $"REPORT_WAITING_2: {msg}");
                });

            var diskAfterSecond = DayRun.Load(sb.Root, DateTime.Today);
            LogBoth(sb, $"SECOND_TIMEOUT kind={second.Kind} stopCount={second.StopRequestCount} stopCalls={stopCalls} waitingCount={waitingMessages.Count} ledgerActive={second.LedgerActiveAfterWait} diskActive={diskAfterSecond.Active} webDisposeCalls={webDisposeCalls}");

            Assert.Equal(ExitOutcomeKind.WaitingTimedOut, second.Kind);
            Assert.Equal(2, waitingMessages.Count);
            Assert.Equal(true, second.LedgerActiveAfterWait);
            Assert.True(diskAfterSecond.Active);
            Assert.Equal(1, second.StopRequestCount);
            Assert.Equal(1, stopCalls);
            Assert.Equal(0, webDisposeCalls);
            Assert.True(coordinator.IsRunning);
        }
        finally
        {
            session.ReleaseBlockedRun();
            try { await runTask.WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
        }
    }

    private static (bool Alive, DateTime? StartUtc) ProbeOsProcess(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited) return (false, null);
            DateTime? startUtc = null;
            try { startUtc = p.StartTime.ToUniversalTime(); } catch { }
            return (true, startUtc);
        }
        catch { return (false, null); }
    }

    [Fact]
    public async Task Q2_06_StarRailStandalone_ThreeOptionExit_AndReconnectPreservesStopFile()
    {
        using var sb = new TestSandbox("Q2", "Q2-06");
        using var currentProc = Process.GetCurrentProcess();
        var livePid = currentProc.Id;
        var startUtc = currentProc.StartTime.ToUniversalTime();

        var runDir = Path.Combine(sb.Root, "StarRail", "out", "full-run", "20261229-020600");
        Directory.CreateDirectory(runDir);
        File.WriteAllLines(Path.Combine(runDir, "run.log"), new[]
        {
            "[2026-12-29 02:06:00] ==== 全账号完整流程批跑开始 runId=20261229-020600 管理员=False 任务=main ====",
            "[2026-12-29 02:06:01] ######## [1/1] 虚构星铁号（UID=100000002）实例=虚构实例 ########"
        });

        var uiDir = Path.Combine(sb.Root, "StarRail", "out", "full-run-ui");
        Directory.CreateDirectory(uiDir);
        var statePath = Path.Combine(uiDir, "state.json");
        var stopFile = Path.Combine(uiDir, "manual-q206.stop");

        // 1) 验证 RunAllStateFile 序列化/反序列化向后兼容 StopFile（含新字段与旧版缺失字段）
        var infoWithStop = new RunAllStateInfo
        {
            Pid = livePid,
            StartedAtUtc = startUtc,
            ProcessStartUtc = startUtc,
            RunDir = runDir,
            Task = "main",
            Timeout = 60,
            Finished = false,
            StopFile = stopFile,
        };
        var serializedWithStop = RunAllStateFile.Serialize(infoWithStop);
        Assert.Contains("\"stopFile\"", serializedWithStop, StringComparison.Ordinal);
        var parsedWithStop = RunAllStateFile.TryParse(serializedWithStop);
        Assert.NotNull(parsedWithStop);
        Assert.Equal(stopFile, parsedWithStop!.StopFile);
        Assert.False(parsedWithStop.Finished);

        var legacyJson = $"{{\"pid\":{livePid},\"startedAtUtc\":\"{startUtc:o}\",\"processStartUtc\":\"{startUtc:o}\",\"runDir\":{JsonSerializer.Serialize(runDir)},\"task\":\"main\",\"timeout\":60,\"finished\":false}}";
        var parsedLegacy = RunAllStateFile.TryParse(legacyJson);
        Assert.NotNull(parsedLegacy);
        Assert.Null(parsedLegacy!.StopFile);
        Assert.Equal(livePid, parsedLegacy.Pid);
        LogBoth(sb, $"SERIALIZE_COMPAT withStopFile={parsedWithStop.StopFile} legacyStopFile={(parsedLegacy.StopFile ?? "<null>")} ");

        // 2) 验证 HasActiveBatchFile：存活匹配无结束标记=true 且保留 StopFile；结束标记/进程死亡/文件缺失/JSON 损坏=false
        File.WriteAllText(statePath, serializedWithStop);
        var hasActiveTrue = RunAllStateFile.HasActiveBatchFile(statePath, ProbeOsProcess, _ => false, out var activeFound);
        Assert.True(hasActiveTrue);
        Assert.NotNull(activeFound);
        Assert.Equal(stopFile, activeFound!.StopFile);

        Assert.False(RunAllStateFile.HasActiveBatchFile(statePath, _ => (true, startUtc), _ => true, out var activeWithEnd));
        Assert.Null(activeWithEnd);

        Assert.False(RunAllStateFile.HasActiveBatchFile(statePath, _ => (false, null), _ => true, out var deadWithEnd));
        Assert.Null(deadWithEnd);

        using var exitedProc = Process.Start(new ProcessStartInfo("pwsh")
        {
            Arguments = "-NoProfile -NonInteractive -Command \"exit 0\"",
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        var exitedPid = exitedProc.Id;
        exitedProc.WaitForExit(5000);
        Assert.False(RunAllStateFile.HasActiveBatchFile(statePath, pid => pid == exitedPid ? ProbeOsProcess(pid) : (false, null), _ => false, out var deadActive));
        Assert.Null(deadActive);

        var missingStatePath = Path.Combine(uiDir, "missing-state.json");
        Assert.False(RunAllStateFile.HasActiveBatchFile(missingStatePath, ProbeOsProcess, _ => false, out var missingActive));
        Assert.Null(missingActive);

        Assert.False(RunAllStateFile.HasActiveBatchFile(statePath, _ => throw new InvalidOperationException("probe boom"), _ => false, out var thrownActive));
        Assert.Null(thrownActive);

        var corruptStatePath = Path.Combine(uiDir, "corrupt-state.json");
        File.WriteAllText(corruptStatePath, "{not-valid-json");
        Assert.False(RunAllStateFile.HasActiveBatchFile(corruptStatePath, ProbeOsProcess, _ => false, out var corruptActive));
        Assert.Null(corruptActive);
        LogBoth(sb, $"HAS_ACTIVE_CHECK true={hasActiveTrue} stopFile={activeFound.StopFile} endedNull={activeWithEnd is null} deadNull={deadActive is null} missingNull={missingActive is null} thrownNull={thrownActive is null} corruptNull={corruptActive is null}");

        // 3) 验证三选项退出：① DetachBackgroundAndExit ② StopAndExit ③ Cancel
        // ① DetachBackgroundAndExit：不发 stop（StopRequestCount==0）、保留 state.json（finished=false）、重连仍判定 Running
        var detachFlow = new ExitFlowCoordinator();
        var detachStopFile = Path.Combine(uiDir, "detach.stop");
        var detachStatePath = Path.Combine(uiDir, "detach-state.json");
        File.WriteAllText(detachStatePath, RunAllStateFile.Serialize(new RunAllStateInfo
        {
            Pid = livePid,
            StartedAtUtc = startUtc,
            ProcessStartUtc = startUtc,
            RunDir = runDir,
            Task = "main",
            Timeout = 60,
            Finished = false,
            StopFile = detachStopFile,
        }));
        int detachStopCalls = 0;
        int detachWaitCalls = 0;
        int detachWebCalls = 0;
        var detachRes = await detachFlow.HandleStarRailStandaloneExitAsync(
            choice: ExitPromptChoice.DetachBackgroundAndExit,
            requestRailStopOnce: () => Interlocked.Increment(ref detachStopCalls),
            waitRailExitAsync: _ => { Interlocked.Increment(ref detachWaitCalls); return Task.FromResult(true); },
            disposeWebAsync: () => { Interlocked.Increment(ref detachWebCalls); return Task.FromResult(new WebDisposeResult(1, false, null)); },
            waitTimeout: TimeSpan.FromSeconds(5));

        Assert.Equal(ExitOutcomeKind.ProceedToClose, detachRes.Kind);
        Assert.Equal(0, detachRes.StopRequestCount);
        Assert.Equal(0, detachStopCalls);
        Assert.Equal(0, detachWaitCalls);
        Assert.Equal(1, detachWebCalls);
        Assert.Null(detachRes.LedgerActiveAfterWait);
        Assert.False(File.Exists(detachStopFile));
        Assert.True(File.Exists(detachStatePath));
        var parsedAfterDetach = RunAllStateFile.TryParse(File.ReadAllText(detachStatePath));
        Assert.NotNull(parsedAfterDetach);
        Assert.False(parsedAfterDetach!.Finished);
        Assert.Equal(RunAllPresence.Running, RunAllStateFile.Judge(parsedAfterDetach, true, true, false));
        Assert.True(RunAllStateFile.HasActiveBatchFile(detachStatePath, ProbeOsProcess, _ => false, out var reconnectedAfterDetach));
        Assert.NotNull(reconnectedAfterDetach);
        Assert.Equal(detachStopFile, reconnectedAfterDetach!.StopFile);
        LogBoth(sb, $"OPTION_DETACH kind={detachRes.Kind} stopCount={detachRes.StopRequestCount} stateFinished={parsedAfterDetach.Finished} reconnectPresence=Running");

        // ② StopAndExit：单发写 stopFile（内容="stop"，重复触发不再写第二次 / StopRequestCount==1）并等退至完成返回 ProceedToClose
        var stopFlow = new ExitFlowCoordinator();
        var stopFile2 = Path.Combine(uiDir, "stop-exit.stop");
        var stopStatePath2 = Path.Combine(uiDir, "stop-state.json");
        File.WriteAllText(stopStatePath2, RunAllStateFile.Serialize(new RunAllStateInfo
        {
            Pid = livePid,
            StartedAtUtc = startUtc,
            ProcessStartUtc = startUtc,
            RunDir = runDir,
            Task = "main",
            Timeout = 60,
            Finished = false,
            StopFile = stopFile2,
        }));
        int writeStopCount = 0;
        bool stopBatchActive = true;
        var allowFinishTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopInfo = new RunAllStateInfo
        {
            Pid = livePid,
            StartedAtUtc = startUtc,
            ProcessStartUtc = startUtc,
            RunDir = runDir,
            Task = "main",
            Timeout = 60,
            Finished = false,
            StopFile = stopFile2,
        };

        // Two exit callers observe one simulated worker. Only that worker writes the final state.
        int workerFinished = 0;
        Task<ExitExecutionResult> InvokeStopAsync() => stopFlow.HandleStarRailStandaloneExitAsync(
            choice: ExitPromptChoice.StopAndExit,
            requestRailStopOnce: () =>
            {
                Interlocked.Increment(ref writeStopCount);
                Directory.CreateDirectory(Path.GetDirectoryName(stopFile2)!);
                File.WriteAllText(stopFile2, "stop");
            },
            waitRailExitAsync: async t =>
            {
                await allowFinishTcs.Task.WaitAsync(t);
                if (Interlocked.Exchange(ref workerFinished, 1) != 0) return true;
                stopBatchActive = false;
                File.WriteAllText(stopStatePath2, RunAllStateFile.Serialize(new RunAllStateInfo
                {
                    Pid = stopInfo.Pid,
                    StartedAtUtc = stopInfo.StartedAtUtc,
                    ProcessStartUtc = stopInfo.ProcessStartUtc,
                    RunDir = stopInfo.RunDir,
                    Task = stopInfo.Task,
                    Timeout = stopInfo.Timeout,
                    Finished = true,
                    StopFile = stopInfo.StopFile,
                }));
                return true;
            },
            disposeWebAsync: () => Task.FromResult(new WebDisposeResult(1, false, null)),
            waitTimeout: TimeSpan.FromSeconds(5));

        var stopTask1 = InvokeStopAsync();
        Assert.True(File.Exists(stopFile2));
        Assert.Equal("stop", File.ReadAllText(stopFile2));
        Assert.Equal(1, writeStopCount);
        var stopTask2 = InvokeStopAsync();
        allowFinishTcs.TrySetResult(true);
        var stopRes1 = await stopTask1;
        var stopRes2 = await stopTask2;

        Assert.Equal(ExitOutcomeKind.ProceedToClose, stopRes1.Kind);
        Assert.Equal(ExitOutcomeKind.ProceedToClose, stopRes2.Kind);
        Assert.Equal(1, stopRes1.StopRequestCount);
        Assert.Equal(1, stopRes2.StopRequestCount);
        Assert.Equal(1, writeStopCount);
        Assert.Equal("stop", File.ReadAllText(stopFile2));
        Assert.False(stopBatchActive);
        Assert.False(RunAllStateFile.HasActiveBatchFile(stopStatePath2, ProbeOsProcess, _ => false, out var afterStopActive));
        Assert.Null(afterStopActive);
        LogBoth(sb, $"OPTION_STOP kind1={stopRes1.Kind} kind2={stopRes2.Kind} stopCount1={stopRes1.StopRequestCount} stopCount2={stopRes2.StopRequestCount} writeCount={writeStopCount} stopFileContent={File.ReadAllText(stopFile2)} batchActive={stopBatchActive}");

        // ③ Cancel：不发 stop（StopRequestCount==0）、保持运行状态
        var cancelFlow = new ExitFlowCoordinator();
        var cancelStopFile = Path.Combine(uiDir, "cancel.stop");
        var cancelStatePath = Path.Combine(uiDir, "cancel-state.json");
        File.WriteAllText(cancelStatePath, RunAllStateFile.Serialize(new RunAllStateInfo
        {
            Pid = livePid,
            StartedAtUtc = startUtc,
            ProcessStartUtc = startUtc,
            RunDir = runDir,
            Task = "main",
            Timeout = 60,
            Finished = false,
            StopFile = cancelStopFile,
        }));
        int cancelStopCalls = 0;
        int cancelWaitCalls = 0;
        int cancelWebCalls = 0;
        var cancelRes = await cancelFlow.HandleStarRailStandaloneExitAsync(
            choice: ExitPromptChoice.Cancel,
            requestRailStopOnce: () => Interlocked.Increment(ref cancelStopCalls),
            waitRailExitAsync: _ => { Interlocked.Increment(ref cancelWaitCalls); return Task.FromResult(true); },
            disposeWebAsync: () => { Interlocked.Increment(ref cancelWebCalls); return Task.FromResult(new WebDisposeResult(1, false, null)); },
            waitTimeout: TimeSpan.FromSeconds(5));

        Assert.Equal(ExitOutcomeKind.Cancelled, cancelRes.Kind);
        Assert.Equal(0, cancelRes.StopRequestCount);
        Assert.Equal(0, cancelStopCalls);
        Assert.Equal(0, cancelWaitCalls);
        Assert.Equal(0, cancelWebCalls);
        Assert.False(File.Exists(cancelStopFile));
        Assert.True(RunAllStateFile.HasActiveBatchFile(cancelStatePath, ProbeOsProcess, _ => false, out var stillRunningInfo));
        Assert.NotNull(stillRunningInfo);
        Assert.False(stillRunningInfo!.Finished);
        Assert.Equal(RunAllPresence.Running, RunAllStateFile.Judge(stillRunningInfo, true, true, false));
        LogBoth(sb, $"OPTION_CANCEL kind={cancelRes.Kind} stopCount={cancelRes.StopRequestCount} stopCalls={cancelStopCalls} stateFinished={stillRunningInfo.Finished} presence=Running");
    }
}
