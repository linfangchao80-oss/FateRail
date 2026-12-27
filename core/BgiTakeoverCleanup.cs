namespace GenshinMulti;

/// <summary>
/// BGI 接管失败清理判定纯逻辑（rumi 2026-12-10 第 7 项：接管失败只清本轮启动的 BetterGI）。
/// 仅做布尔组合，无 IO/进程/窗口副作用，可安全单测。
/// internal + InternalsVisibleTo(GenshinMulti.CoreTests)：公共面（公共 API/配置）不变。
/// </summary>
internal static class BgiTakeoverCleanup
{
    /// <summary>
    /// WaitForInWorldViaBetterGiAsync 接管失败（返回 false）后，是否要对该 BetterGI 做收尾清理：
    ///   · 只有「本轮接管已实际尝试/启动」且「尝试启动前没有任何 BetterGI 进程在跑」才清理——
    ///     那一定是本轮拉起来的实例；
    ///   · 接管前就有的 BetterGI（BGI 单实例，Start-Process 只会触发既有实例执行一条龙）
    ///     是用户自己的，失败收尾绝不能擅关；
    ///   · 未尝试启动（BetterGI.exe 不存在等）不清理。
    /// 成功接管路径不清理（第 6 步复用同一 BGI）；取消路径由上层取消收尾统一清理，不经本判定；
    /// credExpired / identityMismatch 等明确不启动 BGI 的分支根本不进接管，更不会走到这里。
    /// </summary>
    /// <param name="startAttempted">本轮接管是否已实际尝试启动 BetterGI。</param>
    /// <param name="bgiWasRunningBefore">尝试启动前是否已有 BetterGI 进程在运行。</param>
    internal static bool ShouldCleanupAfterFailedTakeover(bool startAttempted, bool bgiWasRunningBefore)
        => startAttempted && !bgiWasRunningBefore;
}
