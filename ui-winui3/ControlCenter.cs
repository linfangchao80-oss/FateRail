using GenshinMulti.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.IO;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Diagnostics;

namespace GenshinMulti.App;
public sealed partial class MainWindow
{
    private readonly DispatcherTimer pulse=new(){Interval=TimeSpan.FromSeconds(30)};
    private static string Root=>App.ProjectRoot;
    private static string Prefs=>Path.Combine(Root,"automation.json");
    private bool managing;
    private bool _suppressCenterNav;
    private int _currentCenterPage;
    private void InitCenter()
    {
        try
        {
            var a=Automation.Load(Root);
            QqNotifyService.Direct=a.Direct;
            OpenCenter(this,null!);
            _=RestoreWebAsync();
            pulse.Tick+=(_,_)=>TickCenter();
            pulse.Start();
            _=Task.Run(()=>{try{Automation.Cleanup(Root,a.Retain);}catch{}});
            TickCenter();
        }
        catch(Exception e){GameHint.Text=e.Message;}
    }
    private string lastPlan="";
    private bool ticking;
    private DateTime cleanupDay=DateTime.Today;
    private async void TickCenter()
    {
        if(ticking || managing || Busy || _runsInFlight!=0)return;
        ticking=true;
        try
        {
            var s=AppSettingsService.Load(Root,out var err).Schedule;
            var a=Automation.Load(Root);
            var day=DayRun.Load(Root,DateTime.Today);
            if(err==null){
                var notice=PlanInfo(s,a,QueueAccounts(),true);
                if(lastPlan!="" && notice!=lastPlan)GameHint.Text="计划名单发生变化，请查看健康检查";
                lastPlan=notice;
            }
            if(cleanupDay!=DateTime.Today)
            {
                cleanupDay=DateTime.Today;
                await Task.Run(()=>Automation.Cleanup(Root,a.Retain));
            }
            if(err==null && !day.Active && a.Applied && a.Due(s,day,DateTime.Now,true)!=null && !GameGate.GenshinOpen && !GameGate.RailOpen)
            {
                var o=CliOptions.Parse(new[]{"--run","all","--scheduled"});
                await RunScheduledGuardedAsync(o);
            }
            await RunHost.Instance.FlushPendingQqAsync();
        }
        catch(Exception e){GameHint.Text=e.Message;}
        finally{ticking=false;}
    }
    private void TogglePause(object sender,RoutedEventArgs e)=>_queueCoordinator.TogglePause();
    private void SkipCurrent(object sender,RoutedEventArgs e)=>_queueCoordinator.RequestSkip();
    [DllImport("PowrProf.dll",SetLastError=true)]
    private static extern bool SetSuspendState(bool hibernate,bool forceCritical,bool disableWakeEvent);
    private void ApplyPower(int action)
    {
        if(GameGate.GenshinOpen || GameGate.RailOpen || RunHost.Instance.IsBusy)return;
        if(action==1)DispatcherQueue.TryEnqueue(TrayExitCore);
        if(action==2 && !SetSuspendState(true,false,false))throw new InvalidOperationException("系统无法休眠");
        if(action==3)Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"shutdown.exe"),"/s /t 0"){UseShellExecute=false,CreateNoWindow=true});
    }
    private void SetCenterNavSelected(int page)
    {
        if (CenterNav == null) return;
        NavigationViewItem target = page switch
        {
            1 => CenterCalendarItem,
            2 => CenterOrderItem,
            3 => CenterPolicyItem,
            4 => CenterBackupItem,
            5 => CenterHealthItem,
            6 => CenterLoginHoldsItem,
            _ => CenterTodayItem,
        };
        if (ReferenceEquals(CenterNav.SelectedItem, target)) return;
        _suppressCenterNav = true;
        try { CenterNav.SelectedItem = target; }
        finally { _suppressCenterNav = false; }
    }
    private void CenterNav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_suppressCenterNav || CenterShell.Visibility != Visibility.Visible) return;
        if (managing) { SetCenterNavSelected(_currentCenterPage); return; }
        if (args.SelectedItem is NavigationViewItem item && item.Tag is string tag && int.TryParse(tag, out var page))
            Draw(page);
    }
    private void HideCenter()
    {
        CenterShell.Visibility=Visibility.Collapsed;
        if(GlobalShell.Visibility!=Visibility.Visible)GameSurface.Visibility=Visibility.Visible;
        CenterButton.Content="双游总览";
    }
    private void OpenCenter(object sender,RoutedEventArgs e)
    {
        if(CenterShell.Visibility==Visibility.Visible){HideCenter();return;}
        if(GlobalShell.Visibility==Visibility.Visible)SetGlobal(false);
        CenterButton.Content="返回游戏";
        GameSurface.Visibility=Visibility.Collapsed;
        CenterShell.Visibility=Visibility.Visible;
        Draw(0);
    }
    private static StackPanel Row(params UIElement[] children)
    {
        var row=new StackPanel{Spacing=8,Orientation=Orientation.Horizontal};
        foreach(var child in children)row.Children.Add(child);
        return row;
    }
    private static TextBlock Txt(string value,double size=13)=>new(){Text=value,FontSize=size,VerticalAlignment=VerticalAlignment.Center,TextWrapping=TextWrapping.Wrap};
    private StackPanel Card(string title,params UIElement[] children)=>AddCard(CenterBody,title,children);
    private static StackPanel AddCard(StackPanel body,string title,params UIElement[] children)
    {
        var panel=new StackPanel{Spacing=12};
        panel.Children.Add(new TextBlock{Text=title,Style=(Style)Application.Current.Resources["CardTitleStyle"]});
        foreach(var child in children)panel.Children.Add(child);
        body.Children.Add(new Border{Style=(Style)Application.Current.Resources["CardStyle"],Child=panel});
        return panel;
    }
    private Button Btn(string text,Action clicked)
    {
        var b=new Button{Content=text,Style=(Style)Application.Current.Resources["AppSecondaryButtonStyle"]};
        b.Click+=(_,_)=>{try{clicked();}catch(Exception ex){GameHint.Text=ex.Message;}};
        return b;
    }
    private async Task Protect(Func<Task> action)
    {
        if(Busy || managing || _runsInFlight!=0){GameHint.Text="请等待当前任务结束";return;}
        managing=true;CenterBody.IsHitTestVisible=false;CenterNav.IsHitTestVisible=false;
        try{await action();}
        catch(Exception ex){GameHint.Text=ex.Message;}
        finally{managing=false;CenterBody.IsHitTestVisible=true;CenterNav.IsHitTestVisible=true;}
    }
    private async Task<bool> Confirm(string title,string message)
    {
        var dlg=new ContentDialog{XamlRoot=RootGrid.XamlRoot,Title=title,Content=message,PrimaryButtonText="确认",CloseButtonText="取消",DefaultButton=ContentDialogButton.Close};
        App.ApplyDialogTheme(dlg);
        return await dlg.ShowAsync()==ContentDialogResult.Primary;
    }
    private void Draw(int page)
    {
        _currentCenterPage = page;
        SetCenterNavSelected(page);
        CenterBody.Children.Clear();CenterScroll.ChangeView(null,0,null);
        try
        {
            var pageTitles = new[] { "今日任务", "执行日历", "账号顺序", "自动化", "配置备份", "健康检查", "掉线账号" };
            if (page >= 0 && page < pageTitles.Length)
            {
                CenterBody.Children.Add(new TextBlock
                {
                    Text = pageTitles[page],
                    Style = (Style)Application.Current.Resources["PageTitleStyle"]
                });
            }
            var a=Automation.Load(Root);
            var s=AppSettingsService.Load(Root).Schedule;
            if(page==0)
            {
                var d=DayRun.Load(Root,DateTime.Today);
                Card("定时计划",Txt((s.Enabled?s.WindowStart:"已关闭")+" · "+PlanInfo(s,a,QueueAccounts())));
                var header=Card(DateTime.Today.ToString("M 月 d 日")+"    "+(Busy?"运行中":d.Active?"上次中断":"双游任务"),
                    Txt(d.Rows.Count==0?"今天还没有队列记录":d.Totals(d.Rows.Keys.Select(k=>new WorkItem(k,""))),17),
                    Txt(!s.Enabled?"每日计划未启用":string.Join("     ",a.Plans(s).Select(x=>x.WindowStart+(x.FixedTime?"":"–"+x.WindowEnd)+"  "+x.OrderLabel()))),
                    Row(Btn("刷新",()=>Draw(0)),Btn("补跑今日失败",()=>_=Protect(()=>ChooseAndRun("failed"))),
                    Btn("强制联跑",()=>_=Protect(()=>ChooseAndRun("force"))),
                    Btn("每日计划",()=>SetGlobal(true))));
                if(d.Active && !Busy)header.Children.Add(Row(Btn("从中断处继续",()=>_=Protect(async()=>{await RunDualAsync(null,"resume");})),
                    Btn("结束中断记录",()=>_=Protect(async()=>{if(await Confirm("结束记录","保留今日结果，放弃等待中的任务。")){d.Active=false;Automation.Save(DayRun.FileName(Root,DateTime.Today),d);Draw(0);}}))));
                foreach(var group in Roster().GroupBy(x=>x.Rail))
                {
                    var box=Card((group.Key?"崩坏：星穹铁道":"原神")+"     "+d.Totals(group));
                    foreach(var x in group)
                    {
                        var row=d.Rows.GetValueOrDefault(x.Key);
                        box.Children.Add(new Expander{HorizontalAlignment=HorizontalAlignment.Stretch,Header=x.Label+"      "+(row?.State??"未执行")+(row!=null?$"      尝试 {row.Attempts} 次   补跑 {row.Repairs} 次   本轮累计 {row.Seconds} 秒":""),Content=Txt(string.IsNullOrEmpty(row?.Detail)?"暂无详情":row.Detail+"\n"+row.Timeline())});
                    }
                }
            }
            if(page==1)
            {
                var calendar=new CalendarView{MaxDate=DateTimeOffset.Now,SelectionMode=CalendarViewSelectionMode.Single};
                var result=Txt("");
                void Show(DateTime date)
                {
                    var day=DayRun.Load(Root,date);
                    result.Text=date.ToString("yyyy-MM-dd")+"    "+(day.Rows.Count==0?"无任务记录":day.Totals(day.Rows.Keys.Select(k=>new WorkItem(k,""))))+"\n"+
                        string.Join("\n",day.Triggers.Select(t=>$"{t.At:HH:mm:ss} · {t.Source} · {t.Count} 个账号"))+"\n"+string.Join("\n",day.Rows.Select(x=>(x.Key.StartsWith("R:")?"星铁":"原神")+GroupReport.Tail(x.Key[2..])+"   "+x.Value.State+"   "+x.Value.Detail+"\n"+x.Value.Timeline()));
                }
                calendar.CalendarViewDayItemChanging+=(_,e)=>{if(!e.InRecycleQueue && File.Exists(DayRun.FileName(Root,e.Item.Date.Date)))e.Item.SetDensityColors(new[]{Microsoft.UI.Colors.DodgerBlue});};
                calendar.SelectedDatesChanged+=(_,_)=>{try{if(calendar.SelectedDates.Count>0)Show(calendar.SelectedDates[0].Date);}catch{result.Text="日期记录损坏";}};
                Show(DateTime.Today);
                Card("执行日历 · 选择日期查看账号结果",calendar,result);
            }
            if(page==2)OrderPage(a);
            if(page==3)PolicyPage(a,s);
            if(page==4)BackupPage();
            if(page==6)DrawLoginHolds();
            if(page==5){
                var report=Txt("正在检查运行状态与资源…");
                report.IsTextSelectionEnabled=true;
                Card("自动化健康检查",Btn("重新检查",()=>Draw(5)),report);
                _=ShowHealthAsync(report);
            }
        }
        catch(Exception ex){CenterBody.Children.Add(Txt("无法加载 · "+ex.Message));}
    }
    private void DrawLoginHolds()
    {
        if (!LoginHolds.TryLoad(Root,out var rows))
        {
            Card("记录异常", Txt(LoginHolds.Warning),Btn("恢复本机备份",()=>_=Protect(async()=>{
                if(await Confirm("恢复掉线记录","保留损坏文件副本，并恢复最近可用记录。恢复后请核对暂停名单。"))
                { LoginHolds.RestoreBackup(Root); Draw(6); }
            })));
            return;
        }
        Card("掉线账号",Txt("手动登录并退出，再采集新凭证。星铁另存后需登记同一份快照。验证会运行游戏及所选日常，遵守登录间隔，结束后不会关机。"), Btn("刷新",()=>Draw(6)));
        int shown = 0;
        foreach (var account in QueueAccounts().OrderBy(a => rows.GetValueOrDefault(a.Key)?.RestoredAt != null))
        {
            if (!rows.TryGetValue(account.Key, out var entry)) continue;
            shown++;
            var title = (account.Rail ? "星铁 · " : "原神 · ") + account.Label;
            var card = Card(title, Txt($"检测到登录失效  {entry.DetectedAt:yyyy-MM-dd HH:mm}"),
                Txt(entry.RestoredAt is { } at ? $"验证通过  {at:yyyy-MM-dd HH:mm}" : entry.Pending ? "已登记新凭证，待验证" : entry.Candidate!=null ? "已采集，请登记新快照" : LoginHolds.Guidance));
            if (entry.Pending && account.Enabled)
                card.Children.Add(Btn("验证并单独补跑",()=>_=Protect(async()=>{
                    if (!await Confirm("单独补跑", "仅执行 " + title + "，将启动游戏。")) return;
                    if (Busy || _runsInFlight != 0 || LoginHolds.Load(Root).GetValueOrDefault(account.Key)!=entry) return;
                    var result = await RunDualAsync(null,"verify",new List<WorkItem>{account.Item});
                    GameHint.Text = result.Message;
                    Draw(6);
                })));
        }
        if (shown == 0) Card("暂无掉线记录");
    }
    private sealed record QueueAccount(string Key,string Name,string Note,bool Enabled,bool RenewOnly)
    {
        public bool Rail=>Key.StartsWith("R:");
        public string Label=>Name+(string.IsNullOrWhiteSpace(Note)?"":" · "+Note.Trim())+GroupReport.Tail(Key[2..]);
        public WorkItem Item=>new(Key,Label);
    }
    private static List<QueueAccount> QueueAccounts()
    {
        var list=new List<QueueAccount>();
        if(File.Exists(Path.Combine(Root,"accounts.json")))
            list.AddRange(new AccountService().LoadConfig(Root).Accounts.Select(x=>new QueueAccount(
                KeyOf(x),x.Id,x.Note??"",x.Enabled,!x.RunBetterGi)));
        var path=Path.Combine(Root,"StarRail","accounts.json");
        if(File.Exists(path)){
            using var doc=JsonDocument.Parse(File.ReadAllText(path));
            foreach(var row in doc.RootElement.GetProperty("accounts").EnumerateArray()){
                var uid=row.GetProperty("uid").ToString();
                var enabled=row.TryGetProperty("enabled",out var en) && en.ValueKind==JsonValueKind.False ? false : true;
                list.Add(new("R:"+uid,row.GetProperty("name").ToString(),
                    row.TryGetProperty("note",out var note)?note.ToString():"",enabled,false));
            }
        }
        return list;
    }
    private static List<WorkItem> Roster()=>QueueAccounts().Select(x=>x.Item).ToList();
    private static List<QueueAccount> QueueOrder(Automation a)=>QueueAccounts().OrderBy(x=>x.Rail)
        .ThenBy(x=>a.Order.IndexOf(x.Key) is int n && n>=0?n:int.MaxValue).ToList();
    private void OrderPage(Automation a)
    {
        var baseRev = ConfigRevision.ComputeAutomation(a);
        var lists=new List<ListView>();
        var timeoutControls=new Dictionary<string,NumberBox>();
        Card("联跑顺序",Txt("每个游戏内拖动或使用上下移。勾选表示允许参与定时，实际运行还需加入每日计划。手动联跑不受勾选限制。每个账号可设 1～360 分钟，填 0 跟随自动化里的默认超时。"));
        foreach(var group in Roster().GroupBy(x=>x.Rail))
        {
            var list=new ListView{CanDragItems=true,AllowDrop=true,CanReorderItems=true,SelectionMode=ListViewSelectionMode.Single};
            foreach(var x in group.OrderBy(x=>a.Order.Contains(x.Key)?a.Order.IndexOf(x.Key):int.MaxValue))
            {
                var check=new CheckBox{Tag=x.Key,Content=Txt(x.Label),IsChecked=!a.Excluded.Contains(x.Key),Width=260};
                var minutes=Number("",0,360,a.AccountTimeouts.GetValueOrDefault(x.Key));
                minutes.Header=null;
                timeoutControls[x.Key]=minutes;
                var line=Row(check,minutes,Txt("分钟"));
                list.Items.Add(line);
            }
            lists.Add(list);
            void Move(int offset)
            {
                var i=list.SelectedIndex;
                if(i<0 || i+offset<0 || i+offset>=list.Items.Count)return;
                var v=list.Items[i];list.Items.RemoveAt(i);list.Items.Insert(i+offset,v);list.SelectedIndex=i+offset;
            }
            Card(group.Key?"星铁":"原神",list,Row(Btn("上移",()=>Move(-1)),Btn("下移",()=>Move(1))));
        }
        CenterBody.Children.Add(Btn("保存顺序、开关和超时",()=>_=Protect(()=>{
            var boxes=lists.SelectMany(x=>x.Items.Cast<StackPanel>()).Select(x=>(CheckBox)x.Children[0]).ToArray();
            baseRev = ConfigStore.UpdateAutomationChecked(Root, baseRev, latest =>
            {
                foreach (var pair in timeoutControls)
                {
                    double value = pair.Value.Value;
                    if (!double.IsInteger(value)) throw new InvalidOperationException("超时请填写整数分钟");
                    latest.SetMinutes(pair.Key, checked((int)value));
                }
                latest.Order = boxes.Select(x => (string)x.Tag).ToList();
                latest.Excluded = boxes.Where(x => x.IsChecked != true).Select(x => (string)x.Tag).ToList();
            });
            GameHint.Text = "顺序、开关和超时已保存";
            return Task.CompletedTask;
        })));
    }
    private static ComboBox Pick(int index,params string[] choices)=>new(){ItemsSource=choices,SelectedIndex=index};
    private static CheckBox Check(string label,bool on)=>new(){Content=label,IsChecked=on};
    private static NumberBox Number(string title,int min,int max,int value)=>new(){Header=title,Minimum=min,Maximum=max,Value=value,SpinButtonPlacementMode=NumberBoxSpinButtonPlacementMode.Inline,Width=165};
    private static void Register(Automation a,ScheduleSettings s)
    {
        var result=s.Enabled?ScheduleService.Register(Path.Combine(AppPaths.BaseDirectory,"GenshinMulti.App.exe"),Root,s.WindowStart,a.Slots.Select(x=>x.Time)):ScheduleService.Unregister();
        if(!result.Ok)throw new InvalidOperationException(result.Message);
    }
    private void PolicyPage(Automation a,ScheduleSettings s)
    {
        var baseRev = ConfigRevision.ComputeAutomation(a);
        var retry=Number("每号失败重试",0,3,a.Retries);
        var timeout=Number("默认超时（分钟）",1,360,a.Timeout);
        var keep=Number("日志保留（天）",7,365,a.Retain);
        var makeup=Check("全队列结束后，失败账号仅补跑一次",a.Makeup);
        var missed=Check("登录或启动后补执行今日错过的计划",a.CatchUp);
        var after=Pick(a.After,"保持开机","退出助手","休眠","关机");
        var theme=Pick(a.Theme,"深色","浅色","跟随系统");
        Card("队列设置",Row(retry,timeout,keep),makeup,missed,Row(Txt("全部成功后"),after,Txt("主题 · 实时生效"),theme),
            Txt("休眠和关机前有 60 秒倒计时，点击停止取消。开机补执行需在全局设置启用自启动。"));
        var gIdle=Number("原神静默（分）",1,360,a.GenshinIdle);
        var rIdle=Number("星铁静默（分）",1,360,a.RailIdle);
        var launch=Number("原神启动（秒）",30,900,a.StartSeconds);
        var login=Number("登录核验（秒）",30,900,a.LoginSeconds);
        var ready=Number("BetterGI（秒）",30,900,a.BgiSeconds);
        Card("阶段超时", Row(launch,login,ready),Row(gIdle,rIdle),Txt("长路线、长战斗可调高静默时间，单号总时限仍生效。"));
        var box=Card("每日附加计划",Txt("沿用主计划账号名单与总开关。每个时间可单独选顺序，当天成功的账号自动去重。请先在全局设置应用主计划。"));
        var entries=new List<(TextBox time,ComboBox mode)>();
        void Add(string time,int mode)
        {
            var t=new TextBox{Text=time,Width=96,MaxLength=5};
            var m=Pick(mode,"仅原神","原神 → 星铁","星铁 → 原神","仅星铁");
            var row=Row(t,m);
            row.Children.Add(Btn("移除",()=>{entries.Remove((t,m));box.Children.Remove(row);}));
            entries.Add((t,m));box.Children.Add(row);
        }
        foreach(var slot in a.Slots)Add(slot.Time,slot.Mode);
        CenterBody.Children.Add(Row(Btn("添加时段",()=>Add("18:00",1)),Btn("保存并应用",()=>_=Protect(async()=>{
            var latestCheck = Automation.Load(Root);
            if (!string.Equals(ConfigRevision.ComputeAutomation(latestCheck), baseRev, StringComparison.Ordinal))
                throw new ConfigConflictException("自动化设置已在其他位置（如网页端）更新，请重新打开自动化页。");
            var slots=entries.Select(x=>new ExtraSlot(AppSettingsService.TimeText(AppSettingsService.ParseTime(x.time.Text)),x.mode.SelectedIndex)).ToList();
            if(slots.Count>20 || slots.Select(x=>x.Time).Append(s.WindowStart).Distinct().Count()!=slots.Count+1)throw new InvalidOperationException("时间重复或超过 20 组");
            if(slots.Any(x=>x.Mode!=0 && s.RailUids.Length==0 || x.Mode!=3 && s.AccountIds is {Length:0}))throw new InvalidOperationException("请先在主计划选择相应账号");
            var retries = checked((int)retry.Value);
            var timeoutVal = checked((int)timeout.Value);
            var gIdleVal = checked((int)gIdle.Value);
            var rIdleVal = checked((int)rIdle.Value);
            var startSecVal = checked((int)launch.Value);
            var loginSecVal = checked((int)login.Value);
            var bgiSecVal = checked((int)ready.Value);
            var retain = checked((int)keep.Value);
            var makeupVal = makeup.IsChecked == true;
            var catchUpVal = missed.IsChecked == true;
            var themeVal = theme.SelectedIndex;
            var afterVal = after.SelectedIndex;
            var candidate = JsonSerializer.Deserialize<Automation>(JsonSerializer.Serialize(latestCheck))!;
            candidate.Slots = slots;
            candidate.Retries = retries;
            candidate.Timeout = timeoutVal;
            candidate.GenshinIdle = gIdleVal;
            candidate.RailIdle = rIdleVal;
            candidate.StartSeconds = startSecVal;
            candidate.LoginSeconds = loginSecVal;
            candidate.BgiSeconds = bgiSecVal;
            candidate.Retain = retain;
            candidate.Applied = true;
            candidate.Makeup = makeupVal;
            candidate.CatchUp = catchUpVal;
            candidate.Theme = themeVal;
            candidate.After = afterVal;
            if(candidate.CatchUp && s.Enabled && candidate.Due(s,DayRun.Load(Root,DateTime.Today),DateTime.Now,true)!=null &&
                !await Confirm("今天有已过时间的计划","保存后可能立即启动游戏执行补跑，确认应用？"))return;
            if (s.Enabled) await Task.Run(() => Register(candidate, s));
            try
            {
                baseRev = ConfigStore.UpdateAutomationChecked(Root, baseRev, latest =>
                {
                    latest.Slots = slots;
                    latest.Retries = retries;
                    latest.Timeout = timeoutVal;
                    latest.GenshinIdle = gIdleVal;
                    latest.RailIdle = rIdleVal;
                    latest.StartSeconds = startSecVal;
                    latest.LoginSeconds = loginSecVal;
                    latest.BgiSeconds = bgiSecVal;
                    latest.Retain = retain;
                    latest.Applied = true;
                    latest.Makeup = makeupVal;
                    latest.CatchUp = catchUpVal;
                    latest.Theme = themeVal;
                    latest.After = afterVal;
                });
            }
            catch
            {
                if (s.Enabled)
                {
                    try
                    {
                        var rollbackAuto = latestCheck;
                        try { rollbackAuto = Automation.Load(Root); } catch { }
                        await Task.Run(() => Register(rollbackAuto, s));
                    }
                    catch { }
                }
                throw;
            }
            ApplyThemeNow(themeVal);
            GameHint.Text = "自动化设置已保存";
        }))));
    }
    internal void MessagesPage(StackPanel body)
    {
        body.Children.Clear();
        var initial=Automation.Load(Root);
        var baseRev = ConfigRevision.ComputeAutomation(initial);
        var feedback=Txt("");
        var details=Check("报告中显示成功账号逐号明细",initial.Details);
        var direct=Check("QQ 官方接口直连，异常解析时使用阿里公共 DNS",initial.Direct);
        var prefix=new TextBox{Header="自定义消息前缀",MaxLength=36,Text=initial.Prefix};
        AddCard(body,"推送高级选项",details,prefix,direct,Txt("各场景推送开关请在上方的「通知分类开关」卡片中统一管理；此处设置报告详略、自定义前缀与接口直连。"));
        body.Children.Add(Btn("保存高级选项",()=>_=Protect(()=>{
            var nextPrefix = prefix.Text;
            var nextDetails = details.IsChecked == true;
            var nextDirect = direct.IsChecked == true;
            baseRev = ConfigStore.UpdateAutomationChecked(Root, baseRev, x =>
            {
                x.Prefix = nextPrefix;
                x.Details = nextDetails;
                x.Direct = nextDirect;
            });
            QqNotifyService.Direct = nextDirect;
            feedback.Text = GameHint.Text = "推送高级选项已保存";
            return Task.CompletedTask;
        })));
        body.Children.Add(feedback);
        var log=AddCard(body,"最近 30 条发送记录");
        var records=new StackPanel{Spacing=8};
        void RefreshRecords()
        {
            records.Children.Clear();
        foreach(var e in QqDelivery.Recent(Root))records.Children.Add(Txt($"{e.Created:MM-dd HH:mm:ss}    {e.Title}    {e.State}    尝试 {e.Count} 次"));
        if(records.Children.Count==0)records.Children.Add(Txt("暂无发送记录"));
        }
        log.Children.Add(Btn("刷新记录",RefreshRecords));
        log.Children.Add(records);
        RefreshRecords();
    }
    private void BackupPage()
    {
        var box=Card("本机配置备份",Txt("含两款游戏账号清单、备注、自动化和主计划。使用当前 Windows 用户加密，不包含游戏凭证快照或单独保存的机器人密钥。"),
          Btn("立即备份",()=>_=Protect(()=>{SettingsArchive.Create(Root);Draw(4);return Task.CompletedTask;})));
        var dir=SettingsArchive.DirectoryPath(Root);
        if(!Directory.Exists(dir))return;
        foreach(var f in Directory.EnumerateFiles(dir,"*.bak").OrderDescending().Take(30))
            box.Children.Add(Row(Txt(Path.GetFileName(f)),Btn("恢复",()=>_=Protect(async()=>{
                if(!await Confirm("恢复配置","将覆盖备份中的配置和账号清单。恢复前会备份当前配置，恢复后助手退出，请重新打开。"))return;
                if(Busy || _runsInFlight!=0)throw new InvalidOperationException("任务已启动，恢复已取消");
                var safe=SettingsArchive.Create(Root);
                try
                {
                    SettingsArchive.Apply(Root,f);
                    var s=AppSettingsService.Load(Root,out var err);
                    if(err!=null)throw new InvalidDataException(err);
                    await Task.Run(()=>Register(Automation.Load(Root),s.Schedule));
                }
                catch{SettingsArchive.Apply(Root,safe);throw;}
                TrayExitCore();
            }))));
    }
}
