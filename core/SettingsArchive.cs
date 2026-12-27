using System.Security.Cryptography;
using System.Text.Json;

namespace GenshinMulti;
public static class SettingsArchive
{
    private static readonly string[] Names=["app-settings.json","automation.json","accounts.json","StarRail/accounts.json"];
    public static string DirectoryPath(string root)=>Path.Combine(root,"out","settings-backup");
    public static string Create(string root)
    {
        var files=Names.Where(n=>File.Exists(Path.Combine(root,n))).ToDictionary(n=>n,n=>File.ReadAllBytes(Path.Combine(root,n)));
        if(!files.ContainsKey("app-settings.json"))files["app-settings.json"]=JsonSerializer.SerializeToUtf8Bytes(new AppSettings());
        if(!files.ContainsKey("automation.json"))files["automation.json"]=JsonSerializer.SerializeToUtf8Bytes(new Automation());
        var bytes=ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(files),null,DataProtectionScope.CurrentUser);
        var file=Path.Combine(Directory.CreateDirectory(DirectoryPath(root)).FullName,DateTime.Now.ToString("yyyyMMdd-HHmmss-fffffff")+".bak");
        File.WriteAllBytes(file,bytes);
        return file;
    }
    public static void Apply(string root,string path)
    {
        var files=JsonSerializer.Deserialize<Dictionary<string,byte[]>>(ProtectedData.Unprotect(File.ReadAllBytes(path),null,DataProtectionScope.CurrentUser))!;
        if(files.Keys.Except(Names).Any())throw new InvalidDataException();
        foreach(var pair in files)
        {
            using var json=JsonDocument.Parse(System.Text.Encoding.UTF8.GetString(pair.Value).TrimStart('\ufeff'),new JsonDocumentOptions{AllowTrailingCommas=true,CommentHandling=JsonCommentHandling.Skip});
            if(json.RootElement.ValueKind!=JsonValueKind.Object)throw new InvalidDataException();
        }
        foreach(var pair in files)
        {
            var target=Path.Combine(root,pair.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var tmp=target+"."+Guid.NewGuid().ToString("N");
            File.WriteAllBytes(tmp,pair.Value); File.Move(tmp,target,true);
        }
    }
}
