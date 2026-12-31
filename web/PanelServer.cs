using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
namespace Dual.Web;
public sealed class PanelServer:IAsyncDisposable
{
    private const int MaxTicketsTotal=512;
    private const int MaxTicketsPerIp=16;
    private const int MaxFailureEntries=4096;
    private const int MaxHomeQueryLength=2048;
    private static readonly TimeSpan TlsRetireGrace=TimeSpan.FromSeconds(15);

    private sealed class TicketEntry
    {
        public long Expires {get;}
        public string Ip {get;}
        public LinkedListNode<string> GlobalNode {get;}
        public LinkedListNode<string> IpNode {get;}
        public TicketEntry(long expires,string ip,LinkedListNode<string> globalNode,LinkedListNode<string> ipNode)
        {
            Expires=expires;Ip=ip;GlobalNode=globalNode;IpNode=ipNode;
        }
    }

    public int Port {get;}
    public bool Loopback {get;}
    private volatile WebTls? tls;
    private readonly HashSet<WebTls> retiredTls=new();
    public string? HttpsAddress=>tls==null?null:$"https://{tls.Host}"+(Port==443?"":":"+Port)+"/";
    private readonly IHost host;
    private readonly object gate=new();
    private readonly Dictionary<string,TicketEntry> tickets=new();
    private readonly LinkedList<string> ticketOrder=new();
    private readonly Dictionary<string,LinkedList<string>> ticketsByIp=new();
    private readonly Dictionary<string,(long reset,int count)> failures=new();
    private readonly Func<WebCommand,CancellationToken,Task<Reply>> dispatch;
    private readonly CancellationTokenSource stopped=new();
    private int disposed;
    private byte[] key;
    private volatile HashSet<string> proxyOrigins;
    private volatile bool trustLoopbackProxy;
    private static HashSet<string> Approved(WebConfig config)=>WebConfig.NormalizeOrigins(config.ProxyOrigins)
        .Split('\n',StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
    static string Asset(string name)
    {
        using var stream=typeof(PanelServer).Assembly.GetManifestResourceStream("Dual.Web."+name)!;
        using var reader=new StreamReader(stream);
        return reader.ReadToEnd();
    }
    static string ResolveVersion()
    {
        var entry=System.Reflection.Assembly.GetEntryAssembly();
        if(entry!=null && (entry.GetName().Name?.StartsWith("GenshinMulti",StringComparison.OrdinalIgnoreCase)??false))
        {
            var info=System.Reflection.CustomAttributeExtensions
                .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(entry)?.InformationalVersion;
            if(!string.IsNullOrWhiteSpace(info))
            {
                var plus=info.IndexOf('+');
                if(plus>=0)info=info[..plus];
                info=info.Trim();
                if(info.Length>0)return info[0] is 'V' or 'v' ? "V"+info[1..] : "V"+info;
            }
            var v=entry.GetName().Version;
            if(v!=null && (v.Major>0 || v.Minor>0))
                return v.Build>=0 ? $"V{v.Major}.{v.Minor}.{v.Build}" : $"V{v.Major}.{v.Minor}";
        }
        return "V3.4.0";
    }
    static readonly string Html=Asset("panel.html").Replace("{{version}}",System.Net.WebUtility.HtmlEncode(ResolveVersion())), Sha=Asset("sha256.min.js"), License=Asset("LICENSE.txt");
    public PanelServer(WebConfig config,Func<WebCommand,CancellationToken,Task<Reply>> handle,bool loopback=false,WebTls? certificate=null)
    {
        if(!config.Enabled || config.Port is <1 or >65535)throw new ArgumentException();
        Loopback=loopback;
        proxyOrigins=Approved(config);
        trustLoopbackProxy=config.TrustLoopbackProxy;
        tls=certificate;
        Port=tls==null?config.Port:config.HttpsPort;
        if(Port is <1 or >65535 || tls!=null && Port==config.Port)throw new ArgumentException("HTTPS 端口必须有效且不能与 HTTP 重复。");
        key=Encoding.UTF8.GetBytes(config.Password());
        if(key.Length<12)throw new ArgumentException("请先设置 Web 密码");
        dispatch=handle;
        host=new HostBuilder().ConfigureWebHost(web=>web.UseKestrel(o=>{
            o.AddServerHeader=false;
            o.Limits.MaxConcurrentConnections=48;
            o.Limits.MaxRequestBodySize=16384;
            o.Limits.RequestHeadersTimeout=TimeSpan.FromSeconds(8);
            o.Limits.KeepAliveTimeout=TimeSpan.FromSeconds(20);
            var address=loopback?IPAddress.Loopback:IPAddress.Any;
            if(tls==null)o.Listen(address,Port);
            else o.Listen(address,Port,listen=>listen.UseHttps(new Microsoft.AspNetCore.Server.Kestrel.Https.TlsHandshakeCallbackOptions{
                OnConnection=_=>{
                    var current=tls??throw new ObjectDisposedException(nameof(PanelServer));
                    return ValueTask.FromResult(new System.Net.Security.SslServerAuthenticationOptions{
                        ServerCertificateContext=current.Context
                    });
                }
            }));
        }).Configure(app=>app.Run(Serve))).Build();
    }
    public Task StartAsync()=>host.StartAsync();
    public void Rotate(WebConfig config,WebTls? certificate=null)
    {
        var allowed=Approved(config);
        var next=Encoding.UTF8.GetBytes(config.Password());
        if(next.Length<12){CryptographicOperations.ZeroMemory(next);throw new ArgumentException();}
        WebTls? oldTls=null;
        CancellationToken token;
        lock(gate)
        {
            if(stopped.IsCancellationRequested){CryptographicOperations.ZeroMemory(next);throw new ObjectDisposedException(nameof(PanelServer));}
            if((tls==null)!=(certificate==null)){CryptographicOperations.ZeroMemory(next);throw new ArgumentException("监听协议不匹配");}
            CryptographicOperations.ZeroMemory(key);
            key=next;
            if(!ReferenceEquals(tls,certificate))
            {
                oldTls=tls;
                tls=certificate;
                if(oldTls!=null)retiredTls.Add(oldTls);
            }
            proxyOrigins=allowed;
            trustLoopbackProxy=config.TrustLoopbackProxy;
            ClearTicketsLocked();
            failures.Clear();
            token=stopped.Token;
        }
        if(oldTls!=null)ScheduleTlsDispose(oldTls,token);
    }
    private void ScheduleTlsDispose(WebTls oldTls,CancellationToken token)
    {
        if(token.IsCancellationRequested)return;
        _ = Task.Run(async ()=>{
            try{await Task.Delay(TlsRetireGrace,token);}
            catch(OperationCanceledException){return;}
            catch(ObjectDisposedException){return;}
            bool shouldDispose;
            lock(gate){shouldDispose=!stopped.IsCancellationRequested && retiredTls.Remove(oldTls);}
            if(shouldDispose)oldTls.Dispose();
        });
    }
    public async ValueTask DisposeAsync()
    {
        if(Interlocked.Exchange(ref disposed,1)!=0)return;
        stopped.Cancel();
        lock(gate){ClearTicketsLocked();CryptographicOperations.ZeroMemory(key);}
        try{await host.StopAsync(TimeSpan.FromSeconds(3));}
        finally
        {
            host.Dispose();
            WebTls? currentTls;
            List<WebTls> toDispose;
            lock(gate)
            {
                currentTls=tls;
                tls=null;
                toDispose=retiredTls.ToList();
                retiredTls.Clear();
            }
            currentTls?.Dispose();
            foreach(var item in toDispose)item.Dispose();
            stopped.Dispose();
        }
    }
    private static IPAddress? NormalizeIp(IPAddress? addr)
    {
        if(addr==null)return null;
        return addr.IsIPv4MappedToIPv6?addr.MapToIPv4():addr;
    }
    private static bool TryParseForwardedIp(ReadOnlySpan<char> raw,out IPAddress ip)
    {
        raw=raw.Trim();
        if(raw.Length==0 || raw.Length>64){ip=IPAddress.None;return false;}
        if(raw.Length>=2 && raw[0]=='"' && raw[^1]=='"')raw=raw[1..^1].Trim();
        if(raw.Length>0 && raw[0]=='[')
        {
            int close=raw.IndexOf(']');
            if(close<=1){ip=IPAddress.None;return false;}
            raw=raw[1..close];
        }
        else
        {
            int colon=raw.IndexOf(':');
            if(colon>0 && raw[(colon+1)..].IndexOf(':')<0)
                raw=raw[..colon];
        }
        if(!IPAddress.TryParse(raw,out var parsed)){ip=IPAddress.None;return false;}
        ip=NormalizeIp(parsed)!;
        return true;
    }
    private string ResolveClientIp(HttpContext ctx)
    {
        var remote=NormalizeIp(ctx.Connection.RemoteIpAddress);
        string fallback=remote?.ToString()??"";
        if(!trustLoopbackProxy || remote==null || !IPAddress.IsLoopback(remote))
            return fallback;
        if(ctx.Request.Headers.TryGetValue("X-Forwarded-For",out var xffValues))
        {
            // Scan from rightmost header and rightmost entry so client-supplied left entries cannot spoof IP.
            for(int i=xffValues.Count-1;i>=0;i--)
            {
                var header=xffValues[i];
                if(string.IsNullOrEmpty(header))continue;
                int end=header.Length;
                while(end>0)
                {
                    int comma=header.LastIndexOf(',',end-1);
                    var segment=header.AsSpan(comma+1,end-comma-1).Trim();
                    end=comma>0?comma:0;
                    if(segment.IsEmpty)continue;
                    if(!TryParseForwardedIp(segment,out var candidate))
                        return fallback;
                    if(IPAddress.IsLoopback(candidate) || candidate.Equals(IPAddress.Any) || candidate.Equals(IPAddress.IPv6Any))
                        continue;
                    return candidate.ToString();
                }
            }
        }
        return fallback;
    }
    private void AddTicketLocked(string token,long expires,string ip)
    {
        var globalNode=ticketOrder.AddLast(token);
        if(!ticketsByIp.TryGetValue(ip,out var ipList))
        {
            ipList=new LinkedList<string>();
            ticketsByIp[ip]=ipList;
        }
        var ipNode=ipList.AddLast(token);
        tickets[token]=new TicketEntry(expires,ip,globalNode,ipNode);
    }
    private bool RemoveTicketLocked(string token,out TicketEntry? entry)
    {
        if(!tickets.Remove(token,out entry))return false;
        ticketOrder.Remove(entry.GlobalNode);
        if(ticketsByIp.TryGetValue(entry.Ip,out var ipList))
        {
            ipList.Remove(entry.IpNode);
            if(ipList.Count==0)ticketsByIp.Remove(entry.Ip);
        }
        return true;
    }
    private void ClearTicketsLocked()
    {
        tickets.Clear();
        ticketOrder.Clear();
        ticketsByIp.Clear();
    }
    private void PruneExpiredTicketsLocked(long now)
    {
        while(ticketOrder.First is {} first && tickets.TryGetValue(first.Value,out var entry) && entry.Expires<now)
            RemoveTicketLocked(first.Value,out _);
    }
    private void EvictForQuotaLocked(string ip)
    {
        while(ticketsByIp.TryGetValue(ip,out var ipList) && ipList.Count>=MaxTicketsPerIp && ipList.First is {} oldestForIp)
            RemoveTicketLocked(oldestForIp.Value,out _);
        while(tickets.Count>=MaxTicketsTotal)
        {
            string? victim=null;
            int maxCount=1;
            foreach(var kv in ticketsByIp)
            {
                if(kv.Value.Count>maxCount && kv.Value.First is {} node)
                {
                    maxCount=kv.Value.Count;
                    victim=node.Value;
                }
            }
            victim??=ticketOrder.First?.Value;
            if(victim==null || !RemoveTicketLocked(victim,out _))break;
        }
    }
    private void PruneFailuresLocked(long now)
    {
        List<string>? expired=null;
        foreach(var kv in failures)
            if(kv.Value.reset<now)(expired??=new()).Add(kv.Key);
        if(expired!=null)
            foreach(var k in expired)failures.Remove(k);
    }
    private void RecordFailureLocked(string ip,long now)
    {
        PruneFailuresLocked(now);
        if(failures.TryGetValue(ip,out var f) && f.reset>now)
        {
            failures[ip]=(f.reset,f.count+1);
            return;
        }
        if(failures.Count>=MaxFailureEntries)
        {
            string? oldestKey=null;
            long oldestReset=long.MaxValue;
            foreach(var kv in failures)
            {
                if(kv.Value.reset<oldestReset)
                {
                    oldestReset=kv.Value.reset;
                    oldestKey=kv.Key;
                }
            }
            if(oldestKey!=null)failures.Remove(oldestKey);
        }
        failures[ip]=(now+60000,1);
    }
    private async Task Serve(HttpContext ctx)
    {
        var req=ctx.Request;var res=ctx.Response;
        res.Headers.CacheControl="no-store";
        res.Headers["X-Frame-Options"]="DENY";
        res.Headers["X-Content-Type-Options"]="nosniff";
        res.Headers["Referrer-Policy"]="no-referrer";
        var route=req.Path.Value;
        if(stopped.IsCancellationRequested){res.StatusCode=503;return;}
        bool isHome=req.Method=="GET" && route=="/";
        if(req.QueryString.HasValue && (!isHome || (req.QueryString.Value?.Length??0)>MaxHomeQueryLength))
        {res.StatusCode=400;return;}
        if(req.Method=="GET" && route is "/" or "/sha.js" or "/license")
        {
            var nonce=Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            res.Headers["Content-Security-Policy"]=$"default-src 'none'; script-src 'self' 'nonce-{nonce}'; style-src 'unsafe-inline'; connect-src 'self'; form-action 'none'; frame-ancestors 'none'; base-uri 'none'";
            res.ContentType=route switch{"/"=>"text/html; charset=utf-8","/sha.js"=>"application/javascript; charset=utf-8",_=>"text/plain; charset=utf-8"};
            await res.WriteAsync(route=="/"?Html.Replace("{{nonce}}",nonce):route=="/sha.js"?Sha:License);
            return;
        }
        // A TLS-terminating proxy can rewrite Host. Trust only exact configured browser origins.
        // Do not derive trust from client-supplied Forwarded or X-Forwarded-* headers.
        if(req.Headers.TryGetValue("Origin",out var origin) && (origin.Count!=1 ||
            (!string.Equals(origin[0],req.Scheme+"://"+req.Host,StringComparison.OrdinalIgnoreCase)
             && !proxyOrigins.Contains(origin[0]??""))))
        {res.StatusCode=403;return;}
        var ip=ResolveClientIp(ctx);
        if(route=="/nonce" && req.Method=="GET")
        {
            string ticket=Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            lock(gate)
            {
                long now=Environment.TickCount64;
                if(stopped.IsCancellationRequested){res.StatusCode=503;return;}
                PruneExpiredTicketsLocked(now);
                PruneFailuresLocked(now);
                if(failures.GetValueOrDefault(ip).count>=8){res.StatusCode=429;return;}
                EvictForQuotaLocked(ip);
                AddTicketLocked(ticket,now+20000,ip);
            }
            res.ContentType="text/plain";await res.WriteAsync(ticket);return;
        }
        if(req.Method!="POST" || route!="/api"){res.StatusCode=404;return;}
        if(!req.HasJsonContentType() || req.ContentLength is null or <2 or >16384){res.StatusCode=400;return;}
        using var cancel=CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted,stopped.Token);
        cancel.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var raw=new byte[(int)req.ContentLength.Value];await req.Body.ReadExactlyAsync(raw,cancel.Token);
            var body=Encoding.UTF8.GetString(raw);
            var token=req.Headers["X-Challenge"].ToString();
            var proof=req.Headers["X-Proof"].ToString();
            lock(gate)
            {
                long now=Environment.TickCount64;
                PruneExpiredTicketsLocked(now);
                PruneFailuresLocked(now);
                if(stopped.IsCancellationRequested){res.StatusCode=503;return;}
                if(failures.GetValueOrDefault(ip).count>=8){res.StatusCode=429;return;}
                if(!RemoveTicketLocked(token,out var ticketEntry) || ticketEntry!.Expires<now){res.StatusCode=410;return;}
                var expected=HMACSHA256.HashData(key,Encoding.UTF8.GetBytes(token+"\n"+body));
                if(proof.Length!=64 || !proof.All(char.IsAsciiHexDigit) || !CryptographicOperations.FixedTimeEquals(expected,Convert.FromHexString(proof)))
                {
                    RecordFailureLocked(ip,now);
                    res.StatusCode=401;return;
                }
                failures.Remove(ip);
            }
            var command=JsonSerializer.Deserialize<WebCommand>(body);
            if(command==null || command.action is not ("status" or "health" or "start" or "retry" or "pause" or "resume" or "skip" or "stop" or "timeout" or "history" or "logs" or "order" or "selected" or "options" or "plan" or "policy" or "notices" or "recover"))
            {res.StatusCode=400;return;}
            var answer=await dispatch(command,cancel.Token).WaitAsync(cancel.Token);
            res.StatusCode=answer.Code;await res.WriteAsJsonAsync(answer.Data,cancel.Token);
        }
        catch(JsonException){res.StatusCode=400;}
        catch(Exception){if(!res.HasStarted)res.StatusCode=503;}
    }
}
