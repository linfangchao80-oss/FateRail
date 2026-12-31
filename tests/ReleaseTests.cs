using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Dual.Vault;
using StarRailHandoff.App;
using Xunit;
namespace GenshinMulti.Tests;

public sealed class ReleaseTests
{
    static TestSandbox Box()=>new("Release",Guid.NewGuid().ToString("N"));
    static string Event(string name="Main")=>$"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] into OnShowUI {{\"event_name\":\"{name}\"}}\n";
    [Fact] public void B01_FirstReadDenied(){
        using var b=Box();var f=Path.Combine(b.Root,"game");
        var guard=new LoginSignals(f);
        using(File.Create(f)){guard.Expired();Assert.True(guard.ReadError);}
        File.WriteAllText(f,Event());guard.Expired();Assert.False(guard.CanRenew);
    }
    [Fact] public void B02_InitialFragmentLost(){
        using var b=Box();var f=Path.Combine(b.Root,"game");
        var guard=new LoginSignals(f);
        File.WriteAllText(f,Event("Common.Toast")[..^4]);guard.Expired();
        File.WriteAllText(f,Event());guard.Expired();Assert.False(guard.CanRenew);
    }
    [Fact] public void B03_LoadingOnly(){
        using var b=Box();var f=Path.Combine(b.Root,"game");
        var guard=new LoginSignals(f){IndependentWorld=true};
        File.WriteAllText(f,Event("Loading")+Event("LoginPage"));guard.Expired();Assert.False(guard.CanRenew);
    }
    [Fact] public void B04_BrokenToast(){
        using var b=Box();var f=Path.Combine(b.Root,"game");
        var guard=new LoginSignals(f);
        File.WriteAllText(f,Event()+Event("Common.Toast"));Assert.False(guard.Expired());Assert.False(guard.CanRenew);
    }
    static string? Poll(BgiWatch w,int seconds,int generation,params string[] events)=>
        w.Poll(TimeSpan.FromSeconds(seconds),generation,true,true,false,events.Length>0,events,TimeSpan.FromSeconds(60),TimeSpan.FromSeconds(180));
    [Fact] public void B10_RebuildAfterLongRun(){
        using var box=Box();
        var log=Path.Combine(box.Root,"bgi.log");
        var cursor=new Orchestrator.LogCursor{Since=DateTime.Now.AddMinutes(-20)};
        var w=new BgiWatch();
        File.WriteAllText(log,"任务启动\n开始战斗\n");
        Orchestrator.ReadLogIncrement(log,cursor);
        Assert.True(cursor.AnyTaskStarted);Assert.Null(Poll(w,1,cursor.Generation,cursor.NewLines.ToArray()));
        File.WriteAllText(log,"");
        Orchestrator.ReadLogIncrement(log,cursor);
        Assert.False(cursor.AnyTaskStarted);Assert.Null(Poll(w,1200,cursor.Generation,cursor.NewLines.ToArray()));
        Assert.NotNull(Poll(w,1261,cursor.Generation));
    }
    [Fact] public void B11_DelayedStartAfterRebuild(){
        var w=new BgiWatch();Assert.Null(Poll(w,1200,1));Assert.Null(Poll(w,1250,1,"任务启动"));Assert.Null(Poll(w,1290,1,"开始战斗"));
    }
    [Fact] public void B12_MultipleTransitionsPerPoll(){
        var w=new BgiWatch();
        for(int i=0;i<9;i++)Assert.Null(Poll(w,60*i,0,"开始战斗","完成战斗","开始战斗","完成战斗"));
        Assert.NotNull(Poll(w,700,0,"完成战斗"));
    }
    [Fact] public async Task B18_Escalate(){
        var gate=new StopGate();var t=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int global=0;
        var local=gate.Start(this,()=>t.Task);
        var next=gate.Start(this,()=>{global++;return Task.CompletedTask;},true);
        Assert.NotSame(local,next);t.SetResult();await next;Assert.Equal(1,global);
    }
    [Fact] public void B19_UnregisteredProcess(){
        using var p=Process.GetCurrentProcess();
        Assert.False(OwnedProcesses.Remember(p,p.MainModule!.FileName!,1));
    }
    [Fact] public void B24_VaultV2(){
        using var b=Box();var id=Guid.NewGuid();var master=RandomNumberGenerator.GetBytes(32);
        byte[] plain=JsonSerializer.SerializeToUtf8Bytes(new{uid="1",valueCount=2,values=new[]{new{name="__LastUid___1",bytes="MQA="},new{name="MIHOYOSDK_ADL_PROD_CN_1",bytes="AQ=="}}});
        var data=GameVault.TransformSnapshot(id,master,"genshin-cn","1","Identity",plain,true);
        var file=Path.Combine(b.Root,"demo.lkcred");
        void Save()=>File.WriteAllText(file,JsonSerializer.Serialize(new{format="GenshinCred/v2",name="demo",uid="1",game="genshin-cn",scope="Identity",valueCount=2,plaintextSha256=Convert.ToHexString(SHA256.HashData(plain)),vaultPayload=data}));
        void Verify()=>LoginHolds.ValidateBackup(b.Root,file,"demo","G:1",(_,game,uid,scope,box)=>GameVault.TransformSnapshot(id,master,game,uid,scope,box,false));
        Save();Verify();data[0]^=1;Save();Assert.ThrowsAny<CryptographicException>(Verify);
        CryptographicOperations.ZeroMemory(master);
    }
    [Fact] public void B25_BadCopiesNeverPrune(){
        using var b=Box();var f=Path.Combine(b.Root,"demo.lkcred");File.WriteAllText(f,Acfix5Tests.BackupFixture());
        var good=LoginHolds.BackupSnapshot(b.Root,"demo")!; File.WriteAllText(f,"{");
        for(int i=0;i<8;i++)Assert.ThrowsAny<JsonException>(()=>LoginHolds.BackupSnapshot(b.Root,"demo",x=>LoginHolds.ValidateBackup(b.Root,x,"demo","G:1")));
        Assert.True(File.Exists(good));Assert.Single(Directory.GetFiles(Path.GetDirectoryName(good)!));
    }
    static void Commit(bool damaged,string key){
        using var b=Box();var dir=Directory.CreateDirectory(Path.Combine(b.Root,"out","creds")).FullName;
        var f=Path.Combine(dir,"demo.lkcred");var staged=f+".stage";
        File.WriteAllText(f,damaged?"{":Acfix5Tests.BackupFixture());File.WriteAllText(staged,Acfix5Tests.BackupFixture());
        LoginHolds.MarkExpired(b.Root,key);LoginHolds.Stage(b.Root,key,"relogin_"+Guid.NewGuid().ToString("N"),true);
        LoginHolds.CommitSnapshot(b.Root,key,"demo",LoginHolds.Load(b.Root)[key],()=>File.Move(staged,f,true),null,"1",staged);
        LoginHolds.ValidateBackup(b.Root,f,"demo","G:1");Assert.False(LoginHolds.Held(b.Root,key));
        if(damaged)Assert.Single(Directory.GetFiles(dir,"*.damaged-*"));
    }
    [Fact] public void B26_ReplaceDamaged()=>Commit(true,"G:1");
    [Fact] public void B27_LegacyNumericId()=>Commit(false,"G:2");
    [Fact] public void B30_SeparateLoginTimes(){
        using var b=Box();var start=DateTime.Today.AddDays(-1);
        var d=Directory.CreateDirectory(Path.Combine(b.Root,"StarRail","out","full-run",start.ToString("yyyyMMdd-HHmmss"))).FullName;
        File.WriteAllText(Path.Combine(d,"summary.json"),JsonSerializer.Serialize(new[]{1,2}.Select(i=>new{Index=i,Uid=i.ToString(),Step="交棒",Exit=0,Result="SUCCESS",EnterAt=start.AddHours(i)})));
        RunAllLogParser.ReplayRecent(b.Root,DateTime.Now,Assert.Fail);
        foreach(int i in new[]{1,2})Assert.Equal(new DateTimeOffset(start.AddHours(i)),LoginHistoryService.Load(b.Root).LastLogin["R:"+i].LoginAt);
    }
    [Fact] public void B31_DeniedHistory(){
        using var b=Box();Directory.CreateDirectory(Path.Combine(b.Root,"StarRail","out","full-run"));
        var w=new List<string>();RunAllLogParser.ReplayRecent(b.Root,DateTime.Now,w.Add,_=>throw new UnauthorizedAccessException());Assert.Single(w);
    }
    [Fact] public async Task B34_AfterAcknowledgement(){
        using var b=Box();var cfg=new QqNotifySettings{Enabled=true,AppId="fake",GroupOpenId="fake",ClientSecret="dummy"};
        LoginHolds.MarkExpired(b.Root,"R:1");int calls=0;
        await QqDelivery.QueueExpiry(b.Root,cfg,"R:1",_=>{},_=>{calls++;return Task.FromResult((false,"[未发送] offline"));});
        Assert.False(LoginHolds.Load(b.Root)["R:1"].AlertPending);
        var f=Directory.GetFiles(Path.Combine(b.Root,"out","qq-history"),"*.json").Single();
        File.WriteAllText(f,"{");
        Task Flush()=>QqDelivery.Deliver(b.Root,cfg,null,_=>{},_=>{calls++;return Task.FromResult((true,"ok"));});
        await Flush();var e=Automation.Read<QqDelivery.Entry>(f);Assert.Equal("待补发",e.State);
        e.Next=DateTime.MinValue;Automation.Save(f,e);await Flush();await Flush();
        Assert.Equal(2,calls);Assert.Equal("成功",Automation.Read<QqDelivery.Entry>(f).State);
    }
    [Fact] public void B36_SchedulePreflight(){
        using var b=Box();var dir=Directory.CreateDirectory(Path.Combine(b.Root,"StarRail","out","srcreds")).FullName;
        File.WriteAllText(Path.Combine(dir,"1.index-txn"),"{}");
        LoginHolds.CheckSchedule(b.Root,["R:2"]);Assert.Throws<InvalidDataException>(()=>LoginHolds.CheckSchedule(b.Root,["R:1"]));
        Assert.Empty(DayRun.Load(b.Root,DateTime.Today).Fired);
    }
}
