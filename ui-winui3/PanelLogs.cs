using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using StarRailHandoff.App;

namespace GenshinMulti.App;

// Only fixed event names, checked numeric fields and masked identifiers leave the desktop.
internal static class PanelLogs
{
    internal record Line(string time,string game,string id,string tail,string level,string text);
    internal record Result(List<Line> lines,bool limited,int unavailable);
    private static readonly Regex Clock=new(@"^\[(?:(\d{4}-\d\d-\d\d) )?([0-2]\d:[0-5]\d:[0-5]\d)\]\s*(.*)$",RegexOptions.Compiled);
    private static readonly Regex Gs=new(@"^═+ 账号 .+? \(UID (\d{5,15})\) 开始");
    private static readonly Regex Sr=new(@"^######## \[\d+/\d+\] .+（UID=(\d{5,15})）实例=");
    private static readonly Regex Step=new(@"^[①②③] (切号|进游戏|交棒)(开始|结束)(?: exit=(-?\d{1,3})\b)?");
    private static readonly Regex Header=new(@"^\[(INFO|STEP|OK|WARN|FAIL|ERROR|BGI|DEBUG)\]\s*");
    private static readonly Regex QueueHeader=new(@"^\[([GR]):(\d{5,15})\] ");
    private static readonly string[] Terms=(
        "触发流水线|触发交棒|确认进入游戏世界|未确认进入游戏世界|未出现游戏窗口|游戏未在前台|启动器|检测到登录页|需要重新登录|游戏已不在运行|游戏仍未能退出|游戏未能退出|确保游戏完全退出|游戏进程已消失|切前台失败|等待游戏退出|步骤超时|检测到身份冲突|未满足安全退出条件|等待小助手退出|正在等待|开始退出游戏|前置检查|等待游戏进入世界|接管期间游戏进程已消失|身份校验未通过|缺少管理员权限|进入世界后 UID 与目标不符|未见结束行|未能完全退出|仍未进入世界|退出码|执行异常|批跑汇总|准备账号与任务|已请求跳过当前账号|手动跳过|正在暂停|已暂停|已继续|暂停后重跑|安全退出|等待退出|队列已停止|本轮已完成|部分账号未完成|运行异常|定时计划已更新|首次执行|账号间隔|重试|补跑|正在准备|启动中|开始联跑|定时窗口|计划任务|自动执行|等待至|已取消|停止请求|紧急停止|批跑开始|批跑结束|批跑未完整结束|停止后续步骤|步骤超时|任务或实例不可用|实例或任务不可用|缺少凭证快照|用户取消|跳过|中止|"+
        "恢复凭证快照|恢复完成|恢复失败|接近过期|已过期|登录间隔不足|登录间隔检查|启动游戏|启动失败|启动后|窗口已就绪|切前台失败|登录页|自动进入成功|自动进入未成功|需要重新登录|登录失败|自动登录|手动登录|进入世界|未进入世界|进入游戏|加载中|切换账号|切号|目标不符|校验失败|身份校验|一致性校验|核对失败|UID 核对|不一致|不匹配|画面尺寸|游戏窗口|弹窗|"+
        "BetterGI 接管登录|BetterGI 已退出|BetterGI 仍在运行|BetterGI 启动失败|BetterGI 运行异常|BetterGI 超时|等待 BetterGI 接管登录|BetterGI 已在运行|启动 BetterGI 一条龙|启动 BetterGI|一条龙和配置组任务结束|一条龙|每日奖励检测|每日委托|委托|凯瑟琳|冒险家协会|自动秘境|秘境|自动战斗|战斗|领取奖励|已领取|未领取|领取|合成浓缩树脂|树脂|传送|自动拾取|自动钓鱼|锄地|配置组|执行脚本|每日派遣|派遣|地脉|签到|自动开门|自动点击|"+
        "小助手任务|小助手运行中|小助手已退出|三月七|体力|清体力|每日实训|模拟宇宙|忘却之庭|差分宇宙|委托派遣|开拓力|执行任务|任务开始|任务结束|任务失败|任务完成|交棒|超时|拒绝|冲突|未能退出|未退出|游戏已退出|游戏已全部退出|关闭游戏|退出游戏|退出后等待|续期成功|续期失败|收尾续期|续期|收尾|需要人工|请手动|运行中|部分完成|失败|异常|报错|错误|警告|成功|完成|开始|结束"
        ).Split('|');
    private static readonly Regex EventTerms=new(string.Join("|",Terms.Select(Regex.Escape)),RegexOptions.Compiled);
    private static readonly Regex Timing=new(@"(耗时|点击|等待|重试|补跑|本轮共|超过) ?(\d{1,4}(?:\.\d{1,2})?) ?(秒|分钟|次|个账号|s|min|/[0-3])(?:\b|$)");
    private static readonly Regex Sensitive=new(@"(?i)password|passwd|cookie|secret|access.token|authorization|bearer|private.key|密码|密钥|https?://|[a-z]:\\|@[\w.]");
    private static bool Plain(string path)=>!File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
    private static string? SafeBgiName(string value)
    {
        var name=Regex.Replace(value,@"\s+"," ").Trim();
        name=Regex.Replace(name,@"\d{6,}","***");
        return name.Length is >0 and <=60 && !Sensitive.IsMatch(name) && !name.Any(char.IsControl)?name:null;
    }
    // BGI 的原始日志可能含路径/命令。只转换下列固定句式，名称经长度、敏感字段和长数字检查后输出。
    private static (string level,string text)? DescribeBgi(string body)
    {
        body=Regex.Replace(body.Trim(),@"^→\s*","");
        var reward=Regex.Match(body,@"^每日奖励检测[：:]\s*(已领取|未领取)");
        if(reward.Success)return reward.Groups[1].Value=="已领取"?("ok","BetterGI · 每日奖励已领取"):("warn","BetterGI · 每日奖励未领取，请手动检查");
        var enabled=Regex.Match(body,@"^启用一条龙任务的数量\s*[:：]\s*(\d{1,3})\s*$");
        if(enabled.Success)return ("info",$"BetterGI · 一条龙启用 {enabled.Groups[1].Value} 项任务");
        var match=Regex.Match(body,@"^开始执行委托\s*[:：]\s*[""“”]([^""“”]{1,80})[""“”]");
        if(match.Success && SafeBgiName(match.Groups[1].Value) is {} commission)return ("info",$"BetterGI · 开始委托「{commission}」");
        match=Regex.Match(body,@"^配置组\s*[""“”]([^""“”]{1,80})[""“”]\s*执行结束$");
        if(match.Success && SafeBgiName(match.Groups[1].Value) is {} group)return ("ok",$"BetterGI · 配置组「{group}」完成");
        match=Regex.Match(body,@"^开始执行JS脚本\s*[:：]\s*[""“”]([^""“”]{1,80})[""“”]");
        if(match.Success && SafeBgiName(match.Groups[1].Value) is {} script)return ("info",$"BetterGI · 执行脚本「{script}」");
        match=Regex.Match(body,@"^[""“”]([^""“”]{1,80})[""“”]\s*(开始|结束|完成)$");
        if(match.Success && SafeBgiName(match.Groups[1].Value) is {} step)
            return match.Groups[1].Value=="任务启动！"?("info","BetterGI · 一条龙任务启动"):(match.Groups[2].Value=="开始"?"info":"ok",$"BetterGI · {step} · {match.Groups[2].Value}");
        if(body.Contains("开始执行自动剧情"))return ("info","BetterGI · 开始自动剧情");
        if(body.Contains("开始执行委托前准备"))return ("info","BetterGI · 委托前准备");
        if(body.Contains("开始执行委托追踪"))return ("info","BetterGI · 开始委托追踪");
        if(body.Contains("开始执行委托识别")||body.Contains("开始执行原神每日委托识别脚本"))return ("info","BetterGI · 识别每日委托");
        return null;
    }
    internal static string? WebBgiText(string body)=>DescribeBgi(body)?.text;
    private static (string level,string text)? Describe(string body,string level)
    {
        if(level=="BGI" && DescribeBgi(body) is {} bgi)return bgi;
        // 实时轨迹由 ObserveGenshin 调用 DescribeBgi 后写入，只回放已规范化的任务描述。
        if(body.StartsWith("BetterGI · ",StringComparison.Ordinal) && !Sensitive.IsMatch(body))return ("info",body);
        var step=Step.Match(body);
        if(step.Success){
            var name=step.Groups[1].Value;
            if(int.TryParse(step.Groups[3].Value,out int code))
                return (code==0?"ok":name=="交棒"&&code==6?"warn":"error",
                    name+"结束 · 退出码 "+code+(code==0?"":" · "+RunAllLogParser.Detail(name,code)));
            return ("info",name+step.Groups[2].Value);
        }
        if(body.StartsWith("恢复凭证快照 "))return ("info","恢复凭证快照");
        if(body.StartsWith("恢复完成 written="))return ("ok","凭证已恢复");
        if(body.StartsWith("续期成功（"))return ("ok","凭证续期成功");
        var enter=Regex.Match(body,@"^自动进入成功（阶段=.*? 点击=(\d{1,3}) 次 耗时=(\d{1,4}(?:\.\d{1,3})?)s）");
        if(enter.Success)return ("ok",$"自动进入成功 · 点击 {enter.Groups[1].Value} 次 · 耗时 {enter.Groups[2].Value} 秒");
        var sev=level switch{"FAIL" or "ERROR"=>"error","WARN"=>"warn","OK"=>"ok",_=>"info"};
        if(Sensitive.IsMatch(body)){
            if(sev is "warn" or "error")return (sev,"此条含敏感字段，详情仅在电脑端查看");
            return null;
        }
        if(sev=="info" && level!="INFO" && level!="STEP"){
            if(Regex.IsMatch(body,"失败|异常|报错|未能|未完整|不匹配|不一致|超时|\\[ERROR\\]"))sev="error";
            else if(Regex.IsMatch(body,"警告|跳过|取消|暂停|\\[停止\\]|\\[WARN\\]"))sev="warn";
            else if(Regex.IsMatch(body,"成功|已退出|已完成"))sev="ok";
        }
        var parts=EventTerms.Matches(body).Select(m=>m.Value).Distinct().Take(5).ToList();
        var timing=Timing.Match(body);
        if(timing.Success){parts.Remove(timing.Groups[1].Value);parts.Add(timing.Value);}
        if(parts.Count==0){
            if(sev=="info")return null;
            parts.Add(sev=="ok"?"步骤完成":"请在桌面端查看此步骤详情");
        }
        var prefix=level=="BGI"?"BetterGI · ":body.StartsWith("[进游戏]")?"进游戏 · ":body.StartsWith("[交棒]")?"小助手 · ":"";
        return (sev,prefix+string.Join(" · ",parts));
    }
    internal static void SingleRail(string root,string uid,string message)
    {
        if(message.Length>4096||!Regex.IsMatch(uid,@"^\d{5,15}$"))return;
        var done=Regex.Match(message,@"^\[(Switch-Account|Enter-Game|Handoff)\] 结束 exit=(-?\d{1,3})$");
        if(done.Success){
            var step=done.Groups[1].Value switch{"Switch-Account"=>"① 切号","Enter-Game"=>"② 进游戏",_=>"③ 交棒"};
            Write(root,"R:"+uid,step+"结束 exit="+done.Groups[2].Value);
        }
        else if(Describe(message,"") is {} ev)
            Write(root,"R:"+uid,ev.text);
    }
    // Persist queue-only events with a date, including between-game and pause transitions.
    internal static void Write(string root,string key,string message)
    {
        try{
            var dir=Path.Combine(root,"logs");
            if(!Directory.Exists(dir)||!Plain(dir))return;
            var now=DateTime.Now;
            var file=Path.Combine(dir,$"queue-{now:yyyyMMdd}.log");
            if(File.Exists(file)&&!Plain(file))return;
            var tag=Regex.IsMatch(key,@"^[GR]:\d{5,15}$")?"["+key+"] ":"";
            File.AppendAllText(file,$"[{now:HH:mm:ss}] {tag}{message.ReplaceLineEndings(" ")}\n");
        }catch(IOException){}catch(UnauthorizedAccessException){}
    }
    internal static Result Read(string root,DateTime date,Func<string,string> hash,CancellationToken token)
    {
        var rows=new List<Line>();
        var files=new List<(string path,string game,DateTime start)>();
        int unavailable=0;bool limited=false;
        var day=date.ToString("yyyyMMdd");
        var yesterday=date==DateTime.MinValue?date:date.AddDays(-1);
        try{
            var logs=Path.Combine(root,"logs");
            if(Directory.Exists(logs)&&Plain(logs)){
                foreach(var p in Directory.EnumerateFiles(logs,"*.log")){
                    token.ThrowIfCancellationRequested();
                    var name=Path.GetFileName(p);
                    if(name=="queue-"+day+".log"||name=="scheduled-"+day+".log")files.Add((p,"Q",date));
                    else if(Regex.IsMatch(name,@"^gui-\d{8}-\d{6}-\d+-\d+\.log$") &&
                        DateTime.TryParseExact(name.Substring(4,15),"yyyyMMdd-HHmmss",CultureInfo.InvariantCulture,DateTimeStyles.None,out var start) &&
                        (start.Date==date || start.Date==yesterday&&File.GetLastWriteTime(p).Date>=date))files.Add((p,"G",start));
                }
            }
            var dir=root;
            foreach(var part in new[]{"StarRail","out","full-run"}){
                dir=Path.Combine(dir,part);
                if(!Directory.Exists(dir)||!Plain(dir)){dir="";break;}
            }
            if(dir!="")foreach(var p in Directory.EnumerateDirectories(dir)){
                token.ThrowIfCancellationRequested();
                if(!DateTime.TryParseExact(Path.GetFileName(p),"yyyyMMdd-HHmmss",CultureInfo.InvariantCulture,DateTimeStyles.None,out var start)
                    || (start.Date!=date && start.Date!=yesterday)||!Plain(p))continue;
                var f=Path.Combine(p,"run.log");
                if(File.Exists(f)&&(start.Date==date||File.GetLastWriteTime(f).Date>=date))files.Add((f,"R",start));
            }
        }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){unavailable++;}
        const int maxFiles=200,maxBytes=4*1024*1024;
        int left=16*1024*1024;
        limited=files.Count>maxFiles;
        foreach(var (path,source,start) in files.OrderByDescending(f=>f.start).Take(maxFiles)){
            if(left<=0){limited=true;break;}
            try{
                if(!Plain(path))continue;
                using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
                int size=(int)Math.Min(stream.Length,Math.Min(left,maxBytes));
                left-=size;
                bool tail=stream.Length>size;
                if(tail){limited=true;stream.Seek(-size,SeekOrigin.End);}
                using var reader=new StreamReader(stream,Encoding.UTF8,true);
                if(tail)reader.ReadLine();
                var uid="";var fileDay=start.Date;string previous="";
                long end=stream.Length;
                while(stream.Position<=end && reader.ReadLine() is {} raw){
                    token.ThrowIfCancellationRequested();
                    if(raw.Length>4096||raw.Length<10)continue;
                    var clock=Clock.Match(raw);
                    if(!clock.Success)continue;
                    var time=clock.Groups[2].Value;
                    if(clock.Groups[1].Success){
                        if(clock.Groups[1].Value!=date.ToString("yyyy-MM-dd"))continue;
                    }else{
                        if(previous.StartsWith("23:")&&time.StartsWith("00:"))fileDay=fileDay.AddDays(1);
                        previous=time;
                    }
                    var body=clock.Groups[3].Value.Trim();
                    var hdr=Header.Match(body);
                    if(hdr.Success)body=body[hdr.Length..];
                    string game=source;
                    var marker=(source=="G"?Gs:source=="R"?Sr:QueueHeader).Match(body);
                    if(source=="Q"){
                        uid="";
                        if(marker.Success){game=marker.Groups[1].Value;uid=marker.Groups[2].Value;body=body[marker.Length..];}
                        else if(Path.GetFileName(path).StartsWith("scheduled-")&&!Regex.IsMatch(body,"定时|窗口|计划|联跑|调度|QQ"))continue;
                    }else if(marker.Success)uid=marker.Groups[1].Value;
                    else if(body.Contains("══ 汇总")||body.Contains("==== 批跑汇总"))uid="";
                    if(!clock.Groups[1].Success && fileDay!=date)continue;
                    var item=marker.Success && source!="Q"?("info","账号开始"):Describe(body,hdr.Groups[1].Value);
                    if(item is not {} t)continue;
                    rows.Add(new(time,game,uid==""?"":hash(game+":"+uid),uid==""?"":uid[^4..],t.Item1,t.Item2));
                    if(rows.Count>30000){rows.RemoveRange(0,10000);limited=true;}
                }
            }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){unavailable++;}
        }
        foreach(var q in QqDelivery.Recent(root).Where(x=>x.Created.Date==date)){
            var status=q.State switch{"成功"=>"ok","失败"=>"error",_=>"warn"};
            rows.Add(new(q.Created.ToString("HH:mm:ss"),"Q","","",status,"QQ 通知 · "+(status=="ok"?"发送成功":status=="error"?"发送失败":"等待或结果未确认")));
        }
        limited|=rows.Count>5000;
        return new(rows.OrderBy(x=>x.time,StringComparer.Ordinal).TakeLast(5000).ToList(),limited,unavailable);
    }
}
