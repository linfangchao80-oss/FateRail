using System.Text.Json;
using Xunit;
using StarRailHandoff.App;

namespace GenshinMulti.Tests;

[Collection("Process ownership")]
public sealed class Acfix3Tests
{
    static TestSandbox Box()=>new("Guard3",Guid.NewGuid().ToString("N"));
    static string State(string root)=>Path.Combine(root,"out","state","login-holds.json");
    static string Candidate(int i)=>"sr_"+i.ToString("x32")+"_123.lkcred";
    static void Publish(string root, DateTimeOffset at)
    {
        var dir=Directory.CreateDirectory(Path.Combine(root,"out","state","login-events"));
        File.WriteAllText(Path.Combine(dir.FullName,$"123.{at.UtcTicks}.expired"),"");
    }

    [Theory]
    [InlineData("reason : account_login_expired",true)]
    [InlineData("reason ： account_login_expired",true)]
    [InlineData("reason : ACCOUNT_LOGIN_EXPIRED",false)]
    [InlineData("error : 账号登录过期，请重新登录。",true)]
    [InlineData("error : 账号登录过期,请重新登录或保存账号密码!",true)]
    [InlineData("error : 账号登录过期，已恢复",false)]
    [InlineData("reason : account_switch",false)]
    [InlineData("reason : network_timeout",false)]
    [InlineData("登录页面",false)]
    [InlineData("reason : stale_snapshot",false)]
    public void WorkerAndUiReason(string s,bool expected)
    {
        foreach(var prefix in new[]{"[交棒] ","[进游戏] "})
            Assert.Equal(expected,LoginSignals.Rail(prefix+s));
    }

    [Theory]
    [InlineData("",true)]
    [InlineData(" (diagnostics)",true)]
    [InlineData("\r",true)]
    [InlineData("\n",true)]
    public void ToastWithoutNewline(string suffix,bool expired)
    {
        using var box=Box();
        var file=Path.Combine(box.Root,"log");
        var guard=new LoginSignals(file);
        var json="""into OnShowUI {"event_name":"Common.Toast","element_data":[{"id":"Common.Toast.Notice","text":"登录状态失效，请重新登录"}]}""";
        File.WriteAllText(file,$"[{DateTime.Now.AddSeconds(1):yyyy-MM-dd HH:mm:ss.fff}] "+json[..^1]);
        Assert.False(guard.Expired());
        File.AppendAllText(file,"}"+suffix);
        Assert.Equal(expired,guard.Expired());
    }

    [Theory]
    [InlineData("距离 1","距离 2")]
    [InlineData("坐标 20","坐标 21")]
    [InlineData("耗时 1","耗时 2")]
    [InlineData("剩余 99","剩余 30")]
    [InlineData("10:11:12","11:12:13")]
    [InlineData("10%","20%")]
    [InlineData("elapsed=90","elapsed=91")]
    public void NoiseDoesNotAdvance(string before,string after)
    {
        var w=new ActivityWatch();
        var limit=TimeSpan.FromMinutes(10);
        Assert.False(w.Stalled(TimeSpan.Zero,ActivityWatch.Step("开始执行 A "+before),limit));
        Assert.True(w.Stalled(limit,ActivityWatch.Step("开始执行 A "+after),limit));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(8)]
    public void LoopEventuallyStops(int count)
    {
        var w=new ActivityWatch();
        for(int i=0;i<20;i++)
            Assert.Equal(i>=count+9,w.Stalled(TimeSpan.FromMinutes(i),"A"+i%count,TimeSpan.FromMinutes(10)));
    }

    [Theory]
    [InlineData("开始执行 X",true)]
    [InlineData("任务启动",true)]
    [InlineData("开始任务",true)]
    [InlineData("一条龙和配置组任务结束",false)]
    [InlineData("任务启动失败",false)]
    [InlineData("重试执行任务",false)]
    [InlineData("领取奖励",false)]
    public void BgiStart(string line,bool start)=>Assert.Equal(start,BgiWatch.StartLine(line));

    [Theory]
    [InlineData(-3600,false)]
    [InlineData(-5,false)]
    [InlineData(0,true)]
    [InlineData(3600,false)]
    public void BgiTime(int seconds,bool fresh)
    {
        var now=DateTime.Now;
        Assert.Equal(fresh,BgiWatch.FreshLine($"[{now.AddSeconds(seconds):yyyy-MM-dd HH:mm:ss.fff}] 开始执行",now));
    }

    [Fact]
    public void CompletionWithoutStartIsNotSuccess()
    {
        Assert.NotNull(new BgiWatch().Observe(TimeSpan.Zero,false,false,true,null,TimeSpan.FromMinutes(1),TimeSpan.FromMinutes(10)));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("backup")]
    [InlineData("empty")]
    [InlineData("deleted")]
    [InlineData("bad")]
    public void MirrorFailsClosed(string kind)
    {
        using var sb=Box();
        LoginHolds.MarkExpired(sb.Root,"R:123");
        var file=State(sb.Root);
        if(kind is "missing" or "deleted") File.Delete(file);
        if(kind is "backup" or "deleted") File.Delete(file+".bak");
        if(kind=="empty") File.WriteAllText(file,"{}");
        if(kind=="bad") File.WriteAllText(file,"null");
        Assert.False(LoginHolds.TryLoad(sb.Root,out _));
        if(kind is "backup" or "deleted") return;
        LoginHolds.RestoreBackup(sb.Root);
        Assert.True(LoginHolds.Held(sb.Root,"R:123"));
    }

    [Fact]
    public void WorkerReplaysOnceAndDoesNotRelockAfterVerification()
    {
        using var sb=Box();
        var now=DateTimeOffset.Now.AddMinutes(-1);
        Publish(sb.Root,now);
        Assert.True(LoginHolds.TakeAlert(sb.Root,"R:123"));
        Assert.False(LoginHolds.TakeAlert(sb.Root,"R:123"));
        Assert.True(LoginHolds.VerifyOriginal(sb.Root,"R:123",LoginHolds.Load(sb.Root)["R:123"]));
        Publish(sb.Root,now);
        Assert.False(LoginHolds.Held(sb.Root,"R:123"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AtomicReplacement(bool fail)
    {
        using var sb=Box();
        var dir=Directory.CreateDirectory(Path.Combine(sb.Root,"out","creds"));
        var path=Path.Combine(dir.FullName,"demo.lkcred");
        var original=Acfix5Tests.BackupFixture();
        File.WriteAllText(path,original);
        LoginHolds.MarkExpired(sb.Root,"G:1");
        var hold=LoginHolds.Load(sb.Root)["G:1"];
        void Run()=>LoginHolds.CommitSnapshot(sb.Root,"G:1","demo",hold,()=>{
            File.WriteAllText(path,"new");
            if(fail) throw new IOException("simulated");
        });
        if(fail) Assert.Throws<IOException>(Run); else Run();
        Assert.Equal(fail?original:"new",File.ReadAllText(path));
        Assert.Equal(fail,LoginHolds.Held(sb.Root,"G:1"));
        Assert.False(File.Exists(State(sb.Root)+".txn"));
    }

    [Fact]
    public void ReplacedCandidateRejectsLateCommit()
    {
        using var sb=Box();
        LoginHolds.MarkExpired(sb.Root,"G:1");
        var hold=LoginHolds.Load(sb.Root)["G:1"];
        LoginHolds.Stage(sb.Root,"G:1","relogin_"+Guid.NewGuid().ToString("N"),true);
        Assert.Throws<InvalidOperationException>(()=>LoginHolds.CommitSnapshot(sb.Root,"G:1","demo",hold,()=>Assert.Fail()));
    }

    [Fact]
    public void InterruptedCommitCanRestorePausedBackup()
    {
        using var sb=Box();
        LoginHolds.MarkExpired(sb.Root,"G:1");
        var expected=LoginHolds.Load(sb.Root)["G:1"];
        var dir=Directory.CreateDirectory(Path.Combine(sb.Root,"out","creds")).FullName;
        var file=Path.Combine(dir,"demo.lkcred");
        var original=Acfix5Tests.BackupFixture();
        File.WriteAllText(file,original);
        var backup=LoginHolds.BackupSnapshot(dir,"demo");
        File.WriteAllText(State(sb.Root)+".txn",JsonSerializer.Serialize(new{Key="G:1",Name="demo",Backup=Path.GetFileName(backup),Expected=expected}));
        File.WriteAllText(file,"interrupted");
        Assert.False(LoginHolds.TryLoad(sb.Root,out _));
        LoginHolds.RestoreBackup(sb.Root);
        Assert.True(LoginHolds.Held(sb.Root,"G:1"));
        Assert.Equal(original,File.ReadAllText(file));
    }

    [Fact]
    public void ProtectActiveAndUnmanagedRailFiles()
    {
        using var sb=Box();
        var rail=Path.Combine(sb.Root,"StarRail");
        var dir=Directory.CreateDirectory(Path.Combine(rail,"out","srcreds"));
        File.WriteAllText(Path.Combine(rail,"accounts.json"),JsonSerializer.Serialize(new{accounts=new[]{new{snapshot=Candidate(0)}}}));
        LoginHolds.MarkExpired(sb.Root,"R:123");
        string PathOf(int i)=>Path.Combine(dir.FullName,Candidate(i));
        for(int i=0;i<9;i++)
        {
            File.WriteAllText(PathOf(i),"mock");
            if(i==1) continue;
            LoginHolds.Stage(sb.Root,"R:123",Candidate(i),false);
            LoginHolds.TrackRailCapture(sb.Root,"123",Candidate(i),false);
            File.SetLastWriteTimeUtc(PathOf(i)+".pending",DateTime.UtcNow.AddDays(-50+i));
        }
        Assert.True(File.Exists(PathOf(0)));
        Assert.True(File.Exists(PathOf(1)));
        Assert.False(File.Exists(PathOf(2)));
        Assert.True(File.Exists(PathOf(8)));
    }

    [Fact]
    public void ManualRecoverySurvivesReload()
    {
        using var sb=Box();
        var day=new DayRun{Manual=true,Recovery=true,VerificationKeys=new(){"R:123"}};
        Automation.Save(DayRun.FileName(sb.Root,DateTime.Today),day);
        var loaded=DayRun.Load(sb.Root,DateTime.Today);
        Assert.True(loaded.Recovery);
        Assert.Contains("R:123",loaded.VerificationKeys);
    }

    [Fact]
    public void HistoricalExpiryCannotOverwriteCandidateOrSuccessfulRecovery()
    {
        using var sb=Box();
        var at=DateTimeOffset.Now.AddHours(-1);
        Assert.True(LoginHolds.ReplayRailExpiry(sb.Root,"123",at));
        LoginHolds.Stage(sb.Root,"R:123",Candidate(1),false);
        Assert.False(LoginHolds.ReplayRailExpiry(sb.Root,"123",at));
        Assert.True(LoginHolds.Register(sb.Root,"R:123",Candidate(1)));
        Assert.True(LoginHolds.Verified(sb.Root,"R:123",Candidate(1)));
        Assert.False(LoginHolds.ReplayRailExpiry(sb.Root,"123",at));
        Assert.False(LoginHolds.Held(sb.Root,"R:123"));
        Assert.False(LoginHolds.ReplayRailExpiry(sb.Root,"456",at.AddDays(-8)));
    }

    [Fact]
    public async Task TimedOutRequestRemainsTracked()
    {
        var pending=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? tracked=null;
        try {
            await Assert.ThrowsAsync<TimeoutException>(()=>MultiGameQueueCoordinator.BoundedStop(
                _=>pending.Task,TimeSpan.FromMilliseconds(80),work=>tracked=work));
            Assert.NotNull(tracked);
            Assert.False(tracked.IsCompleted);
        } finally { pending.TrySetResult(); }
        await tracked.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void CurrentTestProcessIsNotOwned()
    {
        using var p=System.Diagnostics.Process.GetCurrentProcess();
        Assert.False(OwnedProcesses.Matches(p));
    }
}
