using System.Diagnostics;
using System.Text.Json;
using StarRailHandoff.App;
using Xunit;

namespace GenshinMulti.Tests;

[Collection("Process ownership")]
public sealed class Acfix5Tests
{
    internal static string BackupFixture()
    {
        byte[] data=JsonSerializer.SerializeToUtf8Bytes(new{uid="1",valueCount=1,values=new[]{new{name="__LastUid___1",bytes="MQA="}}});
        var enc=System.Security.Cryptography.ProtectedData.Protect(data,null,System.Security.Cryptography.DataProtectionScope.CurrentUser);
        return JsonSerializer.Serialize(new{format="GenshinCred/v1",uid="1",name="demo",valueCount=1,
            plaintextSha256=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)),payloadDpapiBase64=Convert.ToBase64String(enc)});
    }
    static TestSandbox Box()=>new("Acfix5",Guid.NewGuid().ToString("N"));
    static string State(string root)=>Path.Combine(root,"out","state","login-holds.json");
    static string Evidence(DateTime t)=>$"[{t:yyyy-MM-dd HH:mm:ss.fff}] into OnShowUI {{\"event_name\":\"Main\"}}\n";

    [Fact]
    public void A06_BlankInvalidAndUnrelatedLog()
    {
        using var box=Box();
        var file=Path.Combine(box.Root,"log");
        var guard=new LoginSignals(file);
        foreach(var text in new[]{"\n","fresh log\n",Evidence(DateTime.Now.AddSeconds(1)).Replace("}","")}){
            File.AppendAllText(file,text);
            Assert.False(guard.Expired());Assert.False(guard.CanRenew);
        }
        File.AppendAllText(file,Evidence(DateTime.Now.AddSeconds(1)));
        Assert.False(guard.Expired());Assert.True(guard.CanRenew);
    }
    [Fact]
    public void A07_ReplacedOrInterruptedLog()
    {
        using var box=Box();
        var path=Path.Combine(box.Root,"game");
        var guard=new LoginSignals(path);
        File.WriteAllText(path,Evidence(DateTime.Now.AddSeconds(1)));
        guard.Expired();Assert.True(guard.CanRenew);
        File.WriteAllText(path,Evidence(DateTime.Now.AddDays(-1)));
        guard.Expired();Assert.False(guard.CanRenew);
        File.AppendAllText(path,Evidence(DateTime.Now.AddSeconds(1)));
        guard.Expired();Assert.False(guard.CanRenew);
    }
    [Fact]
    public void A11_SwitchOnlyChecksStorage()
    {
        using var box=Box();
        LoginHolds.MarkExpired(box.Root,"G:1");
        Assert.Null(LoginHolds.ForLaunch(box.Root,"G:1",true));
        File.WriteAllText(State(box.Root)+".txn","{}");
        Assert.Throws<InvalidDataException>(()=>LoginHolds.ForLaunch(box.Root,"G:1",true));
    }
    static (string snapshot,string backup) Stale(string root)
    {
        LoginHolds.MarkExpired(root,"G:1");
        var dir=Directory.CreateDirectory(Path.Combine(root,"out","creds")).FullName;
        string file=Path.Combine(dir,"demo.lkcred");
        File.WriteAllText(file,BackupFixture());
        string copy=LoginHolds.BackupSnapshot(dir,"demo")!;
        var tx=new{Key="G:1",Name="demo",Backup=Path.GetFileName(copy),Expected=LoginHolds.Load(root)["G:1"],Digest=LoginHolds.SnapshotDigest(copy)};
        File.WriteAllText(State(root)+".txn",JsonSerializer.Serialize(tx));
        File.WriteAllText(file,"interrupted");
        return (file,copy);
    }
    [Fact]
    public void A12_DamagedBackupNeverOverwrites()
    {
        using var box=Box();
        var (file,copy)=Stale(box.Root);
        foreach(var bytes in new[]{"orig",""}){
            File.WriteAllText(copy,bytes);
            Assert.Throws<InvalidDataException>(()=>LoginHolds.RestoreBackup(box.Root));
            Assert.Equal("interrupted",File.ReadAllText(file));
            Assert.True(File.Exists(State(box.Root)+".txn"));
        }
    }
    [Fact]
    public void A13_RecoveryCanRestart()
    {
        using var box=Box();
        var (file,copy)=Stale(box.Root);
        using(var busy=File.Open(file,FileMode.Open,FileAccess.Read,FileShare.None))
            Assert.True(Record.Exception(()=>LoginHolds.RestoreBackup(box.Root)) is IOException or UnauthorizedAccessException);
        Assert.Equal("interrupted",File.ReadAllText(file));
        Assert.True(File.Exists(State(box.Root)+".txn"));
        LoginHolds.RestoreBackup(box.Root);
        Assert.Equal(File.ReadAllText(copy),File.ReadAllText(file));
        Assert.True(LoginHolds.Held(box.Root,"G:1"));
    }
    [Fact]
    public void A18_NotificationDoesNotInvalidateProof()
    {
        using var box=Box();
        LoginHolds.MarkExpired(box.Root,"G:1");
        var expected=LoginHolds.Load(box.Root)["G:1"];
        var path=Path.Combine(Directory.CreateDirectory(Path.Combine(box.Root,"out","creds")).FullName,"demo.lkcred");
        File.WriteAllText(path,BackupFixture());
        Assert.True(LoginHolds.AcknowledgeAlert(box.Root,"G:1",expected.DetectedAt));
        LoginHolds.CommitSnapshot(box.Root,"G:1","demo",expected,()=>File.WriteAllText(path,"new"));
        Assert.False(LoginHolds.Held(box.Root,"G:1"));
        Assert.False(expected.SameProof(expected with {Candidate="other"}));
    }
    static Process Dummy()=>Process.Start(new ProcessStartInfo("pwsh"){
        Arguments="-NoProfile -NonInteractive -Command Start-Sleep -Milliseconds 2200",
        UseShellExecute=false,CreateNoWindow=true})!;
    static string WaitModulePath(Process p)
    {
        for(int i=0;i<40;i++)
        {
            try { if(p.MainModule?.FileName is {Length:>0} path) return path; }
            catch(System.ComponentModel.Win32Exception) { }
            Thread.Sleep(25);
        }
        return p.MainModule!.FileName!;
    }
    [Fact]
    public void A19_OnlyOneOfTwoPeersOwned()
    {
        using var a=Dummy();using var b=Dummy();
        try {
            OwnedProcesses.BeginAttempt();
            OwnedProcesses.Remember(a,WaitModulePath(a),a.StartTime.ToUniversalTime().Ticks);
            var calls=new List<int>();
            foreach(var p in new[]{a,b})OwnedProcesses.TryStopOwned(p,x=>calls.Add(x.Id));
            Assert.Equal(a.Id,Assert.Single(calls));
        } finally {OwnedProcesses.BeginAttempt();a.WaitForExit(6000);b.WaitForExit(6000);}
    }
    [Fact]
    public void A20_ReplacementBeforeRegistration()
    {
        using var first=Dummy();
        var ticks=first.StartTime.ToUniversalTime().Ticks;
        Assert.True(first.WaitForExit(10000));
        using var next=Dummy();
        OwnedProcesses.BeginAttempt();
        OwnedProcesses.Remember(next,WaitModulePath(next),ticks);
        Assert.False(OwnedProcesses.TryStopOwned(next,_=>Assert.Fail()));
        next.WaitForExit(6000);
    }
    [Fact]
    public async Task A21_StopRequestsShareFailure()
    {
        var gate=new StopGate();
        var wait=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls=0;
        var all=new Task[32];
        Parallel.For(0,32,i=>all[i]=gate.Start(this,()=>{Interlocked.Increment(ref calls);return wait.Task;}));
        wait.SetException(new IOException("stop failed"));
        await Assert.ThrowsAsync<IOException>(()=>Task.WhenAll(all));
        Assert.Equal(1,calls);
    }
    [Fact]
    public void A25_TransitionsAndNumberedNoise()
    {
        var idle=TimeSpan.FromMinutes(3);
        var watch=new ActivityWatch();var fake=new ActivityWatch();
        for(int i=0;i<9;i++){
            Assert.False(watch.Stalled(TimeSpan.FromMinutes(i),ActivityWatch.Step(i%2==0?"开始战斗":"完成战斗"),idle));
            Assert.Equal(i>=3,fake.Stalled(TimeSpan.FromMinutes(i),ActivityWatch.Step($"开始执行任务 第{i}轮"),idle));
        }
    }
    [Fact]
    public void A26_RealTruncateAndRebuild()
    {
        using var box=Box();
        var log=Path.Combine(box.Root,"bgi.log");
        var cur=new Orchestrator.LogCursor{Since=DateTime.Now.AddSeconds(-4)};
        File.WriteAllText(log,"开始执行 旧任务\n领取奖励\n一条龙和配置组任务结束\n");
        Orchestrator.ReadLogIncrement(log,cur);
        Assert.True(cur.FinishedSeen);
        File.WriteAllText(log,"旧数据\n");
        Orchestrator.ReadLogIncrement(log,cur);
        Assert.Empty(cur.NewLines);Assert.Null(cur.CurrentSubtask);Assert.False(cur.FinishedSeen);
        Assert.True(BgiWatch.FreshLine($"[{DateTime.Now:HH:mm:ss}] 任务启动",cur.Since,true,DateTime.Today,true));
        Assert.False(BgiWatch.FreshLine($"[{DateTime.Now:HH:mm:ss}] 任务启动",cur.Since,true,DateTime.Today,false));
        var t=DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        File.AppendAllText(log,$"[{t}] 任务启动\n[{t}] 一条龙和配置组任务结束\n");
        Orchestrator.ReadLogIncrement(log,cur);
        Assert.True(cur.FinishedSeen);Assert.Equal(2,cur.NewLines.Count);
        cur=new Orchestrator.LogCursor{Since=DateTime.Now.AddDays(-1),CurrentDate=DateTime.Today.AddDays(-1)};
        File.WriteAllText(Path.Combine(box.Root,$"better-genshin-impact{cur.CurrentDate:yyyyMMdd}.log"),"开始执行 真任务\n");
        File.WriteAllText(Path.Combine(box.Root,$"better-genshin-impact{DateTime.Today:yyyyMMdd}.log"),"领取奖励\n一条龙和配置组任务结束\n");
        Orchestrator.ReadBgiLogIncrement(box.Root,cur);
        Assert.True(cur.FinishedSeen);Assert.Equal(3,cur.NewLines.Count);
    }
    [Fact]
    public void A27_LockedLogUsesSummary()
    {
        using var box=Box();
        var start=DateTime.Today.AddDays(-2);
        var dir=Directory.CreateDirectory(Path.Combine(box.Root,"StarRail","out","full-run",start.ToString("yyyyMMdd-HHmmss"))).FullName;
        using var busy=File.Open(Path.Combine(dir,"run.log"),FileMode.Create,FileAccess.ReadWrite,FileShare.None);
        File.WriteAllText(Path.Combine(dir,"summary.json"),"""[{"Index":1,"Uid":"987654321","Step":"交棒","Exit":0,"Result":"SUCCESS"}]""");
        var warnings=new List<string>();
        RunAllLogParser.ReplayRecent(box.Root,DateTime.Now,warnings.Add);
        Assert.NotEmpty(warnings);
        Assert.Equal(new DateTimeOffset(start),LoginHistoryService.Load(box.Root).LastLogin["R:987654321"].LoginAt);
    }
    [Fact]
    public async Task A30_DamagedQueueAndDuplicate()
    {
        using var box=Box();
        const string key="R:123";
        LoginHolds.MarkExpired(box.Root,key);
        var cfg=new QqNotifySettings{Enabled=true,AppId="fake",GroupOpenId="fake",ClientSecret="dummy"};
        var state=State(box.Root);
        var before=File.ReadAllText(state);
        int calls=0;
        Task Send()=>QqDelivery.QueueExpiry(box.Root,cfg,key,_=>{},msg=>{calls++;return Task.FromResult((false,"[未发送] offline"));});
        await Send();
        var path=Directory.GetFiles(Path.Combine(box.Root,"out","qq-history"),"*.json").Single();
        File.WriteAllText(path,"{");
        void Replay(){File.WriteAllText(state,before);File.WriteAllText(state+".bak",before);}
        Replay();await Send();Assert.Equal(1,calls);
        Assert.Equal("待补发",Automation.Read<QqDelivery.Entry>(path).State);
        // Even loss of both copies must not suppress a replayed event.
        File.Delete(path+".pending");File.WriteAllText(path,"{");
        Replay();await Send();Assert.Equal(2,calls);
        Replay();await Send();Assert.Equal(2,calls);
        Assert.False(LoginHolds.Load(box.Root)[key].AlertPending);
    }
}
