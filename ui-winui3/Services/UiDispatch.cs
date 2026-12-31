using System;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;

namespace GenshinMulti.App.Services;

/// <summary>
/// UI 线程调度助手（SettingsPage / LogsPage / AccountsPage 三个页面共用）。
/// 背景：WinUI3 没有 <see cref="System.Threading.SynchronizationContext"/>，
/// <c>await Task.Run(...)</c> / <c>await Http.SendAsync(...)</c> 之后的续体默认落在线程池线程，
/// 此时直接改 XAML 控件会抛 COMException(0x8001010E / RPC_E_WRONG_THREAD)——
/// 2026-12-09 05:15:33 SettingsPage.RefreshScheduleStatusAsync 崩溃即此因（logs\crash.log 有留痕）。
/// 语义与 AccountsPage 原私有助手完全一致：HasThreadAccess 快路径 → TryEnqueue →
/// TaskCompletionSource；队列已关闭时 SetException(new InvalidOperationException(...))。
/// </summary>
public static class UiDispatch
{
    /// <summary>
    /// 把 UI 操作调度回指定 DispatcherQueue 并等待完成；已在 UI 线程则直接执行（快路径）。
    /// 队列已关闭、或 queue 为 null（窗口关闭/XAML 拆卸后 Page.DispatcherQueue 会返回 null，
    /// 2026-12-10 22:46:44 DashboardPage.RefreshAsync 的 NullReferenceException 即此解引用）
    /// 时返回的 Task 以 <see cref="InvalidOperationException"/> 失败（不直接抛）。
    /// </summary>
    public static Task RunAsync(DispatcherQueue queue, Action action)
    {
        if (queue is null)
            return Task.FromException(new InvalidOperationException("DispatcherQueue 不可用（窗口已关闭），无法调度 UI 操作"));
        if (queue.HasThreadAccess)
        {
            action();
            return Task.CompletedTask;
        }
        var tcs = new TaskCompletionSource();
        var queued = queue.TryEnqueue(() =>
        {
            try { action(); tcs.SetResult(); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        if (!queued) tcs.SetException(new InvalidOperationException("DispatcherQueue 已关闭，无法调度 UI 操作"));
        return tcs.Task;
    }

    /// <summary>
    /// 带返回值的 UI 操作调度（ContentDialog.ShowAsync 这类需要在 UI 线程上 await 的场景）。
    /// 已在 UI 线程则直接执行；队列已关闭、或 queue 为 null 时返回的 Task 以
    /// <see cref="InvalidOperationException"/> 失败（不直接抛）。
    /// 注意：ContentDialog 必须设 XamlRoot，否则 ShowAsync 会崩（见 AccountsPage 注释）。
    /// </summary>
    public static Task<T> RunFuncAsync<T>(DispatcherQueue queue, Func<Task<T>> func)
    {
        if (queue is null)
            return Task.FromException<T>(new InvalidOperationException("DispatcherQueue 不可用（窗口已关闭），无法调度 UI 操作"));
        if (queue.HasThreadAccess) return func();
        var tcs = new TaskCompletionSource<T>();
        var queued = queue.TryEnqueue(async () =>
        {
            try { tcs.SetResult(await func()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        if (!queued) tcs.SetException(new InvalidOperationException("DispatcherQueue 已关闭，无法调度 UI 操作"));
        return tcs.Task;
    }

    /// <summary>
    /// 不等待的「投递」版本（日志追加这种高频、无需等待的场景）：
    /// 已在 UI 线程则直接执行（保持既有同步语义），否则 TryEnqueue 投递后立即返回。
    /// 队列已关闭、或 queue 为 null 时返回 false、绝不抛。
    /// </summary>
    public static bool Post(DispatcherQueue queue, Action action)
    {
        if (queue is null) return false;
        if (queue.HasThreadAccess)
        {
            action();
            return true;
        }
        return queue.TryEnqueue(() => action());
    }

    private sealed class DispatcherQueueInvoker : IUiThreadInvoker
    {
        private readonly DispatcherQueue _queue;
        public DispatcherQueueInvoker(DispatcherQueue queue) => _queue = queue;
        public bool HasThreadAccess => _queue.HasThreadAccess;
        public bool TryEnqueue(Action action) => _queue.TryEnqueue(() => action());
    }

    /// <summary>
    /// 安全调度回 UI 线程并等待完成：队列为 null 或拒绝调度时记录 WARN 诊断并返回 false，绝不抛错。
    /// 回调自身抛出的异常仍正常传播给调用方。
    /// </summary>
    public static Task<bool> TryRunAsync(DispatcherQueue? queue, string context, Action action)
        => UiThreadGuard.TryRunAsync(
            queue is null ? null : new DispatcherQueueInvoker(queue),
            context,
            action,
            static msg => App.ReportEvent(new LogEvent("WARN", msg)));

    /// <summary>
    /// 安全投递到 UI 线程（不等待）：队列为 null 或拒绝调度时记录 WARN 诊断并返回 false，绝不抛错。
    /// </summary>
    public static bool TryPost(DispatcherQueue? queue, string context, Action action)
        => UiThreadGuard.TryPost(
            queue is null ? null : new DispatcherQueueInvoker(queue),
            context,
            action,
            static msg => App.ReportEvent(new LogEvent("WARN", msg)));
}
