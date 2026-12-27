using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Dual.Web;

public sealed class WebTls:IDisposable
{
    public SslStreamCertificateContext Context { get; }
    public string Summary { get; }
    public string Host { get; }
    private X509Certificate2Collection? certs;
    private int disposed;

    private WebTls(X509Certificate2Collection bundle,string host)
    {
        try
        {
            var leaf=bundle.Cast<X509Certificate2>().Single(x=>x.HasPrivateKey);
            if(DateTime.Now<leaf.NotBefore || DateTime.Now>=leaf.NotAfter)
                throw new ArgumentException("证书尚未生效或已过期，请核对系统时间并选择有效证书。");
            if(leaf.Extensions.OfType<X509BasicConstraintsExtension>().Any(e=>e.CertificateAuthority))
                throw new ArgumentException("请选择网站证书，不能使用 CA 证书。");
            foreach(var eku in leaf.Extensions.OfType<X509EnhancedKeyUsageExtension>())
                if(!eku.EnhancedKeyUsages.Cast<Oid>().Any(o=>o.Value is "1.3.6.1.5.5.7.3.1" or "2.5.29.37.0"))
                    throw new ArgumentException("证书用途不包含 TLS 服务器身份验证。");
            var san=leaf.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault();
            var names=san?.EnumerateDnsNames().ToList()??new();
            Host=host.Trim().ToLowerInvariant();
            if(Host=="")Host=names.FirstOrDefault(x=>!x.Contains('*'))??"";
            if(Uri.CheckHostName(Host)!=UriHostNameType.Dns || Host.Contains('*') || !leaf.MatchesHostname(Host,true,false))
                throw new ArgumentException("请填写证书覆盖的实际域名，不含协议、通配符、端口或路径。");
            var extras=new X509Certificate2Collection();
            foreach(var cert in bundle)
                if(!cert.HasPrivateKey && cert.Thumbprint!=leaf.Thumbprint)extras.Add(cert);
            Context=SslStreamCertificateContext.Create(leaf,extras,offline:true);
            Summary="适用域名："+string.Join("、",names.Take(6))+$"\n到期时间：{leaf.NotAfter:yyyy-MM-dd HH:mm} · 附带证书 {extras.Count} 张";
            certs=bundle;
        }
        catch
        {
            DisposeCollection(bundle);
            throw;
        }
    }

    private static void DisposeCollection(X509Certificate2Collection? collection)
    {
        if(collection==null)return;
        foreach(var c in collection)
        {
            try{c.Dispose();}catch{}
        }
        collection.Clear();
    }

    public void Dispose()
    {
        if(Interlocked.Exchange(ref disposed,1)!=0)return;
        var owned=Interlocked.Exchange(ref certs,null);
        DisposeCollection(owned);
    }

    public static WebTls Open(string encrypted,string host)
    {
        if(string.IsNullOrWhiteSpace(encrypted))throw new ArgumentException("请先选择证书链和配套的私钥文件。");
        byte[]? bytes=null;
        try{
            bytes=ProtectedData.Unprotect(Convert.FromBase64String(encrypted),null,DataProtectionScope.CurrentUser);
            var bundle=X509CertificateLoader.LoadPkcs12Collection(bytes,"",X509KeyStorageFlags.DefaultKeySet);
            return new WebTls(bundle,host);
        }catch(ArgumentException){throw;}
        catch(Exception){throw new ArgumentException("无法读取本机证书，请用当前 Windows 账号重新导入。");}
        finally{if(bytes!=null)CryptographicOperations.ZeroMemory(bytes);}
    }

    public static string Import(string crt,string key)
    {
        if(string.IsNullOrWhiteSpace(crt)||string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("证书和私钥需要成对选择。");
        byte[]? bytes=null;
        var bundle=new X509Certificate2Collection();
        try{
            if(new FileInfo(crt).Length>1024*1024 || new FileInfo(key).Length>128*1024)
                throw new ArgumentException("证书或私钥文件过大，请核对所选文件。");
            var chain=File.ReadAllText(crt);
            using var leaf=X509Certificate2.CreateFromPem(chain,File.ReadAllText(key));
            bundle.ImportFromPem(chain);
            if(bundle.Count>0)
            {
                var first=bundle[0];
                bundle.RemoveAt(0);
                first.Dispose();
            }
            bundle.Add(leaf);
            bytes=bundle.Export(X509ContentType.Pkcs12,"")??throw new CryptographicException();
            return Convert.ToBase64String(ProtectedData.Protect(bytes,null,DataProtectionScope.CurrentUser));
        }catch(Exception){throw new ArgumentException("证书或私钥导入失败。请核对文件可读、证书链首张为网站证书、私钥为匹配的未加密 PEM 格式。");}
        finally{
            if(bytes!=null)CryptographicOperations.ZeroMemory(bytes);
            DisposeCollection(bundle);
        }
    }
}
