using System;
using System.Threading.Tasks;

namespace GenshinMulti.App.Services;

public interface IUiThreadInvoker
{
    bool HasThreadAccess { get; }
    bool TryEnqueue(Action action);
}

public static class UiThreadGuard
{
    public static Task<bool> TryRunAsync(
        IUiThreadInvoker? invoker,
        string context,
        Action action,
        Action<string>? onDiagnostic = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (invoker is null)
        {
            onDiagnostic?.Invoke($"[UI回调跳过] {context}：调度队列不可用（窗口可能已关闭）");
            return Task.FromResult(false);
        }
        if (invoker.HasThreadAccess)
        {
            try
            {
                action();
                return Task.FromResult(true);
            }
            catch (Exception ex)
            {
                return Task.FromException<bool>(ex);
            }
        }
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = invoker.TryEnqueue(() =>
        {
            try
            {
                action();
                tcs.TrySetResult(true);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        if (!queued)
        {
            onDiagnostic?.Invoke($"[UI回调跳过] {context}：调度队列已关闭或拒绝调度");
            return Task.FromResult(false);
        }
        return tcs.Task;
    }

    public static bool TryPost(
        IUiThreadInvoker? invoker,
        string context,
        Action action,
        Action<string>? onDiagnostic = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (invoker is null)
        {
            onDiagnostic?.Invoke($"[UI回调跳过] {context}：调度队列不可用（窗口可能已关闭）");
            return false;
        }
        if (invoker.HasThreadAccess)
        {
            action();
            return true;
        }
        var queued = invoker.TryEnqueue(action);
        if (!queued)
        {
            onDiagnostic?.Invoke($"[UI回调跳过] {context}：调度队列已关闭或拒绝调度");
        }
        return queued;
    }
}
