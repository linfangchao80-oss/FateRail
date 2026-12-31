namespace GenshinMulti;

/// <summary>
/// 凭证快照名规则纯逻辑（2026-12-10 第 4 项：WinUI3 快照名合法性与跨账号唯一性）。
/// 合法性契约与 lib/GenshinCred.psm1 New-GenshinCredSnapshot -Name 的
/// [ValidatePattern('^[A-Za-z0-9_.-]+$')]（GenshinCred.psm1 第 707 行）逐字符一致：
/// 只允许 ASCII 字母、数字、点、下划线、短横线，至少 1 个字符——不放宽也不收紧 PS 侧正则。
/// 仅字符串比较，无 IO/进程/窗口副作用，可安全单测。
/// internal + InternalsVisibleTo(GenshinMulti.CoreTests / GenshinMulti.App)：
/// UI（AccountEditDialog / AccountMgmt / AccountsPage）与测试共用同一份规则，公共面不变。
/// </summary>
internal static class SnapshotNameRules
{
    /// <summary>合法字符集的统一提示用语（错误文案与 lib 契约一致）。</summary>
    internal const string AllowedCharsHint = "字母、数字、点、下划线、短横线";

    /// <summary>
    /// 快照名是否合法：等价正则 ^[A-Za-z0-9_.-]+$（ASCII 字母数字 + '_' '.' '-'，≥1 字符）。
    /// null / 空串 / 含中文、空格、路径分隔符、全角字符等一律 false。
    /// </summary>
    internal static bool IsValid(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        foreach (var c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '_' && c != '.' && c != '-') return false;
        }
        return true;
    }

    /// <summary>
    /// 新增账号快照名留空时的默认值（id、uid 非空与 uid 纯数字由调用方先行校验）：
    /// 「{id}_{uid}」本身合法就保持旧默认（如 A_103654271），避免无必要变化；
    /// 否则（中文代号等）用稳定 ASCII 内部名「account_{uid}」——不随机、不转拼音、不改显示代号。
    /// 返回值仍需调用方过 <see cref="IsValid"/> 与 <see cref="FindDuplicate"/>：
    /// account_{uid} 与既有账号冲突时不静默加后缀，由唯一性校验提示用户手填合法唯一名称。
    /// </summary>
    internal static string DefaultFor(string id, string uid)
    {
        var legacy = $"{id}_{uid}";
        return IsValid(legacy) ? legacy : $"account_{uid}";
    }

    /// <summary>
    /// 跨账号唯一性查找：返回第一个「快照名与 candidate 相同」的其它账号（排除 excludeId），
    /// 无冲突返回 null。快照名比较用 OrdinalIgnoreCase——快照落盘为 Windows 文件名
    /// out\creds\&lt;快照&gt;.lkcred，NTFS 不区分大小写，仅大小写不同的「两个名字」会指向同一个文件，
    /// 续期/捕获（New-GenshinCredSnapshot -Force）会互相覆盖凭证文件，故视为同一快照名。
    /// excludeId 按 Ordinal 比较（与代号主键既有查重口径一致）；更新自身（含仅大小写变化）不算冲突。
    /// </summary>
    internal static AccountConfig? FindDuplicate(
        IEnumerable<AccountConfig> accounts, string? candidate, string? excludeId)
    {
        if (accounts is null || candidate is null) return null;
        foreach (var a in accounts)
        {
            if (string.Equals(a.Id, excludeId, StringComparison.Ordinal)) continue;
            if (string.Equals(a.Snapshot, candidate, StringComparison.OrdinalIgnoreCase)) return a;
        }
        return null;
    }
}
