using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace GenshinMulti;

public static class AccountNotes
{
    private static JsonNode? Parse(string raw) => JsonNode.Parse(raw,
        new JsonNodeOptions {PropertyNameCaseInsensitive=true},
        new JsonDocumentOptions {AllowTrailingCommas=true, CommentHandling=JsonCommentHandling.Skip});

    private static JsonArray Rows(JsonNode? doc) =>
        doc?["accounts"] as JsonArray ?? throw new InvalidDataException("账号清单格式无效");

    public static Dictionary<string,string> Read(string root, bool rail)
    {
        var entries=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var row in Rows(Parse(JsonFile.Read(Path.Combine(root,"accounts.json")))))
        {
            var key=row?[rail?"uid":"id"]?.ToString();
            if(!string.IsNullOrEmpty(key)) entries.Add(key,row?["note"]?.ToString() ?? "");
        }
        return entries;
    }

    public static void Save(string root, bool rail, string key, string uid, string original, string value)
    {
        var file = Path.Combine(root, "accounts.json");
        JsonFile.Update(file, () =>
        {
            var raw = JsonFile.Read(file);
            var doc = Parse(raw);
            var row = Rows(doc).SingleOrDefault(x => x?[rail ? "uid" : "id"]?.ToString() == key);
            if (row == null || row["uid"]?.ToString() != uid || (row["note"]?.ToString() ?? "") != original)
                throw new InvalidOperationException("账号或备注已变更，请刷新后重试。");
            value = value.Trim();
            if (original == value) return;
            row["note"] = value;
            File.Copy(file, file + ".bak-note-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fffffff"), overwrite: true);
            var content = doc!.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });
            JsonFile.WriteText(file, content);
            try
            {
                var backups = new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(file))!)
                    .GetFiles("accounts.json.bak-note-*")
                    .OrderByDescending(f => f.Name, StringComparer.Ordinal)
                    .Skip(3);
                foreach (var f in backups)
                {
                    try { f.Delete(); }
                    catch { }
                }
            }
            catch { }
        });
    }

    public static IReadOnlyDictionary<string,string>? ForGroup(string root, bool rail)
    {
        try {
            if(!AppSettingsService.Load(root,out var error).QqNotify.ShowAccountNotes || error!=null) return null;
            var dir=rail?Path.Combine(root,"StarRail"):root;
            var map=Read(dir,rail);
            if(rail){
                foreach(var row in Rows(Parse(JsonFile.Read(Path.Combine(dir,"accounts.json"))))){
                    var key=row?["uid"]?.ToString();
                    if(key!=null && Label(map,key).Length==0)map[key]=row?["name"]?.ToString()??"";
                }
            }else foreach(var id in map.Keys.ToList())
                if(string.IsNullOrWhiteSpace(map[id]) && !id.All(char.IsDigit))map[id]=id;
            return map;
        } catch { return null; }
    }

    public static string Label(IReadOnlyDictionary<string,string>? notes,string key)
    {
        if(notes==null || !notes.TryGetValue(key,out var raw))return "";
        var label=Clean(raw);
        // 数字备注（例如手机号）继续隐藏；此时用非数字账号代号作为显示名，不把备注写进群消息。
        if(label.Length==0 && !key.All(char.IsDigit))label=Clean(key);
        return label.Length==0?"":" · "+label;
    }
    private static string Clean(string? raw)
    {
        if(string.IsNullOrWhiteSpace(raw))return "";
        if(Regex.IsMatch(raw,@"(?i)password|token|secret|cookie|https?://|密码|密钥|[a-z]:\\") || raw.All(char.IsDigit) && raw.Length>=7)return "";
        var label=Regex.Replace(raw.Trim(),@"[\p{Cc}\p{Cf}\s]+"," ").Replace("@","＠");
        label=Regex.Replace(label,@"\d{7,}","***");
        var chars=System.Globalization.StringInfo.ParseCombiningCharacters(label);
        return chars.Length<=24 ? label : label[..chars[24]]+"…";
    }
}
