using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GenshinMulti;

/// <summary>
/// QQ 机器人 AppSecret（ClientSecret）的安全存储（阶段D）：
/// 用 DPAPI <see cref="DataProtectionScope.CurrentUser"/> 加密后落盘
/// &lt;工程根&gt;\out\secrets\qq-clientsecret.bin——同机同 Windows 用户可解，
/// 跨机 / 跨用户 / 换凭证均不可解（与 lib\GenshinCred.psm1 的 .lkcred 快照同一安全语义）。
///
/// 设计要点：
/// ① 密钥明文绝不进 app-settings.json、绝不进日志、绝不进异常消息；
/// ② 固定非敏感 entropy（程序集标识串）防「跨应用串解」（其它程序拿同一个 DPAPI
///    密文直接 Unprotect 会失败），entropy 本身不含任何秘密；
/// ③ 原子写：先写临时文件再覆盖移动，杜绝半截文件；
/// ④ 容错：LoadQqSecret 对「不存在 / 损坏 / 跨用户解密失败」一律返回 null，绝不抛异常；
/// ⑤ 迁移（MigrateFromPlaintext）带「写入→回读校验」闭环，校验通过才清内存明文，
///    失败保留明文并给出原因，绝不丢数据。
/// </summary>
public static class SecretStore
{
    /// <summary>DPAPI entropy：固定非敏感串（防跨应用串解），不含任何秘密。</summary>
    private static readonly byte[] Entropy =
        Encoding.UTF8.GetBytes("GenshinMulti.Core/QqClientSecret/v1");

    /// <summary>密钥目录 &lt;工程根&gt;\out\secrets。</summary>
    public static string SecretDir(string projectRoot)
        => Path.Combine(projectRoot ?? "", "out", "secrets");

    /// <summary>QQ ClientSecret 密文文件路径。</summary>
    public static string QqSecretPath(string projectRoot)
        => Path.Combine(SecretDir(projectRoot), "qq-clientsecret.bin");

    // ── 基本读写 ─────────────────────────────────────────────────────

    /// <summary>
    /// 把 Secret 用 DPAPI(CurrentUser) 加密写入安全存储（目录自动创建，原子写）。
    /// 调用方保证 <paramref name="secret"/> 非空；空值是编程错误，直接抛。
    /// 磁盘异常向上抛（迁移入口 <see cref="MigrateFromPlaintext"/> 会兜住并回报原因）。
    /// </summary>
    public static void SaveQqSecret(string projectRoot, string secret)
    {
        if (string.IsNullOrEmpty(secret))
            throw new ArgumentException("Secret 不能为空（清空应调用 DeleteQqSecret）", nameof(secret));

        var dir = SecretDir(projectRoot);
        Directory.CreateDirectory(dir);

        var path = QqSecretPath(projectRoot);
        var cipher = ProtectedData.Protect(
            Encoding.UTF8.GetBytes(secret), Entropy, DataProtectionScope.CurrentUser);

        // 原子写：临时文件 → 覆盖移动；失败时清掉临时文件，不留半截。
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(tmp, cipher);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 清理失败忽略 */ }
            throw;
        }
    }

    /// <summary>
    /// 读出并解密 Secret。不存在 / 空文件 / 损坏 / 跨用户解密失败一律返回 null，
    /// 绝不抛异常、绝不打印明文。
    /// </summary>
    public static string? LoadQqSecret(string projectRoot)
    {
        try
        {
            var path = QqSecretPath(projectRoot);
            if (!File.Exists(path)) return null;

            var cipher = File.ReadAllBytes(path);
            if (cipher.Length == 0) return null;

            var plain = ProtectedData.Unprotect(cipher, Entropy, DataProtectionScope.CurrentUser);
            var s = Encoding.UTF8.GetString(plain);
            return string.IsNullOrEmpty(s) ? null : s;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>删除安全存储里的密钥文件（不存在时幂等）。返回删除后是否确实不存在。</summary>
    public static bool DeleteQqSecret(string projectRoot)
    {
        try
        {
            var path = QqSecretPath(projectRoot);
            if (File.Exists(path)) File.Delete(path);
            return !File.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>安全存储里是否确有可解密的密钥（UI 状态判定用）。</summary>
    public static bool HasQqSecret(string projectRoot)
        => LoadQqSecret(projectRoot) is not null;

    // ── 迁移 / 补全 ──────────────────────────────────────────────────

    /// <summary>
    /// 老配置明文迁移：若 <paramref name="qq"/>.ClientSecret 非空（app-settings.json 老明文），
    /// 加密写入安全存储 → 回读校验解密值与原明文一致 → 校验成功才把内存对象的明文置空。
    /// 失败（写不进 / 回读不一致）时保留明文并返回原因，绝不丢数据。
    /// 无明文时是安全 no-op。本方法不碰 app-settings.json，何时落盘由调用方决定。
    /// </summary>
    public static (bool Ok, string? Error) MigrateFromPlaintext(string projectRoot, QqNotifySettings qq)
    {
        if (qq is null) return (true, null);

        var secret = qq.ClientSecret;
        if (string.IsNullOrWhiteSpace(secret)) return (true, null);

        try
        {
            SaveQqSecret(projectRoot, secret);

            // 回读校验：写进去的必须能原样解回来，才允许把明文从内存对象去掉
            var back = LoadQqSecret(projectRoot);
            if (back is not null && string.Equals(back, secret, StringComparison.Ordinal))
            {
                qq.ClientSecret = "";
                return (true, null);
            }

            return (false, "密钥已写入安全存储但回读校验不一致（明文已保留在内存/输入框，未丢数据），请重试");
        }
        catch (Exception ex)
        {
            // ex.Message 只可能是磁盘/DPAPI 系统错误文本，不含密钥内容
            return (false, $"写入安全存储失败：{ex.Message}（明文已保留在内存/输入框，未丢数据）");
        }
    }

    /// <summary>
    /// 发送 / 测试前补全：返回克隆——字段里没有 Secret 但安全存储里有时，
    /// 从安全存储解密补进克隆的 ClientSecret；字段非空则以字段为准（不覆盖）。
    /// 原对象不改动（app-settings.json 的 QqNotify 段保持无明文）。
    /// </summary>
    public static QqNotifySettings Resolve(string projectRoot, QqNotifySettings qq)
    {
        var clone = (qq ?? new QqNotifySettings()).Clone();
        if (string.IsNullOrWhiteSpace(clone.ClientSecret))
        {
            var stored = LoadQqSecret(projectRoot);
            if (!string.IsNullOrEmpty(stored)) clone.ClientSecret = stored;
        }
        return clone;
    }
}
