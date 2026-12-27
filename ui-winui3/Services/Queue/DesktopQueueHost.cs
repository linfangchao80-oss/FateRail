using System;
using System.Threading;
using System.Threading.Tasks;

namespace GenshinMulti.App.Services;

/// <summary>
/// IQueueRuntimeHost 的 WinUI 3 桌面宿主桥接实现：
/// 隔离凭证库设备解锁预检、跨进程文件锁、日志/Web 轨迹、QQ 推送与电源倒计时。
/// </summary>
internal sealed class DesktopQueueHost : IQueueRuntimeHost
{
    private readonly Func<bool, bool> _canStartNewQueue;
    private readonly Func<CancellationToken, Task> _prepareUiAsync;
    private readonly Action<string, string, bool> _reportWebTrace;
    private readonly Func<string, string> _sanitizeDetail;

    public DesktopQueueHost(
        Func<bool, bool> canStartNewQueue,
        Func<CancellationToken, Task> prepareUiAsync,
        Action<string, string, bool> reportWebTrace,
        Func<string, string> sanitizeDetail)
    {
        _canStartNewQueue = canStartNewQueue ?? throw new ArgumentNullException(nameof(canStartNewQueue));
        _prepareUiAsync = prepareUiAsync ?? throw new ArgumentNullException(nameof(prepareUiAsync));
        _reportWebTrace = reportWebTrace ?? throw new ArgumentNullException(nameof(reportWebTrace));
        _sanitizeDetail = sanitizeDetail ?? throw new ArgumentNullException(nameof(sanitizeDetail));
    }

    public Task EnsureVaultReadyAsync(string projectRoot, CancellationToken ct) =>
        Task.Run(() => Dual.Vault.GameVault.CheckDevice(projectRoot), ct);

    public IDisposable? TryAcquireGameLock(string projectRoot, out string error) =>
        GameGate.Enter(projectRoot, false, out error);

    public bool CanStartNewQueue(bool isScheduled) => _canStartNewQueue(isScheduled);

    public Task PrepareUiForQueueAsync(CancellationToken ct) => _prepareUiAsync(ct);

    public void ReportLog(LogEvent evt) => App.ReportEvent(evt);

    public void ReportWebTrace(string itemKey, string stageText, bool persist = true) =>
        _reportWebTrace(itemKey, stageText, persist);

    public Task NotifyQqAsync(QqNotifyCategory category, string message, CancellationToken ct) =>
        RunHost.Instance.NotifyQqAsync(category, message);

    public async Task RunPostActionCountdownAsync(int afterActionCode, Action<string> reportHint, CancellationToken ct)
    {
        var label = afterActionCode switch
        {
            1 => "退出助手",
            2 => "休眠",
            3 => "关机",
            _ => ""
        };
        for (int i = 60; i > 0; i--)
        {
            reportHint($"{i} 秒后{label}，点停止取消");
            await Task.Delay(1000, ct).ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
    }

    public string SanitizeDetail(string value) => _sanitizeDetail(value);
}
