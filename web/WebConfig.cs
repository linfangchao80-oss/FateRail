using System.Security.Cryptography;
using System.Text;
using GenshinMulti;

namespace Dual.Web;
public sealed record WebConfig(bool Enabled,int Port,string Cipher)
{
    public bool HttpsEnabled {get;init;}
    public int HttpsPort {get;init;}=17845;
    public string HttpsHost {get;init;}="";
    public string CertificateCipher {get;init;}="";
    public string ProxyOrigins {get;init;}="";
    public bool LoopbackOnly {get;init;}=true;
    public bool TrustLoopbackProxy {get;init;}=true;
    public bool AllowPublicFirewall {get;init;}=false;
    public static string NormalizeOrigins(string? input)
    {
        var origins=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var raw in (input??"").ReplaceLineEndings("\n").Split('\n',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries)){
            if(raw.Length>400 || raw.Any(c=>char.IsWhiteSpace(c)||char.IsControl(c)) ||
                !System.Text.RegularExpressions.Regex.IsMatch(raw,@"^https?://(?:\[[0-9a-f:]+\]|[\p{L}\p{N}.-]+)(?::[0-9]{1,5})?/?$",System.Text.RegularExpressions.RegexOptions.IgnoreCase) ||
                !Uri.TryCreate(raw,UriKind.Absolute,out var uri) || uri.Port<1 || uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
                throw new ArgumentException("外部地址须包含 http:// 或 https:// 和主机名，可带端口。每行一个，不支持路径、参数或通配符。");
            var host=uri.HostNameType==UriHostNameType.IPv6?uri.Host:uri.IdnHost.ToLowerInvariant();
            origins.Add(uri.Scheme+"://"+host+(uri.IsDefaultPort?"":":"+uri.Port));
            if(origins.Count>16)throw new ArgumentException("最多填写 16 个外部地址");
        }
        return string.Join("\n",origins);
    }
    public static string PathFor(string root)=>Path.Combine(root,"out","secrets","web-control.json");
    public static WebConfig Load(string root)=>File.Exists(PathFor(root))?
        System.Text.Json.JsonSerializer.Deserialize<WebConfig>(File.ReadAllText(PathFor(root)))??throw new InvalidDataException():
        new(false,17844,"");
    public void Save(string root)=>Automation.Save(PathFor(root),this);
    public static string NewPassword()=>Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
    public string Password()=>Cipher==""?"":Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(Cipher),null,DataProtectionScope.CurrentUser));
    public static WebConfig Create(bool enabled,int port,string password)
    {
        if(port is <1 or >65535)throw new ArgumentException("端口须为 1～65535 的整数");
        if(password.Length is <12 or >100 || password.Trim()!=password || password.Any(char.IsControl))
            throw new ArgumentException("密码须为 12～100 个字符，首尾不能有空格");
        return new(enabled,port,Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(password),null,DataProtectionScope.CurrentUser)));
    }
}
public sealed record WebCommand(string action,string? id=null,int minutes=0,string? run=null,string[]? ids=null,string? version=null,
    string? day=null,PlanEdit? plan=null,PolicyEdit? policy=null,NoticeEdit? notices=null);
public sealed record PlanEdit(bool enabled,string start,string end,bool fixedTime,bool bgi,int mode,string[] accounts,ExtraSlot[] slots);
public sealed record PolicyEdit(int retries,int timeout,bool makeup,bool catchUp);
public sealed record NoticeEdit(bool enabled,bool queueStart,bool singleSuccess,bool failureAlert,bool perGameReport,bool dualSummary,bool manualStopSkip,bool details);
public sealed record Reply(int Code,object Data)
{
    public static Reply Error(string text)=>new(409,new {message=text});
    public static Reply Ok(string text)=>new(200,new {message=text});
}
