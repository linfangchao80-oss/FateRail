using Xunit;
using StarRailHandoff.App;
namespace GenshinMulti.Tests;

public sealed class Acfix2Tests
{
    const string Payload = """into OnShowUI, params is: {"event_name":"Common.Toast","element_data":[{"id":"Common.Toast.Notice","text":"登录状态已失效，请重新登录。"}]} (Game.cs:42)""";
    static string Line(DateTime time) => $"[{time:yyyy-MM-dd HH:mm:ss.fff}] {Payload}\n";
    static readonly TimeSpan Ready=TimeSpan.FromMinutes(3), Idle=TimeSpan.FromMinutes(10);

    [Fact]
    public void FutureAndNoiseDoNotCount()
    {
        var now=DateTime.Now;
        Assert.False(LoginSignals.Toast(Line(now.AddHours(1)),now));
        Assert.True(LoginSignals.Toast(Line(now),now.AddSeconds(-1)));
        Assert.False(LoginSignals.Rail("[交棒] error : 账号登录过期，已恢复正常"));
        Assert.False(LoginSignals.Rail("[交棒] reason : account_mismatch"));
    }

    [Fact]
    public void LogRotationAndSplitUtf8()
    {
        using var sb=new TestSandbox("Guard","rotation");
        var path=Path.Combine(sb.Root,"game.log");
        var old=Line(DateTime.Now.AddSeconds(1));
        File.WriteAllText(path,old);
        var probe=new LoginSignals(path);
        Assert.False(probe.Expired());
        File.WriteAllText(path,"short\n");
        Assert.False(probe.Expired());
        var bytes=System.Text.Encoding.UTF8.GetBytes(Line(DateTime.Now.AddSeconds(1)));
        using(var f=File.Open(path,FileMode.Append)){f.Write(bytes[..^25]);}
        Assert.False(probe.Expired());
        using(var f=File.Open(path,FileMode.Append)){f.Write(bytes[^25..]);}
        File.AppendAllText(path,new string('x',250000));
        Assert.True(probe.Expired());
    }

    [Fact]
    public void CorruptionDoesNotSilentlyReleaseAccounts()
    {
        using var sb=new TestSandbox("Guard","broken");
        var path=Path.Combine(sb.Root,"out","state","login-holds.json");
        LoginHolds.MarkExpired(sb.Root,"G:1");
        File.WriteAllText(path,"{broken");
        Assert.False(LoginHolds.TryLoad(sb.Root,out _));
        Assert.Throws<InvalidDataException>(()=>LoginHolds.Held(sb.Root,"G:1"));
        LoginHolds.RestoreBackup(sb.Root);
        Assert.True(LoginHolds.Held(sb.Root,"G:1"));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!,"*.bad-*"));
    }

    [Fact]
    public void RailRequiresExactFreshRegistrationAndVerification()
    {
        using var sb=new TestSandbox("Guard","rail");
        var candidate="sr_"+Guid.NewGuid().ToString("N")+"_12.lkcred";
        LoginHolds.MarkExpired(sb.Root,"R:12");
        Assert.Throws<InvalidDataException>(()=>LoginHolds.Stage(sb.Root,"R:12","../other",true));
        Assert.True(LoginHolds.Stage(sb.Root,"R:12",candidate,false));
        Assert.False(LoginHolds.Register(sb.Root,"R:12","old.lkcred"));
        Assert.False(LoginHolds.Verified(sb.Root,"R:12",candidate));
        Assert.True(LoginHolds.Register(sb.Root,"R:12",candidate));
        Assert.True(LoginHolds.Held(sb.Root,"R:12"));
        Assert.False(LoginHolds.Verified(sb.Root,"R:12","other"));
        Assert.True(LoginHolds.Verified(sb.Root,"R:12",candidate));
        Assert.False(LoginHolds.Held(sb.Root,"R:12"));
    }

    [Fact]
    public void BgiWaitsForProcessAndNeverInfersCompletionFromExit()
    {
        var b=new BgiWatch();
        Assert.Null(b.Observe(TimeSpan.Zero,true,false,false,null,Ready,Idle));
        Assert.NotNull(b.Observe(Ready,true,false,false,null,Ready,Idle));
        Assert.Null(b.Observe(TimeSpan.Zero,true,true,false,"任务启动",Ready,Idle));
        Assert.NotNull(b.Observe(Ready,true,false,false,null,Ready,Idle));
        Assert.NotNull(b.Observe(Ready,false,true,false,null,Ready,Idle));
        Assert.Null(b.Observe(Ready,false,false,true,null,Ready,Idle));
        Assert.NotNull(new BgiWatch().Observe(Ready,true,true,false,null,Ready,Idle));
        Assert.Null(new BgiWatch().Observe(TimeSpan.FromMinutes(2),true,true,false,null,Ready,TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public void RepeatedFailuresDoNotAdvanceAndLongTasksAreConfigurable()
    {
        var timer=new ActivityWatch();
        for(int i=0;i<=30;i++)
            Assert.Equal(i>=10,timer.Stalled(TimeSpan.FromMinutes(i),ActivityWatch.Step($"地图追踪 到达点位失败 重试 {i}"),Idle));
        Assert.False(new ActivityWatch().Stalled(TimeSpan.FromMinutes(15),null,TimeSpan.FromMinutes(30)));
        Assert.NotNull(ActivityWatch.Step("[交棒] [任务进展] 9"));
        Assert.Null(ActivityWatch.Step("任务启动失败，等待 3 秒"));
        Assert.Equal(ActivityWatch.Step("开始执行 A 耗时2"),ActivityWatch.Step("开始执行 A 耗时4"));
    }

    [Fact]
    public async Task StopCommandCannotConsumeEntireGracePeriod()
    {
        var blocked=new TaskCompletionSource();
        try
        {
            await Assert.ThrowsAsync<TimeoutException>(()=>MultiGameQueueCoordinator.BoundedStop(
                _=>blocked.Task,TimeSpan.FromMilliseconds(60)).WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally { blocked.TrySetResult(); }
    }

    [Fact]
    public void SnapshotBackupIsBoundedAndIsolated()
    {
        using var sb=new TestSandbox("Guard","backup");
        var fake=Path.Combine(sb.Root,"demo.lkcred");
        for(int i=0;i<7;i++)
        {
            File.WriteAllText(fake,"dummy"+i);
            LoginHolds.BackupSnapshot(sb.Root,"demo");
        }
        Assert.Equal(5,Directory.GetFiles(Path.Combine(sb.Root,"before-relogin","demo")).Length);
        Assert.Equal("dummy6",File.ReadAllText(fake));
    }

    [Fact]
    public void ExplicitExpirySurvivesIncompleteBatch()
    {
        var state=RunAllLogParser.ParseLines(new[]{"######## [1/1] demo（UID=123456789）实例=a ########",
            "② 进游戏结束 exit=0","③ 交棒开始（任务=main）","[交棒] reason : account_login_expired","[停止] 清理失败"});
        Assert.True(state.Accounts.Single().LoginExpired);
        Assert.False(state.Ended);
    }

    [Fact]
    public void ForceCannotReleaseAnotherOrNewerHold()
    {
        using var sb=new TestSandbox("Guard","force");
        var key="G:123";
        LoginHolds.MarkExpired(sb.Root,key);
        var before=LoginHolds.Load(sb.Root)[key];
        Assert.False(LoginHolds.VerifyOriginal(sb.Root,"G:124",before));
        Assert.True(LoginHolds.VerifyOriginal(sb.Root,key,before));
        LoginHolds.MarkExpired(sb.Root,key);
        var candidate="relogin_"+Guid.NewGuid().ToString("N");
        LoginHolds.Stage(sb.Root,key,candidate,true);
        Assert.False(LoginHolds.VerifyOriginal(sb.Root,key,before));
        Assert.True(LoginHolds.Held(sb.Root,key));
    }

    [Fact]
    public void ExpiredCandidateCannotUnblockAccount()
    {
        using var sb=new TestSandbox("Guard","expired-again");
        const string key="G:456";
        var name="relogin_"+Guid.NewGuid().ToString("N");
        LoginHolds.MarkExpired(sb.Root,key);
        LoginHolds.Stage(sb.Root,key,name,true);
        LoginHolds.MarkExpired(sb.Root,key);
        Assert.False(LoginHolds.Verified(sb.Root,key,name));
        Assert.True(LoginHolds.Held(sb.Root,key));
    }

    [Fact]
    public void OldHistoryIsPrunedButActiveHoldPersists()
    {
        using var sb=new TestSandbox("Guard","history");
        var path=Path.Combine(sb.Root,"out","state","login-holds.json");
        var old=DateTimeOffset.Now.AddDays(-120);
        File.WriteAllText(path,System.Text.Json.JsonSerializer.Serialize(new Dictionary<string,LoginHold>{
             ["G:1"]=new(old,old.AddDays(1)),["R:1"]=new(old)}));
        LoginHolds.MarkExpired(sb.Root,"G:2");
        Assert.False(LoginHolds.Load(sb.Root).ContainsKey("G:1"));
        Assert.True(LoginHolds.Held(sb.Root,"R:1"));
    }

    [Fact]
    public void CutAndRefilledLogOfSameLengthIsRead()
    {
        using var sb=new TestSandbox("Guard","refill");
        string path=Path.Combine(sb.Root,"test.log");
        var valid=Line(DateTime.Now.AddSeconds(1));
        File.WriteAllText(path,valid.Replace("失效","正常"));
        var probe=new LoginSignals(path);
        File.WriteAllText(path,valid);
        Assert.True(probe.Expired());
    }

    [Fact]
    public void ExistingAutomationGetsDefaults()
    {
        var opts=System.Text.Json.JsonSerializer.Deserialize<Automation>("{}")!;
        Assert.Equal(10,opts.RailIdle);
        Assert.Equal(10,opts.GenshinIdle);
        Assert.Equal(90,opts.Timeout);
        opts.RailIdle=0;
        Assert.Throws<InvalidDataException>(()=>Automation.ValidateOrThrow(opts));
    }
}
