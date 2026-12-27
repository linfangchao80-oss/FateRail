namespace GenshinMulti;

/// <summary>
/// 登录身份判定纯逻辑（rumi 2026-12-10 第 3 项：UID 明确不符禁止 BGI 接管）。
/// 仅做字符串比较，无 IO/进程/窗口/注册表副作用，可安全单测。
/// internal + InternalsVisibleTo(GenshinMulti.CoreTests)：公共面（公共 API/配置）不变。
/// </summary>
internal static class LoginIdentity
{
    /// <summary>
    /// 「UID 明确不符」判定：自动登录结果已到 InWorld、实际 FinalUid 非空、目标 targetUid 非空，
    /// 且两者不同 → 属于登录身份校验失败，应直接 failed 并优雅退出游戏，禁止 BGI 接管。
    /// 精确原则（勿扩大）：
    ///   · 判据只看 Stage + FinalUid，不看 Message 中文文案；
    ///   · FinalUid 为空属于「UID 未知」（例如超时收尾读不到注册表），不算明确错号，
    ///     是否接管维持既有语义；
    ///   · Stage 非 InWorld（LoginForm 凭证失效 / 卡在开门页等）不判身份错号，走各自原路径。
    /// </summary>
    /// <param name="stage">Start-GenshinAutoEnter 返回的 Stage。</param>
    /// <param name="finalUid">Start-GenshinAutoEnter 返回的 FinalUid（实际读到的 UID）。</param>
    /// <param name="targetUid">目标账号 UID（acct.Uid）。</param>
    internal static bool IsExplicitUidMismatch(string? stage, string? finalUid, string? targetUid)
        => string.Equals(stage, "InWorld", StringComparison.OrdinalIgnoreCase)
           && !string.IsNullOrEmpty(finalUid)
           && !string.IsNullOrEmpty(targetUid)
           && !string.Equals(finalUid, targetUid, StringComparison.Ordinal);
}
