using GenshinMulti;
using GenshinMulti.App.Services;
using System.Diagnostics;

void Test(bool value,string label)
{
    if(!value) throw new Exception(label);
    Console.WriteLine("PASS "+label);
}
var reminder=new ExitReminder();
reminder.Sample(false,false);
Test(!reminder.Pending,"idle startup");
reminder.Sample(true,false);
reminder.Sample(false,false);
Test(reminder.Pending && reminder.Take()==null,"manual exit");
reminder.Sample(false,false);
Test(!reminder.Pending,"cancel does not repeat");
reminder.Arm("demo");
reminder.Sample(true,false);
reminder.Sample(false,false);
Test(reminder.Pending && reminder.Take()=="demo","switch target");
reminder.Sample(true,true);
reminder.Sample(false,false);
Test(!reminder.Pending,"batch suppression");
reminder.Arm("old");
reminder.Sample(false,false);
reminder.Sample(true,false);
Test(!reminder.Pending && reminder.Target==null,"discard stale target");
BatchReport batch = new();
batch.Reports.Add(new RunReport {Result="success"});
Test(GameGate.CanContinue(batch,1),"success");
Test(!GameGate.CanContinue(null,1),"no report");
Test(!GameGate.CanContinue(batch,2),"incomplete");
batch.Cancelled=true;
Test(!GameGate.CanContinue(batch,1),"cancelled");
batch.Cancelled=false;
foreach(var reason in new[]{"账号已禁用","今天已跑过","登录间隔不足","unknown"})
{
    batch.Reports[0]=new RunReport {Result="skipped",FailureReason=reason};
    Test(GameGate.CanContinue(batch,1)==(reason!="unknown"),reason);
}
foreach(var status in new[]{"failed","partial","cancelled","pending"})
{
    batch.Reports[0].Result=status;
    Test(GameGate.CanContinue(batch,1)==(status is "failed" or "partial"),status);
}
var replay=new BatchReport {Success=3,Failed=2};
foreach(var result in new[]{"success","success","success","failed","failed"})
    replay.Reports.Add(new RunReport{Result=result});
Test(GameGate.CanContinue(replay,5) && GameGate.HasAccountErrors(replay),"3 success + 2 failed continues as partial");
Test(!GameGate.CanContinue(replay,6),"missing account blocks handoff");
replay.CancelledCount=1;
Test(!GameGate.CanContinue(replay,5),"cancelled with errors");
var clear=0;
for(int i=0;i<120;i++) clear=GameGate.NextClearCount(clear,true,false,false);
Test(clear==0,"Genshin or BetterGI still running blocks handoff for all 120 polls");
Test(GameGate.NextClearCount(3,false,true,false)==0 && GameGate.NextClearCount(3,false,false,true)==0,"rail or busy resets wait");
for(int i=0;i<4;i++) clear=GameGate.NextClearCount(clear,false,false,false);
Test(clear==4,"four clear polls permit next stage");
if(args.Length==1)
{
    var root=Path.GetFullPath(args[0]);
    using (var lease=GameGate.Enter(root,false,out var error))
    {
        Test(lease!=null,"genshin lease "+error);
        using var denied=GameGate.Enter(root,true,out _);
        Test(denied==null,"rail blocked");
        var start=new ProcessStartInfo(Path.Combine(root,"StarRail","pwsh","pwsh.exe")){
            RedirectStandardError=true,UseShellExecute=false, CreateNoWindow=true};
        foreach(var arg in new[]{"-NoProfile","-NonInteractive","-File",Path.Combine(root,"StarRail","core","Run-AllAccounts.ps1"),"-Accounts","00000000000000000000000000"})
            start.ArgumentList.Add(arg);
        using var p=Process.Start(start)!;
        var stderr=p.StandardError.ReadToEnd();
        p.WaitForExit();
        Test(p.ExitCode!=0 && stderr.Contains("game.lock"),"independent PowerShell worker blocked "+p.ExitCode);
    }
    using var next=GameGate.Enter(root,true,out var message);
    Test(next!=null,"rail allowed after release "+message);
    using var rejected=GameGate.Enter(root,false,out _);
    Test(rejected==null,"genshin blocked during rail");
}
var fixedPlan=new ScheduleSettings { Enabled=true, BothGames=true, RailFirst=true, FixedTime=true,
    RunBgi=false, WindowStart="23:50",WindowEnd="11:00", RailUids=new[]{"123"},AccountIds=new[]{"A"} };
var today=new DateTime(2026,12,17);
Test(AppSettingsService.Validate(fixedPlan).Ok,"fixed time ignores earlier window end");
Test(ScheduleService.ComputeDelay(fixedPlan,today.AddHours(23)).Delay==TimeSpan.FromMinutes(50),"wait until fixed time");
Test(ScheduleService.ComputeDelay(fixedPlan,today.AddMinutes(1431)).Immediate,"late fixed trigger");
var clone=fixedPlan.Clone();
clone.RailUids[0]="222";
Test(fixedPlan.RailUids[0]=="123" && clone.RailFirst && clone.BothGames && clone.FixedTime,"independent clone");
var dir=Directory.CreateTempSubdirectory("DualSettings-");
try
{
    AppSettingsService.Save(dir.FullName,new AppSettings{Schedule=fixedPlan});
    var saved=AppSettingsService.Load(dir.FullName,out var error).Schedule;
    Test(error==null && saved.RailUids.SequenceEqual(fixedPlan.RailUids) && saved.AccountIds!.SequenceEqual(fixedPlan.AccountIds)
        && saved.RailFirst && saved.FixedTime && saved.BothGames && !saved.RunBgi && saved.WindowStart=="23:50","saved schedule");
    File.WriteAllText(Path.Combine(dir.FullName,"app-settings.json"),"""{"Schedule":{"Enabled":true,"WindowStart":"09:10","WindowEnd":"09:30"}}""");
    var old=AppSettingsService.Load(dir.FullName).Schedule;
    Test(!old.BothGames && !old.FixedTime && old.RailUids.Length==0,"legacy schedule remains Genshin only");
    var delay=ScheduleService.ComputeDelay(old,today.AddHours(9),new Random(5)).Delay.TotalMinutes;
    Test(delay>=10 && delay<=30,"random interval");
}
finally { dir.Delete(true); }
var railOnly=new ScheduleSettings{Enabled=true,RailOnly=true,RailUids=new[]{"000002"},AccountIds=Array.Empty<string>()};
var soloDir=Directory.CreateTempSubdirectory("RailOnly-");
try
{
    AppSettingsService.Save(soloDir.FullName,new AppSettings{Schedule=railOnly.Clone()});
    var loaded=AppSettingsService.Load(soloDir.FullName,out var failure).Schedule;
    Test(failure==null && loaded.RailOnly && !loaded.BothGames && loaded.RailUids.SequenceEqual(railOnly.RailUids) && loaded.AccountIds!.Length==0,"Rail-only settings without Genshin");
    Test(loaded.OrderLabel()=="仅崩坏：星穹铁道","Rail-only summary");
    Test(new ScheduleSettings().OrderLabel()=="仅原神","Genshin-only summary");
    Test(new ScheduleSettings{BothGames=true}.OrderLabel()=="原神 → 星铁","Genshin first");
    Test(new ScheduleSettings{BothGames=true,RailFirst=true}.OrderLabel()=="星铁 → 原神","Rail first");
}
finally { soloDir.Delete(true); }
var okRow=new StarRailHandoff.App.RunAllSummaryRow{Index=1,Step="交棒",Uid="123456789",Name="PRIVATE"};
var badRow=new StarRailHandoff.App.RunAllSummaryRow{Index=2,Step="切号",Exit=1};
var msg=StarRailHandoff.App.RunAllLogParser.QqBatch([okRow],1,true,true);
Test(msg.Contains("星穹铁道") && msg.Contains("全部完成") && !msg.Contains("123456789") && !msg.Contains("PRIVATE"),"rail success and masking");
Test(StarRailHandoff.App.RunAllLogParser.QqBatch([okRow,badRow],3,true,false).Contains("成功 1 / 失败 1 / 未确认 1"),"rail partial failure");
Test(StarRailHandoff.App.RunAllLogParser.QqBatch([],2,false,false).Contains("异常中断"),"rail aborted");
Test(StarRailHandoff.App.RunAllLogParser.QqBatch([okRow],2,true,true).Contains("批次未完成"),"incomplete report");
Test(QqNotifyBuilder.BuildBatchText(batch).Contains("原神日常"),"Genshin result");

var ids=Enumerable.Range(1,7).Select(i=>i.ToString()).ToArray();
var mixed=ids.Select((id,i)=>new StarRailHandoff.App.RunAllSummaryRow{Index=i+1,Uid=id,Step=i==2?"进游戏":"交棒",Exit=i==2?7:0}).ToArray();
var summary=StarRailHandoff.App.RunAllLogParser.QqBatch(mixed,7,true,true);
Test(summary.Contains("成功 6 / 失败 1 / 未确认 0") && summary.Contains("第 3 个账号 · 需要重新登录") && summary.Contains("第 7 个账号 · 完成") && summary.Split("【崩坏").Length==2,"single seven-account summary");
Test(StarRailHandoff.App.RunAllLogParser.CanFinish(mixed,ids,true,false,false),"complete partial batch");
Test(!StarRailHandoff.App.RunAllLogParser.CanFinish(mixed,ids,true,true,false),"explicit stop");
Test(!StarRailHandoff.App.RunAllLogParser.CanFinish(mixed,ids,true,false,true),"game still open");
Test(!StarRailHandoff.App.RunAllLogParser.CanFinish(mixed[..3],ids,true,false,false),"truncated");
Test(!StarRailHandoff.App.RunAllLogParser.CanFinish(mixed,ids.Reverse().ToArray(),true,false,false),"wrong order");
Test(!StarRailHandoff.App.RunAllLogParser.BuildFinalResultFromSummary(mixed).Contains("停止"),"no false stop");
var commission=GroupReport.CommissionInfo(["执行步骤 16 时出错: 视野调整超时","委托 \"报答神明的方式\" 重试 1 次后仍未完成，跳过该委托","委托追踪全部执行完成，共执行 3/4 个委托"]);
Test(commission.Contains("3/4") && commission.Contains("报答神明的方式") && commission.Contains("视野调整超时"),"Genshin commission details");
var testReport=new RunReport{Result="failed",AccountId="PRIVATE",Uid="123456789",ElapsedSec=1982,Renewed=true,FailureReason="PRIVATE secret", DailyReward=new DailyRewardResult{State=DailyRewardState.NotClaimed},BgiResult=new BgiResult{Started=true,SawFinishedLine=true,CommissionInfo=commission}};
var sampleG=QqNotifyBuilder.BuildBatchText(new BatchReport{StartedAt=today.AddHours(11),EndedAt=today.AddHours(12),Reports=[testReport],Failed=1,TotalMinutes=60});
Test(sampleG.Contains("6789") && !sampleG.Contains("123456789") && !sampleG.Contains("PRIVATE") && sampleG.Contains("凭证已续期"),"Genshin group masking");
var state=StarRailHandoff.App.RunAllLogParser.ParseLines(["[2026-12-18 10:33:15] ######## [1/1] PRIVATE（UID=123456789）实例=Private ########","[2026-12-18 10:33:20] ① 切号结束 exit=0","[2026-12-18 10:33:50] ② 进游戏结束 exit=0","[2026-12-18 10:36:35]   [交棒] [m7a][err] 游戏进程已退出，游戏窗口已关闭 PRIVATE","[2026-12-18 10:36:37] ③ 交棒结束 exit=1 结论=TASK_FAILED（任务失败）"]);
var sampleR=StarRailHandoff.App.RunAllLogParser.QqBatch([new StarRailHandoff.App.RunAllSummaryRow{Index=1,Uid="123456789",Step="交棒",Exit=1}],1,true,true,state,today.AddHours(10),today.AddHours(11));
Test(sampleR.Contains("意外关闭") && sampleR.Contains("3分22秒") && !sampleR.Contains("PRIVATE") && !sampleR.Contains("123456789"),"Star Rail task reason and duration");
Test(GroupReport.Join("head",Enumerable.Repeat(new string('测',100),40)).Contains("另有"),"long group report");
Console.WriteLine(sampleG);
Console.WriteLine(sampleR);
var creds = StarRailHandoff.App.RunAllLogParser.TryParseSummaryJson("""
[{"Index":1,"Uid":"100","Exit":1,"Step":"交棒","Result":"失败","CredentialStatus":"UPDATED"},
 {"Index":2,"Uid":"101","Exit":0,"Step":"交棒","Result":"成功","CredentialStatus":"FAILED"}]
""");
Test(creds[0].Failed && !creds[1].Failed, "retry depends only on task");
Test(StarRailHandoff.App.RunAllLogParser.BuildFinalResultFromSummary(creds).Contains("已更新 1，更新失败 1"),"independent credential counts");
Test(StarRailHandoff.App.RunAllLogParser.QqBatch(creds,2,true,true).Contains("凭证 · 已更新"),"credential detail");
var logged = StarRailHandoff.App.RunAllLogParser.TryParseSummaryRow("1. A（100）实例=X 步骤=交棒 exit=1 结果=失败 凭证=UPDATED");
Test(logged?.Result == "失败" && logged.CredentialText == "已更新","credential fallback");
var notesRoot=Directory.CreateTempSubdirectory("acct-notes-");
try {
    var root=notesRoot.FullName;
    var star=Directory.CreateDirectory(Path.Combine(root,"StarRail")).FullName;
    foreach(bool rail in new[]{false,true}) {
        var folder=rail ? star : root;
        var key=rail ? "123456789" : "PRIVATE";
        var file=Path.Combine(folder,"accounts.json");
        File.WriteAllText(file,"""{"accounts":[{"id":"PRIVATE","uid":"123456789","snapshot":"keep","note":"初始备注","m7a":{"exe":"keep"}},{"id":"other","uid":"87654","note":"其他"}],"policy":{"keep":true}}""");
        Test(AccountNotes.Read(folder,rail)[key]=="初始备注","show existing note "+rail);
        AccountNotes.Save(folder,rail,key,"123456789","初始备注","  日常小号 🌟  ");
        Test(AccountNotes.Read(folder,rail)[key]=="日常小号 🌟","edit persists "+rail);
        Test(AccountNotes.ForGroup(root,rail)==null,"notes private by default "+rail);
        bool rejected=false;
        try {AccountNotes.Save(folder,rail,key,"123456789","初始备注","旧页面");}catch(InvalidOperationException){rejected=true;}
        Test(rejected,"reject stale update "+rail);
        var obj=System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
        Test(obj["accounts"]![0]!["snapshot"]!.ToString()=="keep" && obj["accounts"]![0]!["m7a"]!["exe"]!.ToString()=="keep" && obj["accounts"]![1]!["note"]!.ToString()=="其他" && obj["policy"]!["keep"]!.GetValue<bool>(),"preserves other data "+rail);
        Test(Directory.GetFiles(folder,"accounts.json.bak-note-*").Length==1,"note backup "+rail);
    }
    var settings=new AppSettings();
    settings.QqNotify.ShowAccountNotes=true;
    AppSettingsService.Save(root,settings.Clone());
    Test(QqNotifyBuilder.BuildAccountText(testReport,AccountNotes.ForGroup(root,false)).Contains("日常小号 🌟"),"Genshin note in opt-in group report");
    Test(StarRailHandoff.App.RunAllLogParser.QqBatch([okRow],1,true,true,notes:AccountNotes.ForGroup(root,true)).Contains("日常小号 🌟"),"rail note in opt-in group report");
    AccountNotes.Save(star,true,"123456789","123456789","日常小号 🌟","");
    Test(AccountNotes.Read(star,true)["123456789"]=="","clear rail note");
    AccountNotes.Save(root,false,"PRIVATE","123456789","日常小号 🌟","");
    Test(AccountNotes.Read(root,false)["PRIVATE"]=="","clear Genshin note");
    Test(!AccountNotes.Label(new Dictionary<string,string>{{"A","手机 13112345678"}},"A").Contains("13112345678"),"mask numbers in group notes");
    var alias=AccountNotes.Label(new Dictionary<string,string>{{"一月","13800138000"}},"一月");
    Test(alias==" · 一月" && !alias.Contains("13800138000"),"numeric note falls back to safe account alias");
} finally {notesRoot.Delete(true);}
var editRoot=Directory.CreateTempSubdirectory("rename-case-");
try
{
    var root=editRoot.FullName;
    string P(string file)=>Path.Combine(root,file);
    void Put(string f,string body){Directory.CreateDirectory(Path.GetDirectoryName(P(f))!); File.WriteAllText(P(f),body);}
    string Get(string file)=>File.ReadAllText(P(file));
    System.Text.Json.Nodes.JsonNode Doc(string f)=>System.Text.Json.Nodes.JsonNode.Parse(Get(f))!;
    Put("accounts.json","""{"accounts":[{"id":"old","uid":"123456789","snapshot":"old_123456789","note":"old","enabled":true,"custom":"old"},{"id":"other","uid":"222","note":"old"}],"policy":{"accountOrder":["other","old"],"useAccountOrder":true}}""");
    Put("out/creds/old_123456789.lkcred","dummy");
    Put("app-settings.json","""{"Schedule":{"AccountIds":["old","other"],"RailUids":["old"],"Enabled":true,"BothGames":true},"QqNotify":{"Enabled":true,"AppId":"old"}}""");
    Put("out/login-history.json","""{"LastLogin":{"old":{"LoginAt":"2026-12-18T11:15:00+08:00","Source":"scheduled"}}}""");
    Put("out/state/20261218.json","[\"old\",\"other\"]");
    Put("out/state/20261217.json","\"old\"");
    Put("out/runs/20261218-113000/old.json","""{"accountId":"old","uid":"123456789","result":"success"}""");
    Put("app/lastrun.json","""{"reports":[{"accountId":"old","uid":"123456789","result":"success"},{"accountId":"other"}]}""");
    var original=new AccountConfig {Id="old",Uid="123456789",Snapshot="old_123456789",Note="old"};
    var edited=new AccountConfig {Id="主号",Uid=original.Uid,Snapshot=original.Snapshot,Note="新备注",Bettergi=new BettergiConfig{OneDragon="old"}};
    string Rename()=>AccountEditor.RenameGenshin(root,P("app"),original,edited);
    foreach(var badId in new[]{"other","OTHER","..","a/b","AUX","a*","all","abc."}){
        edited.Id=badId;
        bool blocked=false;
        try{Rename();}catch(InvalidOperationException){blocked=true;}
        Test(blocked,"reject invalid or duplicate "+badId);
    }
    edited.Id="主号";
    var all=Directory.GetFiles(root,"*",SearchOption.AllDirectories).ToDictionary(f=>f,File.ReadAllText);
    bool rolled=false;
    using(var locked=File.Open(P("accounts.json"),FileMode.Open,FileAccess.Read,FileShare.Read))
    {
        try{Rename();}catch(IOException){rolled=true;}
    }
    Test(rolled && all.All(k=>File.Exists(k.Key) && File.ReadAllText(k.Key)==k.Value) && !File.Exists(P("out/runs/20261218-113000/主号.json")),"rollback after last write blocked");
    var backup=Rename();
    Test(File.Exists(Path.Combine(backup,"accounts.json")) && File.Exists(Path.Combine(backup,"out/runs/20261218-113000/old.json")),"backup originals");
    Test(Doc("accounts.json")["accounts"]![0]!["id"]!.ToString()=="主号" && Doc("accounts.json")["accounts"]![0]!["custom"]!.ToString()=="old" && Doc("accounts.json")["accounts"]![1]!["note"]!.ToString()=="old","target only");
    Test(Doc("accounts.json")["policy"]!["accountOrder"]![1]!.ToString()=="主号" && Doc("accounts.json")["accounts"]![0]!["bettergi"]!["oneDragon"]!.ToString()=="old","order and BetterGI");
    Test(Get("out/creds/old_123456789.lkcred")=="dummy" && Doc("accounts.json")["accounts"]![0]!["snapshot"]!.ToString()==original.Snapshot,"snapshot unchanged");
    var plan2=AppSettingsService.Load(root);
    Test(plan2.Schedule.AccountIds!.SequenceEqual(new[]{"主号","other"}) && plan2.Schedule.RailUids[0]=="old" && plan2.QqNotify.AppId=="old","schedule only");
    Test(LoginHistoryService.Load(root).LastLogin["主号"].Source=="scheduled","login history");
    Test(DailyRunner.ReadDoneState(root,"20261218").SequenceEqual(new[]{"主号","other"}) && DailyRunner.ReadDoneState(root,"20261217").Single()=="主号","daily state and legacy state");
    Test(Doc("out/runs/20261218-113000/主号.json")["accountId"]!.ToString()=="主号" && Doc("app/lastrun.json")["reports"]![0]!["accountId"]!.ToString()=="主号","history and last report");
    Put("StarRail/accounts.json","""{"accounts":[{"uid":"111","name":"原名","note":"初始","snapshot":"old.lkcred","m7a":{"exe":"unchanged"}},{"uid":"222","name":"其他"}]}""");
    AccountEditor.EditRail(P("StarRail"),"111","原名","初始","星铁主号","新备注");
    var sr=Doc("StarRail/accounts.json")["accounts"]![0]!;
    Test(sr["name"]!.ToString()=="星铁主号" && sr["note"]!.ToString()=="新备注" && sr["m7a"]!["exe"]!.ToString()=="unchanged" && sr["snapshot"]!.ToString()=="old.lkcred","Star Rail rename and binding");
    bool duplicate=false;
    try{AccountEditor.EditRail(P("StarRail"),"111","星铁主号","新备注","其他","");}catch(InvalidOperationException){duplicate=true;}
    Test(duplicate,"Star Rail collision");
}finally{editRoot.Delete(true);}

{
    var test32=Directory.CreateTempSubdirectory("dual-regression-");
    try{
        var stamp=DateTimeOffset.Now.AddMinutes(-2);
        var cfg32=new AppConfig {Accounts=[new AccountConfig{Id="mock",Uid="10560100"}]};
        var list32=new[]{new AccountStatus{Id="mock",Uid="10560100"}};
        var opts32=new BatchOptions(false,0,0,0,true,null);
        LoginHistoryService.RecordLogin(test32.FullName,"mock",stamp,"gui");
        int Candidates(BatchOptions options)=>DailyRunner.BuildPlan(test32.FullName,list32,cfg32,options).Accounts.Count;
        Test(Candidates(opts32)==0,"unrelated login protected");
        Test(Candidates(opts32 with { RetryLogin=stamp })==1,"same-attempt retry allowed");
        LoginHistoryService.RecordLogin(test32.FullName,"mock",stamp.AddMinutes(1),"gui");
        Test(Candidates(opts32 with { RetryLogin=stamp })==0,"intervening login protected");
        var work=new WorkItem("G:10560100","mock");
        var day=new DayRun{Items=[work]};
        day.Track("Web · 选账号联跑",false);
        var outcome=day.Rows[work.Key]=new Outcome();
        foreach(var kind in new[]{"首次执行","重试","补跑"}){
            DayRun.Begin(outcome,kind=="补跑");
            outcome.State=kind=="首次执行"?"部分完成":"失败";outcome.Detail="委托未完成";
            outcome.Record(day,kind,outcome.Began.AddSeconds(32));
            if(kind=="首次执行")Test(day.Totals(day.Items).Contains("部分完成 1") && day.Totals(day.Items).Contains("失败 0"),"separate partial totals");
        }
        Test(outcome.Seconds==96 && outcome.Repairs==1 && !DayRun.Eligible(outcome,true,1),"cumulative seconds and single repair");
        day.Track("桌面 · 选账号联跑",false);
        var next32=day.Rows[work.Key]=outcome.Next();
        DayRun.Begin(next32,false);next32.State="跳过";next32.Detail="登录间隔不足";
        next32.Record(day,"首次执行",next32.Began.AddSeconds(1));
        Test(next32.State=="失败" && next32.History.Count==4 && next32.Blocked && next32.TotalSeconds==97,"skip preserves failure across runs");
        Automation.Save(DayRun.FileName(test32.FullName,today),day);
        var persisted=DayRun.Load(test32.FullName,today);
        Test(persisted.Triggers.Count==2 && persisted.Rows[work.Key].History.Count==4,"ledger persisted");
        Test(StarRailHandoff.App.RunAllLogParser.ReportComplete(mixed,ids,true,false) &&
            !StarRailHandoff.App.RunAllLogParser.CanFinish(mixed,ids,true,false,true),"preserve report while game still closing");
        Test(!StarRailHandoff.App.RunAllLogParser.ReportComplete(mixed,ids,false,false),"no terminal marker");
    }finally{test32.Delete(true);}

    // ── V3.3.6 新增：星铁「重跑今天」/「跳过间隔」、日志间隔解析与双游 SkipInterAccountGap 离线单测 ──
    var srDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "dga-sr-v336-" + Guid.NewGuid().ToString("N")));
    try {
        var dToday = new DateTime(2026, 12, 25);
        var dKey = dToday.ToString("yyyyMMdd");
        var nowAt = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.FromHours(8));

        // 1) StarRail\out\state 读写、去重、坏 JSON 容错与 DayRun 双向联动
        Test(StarRailState.ReadDoneState(srDir.FullName, dKey).Count == 0, "sr done empty initially");
        StarRailState.AddDoneState(srDir.FullName, dKey, "10001");
        StarRailState.AddDoneState(srDir.FullName, dKey, "10001");
        StarRailState.AddDoneState(srDir.FullName, dKey, "10002");
        Test(StarRailState.ReadDoneState(srDir.FullName, dKey).SequenceEqual(new[] { "10001", "10002" }), "sr done state idempotent");
        var dayMerged = new DayRun();
        dayMerged.Rows["R:10003"] = new Outcome { State = "成功" };
        dayMerged.Rows["R:10004"] = new Outcome { State = "失败" };
        dayMerged.Rows["G:10005"] = new Outcome { State = "成功" };
        Automation.Save(DayRun.FileName(srDir.FullName, dToday), dayMerged);
        var effDone = StarRailState.ReadEffectiveDoneUids(srDir.FullName, dToday);
        Test(effDone.SetEquals(new[] { "10001", "10002", "10003" }), "sr effective done merges state + DayRun success only");

        // 2) out\login-history.json 键隔离：原神 "10001" 与星铁 "R:10001" 互不干扰
        LoginHistoryService.RecordLogin(srDir.FullName, "10001", nowAt.AddHours(-1), "gui");
        StarRailState.RecordLogin(srDir.FullName, "10004", nowAt.AddHours(-2), "gui");
        var lh = LoginHistoryService.Load(srDir.FullName);
        Test(!LoginHistoryService.Check(lh, "10001", nowAt).Ok, "genshin 10001 blocked by interval");
        Test(StarRailState.CheckLoginInterval(lh, "10001", nowAt).Ok, "starrail R:10001 isolated from genshin 10001");
        Test(!StarRailState.CheckLoginInterval(lh, "10004", nowAt).Ok, "starrail R:10004 blocked by interval");
        Test(LoginHistoryService.Check(lh, "10004", nowAt).Ok, "genshin 10004 isolated from starrail R:10004");

        // 3) StarRailState.FilterBatchAccounts 三模式（默认 / 仅重跑今天 / 跳过间隔总开关）
        File.WriteAllText(Path.Combine(srDir.FullName, "accounts.json"),
            """{"version":2,"policy":{"gapEnabled":true,"gapMinutesMin":5,"gapMinutesMax":12},"accounts":[]}""");
        var uidList = new[] { "10001", "10004", "10009" }; // 10001=今日已跑, 10004=冷却中, 10009=可执行
        var fDefault = StarRailState.FilterBatchAccounts(srDir.FullName, uidList, dToday, nowAt, forceToday: false, skipGap: false);
        Test(fDefault.RunnableUids.SequenceEqual(new[] { "10009" }) &&
             fDefault.SkippedToday.SequenceEqual(new[] { "10001" }) &&
             fDefault.SkippedInterval.Select(x => x.Uid).SequenceEqual(new[] { "10004" }) &&
             fDefault.GapMinutesMin == 5 && fDefault.GapMinutesMax == 12,
             "sr filter default mode");

        var fForceToday = StarRailState.FilterBatchAccounts(srDir.FullName, uidList, dToday, nowAt, forceToday: true, skipGap: false);
        Test(fForceToday.RunnableUids.SequenceEqual(new[] { "10001", "10009" }) &&
             fForceToday.SkippedToday.Count == 0 &&
             fForceToday.SkippedInterval.Select(x => x.Uid).SequenceEqual(new[] { "10004" }) &&
             fForceToday.GapMinutesMin == 5 && fForceToday.GapMinutesMax == 12,
             "sr filter forceToday only (keeps interval & gap)");

        var fSkipGap = StarRailState.FilterBatchAccounts(srDir.FullName, uidList, dToday, nowAt, forceToday: false, skipGap: true);
        Test(fSkipGap.RunnableUids.SequenceEqual(new[] { "10001", "10004", "10009" }) &&
             fSkipGap.SkippedToday.Count == 0 &&
             fSkipGap.SkippedInterval.Count == 0 &&
             fSkipGap.GapMinutesMin == 0 && fSkipGap.GapMinutesMax == 0,
             "sr filter skipGap bypasses all 3 limits");

        // 3b) V3.3.9: enabled:false 在三种过滤模式下均被剔除并记入 SkippedDisabled
        var srSub = Directory.CreateDirectory(Path.Combine(srDir.FullName, "StarRail"));
        Test(StarRailState.ReadDisabledUids(srDir.FullName).Count == 0, "sr disabled empty when missing");
        File.WriteAllText(Path.Combine(srSub.FullName, "accounts.json"), "{broken json");
        Test(StarRailState.ReadDisabledUids(srDir.FullName).Count == 0, "sr disabled empty when corrupt");
        File.WriteAllText(Path.Combine(srSub.FullName, "accounts.json"),
            """{"schema":2,"accounts":[{"uid":"10001","enabled":true},{"uid":"10004"},{"uid":"10008","enabled":false},{"uid":"10009","enabled":true}]}""");
        Test(StarRailState.ReadDisabledUids(srDir.FullName).SetEquals(new[] { "10008" }), "sr ReadDisabledUids parses enabled:false");
        var uidListWithDisabled = new[] { "10001", "10004", "10008", "10009" };
        var d1 = StarRailState.FilterBatchAccounts(srDir.FullName, uidListWithDisabled, dToday, nowAt, forceToday: false, skipGap: false);
        var d2 = StarRailState.FilterBatchAccounts(srDir.FullName, uidListWithDisabled, dToday, nowAt, forceToday: true, skipGap: false);
        var d3 = StarRailState.FilterBatchAccounts(srDir.FullName, uidListWithDisabled, dToday, nowAt, forceToday: true, skipGap: true);
        Test(d1.SkippedDisabled.SequenceEqual(new[] { "10008" }) && d1.RunnableUids.SequenceEqual(new[] { "10009" }), "sr disabled skipped in default mode");
        Test(d2.SkippedDisabled.SequenceEqual(new[] { "10008" }) && d2.RunnableUids.SequenceEqual(new[] { "10001", "10009" }), "sr disabled skipped in forceToday mode");
        Test(d3.SkippedDisabled.SequenceEqual(new[] { "10008" }) && d3.RunnableUids.SequenceEqual(new[] { "10001", "10004", "10009" }), "sr disabled skipped even with forceToday+skipGap");

        // 4) Automation.Cleanup 清理过期 StarRail\out\state\yyyyMMdd.json，保留近期与非日期文件
        var oldState = StarRailState.StateFilePath(srDir.FullName, "20200101");
        StarRailState.AddDoneState(srDir.FullName, "20200101", "99999");
        File.SetLastWriteTime(oldState, DateTime.Now.AddDays(-60));
        var keepNote = Path.Combine(StarRailState.StateDirectory(srDir.FullName), "custom.json");
        File.WriteAllText(keepNote, "[]");
        File.SetLastWriteTime(keepNote, DateTime.Now.AddDays(-60));
        Automation.Cleanup(srDir.FullName, 30);
        Test(!File.Exists(oldState) && File.Exists(StarRailState.StateFilePath(srDir.FullName, dKey)) && File.Exists(keepNote),
            "cleanup expired StarRail/out/state date json only");

        // 5) RunAllLogParser 解析 [间隔] 与中途停止时已完成账号的 EnterAt/HandoffExit
        var partialState = new StarRailHandoff.App.RunAllLogState();
        StarRailHandoff.App.RunAllLogParser.ParseLine(partialState, "[2026-12-25 11:00:00] ######## [1/2] 账号A（UID=10001）实例=InstA ########");
        StarRailHandoff.App.RunAllLogParser.ParseLine(partialState, "[2026-12-25 11:00:10] ① 切号结束 exit=0");
        StarRailHandoff.App.RunAllLogParser.ParseLine(partialState, "[2026-12-25 11:00:42] ② 进游戏结束 exit=0");
        StarRailHandoff.App.RunAllLogParser.ParseLine(partialState, "[2026-12-25 11:05:12] ③ 交棒结束 exit=0 结论=SUCCESS（任务成功）");
        StarRailHandoff.App.RunAllLogParser.ParseLine(partialState, "[2026-12-25 11:05:15] [间隔] 账号间随机等待 8 分钟（预计至 11:13:15），期间点击停止可立即退出");
        Test(partialState.GapText != null && partialState.GapText.Contains("随机等待 8 分钟"), "parser captures gap text");
        StarRailHandoff.App.RunAllLogParser.ParseLine(partialState, "[2026-12-25 11:05:20] [停止] 账号间等待期间收到停止信号或原神已启动，安全结束后续账号");
        Test(partialState.GapText == null && partialState.Stopped &&
             partialState.Accounts.Count == 1 &&
             partialState.Accounts[0].EnterExit == "0" &&
             partialState.Accounts[0].EnterAt == new DateTime(2026, 12, 25, 11, 0, 42) &&
             partialState.Accounts[0].HandoffExit == "0",
             "parser preserves completed account timestamps before mid-batch stop");

        // 6) DayRun.SkipGap 序列化持久化
        dayMerged.SkipGap = true;
        Automation.Save(DayRun.FileName(srDir.FullName, dToday), dayMerged);
        Test(DayRun.Load(srDir.FullName, dToday).SkipGap, "DayRun SkipGap persisted");
    } finally { srDir.Delete(true); }
}
