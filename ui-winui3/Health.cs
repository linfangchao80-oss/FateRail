using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Text;
using GenshinMulti.App.Services;
using Microsoft.UI.Xaml.Controls;
namespace GenshinMulti.App;

public sealed partial class MainWindow
{
    private sealed record PlanStamp(string Hash,int Gs,int Rail,string Notice);
    private static readonly object planLock=new();
    private static string PlanInfo(ScheduleSettings s,Automation a,List<QueueAccount> all,bool observe=false)
    {
        var gs=all.Where(x=>!x.Rail && x.Enabled && (s.AccountIds==null || s.AccountIds.Contains(x.Name,StringComparer.OrdinalIgnoreCase)) && !a.Excluded.Contains(x.Key)).ToArray();
        var sr=all.Where(x=>x.Rail && s.RailUids.Contains(x.Key[2..]) && !a.Excluded.Contains(x.Key)).ToArray();
        var selected=gs.Concat(sr).Select(x=>x.Key).ToHashSet();
        var omitted=all.Where(x=>x.Enabled && !selected.Contains(x.Key)).Select(DisplayTitle).ToArray();
        var invalid=(s.AccountIds?.Length??gs.Length)-gs.Length+s.RailUids.Length-sr.Length;
        var text=$"计划名单 · 原神 {gs.Length} · 星铁 {sr.Length}";
        if(omitted.Length>0)text+="\n未加入名单 · "+string.Join("、",omitted);
        if(invalid>0)text+=$"\n有 {invalid} 个计划条目已失效、禁用或被排除，请核对";
        var hash=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(selected.OrderBy(k=>k,StringComparer.Ordinal)))));
        lock(planLock){
            var path=Path.Combine(Root,"out","plan-monitor.json");
            try{
                var old=File.Exists(path)?JsonSerializer.Deserialize<PlanStamp>(File.ReadAllText(path)):null;
                var notice=old==null?"":old.Hash==hash?old.Notice:
                    $"{DateTime.Now:MM-dd HH:mm} 检测到名单变化 · 原神 {old.Gs} → {gs.Length}，星铁 {old.Rail} → {sr.Length}";
                if(observe && old?.Hash!=hash)Automation.Save(path,new PlanStamp(hash,gs.Length,sr.Length,notice));
                if(notice!="")text+="\n"+notice;
            }catch{text+="\n名单变化记录不可用，请检查文件权限";}
        }
        return text;
    }
    private static string DisplayTitle(QueueAccount x)
    {
        var title=Caption(x.Note);
        if(title=="" || title=="***")title=Caption(x.Name);
        if(title=="***")title="";
        return (x.Rail?"星铁":"原神")+(title==""?"":" · "+title)+GroupReport.Tail(x.Key[2..]);
    }
    private static List<string> HealthReport(bool local)
    {
        var list=new List<string>();
        var settings=AppSettingsService.Load(Root,out var error);
        if(error!=null)return new(){"配置读取异常，请在电脑端检查全局设置"};
        var a=Automation.Load(Root);
        var profiles=QueueAccounts();
        var s=settings.Schedule;
        list.Add(s.Enabled?"定时已开启 · "+string.Join("、",a.Plans(s).Select(x=>x.WindowStart+" "+x.OrderLabel())):"定时已关闭 · 不会自动执行");
        list.Add(PlanInfo(s,a,profiles,true));
        list.Add($"自动重试 {a.Retries} 次 · 失败补跑 {(a.Makeup?"1 次":"关闭")} · 默认超时 {a.Timeout} 分钟");
        var q=settings.QqNotify;
        var cats=q.Categories??new QqNotifyCategorySettings();
        list.Add("QQ 通知"+(q.Enabled?$"已启用（{cats.EnabledCount()}/{QqNotifyCategorySettings.TotalCount} 分类开启）":"已关闭")+" · 账号备注"+(q.ShowAccountNotes?"已开启":"已关闭")+" · 逐号明细"+(a.Details?"已开启":"已关闭"));
        var day=DayRun.Load(Root,DateTime.Today);
        list.Add("今日记录 · "+day.Totals(profiles.Select(x=>x.Item))+(day.Active?" · 有活动或中断队列":""));
        list.Add($"原神或 BetterGI {(GameGate.GenshinOpen?"运行中":"未运行")} · 星铁 {(GameGate.RailOpen?"运行中":"未运行")} · 三月七助手 {(RailAssistantBusy()?"运行中":"未运行")}");
        if(!profiles.Any(x=>!x.Rail))return list;
        var cfg=new AccountService().LoadConfig(Root);
        int index=0;
        foreach(var root in cfg.Accounts.Where(x=>x.Enabled&&x.RunBetterGi).Select(x=>Orchestrator.ResolveBetterGi(x,cfg).Root.TrimEnd('\\','/')).Distinct(StringComparer.OrdinalIgnoreCase)){
            var tag="BetterGI "+(++index)+(local?" · "+root:"");
            try{
                if(!Path.IsPathFullyQualified(root) || !File.Exists(Path.Combine(root,"BetterGI.exe"))){list.Add(tag+" · 未找到程序");continue;}
                var dir=Path.Combine(root,"User","JsScript","AutoCommission");
                if(!Directory.Exists(dir)){list.Add(tag+" · 未找到 AutoCommission，未使用该脚本时可忽略");continue;}
                var log=Path.Combine(root,"log");
                var missing=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int errors=0;
                var files=Directory.Exists(log)?new DirectoryInfo(log).GetFiles("better-genshin-impact*.log").OrderByDescending(x=>x.LastWriteTime).Take(3).ToArray():Array.Empty<FileInfo>();
                foreach(var file in files){
                    using var stream=file.Open(FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
                    if(stream.Length>8388608)stream.Seek(-8388608,SeekOrigin.End);
                    using var reader=new StreamReader(stream);
                    while(reader.ReadLine() is {} line){
                        if(!line.Contains("AutoCommission",StringComparison.OrdinalIgnoreCase) || !(line.Contains("Could not find",StringComparison.OrdinalIgnoreCase)||line.Contains("找不到")||line.Contains("不存在")))continue;
                        var match=Regex.Match(line,@"AutoCommission[\\/]+(assets[\\/][^'""\r\n:]{1,220}?\.json)",RegexOptions.IgnoreCase);
                        if(!match.Success)continue;
                        var rel=match.Groups[1].Value;
                        if(rel.Contains(".."))continue;
                        errors++;
                        if(!File.Exists(Path.Combine(dir,rel)))missing.Add(rel);
                    }
                }
                list.Add(tag+$" · 最近 {files.Length} 份日志（每份末尾 8 MB） · 缺失记录 {errors} 条 · 当前仍缺 {missing.Count} 个资源"+
                    (missing.Count==0?(files.Length==0?"，暂无日志可核查":""):"\n请在 BetterGI 内核对 AutoCommission 版本并同步脚本资源。"+(local?"\n"+string.Join("\n",missing.Order().Take(80)):"在电脑端健康检查查看文件名。")));
            }catch{list.Add(tag+" · 未能读取资源目录或日志");}
        }
        return list;
    }
    private async Task ShowHealthAsync(TextBlock target)
    {
        try{target.Text=string.Join("\n\n",await Task.Run(()=>HealthReport(true)));}
        catch{target.Text="健康检查失败，请核对账号清单和配置文件";}
    }
}
