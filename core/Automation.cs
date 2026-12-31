using System.Text.Json;

namespace GenshinMulti;

public sealed record ExtraSlot(string Time,int Mode)
{
    public ScheduleSettings Build(ScheduleSettings source)
    {
        var s=source.Clone();
        s.FixedTime=true;
        s.WindowStart=s.WindowEnd=Time;
        s.RailOnly=Mode==3;
        s.BothGames=Mode is 1 or 2;
        s.RailFirst=Mode==2;
        return s;
    }
}
public sealed class Automation
{
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };
    private static readonly JsonSerializerOptions WriteOptions = new();

    internal static void ValidateOrThrow(Automation a)
    {
        if (a is null || a.Retries is < 0 or > 3 || a.GenshinIdle is < 1 or > 360 || a.RailIdle is < 1 or > 360 || a.LoginSeconds is < 30 or > 900 || a.StartSeconds is < 30 or > 900 || a.BgiSeconds is < 30 or > 900 || a.Timeout is < 1 or > 360 || a.AccountTimeouts == null ||
            a.AccountTimeouts.Values.Any(m => m is < 1 or > 360) || a.Retain is < 7 or > 365 ||
            a.After is < 0 or > 3 || a.Theme is < 0 or > 2 || a.Order == null || a.Excluded == null || a.Slots == null ||
            a.Slots.Any(x => x is null || x.Mode is < 0 or > 3 || !AppSettingsService.TryParseTime(x.Time, out _)))
            throw new InvalidDataException("自动化设置无效");
    }

    public static ConfigLoadResult<Automation> LoadForRead(string root)
    {
        var path = Path.Combine(root, "automation.json");
        try
        {
            var json = JsonFile.Read(path);
            try
            {
                if (string.IsNullOrWhiteSpace(json))
                    throw new InvalidDataException("自动化配置文件为空");
                var loaded = JsonSerializer.Deserialize<Automation>(json, ReadOptions);
                if (loaded is null)
                    throw new InvalidDataException("自动化配置文件为空");
                ValidateOrThrow(loaded);
                return new(loaded, ConfigLoadStatus.Ok, null, path);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                var error = "自动化配置文件损坏或无效，已使用默认设置：" + ex.Message;
                return new(new Automation(), ConfigLoadStatus.Corrupted, error, path);
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(new Automation(), ConfigLoadStatus.Missing, null, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var error = "自动化配置文件被锁定或无法访问，已使用默认设置：" + ex.Message;
            return new(new Automation(), ConfigLoadStatus.Locked, error, path);
        }
        catch (Exception ex)
        {
            var error = "读取自动化配置失败，已使用默认设置：" + ex.Message;
            return new(new Automation(), ConfigLoadStatus.Error, error, path);
        }
    }

    public int Retries {get;set;}=1;
    public int Timeout {get;set;}=90;
    public int GenshinIdle {get;set;}=10;
    public int RailIdle {get;set;}=10;
    public int LoginSeconds {get;set;}=180;
    public int StartSeconds {get;set;}=120;
    public int BgiSeconds {get;set;}=180;
    public int Retain {get;set;}=30;
    public int After {get;set;}
    public int Theme {get;set;}
    public bool CatchUp {get;set;}=true;
    public bool Applied {get;set;}
    public bool Makeup {get;set;}=true;
    public bool Start {get;set;}
    public bool Alert {get;set;}
    public bool Summary {get;set;}=true;
    public bool Details {get;set;}=true;
    public bool PerGame {get;set;}=true;
    public bool Direct {get;set;}
    public string Prefix {get;set;}="";
    public Dictionary<string,int> AccountTimeouts {get;set;}=new();
    public int MinutesFor(string key)=>AccountTimeouts.GetValueOrDefault(key,Timeout);
    public void SetMinutes(string key,int value)
    {
        if(value==0)AccountTimeouts.Remove(key);
        else if(value is >=1 and <=360)AccountTimeouts[key]=value;
        else throw new ArgumentOutOfRangeException(nameof(value));
    }
    public List<string> Order {get;set;}=new();
    public List<string> Excluded {get;set;}=new();
    public List<ExtraSlot> Slots {get;set;}=new();
    public static Automation Load(string root)
    {
        var a = Read<Automation>(Path.Combine(root, "automation.json"));
        ValidateOrThrow(a);
        return a;
    }
    public static T Read<T>(string file) where T : new()
    {
        try
        {
            var json = JsonFile.Read(file);
            return JsonSerializer.Deserialize<T>(json, ReadOptions) ?? throw new InvalidDataException(Path.GetFileName(file));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new T();
        }
    }
    public static void Save<T>(string file, T data)
        => JsonFile.Update(file, () => JsonFile.Write(file, data, WriteOptions));

    public static Automation UpdateStrict(string root, Action<Automation> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        var path = Path.Combine(root, "automation.json");
        Automation? result = null;
        JsonFile.Update(path, () =>
        {
            var current = Load(root);
            mutate(current);
            ValidateOrThrow(current);
            JsonFile.Write(path, current, WriteOptions);
            result = current;
        });
        return result!;
    }
    public static Automation Update(string root, Action<Automation> mutate) => UpdateStrict(root, mutate);

    public IEnumerable<ScheduleSettings> Plans(ScheduleSettings s) =>
        Slots.Select(x=>x.Build(s)).Prepend(s).OrderBy(x=>x.WindowStart,StringComparer.Ordinal);
    public ScheduleSettings? Due(ScheduleSettings s,DayRun d,DateTime now,bool startup)
    {
        if(!s.Enabled || startup && !CatchUp)return null;
        return Plans(s).FirstOrDefault(x=>{
            var (start,end)=AppSettingsService.TodayWindow(x,now);
            return now>=start && !d.Fired.Contains(x.WindowStart) &&
                (CatchUp || now< (x.FixedTime?start:end).AddMinutes(2));
        });
    }
    private const long MaxLauncherLogBytes = 10L * 1024 * 1024;

    public static void Cleanup(string root,int days)
    {
        var retainDays=Math.Clamp(days,7,365);
        var cutoff=DateTime.Today.AddDays(-retainDays);

        // 1) 按天清理日志、历史与每日状态文件（仅清理匹配 YYYYMMDD.json 的状态文件，不碰任何账号配置与凭证）
        foreach(var (dir,pattern,dateJsonOnly) in new[]{
            ("logs","*.log",false),
            ("out/history","*.json",false),
            ("out/qq-history","*.json",false),
            ("out/qq-history","*.json.pending",false),
            ("StarRail/logs","*.log",false),
            ("StarRail/logs","enter-game-*.elev.exit",false),
            ("out/state","*.json",true),
            ("StarRail/out/state","*.json",true)})
        {
            var path=Path.Combine(root,dir);
            if(!Directory.Exists(path) || IsReparsePoint(path))continue;
            foreach(var f in SafeGetFiles(path,pattern))
            {
                if(dateJsonOnly && !IsDateStampJson(f.Name))continue;
                if(IsReparsePoint(f))continue;
                if(f.LastWriteTime<cutoff) TryDeleteFile(f);
            }
        }

        // 2) 按天清理运行产物目录（跳过重解析点；edit-backups 额外兜底保留最新 3 份）
        CleanupDirectoryEntries(Path.Combine(root,"StarRail","logs","inworld-evidence"),cutoff,keepNewest:0);
        CleanupDirectoryEntries(Path.Combine(root,"StarRail","out","full-run"),cutoff,keepNewest:0);
        CleanupDirectoryEntries(Path.Combine(root,"out","runs"),cutoff,keepNewest:0);
        CleanupDirectoryEntries(Path.Combine(root,"out","edit-backups"),cutoff,keepNewest:3);

        // 3) launcher.log 超限（>10MB）且未被批跑进程占用时轮转到 launcher.log.1
        RotateLauncherLog(Path.Combine(root,"StarRail","out","full-run-ui","launcher.log"),cutoff);
    }

    private static bool IsReparsePoint(string path)
    {
        try { return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint); }
        catch { return true; }
    }

    private static bool IsReparsePoint(FileSystemInfo info)
    {
        try { return (info.Attributes & FileAttributes.ReparsePoint) != 0; }
        catch { return true; }
    }

    private static bool IsDateStampJson(string fileName)
    {
        if(fileName.Length!=13 || !fileName.EndsWith(".json",StringComparison.OrdinalIgnoreCase))return false;
        for(var i=0;i<8;i++) if(fileName[i] is < '0' or > '9') return false;
        return true;
    }

    private static FileInfo[] SafeGetFiles(string dir,string pattern)
    {
        try { return new DirectoryInfo(dir).GetFiles(pattern); }
        catch { return Array.Empty<FileInfo>(); }
    }

    private static DateTime GetEffectiveLastWriteTime(DirectoryInfo dir,int depth=0)
    {
        if(depth>8 || IsReparsePoint(dir))return DateTime.MaxValue;
        var latest=dir.LastWriteTime;
        try
        {
            foreach(var entry in dir.EnumerateFileSystemInfos())
            {
                if(IsReparsePoint(entry))return DateTime.MaxValue;
                var t=entry is DirectoryInfo sub ? GetEffectiveLastWriteTime(sub,depth+1) : entry.LastWriteTime;
                if(t>latest)latest=t;
            }
        }
        catch { return DateTime.MaxValue; }
        return latest;
    }

    private static void CleanupDirectoryEntries(string dirPath,DateTime cutoff,int keepNewest)
    {
        if(!Directory.Exists(dirPath) || IsReparsePoint(dirPath))return;
        List<(FileSystemInfo Entry,DateTime LastWrite)> items=new();
        try
        {
            foreach(var entry in new DirectoryInfo(dirPath).EnumerateFileSystemInfos())
            {
                if(IsReparsePoint(entry))continue;
                var t=entry is DirectoryInfo sub ? GetEffectiveLastWriteTime(sub) : entry.LastWriteTime;
                if(t==DateTime.MaxValue)continue;
                items.Add((entry,t));
            }
        }
        catch { return; }

        items.Sort((a,b)=>b.LastWrite.CompareTo(a.LastWrite));
        for(var i=Math.Max(0,keepNewest);i<items.Count;i++)
        {
            if(items[i].LastWrite>=cutoff)continue;
            if(items[i].Entry is DirectoryInfo sub) TryDeleteDirectory(sub);
            else if(items[i].Entry is FileInfo file) TryDeleteFile(file);
        }
    }

    private static void RotateLauncherLog(string logPath,DateTime cutoff)
    {
        var backupPath=logPath+".1";
        try
        {
            if(File.Exists(backupPath) && !IsReparsePoint(backupPath) && File.GetLastWriteTime(backupPath)<cutoff)
                File.Delete(backupPath);
        }
        catch { }

        try
        {
            if(!File.Exists(logPath) || IsReparsePoint(logPath))return;
            var info=new FileInfo(logPath);
            if(info.Length<=MaxLauncherLogBytes)return;
            // 仅在无活动批跑写入句柄时轮转，避免打断正在运行的星铁批跑日志偏移
            using(new FileStream(logPath,FileMode.Open,FileAccess.ReadWrite,FileShare.None)) { }
            File.Move(logPath,backupPath,overwrite:true);
        }
        catch { }
    }

    private static void TryDeleteFile(FileInfo file)
    {
        try { file.Delete(); }
        catch { }
    }

    private static void TryDeleteDirectory(DirectoryInfo dir)
    {
        try { dir.Delete(recursive:true); }
        catch { }
    }
}
public sealed record WorkItem(string Key,string Label)
{
    public bool Rail=>Key.StartsWith("R:");
    [System.Text.Json.Serialization.JsonIgnore]
    public string GamePrefix=>KeyPrefixOf(Key);
    public static string KeyPrefixOf(string key)
    {
        var idx=key.IndexOf(':');
        return idx>=0?key[..(idx+1)]:"";
    }
}
public sealed record Attempt(string Run,string Source,string Phase,DateTime Start,int Seconds,string State,string Detail)
{
    public string Text=>$"{Start:HH:mm:ss} · {Source} · {Phase} · {State} · {GroupReport.Duration(Seconds)}\n{Detail}";
}
public sealed record Trigger(string Run,string Source,DateTime At,int Count);
public sealed class Outcome
{
    public string State {get;set;}="等待";
    public int Attempts {get;set;}
    public int Repairs {get;set;}
    public int Seconds {get;set;}
    public string Detail {get;set;}="";
    public DateTime Updated {get;set;}
    public bool Blocked {get;set;}
    public List<Attempt> History {get;set;}=new();
    public DateTimeOffset? OwnLogin {get;set;}
    public DateTime Began {get;set;}
    public int RunSeconds {get;set;}
    public int PreviousSeconds {get;set;}
    public int TotalSeconds=>PreviousSeconds+RunSeconds;
    public Outcome Next()
    {
        var next=new Outcome {History=new(History),PreviousSeconds=Math.Max(TotalSeconds,Seconds)};
        if(History.Count==0 && State!="等待")
            next.History.Add(new("legacy","旧版记录","历史",Updated,Seconds,State,Detail));
        return next;
    }
    public void Record(DayRun day,string phase,DateTime now)
    {
        var start=Began==default?now:Began;
        var elapsed=Math.Max(0,(int)Math.Round((now-start).TotalSeconds));
        Updated=now;RunSeconds+=elapsed;Seconds=RunSeconds;
        var previous=History.LastOrDefault(x=>x.State is not ("跳过" or "暂停" or "中止"));
        History.Add(new(day.Run,day.Source,phase,start,elapsed,State,Detail));
        Began=default;
        if(State=="跳过" && previous?.State is ("失败" or "部分完成" or "超时")){
            Blocked=true;State=previous.State;Detail=previous.Detail+"\n本次跳过 · "+Detail;
        }
    }
    public string Timeline()=>string.Join("\n",History.Select(v=>v.Text));
    public Outcome Copy()=>(Outcome)MemberwiseClone();
    public bool Failed=>State is LoginHolds.Status or "失败" or "部分完成" or "超时";
}
public sealed class DayRun
{
    public string Run {get;set;}="";
    public string Source {get;set;}="";
    public List<Trigger> Triggers {get;set;}=new();
    public void Track(string source,bool resume)
    {
        if(!resume || Run=="")Run=Guid.NewGuid().ToString("N");
        Source=source;
        Triggers.Add(new(Run,source,DateTime.Now,Items.Count));
    }
    public static bool OwnsLogin(DateTimeOffset? expected,DateTimeOffset? actual)=>
        expected.HasValue && actual==expected;
    public Dictionary<string,Outcome> Rows {get;set;}=new();
    public List<string> Fired {get;set;}=new();
    public List<WorkItem> Items {get;set;}=new();
    public bool Active {get;set;}
    public bool Manual {get;set;}
    public bool Recovery {get;set;}
    public List<string> VerificationKeys {get;set;}=new();
    public bool Force {get;set;}
    public bool SkipGap {get;set;}
    public bool Scheduled {get;set;}
    public bool RunBgi {get;set;}=true;
    public string Slot {get;set;}="";
    public string TaskId {get;set;}="main";
    public static string FileName(string root,DateTime date)=>Path.Combine(root,"out","history",date.ToString("yyyyMMdd")+".json");
    public static DayRun Load(string root,DateTime date)
    {
        var file = FileName(root, date);
        try
        {
            var json = JsonFile.Read(file);
            return JsonSerializer.Deserialize<DayRun>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            }) ?? throw new InvalidDataException(Path.GetFileName(file));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            var recovered = Recover(root, date);
            if (recovered.Rows.Count > 0)
            {
                JsonFile.Update(file, () =>
                {
                    if (!File.Exists(file))
                        JsonFile.Write(file, recovered, new JsonSerializerOptions());
                });
            }
            return recovered;
        }
    }

    // 总览以 history 为准；若该文件意外丢失，用当天最新一批 out/runs 报告和 DailyRunner 完成状态恢复。
    // 只读现有报告，找不到证据时仍返回空记录；已存在（包括被有意清空）的历史文件不会被覆盖。
    private static DayRun Recover(string root,DateTime date)
    {
        var day=new DayRun{Source="运行报告恢复"};
        try
        {
            var stamp=date.ToString("yyyyMMdd");
            var runs=Path.Combine(root,"out","runs");
            if(!Directory.Exists(runs))return day;
            var latest=Directory.EnumerateDirectories(runs,stamp+"-*")
                .OrderByDescending(Path.GetFileName,StringComparer.Ordinal).FirstOrDefault();
            if(latest is null)return day;
            var configPath=Path.Combine(root,"accounts.json");
            if(!File.Exists(configPath))return day;
            using var config=JsonDocument.Parse(File.ReadAllText(configPath));
            var accounts=config.RootElement.GetProperty("accounts").EnumerateArray().Select(a=>(
                Id:a.GetProperty("id").GetString()??"",
                Key:"G:"+((a.TryGetProperty("uid",out var uid)&&!string.IsNullOrWhiteSpace(uid.GetString())?uid.GetString():a.GetProperty("id").GetString())??""))).ToList();
            var done=DailyRunner.ReadDoneState(root,stamp).ToHashSet(StringComparer.Ordinal);
            var run=Path.GetFileName(latest);
            var reports=new Dictionary<string,(string State,string Detail,int Seconds,DateTime Updated)>(StringComparer.Ordinal);
            foreach(var file in new DirectoryInfo(latest).GetFiles("*.json"))
            {
                try
                {
                    using var doc=JsonDocument.Parse(File.ReadAllText(file.FullName));
                    var r=doc.RootElement;
                    var id=r.TryGetProperty("accountId",out var a)?a.GetString():null;
                    var result=r.TryGetProperty("result",out var rr)?rr.GetString():null;
                    if(string.IsNullOrEmpty(id)||!accounts.Any(x=>x.Id==id))continue;
                    var state=result switch{"success"=>"成功", "partial"=>"部分完成", "failed"=>"失败", "skipped"=>"跳过", "cancelled"=>"中止", _=>null};
                    if(state is null)continue;
                    var reason=r.TryGetProperty("failureReason",out var fr)&&fr.ValueKind==JsonValueKind.String?fr.GetString():"";
                    var detail=!string.IsNullOrWhiteSpace(reason)?reason!:state switch{"成功"=>"执行成功","中止"=>"任务已取消",_=>"执行"+state};
                    var elapsed=r.TryGetProperty("elapsedSec",out var es)&&es.TryGetDouble(out var d)&&d is >0 and <31536000?(int)Math.Round(d):0;
                    reports[id]=(state,detail,elapsed,file.LastWriteTime);
                }
                catch(JsonException){}
            }
            foreach(var (id,key) in accounts)
            {
                if(reports.TryGetValue(id,out var found))
                {
                    var row=new Outcome{State=found.State,Detail=found.Detail,Seconds=found.Seconds,Attempts=1,Updated=found.Updated};
                    row.History.Add(new Attempt(run,day.Source,"运行报告",found.Updated.AddSeconds(-found.Seconds),found.Seconds,found.State,found.Detail));
                    day.Rows[key]=row;day.Items.Add(new WorkItem(key,id));
                }
                else if(done.Contains(id))
                {
                    const string detail="本轮开始前今日已完成，本轮跳过";
                    var row=new Outcome{State="跳过",Detail=detail,Updated=DateTime.Now};
                    row.History.Add(new Attempt(run,day.Source,"今日已完成",DateTime.Now,0,"跳过",detail));
                    day.Rows[key]=row;day.Items.Add(new WorkItem(key,id));
                }
            }
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            // 损坏或正在写入的报告不阻断总览；有部分证据仍返回已恢复的行。
        }
        return day;
    }
    public static int Budget(Automation a,bool repair,bool manual)=>repair || manual ? 1 : 1+a.Retries;
    public bool VerificationSpent(string key,Outcome row,bool repair) =>
        (Recovery || VerificationKeys?.Contains(key)==true) && (repair || row.Attempts>0);

    [System.Text.Json.Serialization.JsonIgnore]
    public bool DesktopRecoveryOnly => Force || Recovery;

    public static bool Eligible(Outcome row,bool repair,int limit) =>
        !row.Blocked && (repair ? row.Failed && row.Repairs==0 : row.State is not ("成功" or "跳过") && row.Attempts<limit);
    public static void Begin(Outcome row,bool repair)
    {
        if(repair) row.Repairs++; else row.Attempts++;
        row.State="运行中"; row.Began=row.Updated=DateTime.Now;
    }
    public string Totals(IEnumerable<WorkItem> items)
    {
        var rows=items.Select(x=>Rows.GetValueOrDefault(x.Key)??new()).ToList();
        int Count(string state)=>rows.Count(x=>x.State==state);
        var counts=new[]{"成功","部分完成","失败","超时",LoginHolds.Status,"跳过","中止"}.Select(k=>(k,n:Count(k))).ToList();
        return $"共 {rows.Count} · "+string.Join(" · ",counts.Where(x=>x.n>0 || x.k is "成功" or "失败").Select(x=>$"{x.k} {x.n}"))+$" · 未完成 {rows.Count-counts.Sum(x=>x.n)}";
    }
}
