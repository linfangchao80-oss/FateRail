using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace Dual.Vault;

public static class GameVault
{
    public const int MinPasswordLength = 9;
    private sealed record Store(int Version, Guid Id, string Sid, Guid Device, byte[] Salt,
                                  byte[] Recovery, byte[] DeviceBox, byte[] Check);
    private const string Prefix = "DualGameAssistant.v33.";
    private static readonly CngProvider Provider = new("Microsoft Platform Crypto Provider");
    private static string Sid => WindowsIdentity.GetCurrent().User!.Value;
    private static string Folder(string root) => Path.Combine(root,"out","game-vault");
    public static string Location(string root) => Path.Combine(Folder(root),"vault.json");
    private static byte[] Label(Guid id,string purpose) => Encoding.UTF8.GetBytes($"DualVault/1/{id:N}/{purpose}");
    private static CryptographicException Invalid() => new("凭证库校验失败。请检查独立密码、备份或本机授权。");

    private static byte[] Seal(byte[] key,byte[] data,byte[] aad)
    {
        byte[] box=new byte[28+data.Length];
        RandomNumberGenerator.Fill(box.AsSpan(0,12));
        using var aes=new AesGcm(key,16);
        aes.Encrypt(box.AsSpan(0,12),data,box.AsSpan(28),box.AsSpan(12,16),aad);
        return box;
    }
    private static byte[] Open(byte[] key,byte[] box,byte[] aad)
    {
        if(box.Length<28)throw Invalid();
        var plain=new byte[box.Length-28];
        using var aes=new AesGcm(key,16);
        aes.Decrypt(box.AsSpan(0,12),box.AsSpan(28),box.AsSpan(12,16),plain,aad);
        return plain;
    }
    private static byte[] RecoveryKey(string password,byte[] salt)
    {
        if(password.Length is < MinPasswordLength or > 128 || string.IsNullOrWhiteSpace(password))
            throw new ArgumentException("独立密码需要 9 至 128 个字符。");
        return Rfc2898DeriveBytes.Pbkdf2(password,salt,600_000,HashAlgorithmName.SHA256,32);
    }
    private static Store Read(string root)
    {
        var path=Location(root);
        if(!File.Exists(path))throw new InvalidOperationException("请先在全局设置的凭证库中初始化或还原 vault.json。");
        if(new FileInfo(path).Length>16384)throw Invalid();
        var s=JsonSerializer.Deserialize<Store>(File.ReadAllBytes(path))??throw Invalid();
        if(s.Version!=1 || s.Id==Guid.Empty || s.Device==Guid.Empty || s.Salt.Length!=32 ||
            s.Recovery.Length!=60 || s.DeviceBox.Length!=256 || s.Check.Length!=28)throw Invalid();
        return s;
    }
    private static byte[] Checked(Store s,byte[] key)
    {
        try {
            if(key.Length!=32)throw Invalid();
            Open(key,s.Check,Label(s.Id,"check"));
            return key;
        } catch { CryptographicOperations.ZeroMemory(key); throw; }
    }
    private static byte[] WithPassword(Store s,string pass)
    {
        var k=RecoveryKey(pass,s.Salt);
        try { return Checked(s,Open(k,s.Recovery,Label(s.Id,"password"))); }
        finally { CryptographicOperations.ZeroMemory(k); }
    }
    private static byte[] WithDevice(Store s)
    {
        if(s.Sid!=Sid)throw new UnauthorizedAccessException("请使用原 Windows 用户或在凭证库中重新授权。");
        using var key=CngKey.Open(Prefix+s.Device.ToString("N"),Provider,CngKeyOpenOptions.MachineKey|CngKeyOpenOptions.Silent);
        using var rsa=new RSACng(key);
        return Checked(s,rsa.Decrypt(s.DeviceBox,RSAEncryptionPadding.OaepSHA256));
    }
    private static FileStream Lock(string root)
    {
        var folder=new DirectoryInfo(Folder(root));
        using var identity=WindowsIdentity.GetCurrent();
        var acl=new DirectorySecurity();
        acl.SetAccessRuleProtection(true,false);
        foreach(var who in new[]{identity.User!,new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null)})
            acl.AddAccessRule(new FileSystemAccessRule(who,FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
        Directory.CreateDirectory(Path.Combine(root,"out"));
        if(!folder.Exists)folder.Create(acl);
        if((File.GetAttributes(folder.FullName)&FileAttributes.ReparsePoint)!=0)throw Invalid();
        folder.SetAccessControl(acl);
        return File.Open(Path.Combine(folder.FullName,"settings.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
    }
    private static void Commit(string root,Store store,bool create)
    {
        string path=Location(root),temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try {
            using(var f=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                JsonSerializer.Serialize(f,store);
                f.Flush(true);
            }
            File.Move(temp,path,!create);
        } finally { if(File.Exists(temp))File.Delete(temp); }
    }
    private static void Bind(string root,Store s,byte[] master,bool create)
    {
        var id=Guid.NewGuid();
        var options=new CngKeyCreationParameters {
            Provider=Provider,KeyCreationOptions=CngKeyCreationOptions.MachineKey,
            ExportPolicy=CngExportPolicies.None,KeyUsage=CngKeyUsages.Decryption
        };
        options.Parameters.Add(new CngProperty("Length",BitConverter.GetBytes(2048),CngPropertyOptions.None));
        using var device=CngKey.Create(CngAlgorithm.Rsa,Prefix+id.ToString("N"),options);
        try {
            using var rsa=new RSACng(device);
            var next=s with {Sid=Sid,Device=id,DeviceBox=rsa.Encrypt(master,RSAEncryptionPadding.OaepSHA256)};
            CryptographicOperations.ZeroMemory(WithDevice(next));
            Commit(root,next,create);
        } catch { try{device.Delete();}catch{} throw; }
    }
    public static void Initialize(string root,string password)
    {
        using var guard=Lock(root);
        if(File.Exists(Location(root)))throw new InvalidOperationException("凭证库已存在。");
        foreach(var folder in new[]{Path.Combine(root,"out","creds"),Path.Combine(root,"StarRail","out","srcreds")})
            if(Directory.Exists(folder) && Directory.EnumerateFiles(folder,"*.lkcred")
                .Any(f=>File.ReadAllText(f).Contains("vaultPayload",StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("检测到新版快照，请从备份还原原 vault.json。");
        var id=Guid.NewGuid();
        var salt=RandomNumberGenerator.GetBytes(32);
        var k=RecoveryKey(password,salt);
        var master=RandomNumberGenerator.GetBytes(32);
        try {
            var s=new Store(1,id,Sid,Guid.Empty,salt,Seal(k,master,Label(id,"password")),[],
                Seal(master,[],Label(id,"check")));
            CryptographicOperations.ZeroMemory(WithPassword(s,password));
            Bind(root,s,master,true);
        } finally { CryptographicOperations.ZeroMemory(master);CryptographicOperations.ZeroMemory(k); }
    }
    public static void Reauthorize(string root,string password)
    {
        // Authenticate before modifying the device slot. Never overwrite the recovery slot.
        var s=Read(root);
        var master=WithPassword(s,password);
        try {
            using var guard=Lock(root);
            var now=Read(root);
            if(now.Id!=s.Id || !now.Recovery.SequenceEqual(s.Recovery))throw Invalid();
            try {
                CryptographicOperations.ZeroMemory(WithDevice(now));
                return;
            } catch (Exception e) when (e is CryptographicException or UnauthorizedAccessException) {
                Bind(root,now,master,false);
            }
        } finally {CryptographicOperations.ZeroMemory(master);}
    }
    public static void ChangePassword(string root,string current,string next)
    {
        using var guard=Lock(root);
        var s=Read(root);
        var master=WithPassword(s,current);
        try {
            var salt=RandomNumberGenerator.GetBytes(32);
            var k=RecoveryKey(next,salt);
            try {
                var updated=s with {Salt=salt,Recovery=Seal(k,master,Label(s.Id,"password"))};
                CryptographicOperations.ZeroMemory(WithPassword(updated,next));
                Commit(root,updated,false);
            } finally {CryptographicOperations.ZeroMemory(k);}
        } finally {CryptographicOperations.ZeroMemory(master);}
    }
    public static void CheckDevice(string root) => CryptographicOperations.ZeroMemory(WithDevice(Read(root)));
    private static byte[] Transform(string root,string game,string uid,string scope,byte[] input,bool write)
    {
        if(game is not ("genshin-cn" or "starrail-cn") || scope is not ("Identity" or "Full")
           || uid.Any(c=>!char.IsAsciiDigit(c)))throw Invalid();
        var s=Read(root);
        var master=WithDevice(s);
        try {return TransformSnapshot(s.Id,master,game,uid,scope,input,write);}
        finally {CryptographicOperations.ZeroMemory(master);}
    }
    internal static byte[] TransformSnapshot(Guid id,byte[] master,string game,string uid,string scope,byte[] input,bool write)
    {
        var aad=Label(id,$"snapshot/{game}/{uid}/{scope}");
        return write?Seal(master,input,aad):Open(master,input,aad);
    }
    public static byte[] Encrypt(string root,string game,string uid,string scope,byte[] data) =>
        Transform(root,game,uid,scope,data,true);
    public static byte[] Decrypt(string root,string game,string uid,string scope,byte[] box) =>
        Transform(root,game,uid,scope,box,false);
}
