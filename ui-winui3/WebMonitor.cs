using Dual.Web;
using GenshinMulti.App.Services;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
namespace GenshinMulti.App;

public sealed partial class MainWindow
{
    private string webStage="";
    private readonly object _webTraceLock=new();
    private readonly Queue<string> webLog=new();
    private RunHostProgress? gsProgress;
    private static string WebAlias(WorkItem x)=>(x.Rail?"星铁":"原神")+GroupReport.Tail(x.Key[2..]);
    internal void TraceWebForKey(string itemKey,string text,bool persist=true)
    {
        if(string.IsNullOrWhiteSpace(text))return;
        var key=itemKey??"";
        lock(_webTraceLock)
        {
            if(text==webStage)return;
            webStage=text;
        }
        if(persist)PanelLogs.Write(Root,key,text);
        var prefix="";
        if(key!=""){
            try{var profile=QueueAccounts().Find(x=>x.Key==key);if(profile!=null)prefix=DisplayTitle(profile)+" · ";}catch{}
        }
        var line=DateTime.Now.ToString("HH:mm:ss")+"   "+prefix+text;
        lock(_webTraceLock)
        {
            webLog.Enqueue(line);
            while(webLog.Count>100)webLog.Dequeue();
        }
    }
    private void TraceWeb(string text,bool persist=true)=>TraceWebForKey(_queueCoordinator.Snapshot.ActiveItemKey,text,persist);
    private void ObserveGenshin(RunHostProgress p)
    {
        gsProgress=p;
        if(!p.Running)return;
        var stage=p.StageText;
        if(stage.StartsWith("BetterGI:",StringComparison.OrdinalIgnoreCase)){
            // 详细步骤只进 Web 实时轨迹和内存日志；历史页从 GUI 日志读取规范化的同一事件，避免重复。
            if(PanelLogs.WebBgiText(stage["BetterGI:".Length..]) is {} bgi)TraceWeb(bgi,false);
            return;
        }
        foreach(var step in new[]{"领取奖励","每日委托","领取","委托","传送","战斗","秘境","树脂","一条龙","启动 BetterGI","BetterGI","登录","进入游戏","启动游戏","切换账号","切号","续期","退出游戏","准备中","开始","完成","失败"})
            if(stage.Contains(step,StringComparison.OrdinalIgnoreCase)){TraceWeb("原神 · "+step);break;}
    }
    static string SafeDetail(string value)
    {
        if(string.IsNullOrEmpty(value))return "";
        value=Regex.Replace(value,@"(?m)(第 \d+ 个账号)[^\r\n]*：","$1：");
        value=Regex.Replace(value,@"(?m)^.* · (手动跳过|超过 \d+ 分钟，已请求停止|旧版今日已完成)$","$1");
        var safe=value.Split('\n').Where(x=>!Regex.IsMatch(x,@"(?i)(token|secret|password|cookie|https?://|[a-z]:\\|OPENID|密钥|密码)"));
        var s=Regex.Replace(string.Join("\n",safe),@"[A-Za-z0-9_\-]{20,}|\d{6,}","***");
        return s.Length>440?s[..440]+"…":s;
    }
    static int Seconds(DateTime? time)=>time.HasValue?Math.Max(0,(int)(DateTime.Now-time.Value).TotalSeconds):0;
    static int Mode(ScheduleSettings s)=>s.RailOnly?3:!s.BothGames?0:s.RailFirst?2:1;
    private string Revision(Automation a, AppSettings s) => WebId(ConfigRevision.ComputeCombined(a, s));
    private static string KeyOf(AccountConfig ac)=>"G:"+(string.IsNullOrEmpty(ac.Uid)?ac.Id:ac.Uid);
    private static string Caption(string? value)=>SafeDetail(value??"").ReplaceLineEndings(" ").Trim();
    // Numeric desktop aliases are display data in the authenticated account pickers.
    // Keep game UIDs masked and continue to sanitize logs and notifications separately.
    private static string AccountCaption(string name,string key)
    {
        var value=name.Trim();
        if(key.StartsWith("G:") && value!=key[2..] && Regex.IsMatch(value,@"^[0-9]{6,18}$"))
            return value;
        return Caption(value);
    }
    private Reply ProcessPanel(WebCommand cmd,bool active,bool busy)
    {
        var a=Automation.Load(Root);
        var profiles=QueueOrder(a);
        var roster=profiles.Select(x=>x.Item).ToList();
        var map=roster.ToDictionary(x=>WebId(x.Key));
        var settingsRes=AppSettingsService.LoadForRead(Root);
        var settings=settingsRes.Value;
        var error=settingsRes.Error;
        var s=settings.Schedule;
        var version=Revision(a,settings);
        if(cmd.action=="history")
        {
            if(!DateTime.TryParseExact(cmd.day,"yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None,out var date) || date.Date>DateTime.Today)return Reply.Error("日期无效");
            var h=DayRun.Load(Root,date);
            var reports=h.Rows.Select(x=>new{name=profiles.FirstOrDefault(y=>y.Key==x.Key) is {} profile?DisplayTitle(profile):WebAlias(new(x.Key,"")),state=x.Value.State,
                history=x.Value.History.Select(v=>new{time=v.Start.ToString("HH:mm:ss"),source=v.Source,phase=v.Phase,state=v.State,seconds=v.Seconds,detail=SafeDetail(v.Detail)}),
                totalSeconds=Math.Max(x.Value.TotalSeconds,x.Value.Seconds),
                attempts=x.Value.Attempts,repairs=x.Value.Repairs,seconds=x.Value.Seconds,detail=SafeDetail(x.Value.Detail),
                time=x.Value.Updated==default?"":x.Value.Updated.ToString("HH:mm:ss")});
            var qq=QqDelivery.Recent(Root).Where(x=>x.Created.Date==date).Select(x=>new{time=x.Created.ToString("HH:mm:ss"),state=x.State,count=x.Count});
            return new(200,new{reports,qq,triggers=h.Triggers.Select(t=>$"{t.At:HH:mm:ss} · {t.Source} · {t.Count} 个账号")});
        }
        if(cmd.action=="options")
        {
            if(error!=null)return Reply.Error("无法读取桌面设置");
            var keys=new HashSet<string>(s.RailUids.Select(x=>"R:"+x));
            var config=roster.Any(x=>!x.Rail)?new AccountService().LoadConfig(Root):new AppConfig();
            foreach(var ac in s.SelectAccounts(config))keys.Add(KeyOf(ac));
            // Match the desktop schedule's registration order. Only expose display fields.
            var choices=config.Accounts.Select(ac=>new{
                id=WebId(KeyOf(ac)),rail=false,label=AccountCaption(ac.Id,KeyOf(ac)),note=Caption(ac.Note),
                enabled=ac.Enabled,renewOnly=!ac.RunBetterGi
            }).Concat(QueueAccounts().Where(x=>x.Rail).Select(x=>new{
                id=WebId(x.Key),rail=true,label=Caption(x.Name+GroupReport.Tail(x.Key[2..])),note=Caption(x.Note),enabled=x.Enabled,renewOnly=false
            })).ToArray();
            return new(200,new{version,choices,
                plan=new PlanEdit(s.Enabled,s.WindowStart,s.WindowEnd,s.FixedTime,s.RunBgi,Mode(s),
                    roster.Where(x=>keys.Contains(x.Key)&&!a.Excluded.Contains(x.Key)).Select(x=>WebId(x.Key)).ToArray(),a.Slots.ToArray()),
                policy=new PolicyEdit(a.Retries,a.Timeout,a.Makeup,a.CatchUp),
                notices=new NoticeEdit(
                    settings.QqNotify.Enabled,
                    (settings.QqNotify.Categories??new QqNotifyCategorySettings()).QueueStart,
                    (settings.QqNotify.Categories??new QqNotifyCategorySettings()).SingleAccountSuccess,
                    (settings.QqNotify.Categories??new QqNotifyCategorySettings()).FailureAlert,
                    (settings.QqNotify.Categories??new QqNotifyCategorySettings()).PerGameReport,
                    (settings.QqNotify.Categories??new QqNotifyCategorySettings()).DualQueueSummary,
                    (settings.QqNotify.Categories??new QqNotifyCategorySettings()).ManualStopAndSkip,
                    a.Details)});
        }
        var snap=_queueCoordinator.Snapshot;
        var d=DayRun.Load(Root,snap.IsRunning?snap.BatchDate:DateTime.Today);
        if(cmd.action=="status")
        {
            bool alone=!snap.IsRunning && (rail?.Running==true || RunHost.Instance.IsBusy);
            if(rail?.Running==true)TraceWeb(SafeDetail(rail.WebStage));
            var focus=active?d.Items:roster;
            var g=0;var r=0;
            string currentName="";
            var defaults=error==null?DefaultPicks(a,s,profiles):new HashSet<string>();
            var readable=LoginHolds.TryLoad(Root,out var holds);
            var rows=profiles.Select(x=>{
                var pending=holds.GetValueOrDefault(x.Key)?.Pending==true;
                var expired=!readable || holds.GetValueOrDefault(x.Key) is { RestoredAt:null };
                var ordinal=x.Rail?"星铁 "+(++r):"原神 "+(++g);var name=DisplayTitle(x);
                var row=d.Rows.GetValueOrDefault(x.Key);
                if(x.Key==snap.ActiveItemKey)currentName=name;
                var label=AccountCaption(x.Name,x.Key);
                if(label=="" || label=="***")label=ordinal;
                return new{id=WebId(x.Key),name,label,preselect=!expired && defaults.Contains(x.Key),failed=!expired && row?.Failed==true,loginExpired=expired,note=Caption(x.Note),enabled=x.Enabled,renewOnly=x.RenewOnly,
                    tail=GroupReport.Tail(x.Key[2..]).TrimStart(' ','·'),rail=x.Rail,state=!readable?"记录异常":pending?"待验证":expired?LoginHolds.Status:row?.State==LoginHolds.Status?"已更新凭证":row?.State??"未执行",minutes=a.MinutesFor(x.Key),
                    custom=a.AccountTimeouts.ContainsKey(x.Key),position=d.Items.FindIndex(y=>y.Key==x.Key)+1,
                    now=active && x.Key==snap.ActiveItemKey,held=snap.IsPaused && x.Key==snap.ActiveItemKey,detail=!readable?LoginHolds.Warning:pending?"请在桌面掉线账号页验证":expired?LoginHolds.Guidance:row?.State==LoginHolds.Status?"可单独补跑":SafeDetail(row?.Detail??""),attempts=row?.Attempts??0,
                    repairs=row?.Repairs??0,seconds=row?.Seconds??0};
            }).ToList();
            var done=focus.Count(x=>d.Rows.TryGetValue(x.Key,out var z)&&(z.Failed || z.State is "成功" or "跳过" or "中止"));
            string currentWebStage;
            string[] logCopy;
            lock(_webTraceLock){currentWebStage=webStage;logCopy=webLog.Reverse().ToArray();}
            var stage=snap.IsRunning||alone?currentWebStage:RunHost.Instance.WaitCts!=null?"等待定时窗口":snap.LastResultMessage;
            return new Reply(200,new{
                source=d.Source,planInfo=PlanInfo(s,a,profiles,error==null),active,busy,paused=snap.IsPaused,pausing=snap.IsPausing,canPause=snap.CanPause,skippable=snap.CanSkip,failed=rows.Any(x=>x.failed),
                recover=!busy && d.Active && !d.DesktopRecoveryOnly,version,run=snap.RunId,rows,timeout=a.Timeout,stamp=DateTime.Now.ToString("HH:mm:ss")+" 更新",
                today=DateTime.Today.ToString("yyyy-MM-dd"),
                state=snap.IsStopping?"正在停止":active?(snap.IsPausing?"正在暂停 · 等待安全退出":snap.IsPaused?"已暂停":"正在执行"):alone?"单游戏任务":busy?"桌面助手忙碌":d.Active?"中断待恢复":"空闲",
                current=active?(currentName==""?"准备或收尾中":currentName+" · "+snap.PhaseLabel):alone?(rail?.Running==true?"星铁":"原神"):"",
                stage=snap.IsPausing?"请等待当前任务收尾，若游戏未退出请手动关闭":snap.IsPaused?"关闭暂停开关可继续，已中断的账号将重新执行":stage,log=logCopy,elapsed=Seconds(snap.StartedAt??(alone?gsProgress?.StartedAt:null)),
                accountSeconds=Seconds(snap.AccountStartedAt),index=active?snap.CurrentIndex:0,total=active?snap.TotalCount:0,
                plan=active && d.Items.Count>0?string.Join(" → ",d.Items.Select(i=>i.GamePrefix switch{"G:"=>"原神","R:"=>"星铁",var p=>p.TrimEnd(':')}).Distinct()):
                    ManualOrder.SelectedIndex==1?"星铁 → 原神":"原神 → 星铁",
                schedule=s.Enabled?string.Join("  /  ",a.Plans(s).Select(p=>p.WindowStart+(p.FixedTime?"":"–"+p.WindowEnd)+" "+p.OrderLabel())):"未启用定时",
                count=d.Totals(focus),percent=focus.Count==0?0:100*done/focus.Count
            });
        }
        if(busy)return Reply.Error("当前任务进行中，结束后再操作");
        if(cmd.action is "timeout" or "order" or "policy" or "notices")
        {
            if(cmd.action=="notices")
            {
                if(settingsRes.Status is ConfigLoadStatus.Corrupted or ConfigLoadStatus.Locked or ConfigLoadStatus.Error)
                    return Reply.Error("无法读取桌面设置："+settingsRes.Error);
                if(cmd.version!=version)return Reply.Error("设置已变化，请刷新后重新加载");
                if(cmd.notices is not {} n)return Reply.Error("通知选项不全");
                var nextCategories=new QqNotifyCategorySettings{
                    QueueStart=n.queueStart,
                    SingleAccountSuccess=n.singleSuccess,
                    FailureAlert=n.failureAlert,
                    PerGameReport=n.perGameReport,
                    DualQueueSummary=n.dualSummary,
                    ManualStopAndSkip=n.manualStopSkip,
                };
                var candidateQq=settings.QqNotify.Clone();
                candidateQq.Enabled=n.enabled;
                candidateQq.Categories=nextCategories.Clone();
                if(n.enabled && !SecretStore.Resolve(Root,candidateQq).IsConfigured)return Reply.Error("请先在桌面助手配置 QQ 机器人");
                try
                {
                    ConfigStore.UpdateBothChecked(Root, ConfigRevision.ComputeCombined(a, settings), (auto, st) =>
                    {
                        st.QqNotify.Enabled=n.enabled;
                        st.QqNotify.Categories=nextCategories.Clone();
                        auto.Details = n.details;
                    });
                }
                catch (Exception ex) when (ex is ConfigConflictException or InvalidDataException or IOException or InvalidOperationException or JsonException)
                {
                    return Reply.Error(ex.Message);
                }
                if (BotFrame.Content is Views.QqBotPage bot)
                {
                    try { bot.WebNoticesSaved(); }
                    catch (Exception ex) { App.CrashLog("同步网页通知设置", ex); }
                }
                return Reply.Ok("通知设置已保存");
            }
            if(error!=null || cmd.version!=version)return Reply.Error("设置已变化，请刷新后重新加载");
            Action<Automation> mutate;
            if (cmd.action == "timeout")
            {
                if (!(cmd.minutes is >= 0 and <= 360 && cmd.id != null)) return Reply.Error("超时值无效");
                if (cmd.id == "default" && cmd.minutes > 0) mutate = x => x.Timeout = cmd.minutes;
                else if (map.TryGetValue(cmd.id, out var row)) mutate = x => x.SetMinutes(row.Key, cmd.minutes);
                else return Reply.Error("账号或分钟数无效");
            }
            else if (cmd.action == "order")
            {
                if(cmd.ids==null || !map.Keys.ToHashSet().SetEquals(cmd.ids) || cmd.ids.Length!=map.Count)return Reply.Error("账号清单已变化");
                var newOrder = cmd.ids.Select(id => map[id].Key).ToList();
                mutate = x => x.Order = newOrder;
            }
            else
            {
                if (cmd.policy is not { retries: >= 0 and <= 3, timeout: >= 1 and <= 360 } p) return Reply.Error("重试次数或分钟数不正确");
                mutate = x => { x.Retries = p.retries; x.Timeout = p.timeout; x.CatchUp = p.catchUp; x.Applied = true; x.Makeup = p.makeup; };
            }
            try
            {
                ConfigStore.UpdateAutomationChecked(Root, ConfigRevision.ComputeAutomation(a), mutate);
            }
            catch (Exception ex) when (ex is ConfigConflictException or InvalidDataException or IOException or InvalidOperationException or JsonException)
            {
                return Reply.Error(ex.Message);
            }
            return Reply.Ok("设置已保存");
        }
        if(cmd.run!=snap.RunId)return Reply.Error("队列状态已变化，请刷新");
        if(d.Active && cmd.action!="recover")return Reply.Error("上次队列中断，请先续跑或在电脑端结束记录");
        if(GameGate.GenshinOpen || GameGate.RailOpen)return Reply.Error("已有游戏或辅助程序在运行");
        List<WorkItem>? picks=null;
        if(cmd.action is "selected" or "retry")
        {
            if(cmd.ids==null || cmd.ids.Length==0 || cmd.ids.Distinct().Count()!=cmd.ids.Length || !cmd.ids.All(map.ContainsKey))return Reply.Error("请选择有效账号");
            if(cmd.version!=version)return Reply.Error("账号顺序或设置已更新，请重新确认名单");
            picks=cmd.ids.Select(id=>map[id]).ToList();
            if(picks.Any(x=>LoginHolds.Held(Root,x.Key)))return Reply.Error("账号需手动登录并重新采集凭证，请刷新名单");
            if(cmd.action=="retry" && picks.Any(x=>d.Rows.GetValueOrDefault(x.Key)?.Failed!=true))return Reply.Error("请选择失败账号");
            if(profiles.Any(x=>!x.Enabled && picks.Any(y=>y.Key==x.Key)))return Reply.Error("名单里有已禁用的账号，请重新选择");
            var distinctGames=picks.Select(x=>x.GamePrefix).Distinct(StringComparer.Ordinal).Count();
            if(distinctGames>1 && picks.Zip(picks.Skip(1)).Count(z=>!string.Equals(z.First.GamePrefix,z.Second.GamePrefix,StringComparison.Ordinal))>distinctGames-1)return Reply.Error("请按游戏分组执行");
        }
        else if(cmd.action=="start")return Reply.Error("请刷新网页并勾选本次执行账号");
        else if(cmd.action=="recover" && (!d.Active || d.DesktopRecoveryOnly))return Reply.Error("强制执行和凭证验证只能在桌面恢复");
        else if(cmd.action is not ("retry" or "start" or "recover"))return Reply.Error("无效操作");
        var task=RunDualAsync(null,cmd.action switch{"retry"=>"failed","recover"=>"resume",_=>"web"},picks,true);
        if(task.IsCompletedSuccessfully && task.Result.Code==1)return Reply.Error("启动失败，请检查账号、实例和任务选择");
        return Reply.Ok("已提交任务");
    }

    private async Task<Reply> SaveWebPlan(WebCommand cmd,CancellationToken token)
    {
        if(Busy || _runsInFlight>0)return Reply.Error("当前任务正在执行或等待定时窗口，请在任务结束后保存");
        if(managing || GlobalFrame.Content is Views.SchedulePage { IsSavingPlan:true } || BotFrame.Content is Views.QqBotPage { IsSavingBot:true })
            return Reply.Error("其他设置正在保存或检测中，请稍后再试");
        Automation old;
        try{old=Automation.Load(Root);}
        catch(Exception ex) when(ex is InvalidDataException or IOException or InvalidOperationException or JsonException)
        {
            return Reply.Error("无法读取自动化设置："+ex.Message);
        }
        var configRes=AppSettingsService.LoadForRead(Root);
        if(configRes.Status is ConfigLoadStatus.Corrupted or ConfigLoadStatus.Locked or ConfigLoadStatus.Error)
            return Reply.Error("无法读取桌面设置："+configRes.Error);
        var config=configRes.Value;
        var expectedCombinedRev = ConfigRevision.ComputeCombined(old, config);
        if (cmd.version != WebId(expectedCombinedRev)) return Reply.Error("设置已变化，请重新加载");
        if(cmd.plan is not {mode:>=0 and <=3,accounts:not null,slots:{Length:<=20}} edit)return Reply.Error("计划格式无效");
        bool Valid(string t)=>AppSettingsService.TryParseTime(t,out var ts) && t==AppSettingsService.TimeText(ts);
        if(!Valid(edit.start)|| !Valid(edit.end) || edit.slots.Any(x=>x==null||!Valid(x.Time)||x.Mode is <0 or >3)
            ||edit.slots.Select(x=>x.Time).Append(edit.start).Distinct().Count()!=edit.slots.Length+1)return Reply.Error("时段无效或重复");
        var a = JsonSerializer.Deserialize<Automation>(JsonSerializer.Serialize(old))!;
        a.Slots=edit.slots.ToList();
        var chosen=Roster().Where(x=>edit.accounts.Contains(WebId(x.Key))).ToList();
        if(chosen.Count!=edit.accounts.Length)return Reply.Error("名单变化，请刷新");
        var before=config.Schedule;
        var s=new ExtraSlot(edit.start,edit.mode).Build(before);
        s.Enabled=edit.enabled;s.RunBgi=edit.bgi;s.FixedTime=edit.fixedTime;s.WindowEnd=edit.end;
        var valid=AppSettingsService.Validate(s);
        if(!valid.Ok)return Reply.Error(valid.Error??"时间格式无效");
        var service=new AccountService();
        var app=chosen.Any(x=>!x.Rail)?service.LoadConfig(Root):new AppConfig();
        var enabledGs=app.Accounts.Where(x=>x.Enabled).ToArray();
        var pickedGs=enabledGs.Where(x=>chosen.Any(y=>y.Key==KeyOf(x))).Select(x=>x.Id).ToArray();
        s.AccountIds=enabledGs.Length>0 && pickedGs.Length==enabledGs.Length && (s.Enabled || s.BothGames || s.RailOnly) ? null : pickedGs;
        var enabledRailKeys=QueueAccounts().Where(x=>x.Rail && x.Enabled).Select(x=>x.Key).ToHashSet(StringComparer.Ordinal);
        s.RailUids=chosen.Where(x=>x.Rail && enabledRailKeys.Contains(x.Key)).Select(x=>x.Key[2..]).ToArray();
        if(s.Enabled && (pickedGs.Length!=chosen.Count(x=>!x.Rail) || s.RailUids.Length!=chosen.Count(x=>x.Rail) || a.Plans(s).Any(p=>
            !p.RailOnly && pickedGs.Length==0 || (p.BothGames||p.RailOnly)&&s.RailUids.Length==0)))
            return Reply.Error("请为每个计划选择相应的启用账号");
        a.Excluded.RemoveAll(k=>chosen.Any(x=>x.Key==k));
        app.Accounts=new(s.SelectAccounts(app));
        var scheduleEnabled=GlobalFrame.IsEnabled;var botEnabled=BotFrame.IsEnabled;
        managing=true;GlobalButton.IsEnabled=BothStart.IsEnabled=GlobalFrame.IsEnabled=BotFrame.IsEnabled=false;
        try
        {
            if(s.Enabled && s.RunBgi && a.Plans(s).Any(x=>!x.RailOnly) &&
                !await Task.Run(()=>ScheduleService.PreflightBetterGi(app,service).Ok))
                return Reply.Error("BetterGI 前置检查失败，请在电脑端核对一条龙配置");
            token.ThrowIfCancellationRequested();
            if(_queueCoordinator.IsRunning || RunHost.Instance.IsBusy || rail?.Running==true)return Reply.Error("任务已开始，请稍后操作");
            await Task.Run(()=>Register(a,s));
            try
            {
                var slotsCopy = a.Slots.ToList();
                var excludedCopy = a.Excluded.ToList();
                var scheduleCopy = s.Clone();
                ConfigStore.UpdateBothChecked(Root, expectedCombinedRev, (auto, st) =>
                {
                    auto.Slots = slotsCopy;
                    auto.Excluded = excludedCopy;
                    st.Schedule = scheduleCopy;
                });
            }
            catch (Exception ex) when (ex is ConfigConflictException or InvalidDataException or IOException or InvalidOperationException or JsonException)
            {
                try
                {
                    var rollbackAuto = old;
                    var rollbackSchedule = before;
                    try{
                        rollbackAuto = Automation.Load(Root);
                        rollbackSchedule = AppSettingsService.LoadStrict(Root).Schedule;
                    }
                    catch { }
                    await Task.Run(() => Register(rollbackAuto, rollbackSchedule));
                }
                catch { }
                return Reply.Error(ex.Message);
            }
            if(GlobalShell.Visibility==Visibility.Visible && GlobalFrame.Content is Views.SchedulePage desktop){
                try{desktop.WebPlanSaved();}
                catch(Exception ex){App.CrashLog("同步网页定时计划",ex);return Reply.Ok("定时计划已保存，请重新打开桌面设置刷新显示");}
            }
            TraceWeb("定时计划已更新");
            return Reply.Ok("定时计划已保存");
        }finally{managing=false;GlobalFrame.IsEnabled=scheduleEnabled;BotFrame.IsEnabled=botEnabled;GlobalButton.IsEnabled=BothStart.IsEnabled=true;}
    }
}
