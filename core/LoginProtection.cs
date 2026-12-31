using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GenshinMulti;

public interface ILoginExpirySink { void NotifyLoginExpired(string key); }

public sealed record LoginHold(DateTimeOffset DetectedAt, DateTimeOffset? RestoredAt = null,
    string? Candidate = null, bool Registered = false, bool AlertPending = false)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Pending => RestoredAt == null && Registered && Candidate != null;
    public bool SameProof(LoginHold other) => (this with { AlertPending=other.AlertPending }) == other;
}

public static partial class LoginHolds
{
    public const string Status = "需重新登录";
    public const string Guidance = "登录已失效，已暂停自动执行。请手动登录对应账号并重新采集凭证。";
    public const string Warning = "掉线记录损坏或无法读取，已暂停自动执行。请检查权限并在掉线账号页恢复备份。";
    static string FileName(string root) => Path.Combine(root, "out", "state", "login-holds.json");

    // Survives accidental removal of out/state as a whole. No account data here.
    static string GuardFile(string root)=>Path.Combine(root,"out","login-holds.initialized");
    static void MarkInitialized(string root)
    {
        var marker=FileName(root)+".initialized";
        if(!File.Exists(marker)) JsonFile.WriteText(marker,"1");
        if(!File.Exists(GuardFile(root))) JsonFile.WriteText(GuardFile(root),"1");
    }

    static Dictionary<string, LoginHold> Read(string file)
    {
        var rows = JsonSerializer.Deserialize<Dictionary<string, LoginHold>>(JsonFile.Read(file))
            ?? throw new InvalidDataException(Warning);
        foreach (var (key, r) in rows)
            if (!Regex.IsMatch(key, @"^[GR]:[^\\/\r\n]+$") || r == null || r.DetectedAt == default ||
                r.RestoredAt < r.DetectedAt || (r.Registered && r.Candidate == null) ||
                (r.Candidate != null && !ValidName(key,r.Candidate))) throw new InvalidDataException(Warning);
        return rows;
    }

    static bool ValidName(string key,string name) => key.StartsWith("G:")
        ? Regex.IsMatch(name, @"\Arelogin_[a-f0-9]{32}\z")
        : Regex.IsMatch(name, @"\Asr_[a-f0-9]{32}_[0-9]+\.lkcred\z") && name.EndsWith("_"+key[2..]+".lkcred",StringComparison.Ordinal);

    private static Dictionary<string,LoginHold> ReadChecked(string root)
    {
        var file = FileName(root);
        try {
            var rows=Read(file);
            if (File.Exists(file+".bak") || File.Exists(file+".initialized") || File.Exists(GuardFile(root)))
            {
                var mirror=Read(file+".bak");
                if (rows.Count==0 || rows.Count!=mirror.Count || rows.Any(x=>mirror.GetValueOrDefault(x.Key)!=x.Value))
                    throw new InvalidDataException(Warning);
            }
            if(rows.Count>0 && File.Exists(file+".bak")) MarkInitialized(root);
            return rows;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            if (!File.Exists(file+".bak") && !File.Exists(file+".initialized") && !File.Exists(GuardFile(root))) return new();
            throw new InvalidDataException(Warning,ex);
        }
        catch (Exception ex) { throw new InvalidDataException(Warning,ex); }
    }

    public static bool TryLoad(string root,out Dictionary<string,LoginHold> rows)
    {
        try { rows=Load(root); return true; }
        catch (InvalidDataException) { rows=new(); return false; }
    }

    public static void RestoreBackup(string root)
    {
        var file = FileName(root);
        JsonFile.Update(file, () => {
            if (TryLoad(root,out _)) throw new InvalidOperationException("当前记录完好，无需恢复");
            RecoverTransaction(root);
            var backup=Read(file+".bak");
            if(backup.Count==0) throw new InvalidDataException(Warning);
            if (File.Exists(file)) File.Copy(file,file+".bad-"+Guid.NewGuid().ToString("N"));
            JsonFile.Write(file,backup,new());
        });
    }

    public static bool Held(string root,string key) => Load(root).GetValueOrDefault(key) is {RestoredAt:null};
    public static bool MarkExpired(string root,string key)
    {
        return Update(root,key,old => old is {RestoredAt:null, Candidate:null} ? old : new LoginHold(DateTimeOffset.Now,AlertPending:true));
    }
    public static bool Stage(string root,string key,string name,bool registered)
    {
        if (!ValidName(key,name)) throw new InvalidDataException("候选快照标识无效");
        return Update(root,key,old => old is {RestoredAt:null} ? old with {Candidate=name,Registered=registered} : old);
    }
    public static bool Register(string root,string key,string name) =>
        Update(root,key,old => old is {RestoredAt:null} && old.Candidate==name ? old with {Registered=true} : old);
    public static bool VerifyOriginal(string root,string key,LoginHold expected) =>
        Update(root,key,old => old?.SameProof(expected)==true && old is {RestoredAt:null, Candidate:null}
            ? old with {RestoredAt=DateTimeOffset.Now,AlertPending=false} : old);
    public static void ArchiveCandidate(string dir,string name,string original)
    {
        if (!ValidName("G:",name) || !SnapshotNameRules.IsValid(original) || original is "." or ".." || original==name)
            return;
        var source=Path.Combine(dir,name+".lkcred");
        if (!File.Exists(source)) return;
        var archive=Directory.CreateDirectory(Path.Combine(dir,"relogin-candidates"));
        if ((archive.Attributes & FileAttributes.ReparsePoint)!=0) throw new IOException("候选目录不可为链接");
        var account=archive.CreateSubdirectory(original);
        if ((account.Attributes & FileAttributes.ReparsePoint)!=0) throw new IOException("候选目录不可为链接");
        File.Move(source,Path.Combine(account.FullName,name+".lkcred"));
        foreach (var f in account.GetFiles("relogin_*.lkcred").Where(f=>ValidName("G:",Path.GetFileNameWithoutExtension(f.Name)))
            .OrderByDescending(f=>f.LastWriteTimeUtc).Skip(3)) f.Delete();
    }
    public static bool Verified(string root,string key,string name) =>
        Update(root,key,old => old is {Pending:true} && old.Candidate==name
            ? old with {RestoredAt=DateTimeOffset.Now,Candidate=null,Registered=false,AlertPending=false} : old);

    static bool Update(string root,string key,Func<LoginHold?,LoginHold?> change)
    {
        var file=FileName(root);
        bool changed=false;
        JsonFile.Update(file,()=>{
            var rows=Load(root);
            var old=rows.GetValueOrDefault(key);
            var next=change(old);
            if(next==null || next==old) return;
            rows[key]=next;
            foreach(var item in rows.Where(p=>p.Value.RestoredAt < DateTimeOffset.Now.AddDays(-90)).ToList())
                rows.Remove(item.Key);
            // Never publish an unverified release to the recovery copy.
            MarkInitialized(root);
            if(next.RestoredAt==null) JsonFile.Write(file+".bak",rows,new());
            JsonFile.Write(file,rows,new());
            if(next.RestoredAt!=null) JsonFile.Write(file+".bak",rows,new());
            changed=true;
        });
        return changed;
    }

    public static string? BackupSnapshot(string dir,string name,Action<string>? validate=null,string? source=null)
    {
        if (!SnapshotNameRules.IsValid(name) || name is "." or "..") throw new InvalidDataException("快照名无效");
        var path=source??Path.Combine(dir,name+".lkcred");
        if(!File.Exists(path)) return null;
        if(File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))throw new IOException(Warning);
        var archive=Directory.CreateDirectory(Path.Combine(dir,"before-relogin"));
        if ((archive.Attributes & FileAttributes.ReparsePoint)!=0) throw new IOException("备份目录不可为链接");
        var folder=archive.CreateSubdirectory(name);
        if ((folder.Attributes & FileAttributes.ReparsePoint)!=0) throw new IOException("账号备份目录不可为链接");
        var backup=Path.Combine(folder.FullName,Guid.NewGuid().ToString("N")+".lkcred");
        File.Copy(path,backup);
        try {validate?.Invoke(backup);}catch{File.Delete(backup);throw;}
        foreach(var f in folder.GetFiles("*.lkcred").Where(f=>f.FullName!=backup).OrderByDescending(f=>f.CreationTimeUtc).Skip(4))
            if(Guid.TryParseExact(Path.GetFileNameWithoutExtension(f.Name),"N",out _)) f.Delete();
        return backup;
    }
}

public sealed class LoginSignals
{
    readonly DateTime started;
    readonly string path;
    long offset;
    DateTime creation;
    string remainder="";
    bool expired;
    public LoginSignals(string? log=null)
    {
        started=DateTime.Now;
        path=log ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "AppData","LocalLow","miHoYo","原神","output_log.txt");
        try { var info=new FileInfo(path); if(info.Exists){creation=info.CreationTimeUtc;offset=info.Length;
            using var baseline=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            baseline.Position=Math.Max(0,offset-64);
            var size=(int)(offset-baseline.Position);
            var data=new byte[size];
            if(baseline.Read(data)==size) tail=data; else {offset=0;gap=true;}} }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {gap=true;}
    }
    public static bool Rail(string line) => Regex.IsMatch(line,
        @"^\[(交棒|进游戏)\]\s*(?:reason\s*[:：]\s*account_login_expired|error\s*[:：]\s*账号登录过期[，,]请重新登录(?:或保存账号密码)?[。！!]?)\s*$");
    public static bool Toast(string line,DateTime since,DateTime? until=null)
    {
        if (!line.Contains("into OnShowUI") || line.Length<25 || line[0]!='[' ||
            !DateTime.TryParseExact(line.AsSpan(1,23),"yyyy-MM-dd HH:mm:ss.fff",CultureInfo.InvariantCulture,
             DateTimeStyles.None,out var stamp) || stamp<since || stamp>(until??DateTime.Now.AddSeconds(2))) return false;
        int begin=line.IndexOf('{');
        if(begin<0)return false;
        try
        {
            var reader=new Utf8JsonReader(Encoding.UTF8.GetBytes(line[begin..]));
            using var doc=JsonDocument.ParseValue(ref reader);
            var root=doc.RootElement;
            if(root.GetProperty("event_name").GetString()!="Common.Toast") return false;
            foreach(var item in root.GetProperty("element_data").EnumerateArray())
                if(item.TryGetProperty("id",out var id) && id.GetString()=="Common.Toast.Notice" &&
                   item.TryGetProperty("text",out var msg) &&
                   msg.GetString()?.Trim().TrimEnd('。','！','!') is "登录状态失效，请重新登录" or "登录状态已失效，请重新登录") return true;
        }
        catch(Exception ex) when(ex is JsonException or InvalidOperationException or KeyNotFoundException){}
        return false;
    }

    byte[] tail=Array.Empty<byte>();
    bool observed, gap, readAny;
    bool incompleteToast;
    internal bool IndependentWorld {get;set;}
    void Inspect(string line)
    {
        if(line.Length>26 && line[0]=='[' && line[24]==']' &&
           DateTime.TryParseExact(line.AsSpan(1,23),"yyyy-MM-dd HH:mm:ss.fff",CultureInfo.InvariantCulture,
             DateTimeStyles.None,out var at) && at>=started.AddMilliseconds(-1) && at<=DateTime.Now.AddSeconds(2)
           && line.Contains("into OnShowUI"))
        {
            var pos=line.IndexOf('{');
            bool critical=line.Contains("Common.Toast") || line.Contains("登录状态");
            if(pos<0 || line.Contains('\uFFFD')) {gap |= critical;return;}
            try {
                var reader=new Utf8JsonReader(Encoding.UTF8.GetBytes(line[pos..]));
                using var doc=JsonDocument.ParseValue(ref reader);
                var root=doc.RootElement;
                if(!root.TryGetProperty("event_name",out var name) || name.ValueKind!=JsonValueKind.String){gap|=critical;return;}
                string evt=name.GetString()!.Trim();
                if(evt=="Common.Toast"){
                    if(!root.TryGetProperty("element_data",out var list) || list.ValueKind!=JsonValueKind.Array || list.GetArrayLength()==0){gap=true;return;}
                    foreach(var item in list.EnumerateArray())
                        if(!item.TryGetProperty("id",out var id) || id.ValueKind!=JsonValueKind.String ||
                           (id.GetString()=="Common.Toast.Notice" && (!item.TryGetProperty("text",out var msg) ||
                            msg.ValueKind!=JsonValueKind.String || string.IsNullOrWhiteSpace(msg.GetString()))))gap=true;
                    return;
                }
                if(evt=="Main" || (IndependentWorld && Regex.IsMatch(evt,@"^(?:MainPage|MainUI|MainHUD|InWorld|WorldMap|MapPage|PlayerProfile|AdventureBook|DailyTask)(?:\.|$)",RegexOptions.IgnoreCase)))observed=true;
            } catch(Exception ex) when(ex is JsonException or InvalidOperationException){gap |= critical;}
        }
    }
    public bool CanRenew => !expired && !ReadError && !gap && !incompleteToast && observed && offset>0;
    public bool ReadError {get;private set;}
    public bool Expired()
    {
        if(expired)return true;
        try
        {
            using var log=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            var current=File.GetCreationTimeUtc(path);
            var end=log.Length;
            bool reset=current!=creation || end<offset;
            if(!reset && tail.Length>0)
            {
                log.Position=offset-tail.Length;
                var probe=new byte[tail.Length];
                reset=log.Read(probe)!=probe.Length || !probe.SequenceEqual(tail);
            }
            ReadError=false;
            if(reset){gap |= readAny;observed=false;offset=0;remainder="";tail=Array.Empty<byte>();}
            creation=current;
            log.Position=offset;
            var bytes=new byte[32768];
            while(offset<end)
            {
                int n=log.Read(bytes,0,(int)Math.Min(bytes.Length,end-offset));
                if(n==0){gap=true;ReadError=true;break;}
                readAny=true;offset+=n;
                tail=bytes[Math.Max(0,n-64)..n];
                // Latin-1 keeps split UTF-8 sequences intact until a full line is available.
                string[] lines=(remainder+Encoding.Latin1.GetString(bytes,0,n)).Split('\n');
                remainder=lines[^1].Length>131072 ? "" : lines[^1];
                if(lines[^1].Length>131072)gap=true;
                foreach(var raw in lines.SkipLast(1))
                {
                    if(raw.Contains("OnShowUI")) Inspect(Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(raw)));
                    if(raw.Contains("OnShowUI") && Toast(Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(raw)),started)) return expired=true;
                }
            }
            incompleteToast=remainder.Contains("Common.Toast") || remainder.Contains("登录状态");
            if(remainder.Contains("OnShowUI") && remainder.TrimEnd().EndsWith('}')){
                Inspect(Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(remainder)));
                incompleteToast=false;
            }
            // A complete JSON toast may be the last write before exit without a newline.
            if(remainder.Contains("OnShowUI") && Toast(Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(remainder)),started))
                return expired=true;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){gap |= readAny || ex is not (FileNotFoundException or DirectoryNotFoundException);ReadError=true;}
        return false;
    }
}

public sealed class ActivityWatch
{
    readonly HashSet<string> recent=new(StringComparer.Ordinal);
    TimeSpan changed;
    bool battle;
    int repeatedWins;
    public static string? Step(string? text)
    {
        if(string.IsNullOrWhiteSpace(text) || Regex.IsMatch(text,@"重试|失败|错误|异常|等待|超时|retry|error|heartbeat",RegexOptions.IgnoreCase)) return null;
        var match=Regex.Match(text,@"任务进展\]\s*\d+|任务启动|开始执行|一条龙任务执行|到达路径点|到达点位|切换队伍|→ ""|任务完成|开始任务|完成任务|进入副本|战斗结束|领取奖励|任务开始|开始战斗|完成战斗|执行任务|地图追踪.*?(?:到达|完成|点位)");
        if(!match.Success) return null;
        var s=Regex.Replace(text[match.Index..],@"(?:耗时|用时|剩余|elapsed|距离|坐标|进度[:：]|\d{1,2}:\d\d:\d\d|\d+(?:\.\d+)?%).*","",RegexOptions.IgnoreCase);
        return Regex.Replace(s.Trim(),@"第\s*\d+\s*(轮|次|回合)|(?:尝试|计数|序号|retry)\s*[:：#]?\s*\d+","",RegexOptions.IgnoreCase).Trim();
    }
    public bool Stalled(TimeSpan now,string? milestone,TimeSpan limit)
    {
        // Distinct battle transitions may repeat legitimately. Bound the allowance.
        if(milestone?.StartsWith("开始战斗")==true) battle=true;
        if(battle && (milestone?.StartsWith("完成战斗")==true || milestone?.StartsWith("战斗结束")==true)){
            battle=false;
            if(++repeatedWins<=30) changed=now;
        }
        if(!string.IsNullOrWhiteSpace(milestone) && recent.Count<8192 && recent.Add(milestone)){
            changed=now;
        }
        return now-changed>=limit;
    }
}

public sealed class BgiWatch
{
    public static bool FreshLine(string line,DateTime since,bool rebuilt=false,DateTime? logDate=null,bool appended=false)
    {
        var m=Regex.Match(line,@"^\[?(\d{4}-\d\d-\d\d[ T]\d\d:\d\d:\d\d(?:\.\d{1,7})?)");
        if(!m.Success) {
            // Only appended records can borrow the date from a rebuilt daily log.
            if(!rebuilt)return true;
            if(!appended || logDate==null)return false;
            var clock=Regex.Match(line,@"^\[?(\d\d:\d\d:\d\d(?:\.\d{1,7})?)");
            if(!clock.Success)return false;
            return FreshLine(logDate.Value.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture)+" "+clock.Groups[1].Value,since,true);
        }
        return DateTime.TryParse(m.Groups[1].Value,CultureInfo.InvariantCulture,DateTimeStyles.None,out var stamp)
            && stamp>=(rebuilt ? (m.Groups[1].Value.Length==19 ? since.AddTicks(-(since.Ticks%TimeSpan.TicksPerSecond)) : since) : since.AddSeconds(-1)) && stamp<=DateTime.Now.AddSeconds(2);
    }
    public static bool StartLine(string line) => ActivityWatch.Step(line)!=null &&
        Regex.IsMatch(line,@"开始执行|任务启动|一条龙任务执行|开始任务|任务开始");
    ActivityWatch activity=new();
    bool seen,started;
    int generation;
    TimeSpan epoch;
    internal string? Poll(TimeSpan now,int current,bool game,bool process,bool finished,bool hasStart,
        IEnumerable<string> lines,TimeSpan ready,TimeSpan idle)
    {
        if(current!=generation){
            generation=current; epoch=now; seen=started=false; activity=new();
        }
        var elapsed=now-epoch;
        if(hasStart)foreach(var line in lines)
            if(ActivityWatch.Step(line) is string step) activity.Stalled(elapsed,step,idle);
        return Observe(elapsed,game,process,finished,hasStart?"任务启动":null,ready,idle);
    }
    public string? Observe(TimeSpan elapsed,bool game,bool process,bool finished,string? step,TimeSpan ready,TimeSpan idle)
    {
        if(finished) return started || step!=null ? null : "缺少本轮一条龙启动记录";
        if(!game)return "游戏提前退出，未见一条龙完成记录";
        if(!process)return seen ? "BetterGI 异常退出，未见完成记录" : elapsed>=ready ? "BetterGI 进程启动超时" : null;
        seen=true;
        started |= step!=null;
        if(!started)return elapsed>=ready ? "BetterGI 未检测到任务开始" : null;
        return activity.Stalled(elapsed,step,idle) ? $"BetterGI 连续 {idle.TotalMinutes} 分钟无有效进展" : null;
    }
}
