using System.Text.Json;
using System.Text.RegularExpressions;

namespace GenshinMulti;

public static partial class LoginHolds
{
    // The worker publishes immutable events even if the desktop has exited.
    internal static void CheckSchedule(string root,IEnumerable<string> keys)
    {
        Load(root);
        var dir=Path.Combine(root,"StarRail","out","srcreds");
        foreach(var key in keys.Where(k=>k.StartsWith("R:"))){
            if(!Regex.IsMatch(key,@"\AR:[0-9]{1,20}\z"))throw new InvalidDataException(Warning);
            try {File.GetAttributes(Path.Combine(dir,key[2..]+".index-txn"));}
            catch(FileNotFoundException){continue;}
            catch(DirectoryNotFoundException){continue;}
            throw new InvalidDataException("星铁索引事务待恢复，请先在桌面核对快照，计划未消耗");
        }
    }

    public static LoginHold? ForLaunch(string root,string key,bool switchOnly)
    {
        var rows=Load(root);
        return switchOnly ? null : rows.GetValueOrDefault(key);
    }

    public static Dictionary<string, LoginHold> Load(string root)
    {
        var file=FileName(root);
        Dictionary<string,LoginHold>? rows=null;
        try
        {
            JsonFile.Update(file, () => {
                if(File.Exists(file+".txn")) throw new InvalidDataException(Warning);
                rows=ReadChecked(root);
                var dir=Path.Combine(Path.GetDirectoryName(file)!,"login-events");
                if(!Directory.Exists(dir)) return;
                foreach(var path in Directory.GetFiles(dir,"*.expired").Order())
                {
                    var parts=Path.GetFileName(path).Split('.');
                    if(parts.Length!=3 || !Regex.IsMatch(parts[0],@"\A(?:[0-9]{1,20}|G[0-9A-F]{2,200})\z") ||
                       !long.TryParse(parts[1],out var ticks)) throw new InvalidDataException(Warning);
                    var when=new DateTimeOffset(ticks,TimeSpan.Zero);
                    if(when>DateTimeOffset.UtcNow.AddMinutes(1)) throw new InvalidDataException(Warning);
                    var key=parts[0].StartsWith('G')?"G:"+new System.Text.UTF8Encoding(false,true).GetString(Convert.FromHexString(parts[0][1..])):"R:"+parts[0];
                    if(!Regex.IsMatch(key,@"\A[GR]:[^\\/\r\n]+\z"))throw new InvalidDataException(Warning);
                    var old=rows.GetValueOrDefault(key);
                    if(old==null || (when> (old.RestoredAt??old.DetectedAt) &&
                        (old.RestoredAt!=null || old.Candidate!=null)))
                    {
                        rows[key]=new LoginHold(when.ToLocalTime(),AlertPending:true);
                        MarkInitialized(root);
                        JsonFile.Write(file+".bak",rows,new());
                        JsonFile.Write(file,rows,new());
                    }
                    File.Delete(path);
                }
            });
        }
        catch(Exception ex) { throw new InvalidDataException(Warning,ex); }
        return rows!;
    }

    public static bool ReplayRailExpiry(string root,string uid,DateTimeOffset batchStart)
    {
        if(!Regex.IsMatch(uid,@"\A[0-9]{1,20}\z") || batchStart>DateTimeOffset.Now ||
           batchStart<DateTimeOffset.Now.AddDays(-7)) return false;
        return Update(root,"R:"+uid,old=>old==null || old.RestoredAt<batchStart
            ? new LoginHold(batchStart,AlertPending:true) : old);
    }

    internal static bool AcknowledgeAlert(string root,string key,DateTimeOffset detected) =>
        Update(root,key,old=>old is {RestoredAt:null,AlertPending:true} && old.DetectedAt==detected
            ? old with {AlertPending=false}:old);

    public static bool TakeAlert(string root,string key) =>
        Update(root,key,old=>old is {RestoredAt:null,AlertPending:true} ? old with {AlertPending=false}:old);

    // Only unregistered candidates made by this version are eligible for pruning.
    public static void TrackRailCapture(string root,string uid,string name,bool registered)
    {
        if(!Regex.IsMatch(uid,@"\A[0-9]{1,20}\z") || !ValidName("R:"+uid,name)) return;
        var rail=Path.Combine(root,"StarRail");
        var dir=Path.Combine(rail,"out","srcreds");
        var marker=Path.Combine(dir,name+".pending");
        if(registered){File.Delete(marker);return;}
        var active=Load(root);
        if(active.GetValueOrDefault("R:"+uid)?.Candidate!=name) return;
        JsonFile.WriteText(marker,"acfix3");
        var keep=new HashSet<string>(StringComparer.OrdinalIgnoreCase){name};
        foreach(var row in active.Values) if(row.Candidate!=null) keep.Add(row.Candidate);
        var registry=Path.Combine(rail,"accounts.json");
        using var doc=JsonDocument.Parse(JsonFile.Read(registry));
        foreach(var row in doc.RootElement.GetProperty("accounts").EnumerateArray())
            keep.Add(Path.GetFileName(row.GetProperty("snapshot").GetString() ?? ""));
        var folder=new DirectoryInfo(dir);
        if(folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
        foreach(var f in folder.GetFiles("sr_*_"+uid+".lkcred.pending").OrderByDescending(x=>x.LastWriteTimeUtc).Skip(5))
        {
            var file=f.Name[..^8];
            if(!ValidName("R:"+uid,file) || keep.Contains(file) || f.LastWriteTimeUtc>DateTime.UtcNow.AddDays(-30)
                || f.Attributes.HasFlag(FileAttributes.ReparsePoint) || File.ReadAllText(f.FullName)!="acfix3") continue;
            File.Delete(Path.Combine(dir,file));
            f.Delete();
        }
    }

    private sealed record Transaction(string Key, string Name, string Backup, LoginHold Expected,string? Digest=null,string? VerifiedUid=null);
    // acfix4 journals have no file digest. Check their embedded account and payload too.
    internal static void ValidateBackup(string root,string path,string name,string key,Func<string,string,string,string,byte[],byte[]>? open=null)
    {
        using var json=JsonDocument.Parse(File.ReadAllBytes(path));
        var env=json.RootElement;
        string Field(string id)=>env.GetProperty(id).GetString() ?? throw new InvalidDataException(Warning);
        var uid=Field("uid");
        if(Field("name")!=name || !Regex.IsMatch(uid,@"\A[0-9]{1,20}\z") ||
           (Regex.IsMatch(key,@"\AG:[0-9]+\z") && key!="G:"+uid)) throw new InvalidDataException(Warning);
        var data=Field("format") switch {
            "GenshinCred/v2" when Field("game")=="genshin-cn" =>
                (open??Dual.Vault.GameVault.Decrypt)(root,"genshin-cn",uid,Field("scope"),Convert.FromBase64String(Field("vaultPayload"))),
            "GenshinCred/v1" => System.Security.Cryptography.ProtectedData.Unprotect(
                Convert.FromBase64String(Field("payloadDpapiBase64")),null,System.Security.Cryptography.DataProtectionScope.CurrentUser),
            _ => throw new InvalidDataException(Warning)
        };
        try {
            if(!string.Equals(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)),
                Field("plaintextSha256"),StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException(Warning);
            using var doc=JsonDocument.Parse(data);
            var p=doc.RootElement;
            var values=p.GetProperty("values");
            var count=values.GetArrayLength();
            var found=false;
            bool credential=false;
            foreach(var item in values.EnumerateArray())
            {
                if(item.GetProperty("name").GetString()?.StartsWith("MIHOYOSDK_ADL_PROD_CN_",StringComparison.Ordinal)==true){
                    var slot=item.GetProperty("bytes").GetBytesFromBase64();
                    try {credential=slot.Length>0;} finally {System.Security.Cryptography.CryptographicOperations.ZeroMemory(slot);}
                }
                if(item.GetProperty("name").GetString()?.StartsWith("__LastUid___",StringComparison.Ordinal)!=true) continue;
                var bytes=item.GetProperty("bytes").GetBytesFromBase64();
                try {
                    if(found || System.Text.Encoding.ASCII.GetString(bytes).Split('\0')[0]!=uid)
                        throw new InvalidDataException(Warning);
                    found=true;
                } finally {System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);}
            }
            if(!found || (Field("format")=="GenshinCred/v2" && !credential))throw new InvalidDataException(Warning);
            if(count<1 || count!=env.GetProperty("valueCount").GetInt32() || count!=p.GetProperty("valueCount").GetInt32()
                || p.GetProperty("uid").GetString()!=uid) throw new InvalidDataException(Warning);
        } finally {System.Security.Cryptography.CryptographicOperations.ZeroMemory(data);}
    }

    internal static string SnapshotDigest(string path)
    {
        using var stream=File.OpenRead(path);
        if(stream.Length==0) throw new InvalidDataException("备份为空");
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    }

    // Run the snapshot replacement and the state change under the same cross-process lock.
    public static void CommitSnapshot(string root,string key,string original,LoginHold expected,Action replace) =>
        CommitSnapshot(root,key,original,expected,replace,null);

    internal static void CommitSnapshot(string root,string key,string original,LoginHold expected,
        Action replace,Action<string>? checkpoint,string? verifiedUid=null,string? staged=null)
    {
        var file=FileName(root);
        JsonFile.Update(file,()=>{
            if(Load(root).GetValueOrDefault(key)?.SameProof(expected)!=true || expected.RestoredAt!=null ||
                (!expected.Pending && expected.Candidate!=null)) throw new InvalidOperationException("凭证状态已变化");
            var dir=Path.Combine(root,"out","creds");
            var identity=verifiedUid==null?key:"G:"+verifiedUid;
            void Validate(string path)=>ValidateBackup(root,path,original,identity);
            if(staged!=null)Validate(staged);
            string backup;
            try {
                backup=BackupSnapshot(dir,original,Validate)??throw new IOException("原快照不存在，未替换");
            }catch(Exception ex) when(staged!=null && verifiedUid!=null && expected.Pending &&
                ex is JsonException or InvalidDataException or FormatException or System.Security.Cryptography.CryptographicException or KeyNotFoundException){
                var old=Path.Combine(dir,original+".lkcred");
                // Never restore corrupt bytes. Keep them separately and roll back to a paused verified snapshot.
                // A readable envelope belonging to another account must never be displaced.
                try {
                    using var envelope=JsonDocument.Parse(File.ReadAllBytes(old));
                    var env=envelope.RootElement;
                    if(env.ValueKind==JsonValueKind.Object &&
                       ((env.TryGetProperty("uid",out var owner) && owner.ToString()!=verifiedUid) ||
                        (env.TryGetProperty("name",out var label) && label.ToString()!=original)))
                        throw new InvalidDataException("正式凭证身份不匹配，拒绝替换");
                }catch(JsonException){ /* malformed bytes are quarantined below */ }
                File.Copy(old,old+".damaged-"+Guid.NewGuid().ToString("N"));
                backup=BackupSnapshot(dir,original,Validate,staged)??throw new IOException(Warning);
            }
            JsonFile.Write(file+".txn",new Transaction(key,original,Path.GetFileName(backup),expected with {AlertPending=ReadChecked(root)[key].AlertPending},SnapshotDigest(backup),verifiedUid),new());
            try
            {
                checkpoint?.Invoke("journal");
                replace();
                if(staged!=null)Validate(Path.Combine(dir,original+".lkcred"));
                checkpoint?.Invoke("snapshot");
                var rows=ReadChecked(root);
                rows[key]=expected with {RestoredAt=DateTimeOffset.Now,Candidate=null,Registered=false,AlertPending=false};
                JsonFile.Write(file+".bak",rows,new());
                checkpoint?.Invoke("mirror");
                JsonFile.Write(file,rows,new());
                checkpoint?.Invoke("main");
                File.Delete(file+".txn");
            }
            catch { RecoverTransaction(root); throw; }
        });
    }

    // Explicit recovery always returns to the known, paused state.
    private static void RecoverTransaction(string root)
    {
        var file=FileName(root);
        if(!File.Exists(file+".txn")) return;
        var tx=JsonSerializer.Deserialize<Transaction>(JsonFile.Read(file+".txn")) ?? throw new InvalidDataException(Warning);
        if(!SnapshotNameRules.IsValid(tx.Name) || tx.Name is "." or ".." ||
           !Regex.IsMatch(tx.Backup,@"\A[a-f0-9]{32}\.lkcred\z") || !tx.Key.StartsWith("G:") ||
           tx.Expected.RestoredAt!=null) throw new InvalidDataException(Warning);
        var rows=Read(file+".bak");
        if(!rows.ContainsKey(tx.Key)) throw new InvalidDataException(Warning);
        var dir=Path.Combine(root,"out","creds");
        var archive=Path.Combine(dir,"before-relogin");
        var folder=Path.Combine(archive,tx.Name);
        var source=Path.Combine(folder,tx.Backup);
        foreach(var p in new[]{dir,archive,folder,source})
            if(File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint)) throw new IOException(Warning);
        var target=Path.Combine(dir,tx.Name+".lkcred");
        var tmp=target+"."+Guid.NewGuid().ToString("N")+".tmp";
        File.Copy(source,tmp);
        try {
            if(tx.Digest!=null && SnapshotDigest(tmp)!=tx.Digest)
                throw new InvalidDataException("缺少可信备份摘要或文件损坏，已保留事务和当前快照");
            ValidateBackup(root,tmp,tx.Name,tx.VerifiedUid==null?tx.Key:"G:"+tx.VerifiedUid);
            File.Move(tmp,target,true);
        } finally {File.Delete(tmp);}
        rows[tx.Key]=tx.Expected;
        JsonFile.Write(file+".bak",rows,new());
        JsonFile.Write(file,rows,new());
        File.Delete(file+".txn");
    }
}
