using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace GenshinMulti;

/// <summary>游戏静态元数据：替代原先散落在编排逻辑中的 WorkItem.Rail 布尔分支。</summary>
public sealed record GameDescriptor(
    string GameId,
    string KeyPrefix,
    string ShortName,
    string ReportTitle,
    string AlertTitle);

/// <summary>多游戏队列触发模式（对齐原 DualQueue.cs 的 normal / failed / force / resume / web 语义）。</summary>
public enum QueueRunMode
{
    Normal,
    RetryFailed,
    Force,
    Resume,
    Web,
    Recovery
}

/// <summary>单号运行期间的中断原因，用于区分全局停止、暂停、跳过与超时。</summary>
public enum GameStopReason
{
    QueueStop,
    Pause,
    Skip,
    Timeout
}

/// <summary>单号执行的结构化结果分类。</summary>
public enum GameOutcomeKind
{
    Succeeded,
    Partial,
    Failed,
    Skipped,
    TimedOut,
    Paused,
    Cancelled,
    FatalAbort,
    LoginExpired
}

/// <summary>单游戏的账号筛选与本轮会话准备请求。</summary>
public sealed record GamePrepareRequest(
    string ProjectRoot,
    QueueRunMode Mode,
    ScheduleSettings? SchedulePlan,
    IReadOnlyList<WorkItem>? ExplicitItems,
    Automation Automation,
    DayRun DayLedger,
    bool IsScheduled,
    bool HasOtherGamesParticipating,
    string? PreferredTaskId,
    bool SkipInterAccountGap = false);

/// <summary>单游戏的准备结果：包含筛选排序后的可执行项与本轮活动会话。</summary>
public sealed record GamePrepareResult(
    bool Participating,
    IReadOnlyList<WorkItem> Items,
    string? TaskId,
    IGameRunSession? Session)
{
    public static GamePrepareResult NotParticipating { get; } =
        new(false, Array.Empty<WorkItem>(), null, null);
}

/// <summary>单号执行请求上下文。</summary>
public sealed record GameRunRequest(
    WorkItem Item,
    int GameOrdinal,
    int QueueIndex,
    int QueueTotal,
    int TimeoutMinutes,
    QueueRunMode Mode,
    bool IsScheduled,
    bool IsRepair,
    bool IsRetry,
    bool IsPauseRestart,
    bool RunBgi,
    string PhaseLabel,
    DateTimeOffset AttemptStartedAt,
    DateTimeOffset? OwnLoginAt,
    DateTimeOffset? InterruptedLoginAt);

/// <summary>单号执行结果（结构化回传，避免上层依赖底层日志或异常文本猜测结果）。</summary>
public sealed record GameRunOutcome(
    GameOutcomeKind Kind,
    string StateText,
    string Detail,
    bool CompletedCleanly = false,
    string? FatalAbortReason = null,
    bool RecordAbortedRowBeforeThrow = false,
    DateTimeOffset? OwnLoginAt = null,
    DateTimeOffset? InterruptedLoginAt = null,
    bool? ExpiryAlertNeeded = null);

/// <summary>单游戏适配器向编排器上报的细粒度实时进度。</summary>
public sealed record GameRunProgress(
    string GameId,
    string ItemKey,
    string HintText,
    string? WebStageText = null,
    bool PersistWebTrace = true,
    string? TimeoutReason = null);

/// <summary>
/// 多游戏执行器抽象（无 UI 依赖）：
/// 新游戏接入只需实现本接口并注册到 MultiGameQueueCoordinator，无需改动核心编排状态机。
/// </summary>
public interface IGameTaskRunner
{
    GameDescriptor Descriptor { get; }

    /// <summary>判断给定 WorkItem.Key 是否归属本游戏。</summary>
    bool OwnsKey(string itemKey) =>
        itemKey.StartsWith(Descriptor.KeyPrefix, StringComparison.Ordinal);

    /// <summary>游戏本体进程或底层任务宿主是否正在运行（用于启动前硬互斥检查）。</summary>
    bool IsGameOrHostBusy();

    /// <summary>游戏附属辅助程序是否正在收尾退出（如星铁三月七小助手；允许等待清场而非立即判错）。</summary>
    bool IsHelperDraining() => false;

    /// <summary>是否存在任何游戏本体、宿主或辅助进程占用（用于暂停排空、跨号清场与残留复核）。</summary>
    bool IsBusyOrResidualRunning() => IsGameOrHostBusy() || IsHelperDraining();

    /// <summary>强制清理本游戏及辅助工具的残留进程（仅在 300s 优雅收尾超时或收尾后仍有残留时调用）。</summary>
    Task ForceKillResidualProcessesAsync(CancellationToken ct = default);

    /// <summary>账号筛选、配置校验、本游戏内排序与本轮会话初始化。</summary>
    Task<GamePrepareResult> PrepareAsync(GamePrepareRequest request, CancellationToken ct);

    /// <summary>供 Web 轨迹、日志和异常文案使用的脱敏账号别名（即使未创建会话也可调用）。</summary>
    string FormatWebAlias(WorkItem item);

    /// <summary>构建单号简报行（供实时异常通知、最终汇总及中止汇总复用）。</summary>
    string FormatBriefLine(string projectRoot, WorkItem item, Outcome row);
}

/// <summary>单个游戏在一次队列运行期间的活动会话（持有本轮配置/面板上下文，finally 释放）。</summary>
public interface IGameRunSession : IAsyncDisposable
{
    GameDescriptor Descriptor { get; }

    /// <summary>旧版完成标记兼容检查（如星铁 scheduled-rail-yyyyMMdd.done），返回非空则标记跳过。</summary>
    string? CheckLegacySkipReason(WorkItem item, DateTime batchDate, bool isScheduled) => null;

    /// <summary>单号启动前防漂移校验（如星铁检查任务选择是否变化）。</summary>
    Task ValidateBeforeAttemptAsync(WorkItem item, CancellationToken ct) => Task.CompletedTask;

    /// <summary>计算同游戏相邻账号间的策略冷却间隔（如原神随机 5~20 分钟；星铁返回 TimeSpan.Zero）。</summary>
    TimeSpan GetInterAccountDelay(string? previousGameId, WorkItem nextItem) => TimeSpan.Zero;

    /// <summary>单号执行入口：委托底层成熟引擎运行单个账号并通过 progress 上报阶段。</summary>
    Task<GameRunOutcome> RunAccountAsync(
        GameRunRequest request,
        IProgress<GameRunProgress> progress,
        CancellationToken ct);

    /// <summary>向底层引擎发送优雅收尾信号（暂停/跳过/超时/停止），绝不直接强杀。</summary>
    Task RequestGracefulStopAsync(GameStopReason reason, CancellationToken ct = default);

    /// <summary>复用会话级缓存（如账号备注表）构建单号简报行。</summary>
    string FormatBriefLine(WorkItem item, Outcome row);
}
