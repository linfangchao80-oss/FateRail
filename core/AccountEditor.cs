using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace GenshinMulti;

public static class AccountEditor
{
    private static readonly JsonSerializerOptions WriteOptions=new() {
        WriteIndented=true, Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly JsonSerializerOptions ReadOptions=new(){PropertyNameCaseInsensitive=true};
    private static JsonNode Parse(string text) => JsonNode.Parse(text,
        new JsonNodeOptions{PropertyNameCaseInsensitive=true},
        new JsonDocumentOptions{AllowTrailingCommas=true,CommentHandling=JsonCommentHandling.Skip})
        ?? throw new InvalidDataException("配置为空，请刷新后重试。");

    public static bool ValidId(string id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length<=80 && id==id.Trim() && !id.EndsWith('.') &&
        !id.Any(char.IsControl) && id.IndexOfAny(Path.GetInvalidFileNameChars())<0 &&
        !Regex.IsMatch(id,@"^(?:con|prn|aux|nul|com[1-9]|lpt[1-9])(?:\.|$)|^all$", RegexOptions.IgnoreCase);

    private sealed record Change(string Source,string Target,string Before,string After);
    private static string Commit(string root,List<Change> edits)
    {
        var tag=DateTime.Now.ToString("yyyyMMdd-HHmmss-fffffff");
        var backup=Path.Combine(root,"out","edit-backups",tag);
        var undo=new Stack<Action>();
        var temps=new List<string>();
        try
        {
            foreach(var edit in edits)
            {
                var path=edit.Source;
                var rel=Path.GetRelativePath(root,path);
                if(Path.IsPathRooted(rel) || rel.StartsWith(".."+Path.DirectorySeparatorChar))
                    throw new IOException("备份路径不属于当前助手目录。");
                string copy=Path.Combine(backup,rel);
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                var temp=path+"."+tag+".tmp";
                temps.Add(temp);
                File.WriteAllText(temp,edit.After,new UTF8Encoding(false));
                if(JsonFile.Read(path)!=edit.Before) throw new IOException("文件已被其他任务修改，请刷新后重试。");
                if(path==edit.Target)
                {
                    File.Replace(temp,path,copy);
                    undo.Push(()=>File.Copy(copy,path,true));
                }
                else
                {
                    File.Copy(path,copy);
                    string parked=path+"."+tag+".old";
                    File.Move(path,parked);
                    temps.Add(parked);
                    undo.Push(()=>File.Copy(copy,path,false));
                    File.Move(temp,edit.Target);
                    undo.Push(()=>File.Delete(edit.Target));
                }
            }
            return backup;
        }
        catch
        {
            bool failed=false;
            while(undo.TryPop(out var restore)) try { restore(); } catch { failed=true; }
            if(failed) throw new IOException("还原未完全成功，请检查备份目录 "+backup);
            throw;
        }
        finally { foreach(var temp in temps) try {File.Delete(temp);} catch {} }
    }

    public static string EditRail(string root,string uid,string oldName,string oldNote,string name,string note)
    {
        name=name.Trim();
        if(name.Length is 0 or >48 || name.Any(char.IsControl)) throw new InvalidOperationException("名称需填写 1 至 48 个字符。");
        string file=Path.Combine(root,"accounts.json");
        string backup="";
        JsonFile.Update(file, () =>
        {
            var raw=JsonFile.Read(file);
            var doc=Parse(raw);
            var rows=doc["accounts"]!.AsArray();
            var row=rows.SingleOrDefault(x=>x?["uid"]?.ToString()==uid);
            if(row==null || (row["name"]?.ToString()??"")!=oldName || (row["note"]?.ToString()??"")!=oldNote)
                throw new InvalidOperationException("账号信息已变动，请刷新后重试。");
            if(name!=oldName && rows.Any(x=>x!=row && string.Equals(x?["name"]?.ToString(),name,StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("该名称已被其他账号使用。");
            row["name"]=name;
            row["note"]=note.Trim();
            backup=Commit(root,[new(file,file,raw,doc.ToJsonString(WriteOptions))]);
        });
        return backup;
    }

    public static string RenameGenshin(string root,string appDir,AccountConfig original,AccountConfig edited)
    {
        var old=original.Id;
        var next=edited.Id;
        if(!ValidId(next) || edited.Uid!=original.Uid || edited.Snapshot!=original.Snapshot)
            throw new InvalidOperationException("请使用有效代号，改名时保持 UID 和快照不变。");
        var edits=new List<Change>();
        string file=Path.Combine(root,"accounts.json"), raw=File.ReadAllText(file);
        var doc=Parse(raw);
        var rows=doc["accounts"]!.AsArray();
        var row=rows.SingleOrDefault(x=>x?["id"]?.ToString()==old);
        if(row==null || JsonSerializer.Serialize(row.Deserialize<AccountConfig>(ReadOptions))!=JsonSerializer.Serialize(original))
            throw new InvalidOperationException("账号信息已变动，请刷新后重试。");
        bool Same(string? id,string value)=>string.Equals(id,value,StringComparison.OrdinalIgnoreCase);
        if(rows.Any(x=>x!=row && (Same(x?["id"]?.ToString(),next)||Same(x?["id"]?.ToString(),old))))
            throw new InvalidOperationException("代号与其他账号重复，请换一个。");
        void Conflict()=>throw new InvalidOperationException("新代号已有历史记录或计划关联，请换一个代号，避免覆盖。");
        bool Rewrite(JsonNode? list)
        {
            if(list==null) return false;
            var a=list.AsArray();
            bool changed=false;
            for(int i=0;i<a.Count;i++)
            {
                var value=a[i]?.ToString();
                if(Same(value,old)){a[i]=next;changed=true;}
                else if(Same(value,next))Conflict();
            }
            return changed;
        }
        void Plan(string path,Func<JsonNode,bool> update,string? dest=null)
        {
            if(!File.Exists(path))return;
            var before=File.ReadAllText(path);
            if(string.IsNullOrWhiteSpace(before))return;
            var node=Parse(before);
            if(update(node))edits.Add(new(path,dest??path,before,node.ToJsonString(WriteOptions)));
        }
        bool Report(JsonNode? r)
        {
            if(r==null)return false;
            string? key=r["accountId"]?.ToString();
            if(!Same(key,old)){if(Same(key,next))Conflict();return false;}
            var uid=r["uid"]?.ToString();
            if(!string.IsNullOrEmpty(uid) && uid!=original.Uid)Conflict();
            r["accountId"]=next;
            return true;
        }
        Rewrite(doc["policy"]?["accountOrder"]);
        row["id"]=next;
        row["note"]=edited.Note;
        row["enabled"]=edited.Enabled;
        row["runBetterGi"]=edited.RunBetterGi;
        if(edited.Bettergi!=null){
            row["bettergi"]??=new JsonObject();
            row["bettergi"]!["root"]=edited.Bettergi.Root;
            row["bettergi"]!["oneDragon"]=edited.Bettergi.OneDragon;
        }
        Plan(Path.Combine(root,"app-settings.json"),n=>Rewrite(n["Schedule"]?["AccountIds"]));
        Plan(Path.Combine(root,"out","login-history.json"),n=>{
            if(n["LastLogin"] is not JsonObject history)return false;
            if(!Same(old,next) && history.ContainsKey(next))Conflict();
            if(!history.TryGetPropertyValue(old,out var value))return false;
            history.Remove(old);history[next]=value;return true;
        });
        var state=Path.Combine(root,"out","state");
        if(Directory.Exists(state))foreach(var path in Directory.EnumerateFiles(state,"????????.json"))
        {
            if(!Regex.IsMatch(Path.GetFileNameWithoutExtension(path),@"^\d{8}$"))continue;
            var before=File.ReadAllText(path);
            if(string.IsNullOrWhiteSpace(before))continue;
            var n=Parse(before);
            var ids=n is JsonValue ? new JsonArray(n) : n.AsArray();
            if(Rewrite(ids))edits.Add(new(path,path,before,ids.ToJsonString(WriteOptions)));
        }
        Plan(Path.Combine(appDir,"lastrun.json"),n=>{
            if(n["reports"] is not JsonArray reports)return Report(n);
            bool changed=false;
            foreach(var r in reports)changed|=Report(r);
            return changed;
        });
        string runs=Path.Combine(root,"out","runs");
        if(Directory.Exists(runs))foreach(var dir in Directory.EnumerateDirectories(runs))
        {
            if((File.GetAttributes(dir)&FileAttributes.ReparsePoint)!=0)continue;
            var target=Path.Combine(dir,next+".json");
            foreach(var source in Directory.EnumerateFiles(dir,"*.json"))
            {
                string id=Path.GetFileNameWithoutExtension(source);
                if(!Same(id,old)){if(Same(id,next))Conflict();continue;}
                Plan(source,n=>{
                    if(string.IsNullOrEmpty(n["accountId"]?.ToString()))n["accountId"]=old;
                    if(!Report(n))Conflict();
                    return true;
                },target);
            }
        }
        edits.Add(new(file,file,raw,doc.ToJsonString(WriteOptions)));
        return Commit(root,edits);
    }
}
