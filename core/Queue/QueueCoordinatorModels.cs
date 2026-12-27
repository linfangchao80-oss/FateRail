using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace GenshinMulti;

/// <summary>多游戏编排器的显式生命周期状态。</summary>
public enum QueueLifecycleState
{
    Idle,
    Preparing,
    Running,
    WaitingGap,
    Pausing,
    Paused,
    Stopping,
    PostActionCountdown
}

/// <summary>发起一次多游戏队列运行的请求参数。</summary>
public sealed record QueueStartRequest(
    string ProjectRoot,
    QueueRunMode Mode,
    ScheduleSettings? SchedulePlan,
    IReadOnlyList<WorkItem>? RequestedItems,
    IReadOnlyList<string> PreferredGamePrefixes,
    string? PreferredStarRailTaskId,
    bool FromWeb,
    bool SkipInterAccountGap = false);

/// <summary>队列执行完成后的返回结果（兼容既有 0/1/2/3 返回码与电源后置动作）。</summary>
public sealed record QueueRunResult(
    int Code,
    string Message,
    int PendingPostActionCode = 0);

/// <summary>暂停/继续/跳过/停止等外部控制指令的响应结果。</summary>
public sealed record QueueControlResult(
    bool Accepted,
    string Message);

/// <summary>
/// 编排器对外暴露的不可变状态快照：
/// 由编排器在短锁内原子替换，UI 与 Web 控制层可任意线程无阻塞读取。
/// </summary>
public sealed record QueueSnapshot(
    QueueLifecycleState State,
    string RunId,
    string Source,
    DateTime BatchDate,
    bool CrossedMidnight,
    DateTime? StartedAt,
    DateTime? AccountStartedAt,
    string ActiveItemKey,
    string ActiveGameId,
    string CurrentBanner,
    string PhaseLabel,
    string StageText,
    string HintText,
    string LastResultMessage,
    int CurrentIndex,
    int TotalCount,
    bool IsPaused,
    bool IsPausing,
    bool IsSkipRequested,
    bool CanPause,
    bool CanSkip,
    bool CanStop,
    IReadOnlyList<WorkItem> ActiveItems)
{
    public static QueueSnapshot CreateInitial() => new(
        State: QueueLifecycleState.Idle,
        RunId: Guid.NewGuid().ToString("N"),
        Source: "",
        BatchDate: DateTime.Today,
        CrossedMidnight: false,
        StartedAt: null,
        AccountStartedAt: null,
        ActiveItemKey: "",
        ActiveGameId: "",
        CurrentBanner: "",
        PhaseLabel: "",
        StageText: "",
        HintText: "",
        LastResultMessage: "",
        CurrentIndex: 0,
        TotalCount: 0,
        IsPaused: false,
        IsPausing: false,
        IsSkipRequested: false,
        CanPause: false,
        CanSkip: false,
        CanStop: false,
        ActiveItems: Array.Empty<WorkItem>());

    public bool IsRunning => State != QueueLifecycleState.Idle;
    public bool IsActive => State is not (QueueLifecycleState.Idle or QueueLifecycleState.Stopping);
    public bool IsStopping => State == QueueLifecycleState.Stopping;
}

/// <summary>
/// 编排器与外部宿主环境（桌面 UI / 凭证库 / 跨进程锁 / QQ 推送 / Web 轨迹）的隔离边界。
/// </summary>
public interface IQueueRuntimeHost
{
    /// <summary>凭证库设备自动解锁预检（桌面端委托 Dual.Vault.GameVault.CheckDevice，不改 vault\）。</summary>
    Task EnsureVaultReadyAsync(string projectRoot, CancellationToken ct);

    /// <summary>短期探测并释放 out\game.lock（绝不在整条队列期间长持，避免阻塞各游戏底层引擎自身加锁）。</summary>
    IDisposable? TryAcquireGameLock(string projectRoot, out string error);

    /// <summary>启动前外部互斥校验（含单游戏任务、定时等待期、桌面管理操作与 _runsInFlight 约束）。</summary>
    bool CanStartNewQueue(bool isScheduled);

    /// <summary>队列启动前准备宿主界面（如关闭全局设置/双游总览页）。</summary>
    Task PrepareUiForQueueAsync(CancellationToken ct);

    /// <summary>上报桌面运行日志事件。</summary>
    void ReportLog(LogEvent evt);

    /// <summary>记录 Web 实时轨迹（支持内存队列 + PanelLogs 落盘，须线程安全）。</summary>
    void ReportWebTrace(string itemKey, string stageText, bool persist = true);

    /// <summary>发送 QQ 推送通知。</summary>
    Task NotifyQqAsync(QqNotifyCategory category, string message, CancellationToken ct);

    /// <summary>队列全部成功后执行电源/退出动作前的可取消倒计时（60 秒）。</summary>
    Task RunPostActionCountdownAsync(int afterActionCode, Action<string> reportHint, CancellationToken ct);

    /// <summary>脱敏详情文本（对齐原 MainWindow.SafeDetail，供异常日志与中止原因使用）。</summary>
    string SanitizeDetail(string value);
}
