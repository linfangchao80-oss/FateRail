using Dual.Web;
using Windows.ApplicationModel.DataTransfer;
using GenshinMulti.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Security.Cryptography;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.IO;
using System.Threading;

namespace GenshinMulti.App;
public sealed partial class MainWindow
{
    private PanelServer? webServer,httpsServer;
    private string webError="";
    private readonly byte[] webSalt=RandomNumberGenerator.GetBytes(32);
    private bool webChanging,webAllowPublic;
    private string WebId(string key)=>Convert.ToHexString(HMACSHA256.HashData(webSalt,Encoding.UTF8.GetBytes(key)))[..24];
    private readonly SemaphoreSlim logGate=new(1,1);
    private async Task<Reply> ReadPanelLogs(WebCommand cmd,CancellationToken token)
    {
        if(!DateTime.TryParseExact(cmd.day,"yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None,out var date)||date>DateTime.Today||date.Year<2000)return Reply.Error("日期无效");
        await logGate.WaitAsync(token);
        try{
            var logs=await Task.Run(()=>PanelLogs.Read(Root,date,WebId,token),token);
            var version=WebId(System.Text.Json.JsonSerializer.Serialize(logs));
            if(version==cmd.version)return new(200,new{unchanged=true});
            return new(200,new{version,logs.lines,logs.limited,logs.unavailable});
        }catch(OperationCanceledException){throw;}
        catch(Exception){return Reply.Error("读取运行日志失败，请稍后重试");}
        finally{logGate.Release();}
    }
    private Task<Reply> WebDispatch(WebCommand cmd,CancellationToken token)
    {
        if(cmd.action=="health"&&!webChanging&&!_exitStarted)
            return Task.Run(()=>{try{return new Reply(200,new{checks=HealthReport(false)});}catch{return Reply.Error("健康检查失败，请在电脑端检查账号配置");}},token);
        if(cmd.action=="logs"&&!webChanging&&!_exitStarted)return ReadPanelLogs(cmd,token);
        var result=new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        if(!DispatcherQueue.TryEnqueue(async ()=>{
            if(token.IsCancellationRequested || webChanging || _exitStarted){result.TrySetResult(Reply.Error("服务正在切换"));return;}
            try{result.TrySetResult(cmd.action=="plan"?await SaveWebPlan(cmd,token):HandleWeb(cmd));}
            catch(Exception e){App.CrashLog("Web 控制",e);result.TrySetResult(Reply.Error("操作失败，请检查桌面助手运行日志"));}
        }))result.TrySetResult(Reply.Error("窗口不可用"));
        return result.Task;
    }
    private Reply HandleWeb(WebCommand cmd)
    {
        var snap=_queueCoordinator.Snapshot;
        bool active=snap.IsActive;
        bool busy=Busy || managing || _runsInFlight>0;
        if(cmd.action is "pause" or "resume" or "stop" or "skip")
        {
            if(!active || cmd.run!=snap.RunId)return Reply.Error("队列已变化，请刷新");
            if(cmd.action=="stop")
            {
                var stopRes=_queueCoordinator.RequestStop(cmd.run);
                return stopRes.Accepted?Reply.Ok(stopRes.Message):Reply.Error(stopRes.Message);
            }
            if(cmd.action=="skip")
            {
                var skipRes=_queueCoordinator.RequestSkip(cmd.run);
                return skipRes.Accepted?Reply.Ok(skipRes.Message):Reply.Error(skipRes.Message);
            }
            if(!snap.CanPause)return Reply.Error(snap.IsPausing?"正在安全退出，请稍候":"当前阶段不可暂停");
            if((cmd.action=="pause")!=snap.IsPaused)
            {
                var ctrl=cmd.action=="pause"
                    ?_queueCoordinator.RequestPause(cmd.run)
                    :_queueCoordinator.RequestResume(cmd.run);
                if(!ctrl.Accepted)return Reply.Error(ctrl.Message);
            }
            var after=_queueCoordinator.Snapshot;
            return Reply.Ok(after.IsPausing?"已请求暂停当前账号":after.IsPaused?"已暂停":"队列已继续");
        }
        return ProcessPanel(cmd,active,busy);
    }
    private static string FirewallName=>"DualGameAssistant.Web."+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(AppPaths.BaseDirectory.ToUpperInvariant())))[..12];
    private const int FirewallProfilesLocal=1|2; // Domain (1) + Private (2)
    private const int FirewallProfilesAll=1|2|4; // Domain (1) + Private (2) + Public (4)
    private static void SetFirewall(int port,int secure=0,bool allowPublic=false)
    {
        dynamic policy=Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2",true)!)!;
        dynamic rules=policy.Rules;
        int matches=0;
        foreach(dynamic entry in rules)
            if(string.Equals((string)entry.Name,FirewallName,StringComparison.OrdinalIgnoreCase))matches++;
        for(int i=0;i<matches;i++)rules.Remove(FirewallName);
        if(port==0 && secure==0)return;
        dynamic rule=Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FWRule",true)!)!;
        rule.Name=FirewallName;
        rule.ApplicationName=Environment.ProcessPath!;
        rule.Protocol=6;
        rule.LocalPorts=port==0?secure.ToString():secure==0?port.ToString():$"{port},{secure}";
        rule.Direction=1;
        rule.Profiles=allowPublic?FirewallProfilesAll:FirewallProfilesLocal;
        rule.Action=1;
        rule.Enabled=true;
        rules.Add(rule);
    }
    private async Task RestoreWebAsync()
    {
        try{
            var cfg=WebConfig.Load(Root);
            if(!cfg.Enabled)return;
            try{await ConfigureWeb(cfg,false);}
            catch when(cfg.HttpsEnabled){
                await ConfigureWeb(cfg with {HttpsEnabled=false},false);
                webError="HTTPS 启动失败，请核对证书有效期和端口。原 HTTP 服务仍可用。";
                GameHint.Text=webError;
            }
        }
        catch(Exception e){webError="启动失败，请检查端口、密码和防火墙权限";GameHint.Text=webError;App.CrashLog("Web 启动",e);}
    }
    private async Task ConfigureWeb(WebConfig next,bool save)
    {
        if(webChanging)throw new InvalidOperationException("正在应用设置");
        webChanging=true;
        var old=webServer;
        var previousTls=httpsServer;
        var previousAllowPublic=webAllowPublic;
        PanelServer? candidate=null,secure=null;
        WebTls? unownedCert=null;
        bool enableTls=next.Enabled && next.HttpsEnabled;
        try
        {
            if(enableTls && (next.HttpsPort is <1 or >65535 || next.HttpsPort==next.Port))
                throw new ArgumentException("HTTPS 端口须为 1～65535，且不能与 HTTP 端口重复。");
            unownedCert=enableTls?await Task.Run(()=>WebTls.Open(next.CertificateCipher,next.HttpsHost)):null;

            bool needNewTls=enableTls && (previousTls==null || previousTls.Port!=next.HttpsPort || previousTls.Loopback!=next.LoopbackOnly);
            bool needNewHttp=next.Enabled && (old==null || old.Port!=next.Port || old.Loopback!=next.LoopbackOnly);

            // Rebinding the same port between 0.0.0.0 and 127.0.0.1 conflicts on Windows; stop old listener first.
            if(needNewTls && previousTls!=null && previousTls.Port==next.HttpsPort)
            {
                httpsServer=null;
                await previousTls.DisposeAsync();
                previousTls=null;
            }
            if(needNewHttp && old!=null && old.Port==next.Port)
            {
                webServer=null;
                await old.DisposeAsync();
                old=null;
            }
            if(needNewTls && old!=null && old.Port==next.HttpsPort && (!next.Enabled || next.Port!=old.Port))
            {
                webServer=null;
                await old.DisposeAsync();
                old=null;
            }
            if(needNewHttp && previousTls!=null && previousTls.Port==next.Port && (!enableTls || next.HttpsPort!=previousTls.Port))
            {
                httpsServer=null;
                await previousTls.DisposeAsync();
                previousTls=null;
            }

            if(needNewTls){
                secure=new PanelServer(next,WebDispatch,loopback:next.LoopbackOnly,certificate:unownedCert);
                unownedCert=null;
                await secure.StartAsync();
            }
            if(needNewHttp){
                candidate=new PanelServer(next,WebDispatch,loopback:next.LoopbackOnly);
                await candidate.StartAsync();
            }
            try{
                bool openFirewall=next.Enabled && !next.LoopbackOnly;
                SetFirewall(openFirewall?next.Port:0,openFirewall && enableTls?next.HttpsPort:0,openFirewall && next.AllowPublicFirewall);
                if(save)next.Save(Root);
            }catch{
                try{SetFirewall(old is {Loopback:false}?old.Port:0,previousTls is {Loopback:false}?previousTls.Port:0,previousAllowPublic);}catch{}
                throw;
            }
            if(next.Enabled && candidate==null)old!.Rotate(next);
            webServer=next.Enabled?candidate??old:null;
            if(enableTls && secure==null)
            {
                var rotatedCert=unownedCert;
                unownedCert=null;
                try{previousTls!.Rotate(next,rotatedCert);}
                catch{rotatedCert?.Dispose();throw;}
            }
            httpsServer=enableTls?secure??previousTls:null;
            webAllowPublic=next.Enabled && !next.LoopbackOnly && next.AllowPublicFirewall;
            candidate=secure=null;
            webError="";
            if(previousTls!=null && previousTls!=httpsServer)await previousTls.DisposeAsync();
            if(old!=null && old!=webServer)await old.DisposeAsync();
        }
        finally
        {
            webChanging=false;
            unownedCert?.Dispose();
            if(candidate!=null)await candidate.DisposeAsync();
            if(secure!=null)await secure.DisposeAsync();
        }
    }
    internal async Task<WebDisposeResult> DisposeWebServersAsync()
    {
        var http = Interlocked.Exchange(ref webServer, null);
        var https = Interlocked.Exchange(ref httpsServer, null);
        var res = await ExitFlowCoordinator.DisposeServersWithBudgetAsync(http, https, TimeSpan.FromMilliseconds(1500));
        if (http != null || https != null)
            App.ReportEvent(new LogEvent(res.TimedOut ? "WARN" : "INFO", $"[退出] Web 服务释放耗时={res.ElapsedMs}ms，timedOut={res.TimedOut}"));
        else
            App.ReportEvent(new LogEvent("INFO", $"[退出] Web 服务释放耗时={res.ElapsedMs}ms，timedOut={res.TimedOut}（无活动监听）"));
        if (!string.IsNullOrWhiteSpace(res.Error))
            App.CrashLog("Web 服务退出释放", new InvalidOperationException(res.Error));
        return res;
    }
    private void ShowWeb()
    {
        SetGlobalNavSelected(GlobalWebItem);
        GlobalFrame.Visibility=BotFrame.Visibility=Visibility.Collapsed;
        WebViewHost.Visibility=Visibility.Visible;
        WebBody.Children.Clear();
        try
        {
            var cfg=WebConfig.Load(Root);
            var toggle=new ToggleSwitch{Header="启用 Web 控制",IsOn=cfg.Enabled,OnContent="开启",OffContent="关闭"};
            var port=Number("HTTP 端口",1,65535,cfg.Port);
            var loopbackOnly=new ToggleSwitch{Header="仅本机回环监听（127.0.0.1）",IsOn=cfg.LoopbackOnly,OnContent="开启",OffContent="关闭"};
            var trustProxy=new ToggleSwitch{Header="信任本机反代 X-Forwarded-For",IsOn=cfg.TrustLoopbackProxy,OnContent="开启",OffContent="关闭"};
            var allowPublic=new ToggleSwitch{Header="允许公用网络防火墙入站",IsOn=cfg.AllowPublicFirewall,OnContent="开启",OffContent="关闭",IsEnabled=!cfg.LoopbackOnly};
            loopbackOnly.Toggled+=(_,_)=>allowPublic.IsEnabled=!loopbackOnly.IsOn;
            var proxies=new TextBox{Header="反向代理 · 可信外部地址（可选，每行一个）",
                Text=cfg.ProxyOrigins??"",AcceptsReturn=true,MinHeight=74,MaxHeight=150,MaxLength=6500,
                PlaceholderText="https://example.com:8443",TextWrapping=TextWrapping.Wrap,IsSpellCheckEnabled=false};
            var pass=new PasswordBox{Header="访问密码 · 12～100 个字符",Password=cfg.Cipher==""?WebConfig.NewPassword():cfg.Password(),MaxLength=100,PasswordRevealMode=PasswordRevealMode.Hidden};
            var reveal=Btn("显示密码",()=>{});
            reveal.Click+=(_,_)=>{
                bool hidden=pass.PasswordRevealMode==PasswordRevealMode.Hidden;
                pass.PasswordRevealMode=hidden?PasswordRevealMode.Visible:PasswordRevealMode.Hidden;
                reveal.Content=hidden?"隐藏密码":"显示密码";
            };
            var https=new ToggleSwitch{Header="独立 HTTPS 监听",IsOn=cfg.HttpsEnabled,OnContent="开启",OffContent="关闭"};
            var tlsPort=Number("HTTPS 端口",1,65535,cfg.HttpsPort);
            var domain=new TextBox{Header="证书对应的实际域名",Text=cfg.HttpsHost,PlaceholderText="例如 web.example.com",IsSpellCheckEnabled=false};
            var crt=new TextBox{Header="证书链文件（.crt / .pem）",PlaceholderText="选择或填写完整证书链路径"};
            var keyPath=new TextBox{Header="私钥文件（.key / .pem）",PlaceholderText="选择或填写配套私钥路径"};
            var certInfo=Txt(cfg.CertificateCipher==""?"尚未导入证书":"已加密保存证书 · "+cfg.HttpsHost);
            var clearCert=new CheckBox{Content="应用时移除已保存的证书和私钥"};
            var feedback=Txt(webError);
            Button Browse(TextBox target,string extension){
                var button=new Button{Content="浏览…",VerticalAlignment=VerticalAlignment.Bottom,Style=(Style)Application.Current.Resources["AppSecondaryButtonStyle"]};
                button.Click+=async(_,_)=>{
                    try{
                        var picker=new Microsoft.Windows.Storage.Pickers.FileOpenPicker(AppWindow.Id);
                        picker.FileTypeFilter.Add(extension);picker.FileTypeFilter.Add(".pem");
                        var picked=await picker.PickSingleFileAsync();
                        if(picked!=null){target.Text=picked.Path;clearCert.IsChecked=false;}
                    }catch{certInfo.Text="文件选择器不可用，请直接粘贴文件路径。";}
                };
                return button;
            }
            Grid PathRow(TextBox field,string extension){
                var grid=new Grid{ColumnSpacing=8};
                grid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
                grid.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
                var browse=Browse(field,extension);Grid.SetColumn(browse,1);
                grid.Children.Add(field);grid.Children.Add(browse);return grid;
            }
            async Task<(string encrypted,string host)> PrepareCertificate(bool inspect){
                var file=crt.Text.Trim().Trim('"');var key=keyPath.Text.Trim().Trim('"');
                var name=domain.Text.Trim();var savedCert=cfg.CertificateCipher;
                if(clearCert.IsChecked==true){
                    if(https.IsOn || inspect || file!="" || key!="")throw new ArgumentException("移除前请关闭独立 HTTPS 并清空文件路径。");
                    return ("","");
                }
                bool importing=file!="" || key!="";
                if(!importing && !inspect && !https.IsOn)return (savedCert,cfg.HttpsHost);
                var encrypted=importing?await Task.Run(()=>WebTls.Import(file,key)):savedCert;
                using var details=await Task.Run(()=>WebTls.Open(encrypted,name));
                certInfo.Text=details.Summary+(importing?"\n验证通过，应用设置后保存。":"");
                domain.Text=details.Host;
                return (encrypted,details.Host);
            }
            var verify=new Button{Content="检查证书和私钥",Style=(Style)Application.Current.Resources["AppSecondaryButtonStyle"]};
            verify.Click+=async(_,_)=>{
                verify.IsEnabled=false;
                try{await PrepareCertificate(true);}
                catch(ArgumentException e){certInfo.Text=e.Message;}
                catch{certInfo.Text="证书验证失败，请检查格式和域名。";}
                finally{verify.IsEnabled=true;}
            };
            if(cfg.CertificateCipher!=""){
                try{using var preview=WebTls.Open(cfg.CertificateCipher,cfg.HttpsHost);certInfo.Text=preview.Summary;}
                catch{certInfo.Text="证书已过期或不可用，请重新导入。";}
            }
            var copy=Btn("复制生效密码",()=>{
                var saved=WebConfig.Load(Root);
                if(!saved.Enabled || webServer==null){feedback.Text="请先开启 Web 控制并应用设置。";return;}
                var data=new DataPackage();
                data.SetText(saved.Password());
                var options=new ClipboardContentOptions{IsAllowedInHistory=false,IsRoamable=false};
                bool ok=Clipboard.SetContentWithOptions(data,options);
                feedback.Text=!ok?"剪贴板暂不可用，请重试。":pass.Password==saved.Password()?"已复制当前生效的密码。":"已复制当前生效的密码。输入框中的修改尚未应用。";
            });
            pass.PasswordChanged+=(_,_)=>{
                feedback.Text=pass.Password==cfg.Password()?"":"密码已编辑。点击「应用 Web 设置」后，新密码才会生效。";
            };
            var address=Txt("");address.IsTextSelectionEnabled=true;
            void Info(){
                if(webServer==null){address.Text="当前未监听";return;}
                var urls=new List<string>();
                if(!webServer.Loopback){
                    urls.AddRange(NetworkInterface.GetAllNetworkInterfaces().Where(n=>n.OperationalStatus==OperationalStatus.Up)
                        .SelectMany(n=>n.GetIPProperties().UnicastAddresses).Select(n=>n.Address)
                        .Where(ip=>ip.AddressFamily==AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip)).Distinct()
                        .Select(ip=>$"http://{ip}:{webServer.Port}/"));
                }
                urls.Add($"http://127.0.0.1:{webServer.Port}/");
                if(httpsServer?.HttpsAddress is {} url)urls.Add(url);
                urls.AddRange((cfg.ProxyOrigins??"").Split('\n',StringSplitOptions.RemoveEmptyEntries));
                address.Text=string.Join("\n",urls);
            }
            Info();
            var apply=new Button{Content="应用 Web 设置",Style=(Style)Application.Current.Resources["AppPrimaryButtonStyle"]};
            apply.Click+=async(_,_)=>{
                WebBody.IsHitTestVisible=false;apply.IsEnabled=copy.IsEnabled=false;
                try{
                    if(!double.IsInteger(port.Value))throw new ArgumentException("端口须为整数");
                    var allowed=WebConfig.NormalizeOrigins(proxies.Text);
                    if(!double.IsInteger(tlsPort.Value)||tlsPort.Value==port.Value && https.IsOn)
                        throw new ArgumentException("请填写与 HTTP 不同的 HTTPS 端口。");
                    var pair=await PrepareCertificate(false);
                    var next=(toggle.IsOn?WebConfig.Create(true,checked((int)port.Value),pass.Password):cfg with {Enabled=false}) with {
                        ProxyOrigins=allowed,HttpsEnabled=https.IsOn,HttpsPort=checked((int)tlsPort.Value),
                        CertificateCipher=pair.encrypted,HttpsHost=pair.host,
                        LoopbackOnly=loopbackOnly.IsOn,TrustLoopbackProxy=trustProxy.IsOn,AllowPublicFirewall=allowPublic.IsOn};
                    await ConfigureWeb(next,true);
                    cfg=next;port.Value=cfg.Port;proxies.Text=cfg.ProxyOrigins;
                    loopbackOnly.IsOn=cfg.LoopbackOnly;trustProxy.IsOn=cfg.TrustLoopbackProxy;
                    allowPublic.IsOn=cfg.AllowPublicFirewall;allowPublic.IsEnabled=!cfg.LoopbackOnly;
                    crt.Text=keyPath.Text="";clearCert.IsChecked=false;domain.Text=cfg.HttpsHost;
                    certInfo.Text=cfg.CertificateCipher==""?"尚未导入证书":certInfo.Text.Replace("验证通过，应用设置后保存。","已加密保存。");
                    pass.Password=cfg.Cipher==""?WebConfig.NewPassword():cfg.Password();
                    pass.PasswordRevealMode=PasswordRevealMode.Hidden;reveal.Content="显示密码";
                    feedback.Text=next.Enabled?"设置已生效，请使用下方地址访问。":"Web 控制已关闭。";
                }catch(ArgumentException e){feedback.Text=e.Message;}
                catch(Exception e){feedback.Text="应用失败，请检查端口是否被占用及防火墙权限。";App.CrashLog("Web 设置",e);}
                finally{Info();WebBody.IsHitTestVisible=true;apply.IsEnabled=copy.IsEnabled=true;}
            };
            AddCard(WebBody,"Web 控制",Txt("本机使用 HTTP 监听。默认仅回环监听（127.0.0.1），供本机 frpc 等反向代理转发；外网请通过具有可信 HTTPS 证书的反向代理访问，使用独立的随机密码。"),
                Row(toggle,port),
                Row(loopbackOnly,trustProxy),
                Txt("「信任本机反代 X-Forwarded-For」仅在使用 Sakura Frp HTTP(S) 隧道、Nginx、Caddy 等会追加客户端 IP 的本机反代时开启；若使用纯 TCP 透传隧道请关闭。"),
                allowPublic,
                Txt("关闭仅回环监听后，防火墙默认仅对域和专用网络（Domain + Private）开放入站；仅在确需公用网络直连时再开启此项。"),
                pass,Row(reveal,copy,Btn("生成随机密码",()=>pass.Password=WebConfig.NewPassword())),proxies,
                Txt("填写浏览器地址栏的协议、域名和端口。无需填写路径。清空后应用可取消额外信任。"));
            AddCard(WebBody,"手动导入 HTTPS 证书",Txt("使用 Sakura Frp 自动 HTTPS 时通常无需导入。这里的证书仅用于助手独立 HTTPS 端口，原 HTTP 端口仍保留。"),
                Row(https,tlsPort),domain,PathRow(crt,".crt"),PathRow(keyPath,".key"),verify,certInfo,
                Txt("应用后使用当前 Windows 账号加密保存，不依赖原文件。手动证书到期前请重新导入。"),clearCert);
            AddCard(WebBody,"保存并应用",feedback,apply);
            AddCard(WebBody,"浏览器访问地址",address,Txt("手机或电脑打开对应地址，输入访问密码。助手退出后控制页不可用。"));
        }
        catch(Exception e){WebBody.Children.Add(Txt("Web 设置读取失败 "+e.GetType().Name));}
    }
}
