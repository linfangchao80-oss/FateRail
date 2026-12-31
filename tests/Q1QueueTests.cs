using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Dual.Web;

namespace GenshinMulti.Tests;

public sealed class Q1QueueTests
{
    [Fact]
    public async Task LoginExpiry_DoesNotRetryOrBlockFollowingThree()
    {
        using var sb = new TestSandbox("Q1", "Q1-340");
        Automation.Save(Path.Combine(sb.Root,"automation.json"), new Automation { Retries=2, Makeup=true });
        int alerts=0;
        var host = new StubHost(sb.Log,(cat,msg,ct)=>{
            if(cat == QqNotifyCategory.FailureAlert)
            {
                alerts++;
                throw new IOException("offline");
            }
            return Task.CompletedTask;
        });
        var runner = new StubRunner(outcome:new GameRunOutcome(GameOutcomeKind.LoginExpired,LoginHolds.Status,LoginHolds.Guidance,true));
        var coordinator = new MultiGameQueueCoordinator(new[] { runner },host,TimeSpan.FromSeconds(5));
        var items = Enumerable.Range(1,4).Select(i=>new WorkItem("G:test"+i,"账号"+i)).ToArray();
        var req = new QueueStartRequest(sb.Root,QueueRunMode.Normal,null,items,new[]{"G:"},null,false,true);
        await coordinator.RunAsync(req);
        var day = DayRun.Load(sb.Root,DateTime.Today);
        var first = day.Rows[items[0].Key];
        Assert.True(first.Blocked);
        Assert.Equal(1,first.Attempts);
        Assert.Equal(0,first.Repairs);
        Assert.True(LoginHolds.Held(sb.Root,items[0].Key));
        Assert.All(items.Skip(1), x => Assert.Equal("成功",day.Rows[x.Key].State));
        await coordinator.RunAsync(req);
        Assert.Equal(1,alerts);
        var name="relogin_"+Guid.NewGuid().ToString("N");
        Assert.True(LoginHolds.Stage(sb.Root,items[0].Key,name,true));
        Assert.True(LoginHolds.Verified(sb.Root,items[0].Key,name));
        var next = new MultiGameQueueCoordinator(new[] {new StubRunner(outcome:new GameRunOutcome(GameOutcomeKind.Succeeded,"成功","",true))},host);
        await next.RunAsync(new QueueStartRequest(sb.Root,QueueRunMode.RetryFailed,null,items.Take(1).ToArray(),new[]{"G:"},null,false,true));
        Assert.Equal("成功",DayRun.Load(sb.Root,DateTime.Today).Rows[items[0].Key].State);
    }

    [Fact]
    public async Task RecoveryAfterMidnightNeverAppliesPowerOrClearsHoldOnStubSuccess()
    {
        using var sb=new TestSandbox("Q1","Recovery340");
        Automation.Save(Path.Combine(sb.Root,"automation.json"),new Automation{After=3,Makeup=true,Retries=2});
        var item=new WorkItem("G:123456789","demo");
        LoginHolds.MarkExpired(sb.Root,item.Key);
        LoginHolds.Stage(sb.Root,item.Key,"relogin_"+Guid.NewGuid().ToString("N"),true);
        var host=new StubHost(sb.Log);
        var queue=new MultiGameQueueCoordinator(new[]{new StubRunner(outcome:new GameRunOutcome(GameOutcomeKind.Succeeded,"成功","",true))},host);
        var req=new QueueStartRequest(sb.Root,QueueRunMode.Recovery,null,new[]{item},new[]{"G:"},null,false,true);
        var result=await queue.RunAsync(req);
        Assert.Equal(0,result.Code);
        Assert.Equal(0,result.PendingPostActionCode);
        Assert.Equal(1,DayRun.Load(sb.Root,DateTime.Today).Rows[item.Key].Attempts);
        Assert.True(LoginHolds.Held(sb.Root,item.Key));
    }

    [Fact]
    public async Task T17_ResumeAfterFailedVerificationCannotUseRetryBudget()
    {
        using var sb=new TestSandbox("Q1","T17");
        var item=new WorkItem("G:123","test");
        var day=new DayRun{Force=true,Active=true,Items=new(){item},VerificationKeys=new(){item.Key}};
        day.Rows[item.Key]=new Outcome{State="失败",Attempts=1};
        Automation.Save(DayRun.FileName(sb.Root,DateTime.Today),day);
        Automation.Save(Path.Combine(sb.Root,"automation.json"),new Automation{Retries=3,Makeup=true});
        var queue=new MultiGameQueueCoordinator(new[]{new StubRunner(outcome:
            new GameRunOutcome(GameOutcomeKind.Succeeded,"成功","unexpected",true))},new StubHost(sb.Log));
        var result=await queue.RunAsync(new QueueStartRequest(sb.Root,QueueRunMode.Resume,null,null,new[]{"G:"},null,false,true));
        var row=DayRun.Load(sb.Root,DateTime.Today).Rows[item.Key];
        Assert.Equal(2,result.Code);
        Assert.Equal("失败",row.State);
        Assert.Equal(1,row.Attempts);
        Assert.Equal(0,row.Repairs);
    }

    [Fact]
    public async Task T21_WebRestoreRejectedByCoordinator()
    {
        using var sb=new TestSandbox("Q1","T21");
        var day=new DayRun{Recovery=true,Manual=true,Active=true,Items=new(){new WorkItem("G:123","test")}};
        Automation.Save(DayRun.FileName(sb.Root,DateTime.Today),day);
        var queue=new MultiGameQueueCoordinator(new[]{new StubRunner()},new StubHost(sb.Log));
        var result=await queue.RunAsync(new QueueStartRequest(sb.Root,QueueRunMode.Resume,null,null,new[]{"G:"},null,true,false));
        Assert.Equal(1,result.Code);
        Assert.Contains("桌面",result.Message);
        Assert.True(DayRun.Load(sb.Root,DateTime.Today).Active);
    }

    [Fact]
    public async Task T22_ScheduledSlotNotConsumedWhenTransactionExists()
    {
        using var sb=new TestSandbox("Q1","T22");
        LoginHolds.MarkExpired(sb.Root,"G:1");
        File.WriteAllText(Path.Combine(sb.Root,"out","state","login-holds.json.txn"),"{}");
        var queue=new MultiGameQueueCoordinator(new[]{new StubRunner()},new StubHost(sb.Log));
        var result=await queue.RunAsync(new QueueStartRequest(sb.Root,QueueRunMode.Normal,new ScheduleSettings(),null,new[]{"G:"},null,false,false));
        Assert.Equal(1,result.Code);
        Assert.Contains(LoginHolds.Warning,result.Message);
        Assert.Empty(DayRun.Load(sb.Root,DateTime.Today).Fired);
    }

    [Fact]
    public async Task A29_WebForceResumeRejected()
    {
        using var sb=new TestSandbox("Q1","A29");
        var day=new DayRun{Force=true,Active=true,Items=new(){new WorkItem("G:123","test")}};
        Automation.Save(DayRun.FileName(sb.Root,DateTime.Today),day);
        var q=new MultiGameQueueCoordinator(new[]{new StubRunner()},new StubHost(sb.Log));
        var r=await q.RunAsync(new QueueStartRequest(sb.Root,QueueRunMode.Resume,null,null,new[]{"G:"},null,true,false));
        Assert.Contains("桌面",r.Message);
        Assert.True(DayRun.Load(sb.Root,DateTime.Today).Active);
    }

    [Fact]
    public async Task A28_PauseCannotRestartVerification()
    {
        using var sb=new TestSandbox("Q1","A28");
        LoginHolds.MarkExpired(sb.Root,"G:123");
        var runner=new StubRunner();
        var q=new MultiGameQueueCoordinator(new[]{runner},new StubHost(sb.Log));
        var stop=new TaskCompletionSource<GameRunOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts=0;
        runner.PauseTask=()=>{
            attempts++;
            q.RequestPause();
            return stop.Task;
        };
        runner.Stopping=()=>stop.TrySetResult(new GameRunOutcome(GameOutcomeKind.Cancelled,"中止","",false));
        await q.RunAsync(new QueueStartRequest(sb.Root,QueueRunMode.Force,null,new[]{new WorkItem("G:123","test")},new[]{"G:"},null,false,true)).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(1,attempts);
        var row=DayRun.Load(sb.Root,DateTime.Today).Rows["G:123"];
        Assert.True(row.Blocked);
        Assert.Equal(1,row.Attempts);
        Assert.True(LoginHolds.Held(sb.Root,"G:123"));
    }

    [Fact] public async Task B17_GraceFailedAfterExit(){
        using var b=new TestSandbox("Q1","B17");
        var r=new StubRunner();var q=new MultiGameQueueCoordinator([r],new StubHost(b.Log));
        var done=new TaskCompletionSource<GameRunOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        r.PauseTask=()=>{q.RequestSkip();return done.Task;};
        r.Stopping=()=>{r.Residual=true;done.SetResult(new GameRunOutcome(GameOutcomeKind.Cancelled,"取消","",false));throw new TimeoutException();};
        await q.RunAsync(new QueueStartRequest(b.Root,QueueRunMode.Normal,null,[new WorkItem("G:1","a")],["G:"],null,false,true)).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(1,r.Cleaned);Assert.False(r.Residual);
    }
    [Fact] public async Task B32_ResumeAfterPause(){
        using var b=new TestSandbox("Q1","B32");
        LoginHolds.MarkExpired(b.Root,"G:1");
        var r=new StubRunner();var q=new MultiGameQueueCoordinator([r],new StubHost(b.Log));
        int calls=0;
        var done=new TaskCompletionSource<GameRunOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        r.PauseTask=()=>{calls++;q.RequestPause();return done.Task;};
        r.Stopping=()=>done.TrySetResult(new GameRunOutcome(GameOutcomeKind.Cancelled,"取消","",false));
        await q.RunAsync(new QueueStartRequest(b.Root,QueueRunMode.Force,null,[new WorkItem("G:1","a")],["G:"],null,false,true));
        var day=DayRun.Load(b.Root,DateTime.Today);Assert.True(day.Rows["G:1"].Blocked);
        day.Active=true;Automation.Save(DayRun.FileName(b.Root,DateTime.Today),day);
        var next=new MultiGameQueueCoordinator([r],new StubHost(b.Log));
        await next.RunAsync(new QueueStartRequest(b.Root,QueueRunMode.Resume,null,null,["G:"],null,false,true));
        Assert.Equal(1,calls);Assert.Equal(1,DayRun.Load(b.Root,DateTime.Today).Rows["G:1"].Attempts);
    }
    [Fact] public async Task B33_CancelAndCrash(){
        using var b=new TestSandbox("Q1","B33");LoginHolds.MarkExpired(b.Root,"G:1");
        var r=new StubRunner();int n=0;r.PauseTask=()=>{n++;return Task.FromCanceled<GameRunOutcome>(new CancellationToken(true));};
        var q=new MultiGameQueueCoordinator([r],new StubHost(b.Log));
        await q.RunAsync(new QueueStartRequest(b.Root,QueueRunMode.Force,null,[new WorkItem("G:1","a")],["G:"],null,false,true));
        var day=DayRun.Load(b.Root,DateTime.Today);
        Assert.True(day.Rows["G:1"].Blocked);
        day.Active=true;day.Rows["G:1"].State="运行中";day.Rows["G:1"].Blocked=false;
        Automation.Save(DayRun.FileName(b.Root,DateTime.Today),day);
        await new MultiGameQueueCoordinator([r],new StubHost(b.Log)).RunAsync(new QueueStartRequest(b.Root,QueueRunMode.Resume,null,null,["G:"],null,false,true));
        Assert.Equal(1,n);Assert.True(DayRun.Load(b.Root,DateTime.Today).Rows["G:1"].Blocked);
    }
    [Fact] public async Task B35_LoopbackRecovery(){
        using var b=new TestSandbox("Q1","B35");int calls=0;
        var r=new StubRunner{PauseTask=()=>{calls++;return Task.FromResult(new GameRunOutcome(GameOutcomeKind.Succeeded,"成功","",true));}};
        var q=new MultiGameQueueCoordinator([r],new StubHost(b.Log));
        var port=TestSandbox.GetFreeLoopbackPort();var password=Guid.NewGuid().ToString("N");
        await using var server=new PanelServer(WebConfig.Create(true,port,password),async(cmd,ct)=>{
            if(cmd.action!="recover")return Reply.Error("action");
            var result=await q.RunAsync(new QueueStartRequest(b.Root,QueueRunMode.Resume,null,null,["G:"],null,true,true));
            return result.Code==0?Reply.Ok("done"):Reply.Error(result.Message);
        },loopback:true);
        await server.StartAsync();
        foreach(bool force in new[]{true,false}){
            var day=new DayRun{Active=true,Force=force,Items=[new WorkItem("G:1","a")]};
            day.Rows["G:1"]=new Outcome();Automation.Save(DayRun.FileName(b.Root,DateTime.Today),day);
            var reply=await TestSandbox.SendWebCommandAsync(port,password,new WebCommand("recover"));
            Assert.Equal(force?409:200,(int)reply.Status);Assert.Equal(force?0:1,calls);
        }
    }
    [Fact] public async Task ScheduleRefusesUnresolvedRailIndex(){
        using var b=new TestSandbox("Q1","rail-schedule");
        var settings=new AppSettings();settings.Schedule.Enabled=true;settings.Schedule.RailOnly=true;
        AppSettingsService.Save(b.Root,settings);
        var plan=AppSettingsService.Load(b.Root,out _).Schedule;
        var dir=Directory.CreateDirectory(Path.Combine(b.Root,"StarRail","out","srcreds")).FullName;
        File.WriteAllText(Path.Combine(dir,"1.index-txn"),"{}");
        var runner=new StubRunner{Rail=true};
        var q=new MultiGameQueueCoordinator([runner],new StubHost(b.Log));
        var result=await q.RunAsync(new QueueStartRequest(b.Root,QueueRunMode.Normal,plan,null,["R:"],null,false,false));
        Assert.Contains("索引事务",result.Message);
        Assert.Empty(DayRun.Load(b.Root,DateTime.Today).Fired);
    }
    private sealed class StubHost : IQueueRuntimeHost
    {
        private readonly Action<string> _log;
        private readonly Func<QqNotifyCategory, string, CancellationToken, Task>? _onNotify;
        public int NotifyCalls;
        public StubHost(Action<string> log, Func<QqNotifyCategory, string, CancellationToken, Task>? onNotify = null) { _log = log; _onNotify = onNotify; }
        public Task EnsureVaultReadyAsync(string projectRoot, CancellationToken ct) => Task.CompletedTask;
        public IDisposable? TryAcquireGameLock(string projectRoot, out string error) { error = ""; return new Noop(); }
        public bool CanStartNewQueue(bool isScheduled) => true;
        public Task PrepareUiForQueueAsync(CancellationToken ct) => Task.CompletedTask;
        public void ReportLog(LogEvent evt) => _log($"[HOST][{evt.Level}] {evt.Message}");
        public void ReportWebTrace(string itemKey, string stageText, bool persist = true) => _log($"[TRACE] {itemKey}: {stageText}");
        public Task NotifyQqAsync(QqNotifyCategory category, string message, CancellationToken ct)
        {
            var n = Interlocked.Increment(ref NotifyCalls);
            _log($"[NOTIFY #{n}] cat={category} len={message.Length}");
            return _onNotify != null ? _onNotify(category, message, ct) : Task.CompletedTask;
        }
        public Task RunPostActionCountdownAsync(int afterActionCode, Action<string> reportHint, CancellationToken ct) => Task.CompletedTask;
        public string SanitizeDetail(string value) => value;
        private sealed class Noop : IDisposable { public void Dispose() { } }
    }

    private sealed class StubRunner : IGameTaskRunner
    {
        private readonly Func<WorkItem, Outcome, string>? _formatBrief;
        private readonly GameRunOutcome? _outcome;
        public bool Rail;
        public GameDescriptor Descriptor => Rail?new("starrail","R:","星铁","星铁","异常"):new("genshin", "G:", "原神(桩)", "原神日常(桩)", "原神异常(桩)");
        public bool Residual;
        public int Cleaned;
        public bool IsGameOrHostBusy() => Residual;
        public Task ForceKillResidualProcessesAsync(CancellationToken ct = default) {Cleaned++;Residual=false;return Task.CompletedTask;}
        public Func<Task<GameRunOutcome>>? PauseTask;
        public Action? Stopping;
        public StubRunner(Func<WorkItem, Outcome, string>? formatBrief = null, GameRunOutcome? outcome = null) { _formatBrief = formatBrief; _outcome = outcome; }
        public Task<GamePrepareResult> PrepareAsync(GamePrepareRequest request, CancellationToken ct)
        {
            var items = new List<WorkItem>(request.ExplicitItems ?? Array.Empty<WorkItem>());
            if(Rail)items.Add(new WorkItem("R:1","rail"));
            return Task.FromResult(items.Count == 0
                ? GamePrepareResult.NotParticipating
                : new GamePrepareResult(true, items, "stub-task", new StubSession(Descriptor, _formatBrief, _outcome){PauseTask=PauseTask,Stopping=Stopping}));
        }
        public string FormatWebAlias(WorkItem item) => item.Label;
        public string FormatBriefLine(string projectRoot, WorkItem item, Outcome row)
            => _formatBrief != null ? _formatBrief(item, row) : $"{item.Label} · {row.State}";
    }

    private sealed class StubSession : IGameRunSession
    {
        private readonly Func<WorkItem, Outcome, string>? _formatBrief;
        private readonly GameRunOutcome? _outcome;
        public GameDescriptor Descriptor { get; }
        public Func<Task<GameRunOutcome>>? PauseTask;
        public Action? Stopping;
        public StubSession(GameDescriptor desc, Func<WorkItem, Outcome, string>? formatBrief, GameRunOutcome? outcome = null) { Descriptor = desc; _formatBrief = formatBrief; _outcome = outcome; }
        public Task<GameRunOutcome> RunAccountAsync(GameRunRequest request, IProgress<GameRunProgress> progress, CancellationToken ct)
            => PauseTask?.Invoke() ?? Task.FromResult(_outcome?.Kind == GameOutcomeKind.LoginExpired && request.QueueIndex > 1
                ? new GameRunOutcome(GameOutcomeKind.Succeeded,"成功","",true) : _outcome ?? new GameRunOutcome(GameOutcomeKind.Cancelled, "中止", "模拟中止以触发 finally 通知", CompletedCleanly: false));
        public Task RequestGracefulStopAsync(GameStopReason reason, CancellationToken ct = default) {Stopping?.Invoke();return Task.CompletedTask;}
        public string FormatBriefLine(WorkItem item, Outcome row)
            => _formatBrief != null ? _formatBrief(item, row) : $"{item.Label} · {row.State}";
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Q1_01_NotifyQqThrowsInFinally_ShouldStillResetCoordinatorToIdle()
    {
        using var sb = new TestSandbox("Q1", "Q1-01");
        Automation.Save(Path.Combine(sb.Root, "automation.json"), new Automation { Retries = 0, Timeout = 10 });
        var shouldThrow = true;
        var host = new StubHost(sb.Log, (cat, msg, ct) =>
        {
            if (shouldThrow && cat != QqNotifyCategory.QueueStart)
            {
                sb.Log($"INJECTING NotifyQqAsync throw for cat={cat}");
                throw new InvalidOperationException("Simulated QQ Notify failure in finally");
            }
            return Task.CompletedTask;
        });
        var coordinator = new MultiGameQueueCoordinator(new[] { new StubRunner() }, host, TimeSpan.FromSeconds(5));
        var req = new QueueStartRequest(sb.Root, QueueRunMode.Normal, null, new[] { new WorkItem("G:fake_acc_1", "虚构号1") }, new[] { "G:" }, null, false, true);

        Exception? firstEx = null;
        try { var r = await coordinator.RunAsync(req); sb.Log($"FIRST_RUN_RETURNED code={r.Code} msg={r.Message}"); }
        catch (Exception ex) { firstEx = ex; sb.Log($"FIRST_RUN_THREW {ex.GetType().FullName}: {ex.Message}"); sb.Log($"STACK: {ex.StackTrace}"); }

        var isRunningAfterFirst = coordinator.IsRunning;
        var stateAfterFirst = coordinator.Snapshot.State;
        sb.Log($"AFTER_FIRST isRunning={isRunningAfterFirst} state={stateAfterFirst} stage={coordinator.Snapshot.StageText}");

        shouldThrow = false;
        Exception? secondEx = null;
        QueueRunResult? secondRes = null;
        try
        {
            secondRes = await coordinator.RunAsync(new QueueStartRequest(sb.Root, QueueRunMode.Normal, null, new[] { new WorkItem("G:fake_acc_2", "虚构号2") }, new[] { "G:" }, null, false, true));
            sb.Log($"SECOND_RUN_RETURNED code={secondRes.Code} msg={secondRes.Message}");
        }
        catch (Exception ex) { secondEx = ex; sb.Log($"SECOND_RUN_THREW {ex.GetType().FullName}: {ex.Message}"); }

        var dayAfter = DayRun.Load(sb.Root, DateTime.Today);
        sb.Log($"DAY_LEDGER_ACTIVE={dayAfter.Active} firstNotifyCalls={host.NotifyCalls} firstEx={firstEx?.GetType().Name ?? "none"} secondEx={secondEx?.GetType().Name ?? "none"}");

        Assert.False(isRunningAfterFirst, $"NotifyQqAsync 抛异常后 coordinator.IsRunning 仍为 true（state={stateAfterFirst}），协调器死锁。");
        Assert.Equal(QueueLifecycleState.Idle, stateAfterFirst);
        Assert.Null(secondEx);
        Assert.True(secondRes != null && !secondRes.Message.Contains("正在运行", StringComparison.Ordinal), $"第二次启动被拒：{secondRes?.Message}");
    }

    [Fact]
    public async Task Q1_02_FormatBriefLineThrowsInFinally_ShouldStillResetCoordinatorToIdle()
    {
        using var sb = new TestSandbox("Q1", "Q1-02");
        Automation.Save(Path.Combine(sb.Root, "automation.json"), new Automation { Retries = 0, Timeout = 10 });
        var shouldThrowBrief = true;
        var runner = new StubRunner((item, row) =>
        {
            if (shouldThrowBrief)
            {
                sb.Log($"INJECTING FormatBriefLine throw for item={item.Key}");
                throw new InvalidOperationException("Simulated FormatBriefLine failure during finally LINQ eval");
            }
            return $"{item.Label} · {row.State}";
        });
        var coordinator = new MultiGameQueueCoordinator(new[] { runner }, new StubHost(sb.Log), TimeSpan.FromSeconds(5));
        var req = new QueueStartRequest(sb.Root, QueueRunMode.Normal, null, new[] { new WorkItem("G:fake_acc_1", "虚构号1") }, new[] { "G:" }, null, false, true);

        try { var r = await coordinator.RunAsync(req); sb.Log($"FIRST_RUN_RETURNED code={r.Code} msg={r.Message}"); }
        catch (Exception ex) { sb.Log($"FIRST_RUN_THREW {ex.GetType().FullName}: {ex.Message}"); }

        var isRunningAfterFirst = coordinator.IsRunning;
        var stateAfterFirst = coordinator.Snapshot.State;
        sb.Log($"AFTER_FIRST isRunning={isRunningAfterFirst} state={stateAfterFirst}");

        shouldThrowBrief = false;
        Exception? secondEx = null;
        try { var r2 = await coordinator.RunAsync(req); sb.Log($"SECOND_RUN_RETURNED code={r2.Code} msg={r2.Message}"); }
        catch (Exception ex) { secondEx = ex; sb.Log($"SECOND_RUN_THREW {ex.GetType().FullName}: {ex.Message}"); }

        Assert.False(isRunningAfterFirst, $"FormatBriefLine 抛异常后 coordinator.IsRunning 仍为 true（state={stateAfterFirst}），协调器死锁。");
        Assert.Equal(QueueLifecycleState.Idle, stateAfterFirst);
        Assert.Null(secondEx);
    }

    [Fact]
    public async Task Q1_03_NormalCompletion_NotifyQqThrows_ShouldStillResetAndReturnCleanResult()
    {
        using var sb = new TestSandbox("Q1", "Q1-03");
        Automation.Save(Path.Combine(sb.Root, "automation.json"), new Automation { Retries = 0, Timeout = 10 });
        var shouldThrow = true;
        var injectedCategories = new List<QqNotifyCategory>();
        var host = new StubHost(sb.Log, (cat, msg, ct) =>
        {
            if (shouldThrow && cat is QqNotifyCategory.PerGameReport or QqNotifyCategory.DualQueueSummary)
            {
                injectedCategories.Add(cat);
                sb.Log($"INJECTING NotifyQqAsync throw for cat={cat}");
                throw new InvalidOperationException($"Simulated QQ Notify failure for {cat}");
            }
            return Task.CompletedTask;
        });
        var runner = new StubRunner(outcome: new GameRunOutcome(GameOutcomeKind.Succeeded, "成功", "模拟正常完成", CompletedCleanly: true));
        var coordinator = new MultiGameQueueCoordinator(new[] { runner }, host, TimeSpan.FromSeconds(5));
        var req = new QueueStartRequest(sb.Root, QueueRunMode.Normal, null, new[] { new WorkItem("G:fake_acc_1", "虚构号1") }, new[] { "G:" }, null, false, true);

        var firstRes = await coordinator.RunAsync(req);
        var isRunningAfterFirst = coordinator.IsRunning;
        var stateAfterFirst = coordinator.Snapshot.State;
        var idleTask = coordinator.WaitForIdleAsync();
        sb.Log($"FIRST_RUN_RETURNED code={firstRes.Code} msg={firstRes.Message}");
        sb.Log($"AFTER_FIRST isRunning={isRunningAfterFirst} state={stateAfterFirst} idleCompleted={idleTask.IsCompleted} injected={string.Join(",", injectedCategories)}");

        Assert.Equal(0, firstRes.Code);
        Assert.False(coordinator.IsRunning);
        Assert.Equal(QueueLifecycleState.Idle, coordinator.Snapshot.State);
        Assert.True(idleTask.IsCompleted);
        await idleTask;
        Assert.Equal(2, injectedCategories.Count);
        Assert.Contains(QqNotifyCategory.PerGameReport, injectedCategories);
        Assert.Contains(QqNotifyCategory.DualQueueSummary, injectedCategories);

        shouldThrow = false;
        var secondRes = await coordinator.RunAsync(new QueueStartRequest(sb.Root, QueueRunMode.Normal, null, new[] { new WorkItem("G:fake_acc_2", "虚构号2") }, new[] { "G:" }, null, false, true));
        var dayAfter = DayRun.Load(sb.Root, DateTime.Today);
        sb.Log($"SECOND_RUN_RETURNED code={secondRes.Code} msg={secondRes.Message} DAY_LEDGER_ACTIVE={dayAfter.Active}");
        Assert.Equal(0, secondRes.Code);
        Assert.False(secondRes.Message.Contains("正在运行", StringComparison.Ordinal));
        Assert.False(secondRes.Message.Contains("已有任务", StringComparison.Ordinal));
        Assert.False(dayAfter.Active);
    }
}