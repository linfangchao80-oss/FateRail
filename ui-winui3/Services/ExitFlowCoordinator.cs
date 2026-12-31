using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace GenshinMulti.App.Services;

public enum ExitActiveKind
{
    None,
    DualQueue,
    StarRailStandaloneBatch,
    SingleTask
}

public enum ExitPromptChoice
{
    Cancel,
    StopAndExit,
    DetachBackgroundAndExit
}

public enum ExitOutcomeKind
{
    Cancelled,
    ProceedToClose,
    WaitingTimedOut
}

public sealed record ExitExecutionResult(
    ExitOutcomeKind Kind,
    int StopRequestCount,
    long QueueWaitMs,
    long WebDisposeMs,
    bool WebDisposeTimedOut,
    bool? LedgerActiveAfterWait,
    string StatusMessage);

public sealed record WebDisposeResult(
    long ElapsedMs,
    bool TimedOut,
    string? Error);

public sealed class ExitFlowCoordinator
{
    private readonly object _gate = new();
    private bool _dualStopSent;
    private bool _railStopSent;
    private bool _singleStopSent;
    private int _stopRequestCount;

    public int StopRequestCount
    {
        get
        {
            lock (_gate) return _stopRequestCount;
        }
    }

    public void ResetStopFlags()
    {
        lock (_gate)
        {
            _dualStopSent = false;
            _railStopSent = false;
            _singleStopSent = false;
            _stopRequestCount = 0;
        }
    }

    public static ExitActiveKind DetectActive(
        bool dualQueueRunning,
        bool starRailStandaloneBatchActive,
        bool singleTaskBusy)
    {
        if (dualQueueRunning) return ExitActiveKind.DualQueue;
        if (starRailStandaloneBatchActive) return ExitActiveKind.StarRailStandaloneBatch;
        if (singleTaskBusy) return ExitActiveKind.SingleTask;
        return ExitActiveKind.None;
    }

    public async Task<ExitExecutionResult> HandleDualQueueExitAsync(
        bool confirmed,
        Action requestDualStop,
        Func<TimeSpan, Task<bool>> waitDualIdleAsync,
        Func<bool> isLedgerActive,
        Func<Task<WebDisposeResult>> disposeWebAsync,
        TimeSpan waitTimeout,
        Action<string>? reportWaiting = null)
    {
        if (!confirmed)
        {
            return new ExitExecutionResult(
                ExitOutcomeKind.Cancelled,
                GetStopCount(),
                0,
                0,
                false,
                null,
                "已取消退出。");
        }

        bool shouldSend;
        lock (_gate)
        {
            if (!_dualStopSent)
            {
                _dualStopSent = true;
                _stopRequestCount++;
                shouldSend = true;
            }
            else
            {
                shouldSend = false;
            }
        }

        if (shouldSend)
            requestDualStop();

        var effectiveTimeout = waitTimeout < TimeSpan.Zero ? TimeSpan.Zero : waitTimeout;
        var sw = Stopwatch.StartNew();
        var settled = await waitDualIdleAsync(effectiveTimeout).ConfigureAwait(false);
        sw.Stop();

        bool? ledgerActive;
        try
        {
            ledgerActive = isLedgerActive();
        }
        catch
        {
            ledgerActive = null;
        }

        if (!settled)
        {
            var ledgerText = ledgerActive.HasValue
                ? (ledgerActive.Value ? "仍在激活" : "已清零")
                : "读取失败";
            var msg = $"双游队列安全停止等待超时（{sw.ElapsedMilliseconds}ms），队列尚未空闲（磁盘账本：{ledgerText}）；已保持运行不强杀，请稍候再试或在界面中查看状态。";
            reportWaiting?.Invoke(msg);
            return new ExitExecutionResult(
                ExitOutcomeKind.WaitingTimedOut,
                GetStopCount(),
                sw.ElapsedMilliseconds,
                0,
                false,
                ledgerActive,
                msg);
        }

        if (ledgerActive != false)
        {
            var ledgerText = ledgerActive == true
                ? "磁盘账本仍标记为激活（Active=true）"
                : "无法确认磁盘账本状态（读取失败）";
            var msg = $"双游队列等待已结束，但{ledgerText}，无法确认安全收尾完成；已保持运行不强杀、不强制关闭，请检查运行日志后再试。";
            reportWaiting?.Invoke(msg);
            return new ExitExecutionResult(
                ExitOutcomeKind.WaitingTimedOut,
                GetStopCount(),
                sw.ElapsedMilliseconds,
                0,
                false,
                ledgerActive,
                msg);
        }

        var web = await disposeWebAsync().ConfigureAwait(false);
        var statusMessage = web.TimedOut
            ? $"双游队列已安全停止，Web 服务释放超时（{web.ElapsedMs}ms），继续退出。"
            : $"双游队列已安全停止并完成清理（队列等待 {sw.ElapsedMilliseconds}ms，Web 释放 {web.ElapsedMs}ms）。";
        return new ExitExecutionResult(
            ExitOutcomeKind.ProceedToClose,
            GetStopCount(),
            sw.ElapsedMilliseconds,
            web.ElapsedMs,
            web.TimedOut,
            false,
            statusMessage);
    }

    public async Task<ExitExecutionResult> HandleStarRailStandaloneExitAsync(
        ExitPromptChoice choice,
        Action requestRailStopOnce,
        Func<TimeSpan, Task<bool>> waitRailExitAsync,
        Func<Task<WebDisposeResult>> disposeWebAsync,
        TimeSpan waitTimeout,
        Action<string>? reportWaiting = null)
    {
        if (choice == ExitPromptChoice.Cancel)
        {
            return new ExitExecutionResult(
                ExitOutcomeKind.Cancelled,
                GetStopCount(),
                0,
                0,
                false,
                null,
                "已取消退出。");
        }

        if (choice == ExitPromptChoice.DetachBackgroundAndExit)
        {
            var detachWeb = await disposeWebAsync().ConfigureAwait(false);
            var detachMsg = detachWeb.TimedOut
                ? $"仅关闭界面，星铁独立批跑继续在后台运行（Web 释放超时 {detachWeb.ElapsedMs}ms）。"
                : $"仅关闭界面，星铁独立批跑继续在后台运行（Web 释放 {detachWeb.ElapsedMs}ms）。";
            return new ExitExecutionResult(
                ExitOutcomeKind.ProceedToClose,
                GetStopCount(),
                0,
                detachWeb.ElapsedMs,
                detachWeb.TimedOut,
                null,
                detachMsg);
        }

        if (choice != ExitPromptChoice.StopAndExit)
        {
            return new ExitExecutionResult(
                ExitOutcomeKind.Cancelled,
                GetStopCount(),
                0,
                0,
                false,
                null,
                "已取消退出。");
        }

        bool shouldSend;
        lock (_gate)
        {
            if (!_railStopSent)
            {
                _railStopSent = true;
                _stopRequestCount++;
                shouldSend = true;
            }
            else
            {
                shouldSend = false;
            }
        }

        if (shouldSend)
            requestRailStopOnce();

        var effectiveTimeout = waitTimeout < TimeSpan.Zero ? TimeSpan.Zero : waitTimeout;
        var sw = Stopwatch.StartNew();
        var settled = await waitRailExitAsync(effectiveTimeout).ConfigureAwait(false);
        sw.Stop();

        if (!settled)
        {
            var msg = $"星铁独立批跑安全停止等待超时（{sw.ElapsedMilliseconds}ms），后台批跑尚未结束；已保持运行不强杀、不强制关闭，请查看批跑日志或稍后再试。";
            reportWaiting?.Invoke(msg);
            return new ExitExecutionResult(
                ExitOutcomeKind.WaitingTimedOut,
                GetStopCount(),
                sw.ElapsedMilliseconds,
                0,
                false,
                null,
                msg);
        }

        var web = await disposeWebAsync().ConfigureAwait(false);
        var statusMessage = web.TimedOut
            ? $"星铁独立批跑已安全停止，Web 服务释放超时（{web.ElapsedMs}ms），继续退出。"
            : $"星铁独立批跑已安全停止并完成清理（等待 {sw.ElapsedMilliseconds}ms，Web 释放 {web.ElapsedMs}ms）。";
        return new ExitExecutionResult(
            ExitOutcomeKind.ProceedToClose,
            GetStopCount(),
            sw.ElapsedMilliseconds,
            web.ElapsedMs,
            web.TimedOut,
            null,
            statusMessage);
    }

    public async Task<ExitExecutionResult> HandleSingleTaskExitAsync(
        bool confirmed,
        Action requestSingleStop,
        Func<TimeSpan, Task<bool>> waitSingleDoneAsync,
        Func<Task<WebDisposeResult>> disposeWebAsync,
        TimeSpan waitTimeout,
        Action<string>? reportWaiting = null)
    {
        if (!confirmed)
        {
            return new ExitExecutionResult(
                ExitOutcomeKind.Cancelled,
                GetStopCount(),
                0,
                0,
                false,
                null,
                "已取消退出。");
        }

        bool shouldSend;
        lock (_gate)
        {
            if (!_singleStopSent)
            {
                _singleStopSent = true;
                _stopRequestCount++;
                shouldSend = true;
            }
            else
            {
                shouldSend = false;
            }
        }

        if (shouldSend)
            requestSingleStop();

        var effectiveTimeout = waitTimeout < TimeSpan.Zero ? TimeSpan.Zero : waitTimeout;
        var sw = Stopwatch.StartNew();
        var settled = await waitSingleDoneAsync(effectiveTimeout).ConfigureAwait(false);
        sw.Stop();

        if (!settled)
        {
            var msg = $"当前任务安全停止等待超时（{sw.ElapsedMilliseconds}ms），任务尚未收尾完成；已保持运行不强杀、不强制关闭，请等待任务结束或查看日志后再试。";
            reportWaiting?.Invoke(msg);
            return new ExitExecutionResult(
                ExitOutcomeKind.WaitingTimedOut,
                GetStopCount(),
                sw.ElapsedMilliseconds,
                0,
                false,
                null,
                msg);
        }

        var web = await disposeWebAsync().ConfigureAwait(false);
        var statusMessage = web.TimedOut
            ? $"当前任务已安全停止，Web 服务释放超时（{web.ElapsedMs}ms），继续退出。"
            : $"当前任务已安全停止并完成清理（等待 {sw.ElapsedMilliseconds}ms，Web 释放 {web.ElapsedMs}ms）。";
        return new ExitExecutionResult(
            ExitOutcomeKind.ProceedToClose,
            GetStopCount(),
            sw.ElapsedMilliseconds,
            web.ElapsedMs,
            web.TimedOut,
            null,
            statusMessage);
    }

    public static async Task<WebDisposeResult> DisposeServersWithBudgetAsync(
        IAsyncDisposable? http,
        IAsyncDisposable? https,
        TimeSpan budget)
    {
        var sw = Stopwatch.StartNew();
        var tasks = new List<Task>(2);
        if (http is not null) StartSafeDispose(http, tasks);
        if (https is not null) StartSafeDispose(https, tasks);

        if (tasks.Count == 0)
            return new WebDisposeResult(0, false, null);

        var all = Task.WhenAll(tasks);
        _ = all.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);

        if (budget <= TimeSpan.Zero)
        {
            if (!all.IsCompleted)
            {
                sw.Stop();
                return new WebDisposeResult(sw.ElapsedMilliseconds, true, null);
            }
        }
        else
        {
            var delayTask = Task.Delay(budget);
            var winner = await Task.WhenAny(all, delayTask).ConfigureAwait(false);
            if (!ReferenceEquals(winner, all))
            {
                sw.Stop();
                return new WebDisposeResult(sw.ElapsedMilliseconds, true, null);
            }
        }

        string? error = null;
        if (all.IsFaulted && all.Exception is not null)
        {
            var inner = all.Exception.InnerExceptions;
            error = inner.Count > 0
                ? string.Join("; ", inner.Select(static e => e.Message))
                : all.Exception.Message;
        }

        sw.Stop();
        return new WebDisposeResult(sw.ElapsedMilliseconds, false, error);
    }

    private static void StartSafeDispose(IAsyncDisposable server, List<Task> tasks)
    {
        try
        {
            var task = ObserveDisposeAsync(server);
            _ = task.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
            tasks.Add(task);
        }
        catch (Exception ex)
        {
            var faulted = Task.FromException(ex);
            _ = faulted.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
            tasks.Add(faulted);
        }
    }

    private static async Task ObserveDisposeAsync(IAsyncDisposable server)
    {
        await server.DisposeAsync().ConfigureAwait(false);
    }

    private int GetStopCount()
    {
        lock (_gate) return _stopRequestCount;
    }
}
