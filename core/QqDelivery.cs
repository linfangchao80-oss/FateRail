using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GenshinMulti;
public static class QqDelivery
{
    internal sealed class QqPreSendException(string message, Exception? inner = null) : Exception(message, inner);

    static readonly HttpClient Resolver=new(new HttpClientHandler{UseProxy=false,AllowAutoRedirect=false}){Timeout=TimeSpan.FromSeconds(5)};
    internal static readonly HttpClient Direct=new(new SocketsHttpHandler{
        UseProxy=false,AllowAutoRedirect=false,PooledConnectionLifetime=TimeSpan.FromMinutes(5),
        ConnectCallback=async(ctx,token)=>{
            var ep=ctx.DnsEndPoint;
            if(ep.Host is not ("bots.qq.com" or "api.bot.qq.com") || ep.Port!=443)
                throw new QqPreSendException("仅允许 QQ 官方域名");
            IPAddress[] ips;
            try{ips=await Dns.GetHostAddressesAsync(ep.Host,token);}
            catch(OperationCanceledException ex){throw new QqPreSendException("DNS 解析超时",ex);}
            catch(SocketException){ips=[];}
            bool Usable(IPAddress ip)=>ip.AddressFamily==AddressFamily.InterNetwork &&
                !IPAddress.IsLoopback(ip) && !(ip.GetAddressBytes() is [198,18 or 19,_,_] or [10,_,_,_] or [192,168,_,_] or [172,>=16 and <=31,_,_] or [169,254,_,_] or [0,_,_,_]);
            ips=ips.Where(Usable).ToArray();
            if(ips.Length==0)
            {
                try
                {
                    var dohJson=await Resolver.GetStringAsync("https://dns.alidns.com/resolve?type=A&name="+ep.Host,token);
                    using var doc=JsonDocument.Parse(dohJson);
                    var resolved=new List<IPAddress>();
                    if(doc.RootElement.TryGetProperty("Answer",out var answer) && answer.ValueKind==JsonValueKind.Array)
                    {
                        foreach(var item in answer.EnumerateArray())
                        {
                            if(item.ValueKind==JsonValueKind.Object &&
                               item.TryGetProperty("type",out var typeEl) && typeEl.ValueKind==JsonValueKind.Number && typeEl.TryGetInt32(out var recType) && recType==1 &&
                               item.TryGetProperty("data",out var dataEl) && dataEl.ValueKind==JsonValueKind.String &&
                               IPAddress.TryParse(dataEl.GetString(),out var ip) && Usable(ip))
                                resolved.Add(ip);
                        }
                    }
                    ips=resolved.ToArray();
                }
                catch(Exception ex){throw new QqPreSendException($"直连 DoH 解析失败：{ex.GetType().Name}",ex);}
                if(ips.Length==0)throw new QqPreSendException($"直连 DoH 未返回可用 IP：{ep.Host}");
            }
            var socket=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp);
            try{await socket.ConnectAsync(ips,443,token);return new NetworkStream(socket,true);}
            catch(Exception ex){socket.Dispose();throw new QqPreSendException($"直连建连失败：{ex.GetType().Name}",ex);}
        }}){Timeout=TimeSpan.FromSeconds(20)};
    public sealed class Entry
    {
        public DateTime Created {get;set;}=DateTime.Now;
        public string State {get;set;}="等待";
        public string Title {get;set;}="";
        public string Target {get;set;}="";
        public string Payload {get;set;}="";
        public int Count {get;set;}
        public DateTime Next {get;set;}
        public QqNotifyCategory? Category {get;set;}
    }
    static readonly SemaphoreSlim Gate=new(1);
    static string Hash(string s)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    static string Dir(string root)=>Path.Combine(root,"out","qq-history");
    public static IEnumerable<Entry> Recent(string root)=>Directory.Exists(Dir(root))?
        Directory.EnumerateFiles(Dir(root),"*.json").OrderDescending().Take(30).Select(Automation.Read<Entry>):[];
    public static bool Retry(string reason)=>reason.StartsWith("[未发送]",StringComparison.Ordinal);
    public static Task Send(string root,QqNotifySettings cfg,QqNotifyCategory category,string text,Action<string> log)
        => Deliver(root,cfg,category,text,log,body=>QqNotifyService.SendAsync(cfg,body));
    public static Task FlushPendingAsync(string root,QqNotifySettings cfg,Action<string> log)
        => Deliver(root,cfg,null,null,log,body=>QqNotifyService.SendAsync(cfg,body));
    internal static Task Deliver(string root,QqNotifySettings cfg,string? text,Action<string> log,Func<string,Task<(bool Ok,string Message)>> send)
        => Deliver(root,cfg,null,text,log,send);
    internal static async Task Deliver(string root,QqNotifySettings cfg,QqNotifyCategory? category,string? text,Action<string> log,Func<string,Task<(bool Ok,string Message)>> send)
    {
        // 统一拦截网关：在任何落盘与 DPAPI 加密入队之前执行，被关闭分类绝不写入补发队列。
        if(text!=null && category.HasValue)
        {
            var (allowed,skipMessage)=QqNotifyService.EvaluateGate(cfg,category.Value);
            if(!allowed)
            {
                if(!string.IsNullOrEmpty(skipMessage))log(skipMessage);
                return;
            }
        }
        else if(!cfg.IsConfigured)return;
        await Gate.WaitAsync();
        try
        {
            var a=Automation.Load(root);
            QqNotifyService.Direct=a.Direct;
            var target=Hash(cfg.AppId+"|"+cfg.GroupOpenId+"|"+cfg.BaseUrl);
            var dir=Directory.CreateDirectory(Dir(root)).FullName;
            var files=new List<string>();
            if(text!=null)
            {
                var message=a.Prefix+text;
                var hash=Hash(target+message);
                if(Directory.EnumerateFiles(dir,"*-"+hash+".json").Any(x=>File.GetLastWriteTime(x)>DateTime.Now.AddMinutes(-2)))return;
                var path=Path.Combine(dir,DateTime.Now.ToString("yyyyMMddHHmmssfff")+"-"+hash+".json");
                var title=text.StartsWith("【") && text.IndexOf('】') is >0 and <24?text[..(text.IndexOf('】')+1)]:"账号通知";
                var entry=new Entry{Title=title,Target=target,Category=category,Payload=Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(message),null,DataProtectionScope.CurrentUser))};
                Automation.Save(path,entry);files.Add(path);
            }
            else files.AddRange(Directory.EnumerateFiles(dir,"*.json").Where(x=>File.GetLastWriteTime(x)>DateTime.Now.AddHours(-24)).Order());
            foreach(var f in files)
            {
                var e=Automation.Read<Entry>(f);
                if(e.Target!=target || e.Next>DateTime.Now || e.State is not ("等待" or "待补发") || e.Created<DateTime.Now.AddHours(-24))continue;
                if(text==null && e.Category.HasValue && !cfg.IsCategoryEnabled(e.Category.Value))
                {
                    e.State="已跳过（分类关闭）";
                    e.Payload="";
                    Automation.Save(f,e);
                    log($"[QQ] 分类「{QqNotifyCategoryInfo.DisplayName(e.Category.Value)}」({e.Category.Value}) 已关闭，取消待补发条目");
                    continue;
                }
                var body=Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(e.Payload),null,DataProtectionScope.CurrentUser));
                e.Count++; e.State="发送中或结果未知";Automation.Save(f,e);
                var result=await send(body);
                e.State=result.Ok?"成功":Retry(result.Message) && e.Count<4?"待补发":result.Message.StartsWith("[结果未知]")?"结果未知，未重发":"失败";
                e.Next=DateTime.Now.AddMinutes(e.Count switch{1=>1,2=>5,_=>15});
                if(e.State!="待补发")e.Payload="";
                Automation.Save(f,e);
                log(result.Message);
            }
        }
        finally{Gate.Release();}
    }
}
