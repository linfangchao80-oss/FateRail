using System.Diagnostics;
using StarRailHandoff.App;
using Xunit;

namespace GenshinMulti.Tests;

[Collection("Process ownership")]
public sealed class Acfix4Tests
{
    static TestSandbox Box()=>new("Acfix4",Guid.NewGuid().ToString("N"));
    static string State(string root)=>Path.Combine(root,"out","state","login-holds.json");

    [Fact]
    public void T06_UnknownPeerIsNeverOwned()
    {
        using var self=Process.GetCurrentProcess();
        OwnedProcesses.BeginAttempt();
        var calls=new List<int>();
        Assert.False(OwnedProcesses.TryStopOwned(self,p=>calls.Add(p.Id)));
        OwnedProcesses.Remember(self,Path.Combine(Path.GetTempPath(),self.ProcessName+".exe"));
        Assert.False(OwnedProcesses.TryStopOwned(self,p=>calls.Add(p.Id)));
        Assert.Empty(calls);
        // Use a recording callback only. No process termination.
        try
        {
            OwnedProcesses.Remember(self,self.MainModule!.FileName!);
            Assert.True(OwnedProcesses.TryStopOwned(self,p=>calls.Add(p.Id)));
            Assert.Equal(self.Id,Assert.Single(calls));
        }
        finally { OwnedProcesses.BeginAttempt(); }
    }

    [Fact]
    public void T07_ReusedPidNeedsTimeAndPath()
    {
        Assert.True(OwnedProcesses.SameLaunch(11,"a.exe",11,"A.exe"));
        Assert.False(OwnedProcesses.SameLaunch(11,"a.exe",12,"a.exe"));
        Assert.False(OwnedProcesses.SameLaunch(11,"a.exe",11,"b.exe"));
    }

    [Fact]
    public async Task T08_WaitForActualStop()
    {
        var gate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending=OwnedProcesses.AwaitStop(global=>{Assert.False(global);return gate.Task;});
        Assert.False(pending.IsCompleted);
        gate.SetResult();
        await pending;
    }

    [Fact]
    public void T11_UnreadableLogBlocksRenewal()
    {
        using var b=Box();
        var path=Path.Combine(b.Root,"game.log");
        var detector=new LoginSignals(path);
        Assert.False(detector.Expired());
        Assert.False(detector.CanRenew);
        File.WriteAllText(path,$"[{DateTime.Now.AddSeconds(1):yyyy-MM-dd HH:mm:ss.fff}] into OnShowUI {{\"event_name\":\"Main\"}}");
        Assert.False(detector.Expired());
        Assert.True(detector.CanRenew);
        using var locked=File.Open(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None);
        Assert.False(detector.Expired());
        Assert.False(detector.CanRenew);
    }

    [Theory]
    [InlineData("journal")]
    [InlineData("snapshot")]
    [InlineData("mirror")]
    [InlineData("main")]
    public void T12_RollbackEachPhase(string phase)
    {
        using var b=Box();
        var file=Path.Combine(Directory.CreateDirectory(Path.Combine(b.Root,"out","creds")).FullName,"demo.lkcred");
        var original=Acfix5Tests.BackupFixture();
        File.WriteAllText(file,original);
        LoginHolds.MarkExpired(b.Root,"G:1");
        var old=LoginHolds.Load(b.Root)["G:1"];
        var ex=Assert.Throws<IOException>(()=>LoginHolds.CommitSnapshot(b.Root,"G:1","demo",old,
            ()=>File.WriteAllText(file,"new"),s=>{if(s==phase)throw new IOException(s);}));
        Assert.Equal(phase,ex.Message);
        Assert.Equal(original,File.ReadAllText(file));
        Assert.Equal(old,LoginHolds.Load(b.Root)["G:1"]);
        Assert.False(File.Exists(State(b.Root)+".txn"));
    }

    [Fact]
    public void T14_BothEmpty()
    {
        using var b=Box();
        LoginHolds.MarkExpired(b.Root,"G:1");
        foreach(var suffix in new[]{"",".bak"}) File.WriteAllText(State(b.Root)+suffix,"{}");
        Assert.False(LoginHolds.TryLoad(b.Root,out _));
    }

    [Fact]
    public void T14_WholeStateFolderMissing()
    {
        using var b=Box();
        LoginHolds.MarkExpired(b.Root,"R:1");
        Directory.Move(Path.Combine(b.Root,"out","state"),Path.Combine(b.Root,"out","state-lost"));
        Assert.False(LoginHolds.TryLoad(b.Root,out _));
    }

    static void Batch(string root,DateTime start,string uid,string line)
    {
        var dir=Directory.CreateDirectory(Path.Combine(root,"StarRail","out","full-run",start.ToString("yyyyMMdd-HHmmss")));
        File.WriteAllLines(Path.Combine(dir.FullName,"run.log"),new[]{
            $"[{start:yyyy-MM-dd HH:mm:ss}] ######## [1/1] A（UID={uid}）实例=a ########",
            $"[{start.AddMinutes(1):yyyy-MM-dd HH:mm:ss}] "+line});
    }

    [Fact]
    public void T15_MidnightHistoryAndSummaryFallback()
    {
        using var b=Box();
        var at=DateTime.Today.AddDays(-1).AddSeconds(-30);
        Batch(b.Root,at,"123456789","② 进游戏结束 exit=0");
        var path=Directory.CreateDirectory(Path.Combine(b.Root,"StarRail","out","full-run",at.AddHours(-1).ToString("yyyyMMdd-HHmmss")));
        File.WriteAllText(Path.Combine(path.FullName,"summary.json"),"""[{"Index":1,"Uid":"987654321","Step":"交棒","Exit":0,"Result":"SUCCESS"}]""");
        RunAllLogParser.ReplayRecent(b.Root,DateTime.Now,s=>Assert.Fail(s));
        var h=LoginHistoryService.Load(b.Root);
        Assert.Equal(new DateTimeOffset(at.AddMinutes(1)),h.LastLogin["R:123456789"].LoginAt);
        Assert.Equal(new DateTimeOffset(at.AddHours(-1)),h.LastLogin["R:987654321"].LoginAt);
    }

    [Fact]
    public void T16_MultipleDaysAndRestoredAccount()
    {
        using var b=Box();
        foreach(var n in new[]{1,3,6,8}) Batch(b.Root,DateTime.Now.AddDays(-n),"12345678"+n,"[交棒] reason : account_login_expired");
        void Replay()=>RunAllLogParser.ReplayRecent(b.Root,DateTime.Now,s=>Assert.Fail(s));
        Replay();
        var rows=LoginHolds.Load(b.Root);
        Assert.Equal(3,rows.Count);
        Assert.DoesNotContain("R:123456788",rows.Keys);
        const string key="R:123456783";
        Assert.True(LoginHolds.VerifyOriginal(b.Root,key,rows[key]));
        Replay();
        Assert.False(LoginHolds.Held(b.Root,key));
    }

    [Fact]
    public void T17_ForceResumeNeverRepeatsVerification()
    {
        using var b=Box();
        var d=new DayRun{Force=true,VerificationKeys=new(){"R:123"}};
        d.Rows["R:123"]=new Outcome{Attempts=1,State="失败"};
        Automation.Save(DayRun.FileName(b.Root,DateTime.Today),d);
        d=DayRun.Load(b.Root,DateTime.Today);
        foreach(var repair in new[]{true,false})
            Assert.True(d.VerificationSpent("R:123",d.Rows["R:123"],repair));
        Assert.False(d.VerificationSpent("R:456",new Outcome{Attempts=1},false));
    }

    [Fact]
    public async Task T18_QqHandoffAndRetryFromDisk()
    {
        using var b=Box();
        const string key="R:123456789";
        LoginHolds.MarkExpired(b.Root,key);
        var cfg=new QqNotifySettings{AppId="fake",GroupOpenId="fake_group",ClientSecret="dummy"};
        int calls=0;
        Task<(bool,string)> Fail(string text){calls++;return Task.FromResult((false,"[未发送] offline"));}
        await QqDelivery.QueueExpiry(b.Root,cfg,key,_=>{},Fail);
        Assert.True(LoginHolds.Load(b.Root)[key].AlertPending);
        cfg.Enabled=true;
        await QqDelivery.QueueExpiry(b.Root,cfg,key,_=>{},Fail);
        Assert.Equal(1,calls);
        Assert.False(LoginHolds.Load(b.Root)[key].AlertPending);
        var file=Directory.GetFiles(Path.Combine(b.Root,"out","qq-history"),"*.json").Single();
        var entry=Automation.Read<QqDelivery.Entry>(file);
        Assert.Equal("待补发",entry.State);
        entry.Next=DateTime.Now.AddMinutes(-1);
        Automation.Save(file,entry);
        await QqDelivery.Deliver(b.Root,cfg,null,_=>{},s=>Task.FromResult((true,"sent")));
        Assert.Equal("成功",Automation.Read<QqDelivery.Entry>(file).State);
    }

    [Fact]
    public void T19_RebuiltBgiLogRequiresFreshDate()
    {
        var now=DateTime.Now.AddSeconds(-5);
        Assert.True(BgiWatch.FreshLine("任务启动",now));
        Assert.False(BgiWatch.FreshLine("任务启动",now,true));
        Assert.False(BgiWatch.FreshLine("一条龙和配置组任务结束",now,true));
        Assert.True(BgiWatch.FreshLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] 任务启动",now,true));
    }

    [Fact]
    public void T20_NineStepCycleStops()
    {
        var watch=new ActivityWatch();
        for(int i=0;i<=18;i++)
            Assert.Equal(i==18,watch.Stalled(TimeSpan.FromMinutes(i),"step"+i%9,TimeSpan.FromMinutes(10)));
    }

    [Fact]
    public void T21_WebCannotRecoverDesktopOnly()
    {
        Assert.True(new DayRun{Recovery=true}.DesktopRecoveryOnly);
        Assert.True(new DayRun{Force=true}.DesktopRecoveryOnly);
        Assert.False(new DayRun().DesktopRecoveryOnly);
    }

    [Fact]
    public void T22_PendingTransactionBlocksScheduledAccount()
    {
        using var b=Box();
        LoginHolds.MarkExpired(b.Root,"G:1");
        File.WriteAllText(State(b.Root)+".txn","{}");
        Assert.Throws<InvalidDataException>(()=>LoginHolds.Load(b.Root));
        Assert.Throws<InvalidDataException>(()=>LoginHolds.Held(b.Root,"R:2"));
    }
}
