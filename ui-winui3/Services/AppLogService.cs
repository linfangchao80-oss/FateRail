using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Microsoft.UI.Dispatching;

namespace GenshinMulti.App.Services;

/// <summary>
/// UI 日志服务：线程安全，实现 <see cref="IProgress{T}"/>（T = core 的 LogEvent），
/// 可直接交给 Orchestrator / DailyRunner 当 progress 使用。
/// 每条日志双写：① 文件 &lt;工程根&gt;\logs\ui-winui3.log（追加）② 所有订阅者
/// （订阅时捕获 DispatcherQueue，跨线程投递一律 TryEnqueue 回 UI 线程）。
/// </summary>
public sealed class AppLogService : IProgress<LogEvent>, IDisposable
{
    private readonly object _gate = new();
    private readonly List<LogEvent> _history = new();
    private readonly List<Subscription> _subscriptions = new();
    private readonly StreamWriter _writer;
    private bool _disposed;

    /// <summary>服务自身日志文件路径（&lt;工程根&gt;\logs\ui-winui3.log）。</summary>
    public string FilePath { get; }

    public AppLogService(string projectRoot)
    {
        var dir = Path.Combine(projectRoot, "logs");
        Directory.CreateDirectory(dir);
        FilePath = Path.Combine(dir, "ui-winui3.log");
        // FileShare.ReadWrite：多进程可同时追加（单实例转发的第二进程 / 计划任务与 GUI 并存都会
        // 撞同一份日志）。此前 StreamWriter 默认 FileShare.Read，第二个进程直接 IOException
        // 崩在启动路上（2026-12-10 阶段C 单实例冒烟实测，进程 B 秒退 0xE0434352）。
        var stream = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true,
        };
    }

    /// <summary>历史快照（拷贝，线程安全）。</summary>
    public IReadOnlyList<LogEvent> History
    {
        get { lock (_gate) return _history.ToArray(); }
    }

    /// <summary>记录一条日志（IProgress&lt;LogEvent&gt;.Report）。任何线程可调。</summary>
    public void Report(LogEvent value)
    {
        if (value is null || _disposed) return;

        Subscription[] subs;
        lock (_gate)
        {
            _history.Add(value);
            try
            {
                _writer.WriteLine($"[{value.Time:HH:mm:ss}] [{value.Level}] " +
                    (string.IsNullOrEmpty(value.AccountId) ? "" : $"[{value.AccountId}] ") + value.Message);
            }
            catch { /* 日志落盘失败不能影响业务 */ }
            subs = _subscriptions.ToArray();
        }

        foreach (var sub in subs)
            sub.Deliver(value);
    }

    /// <summary>订阅日志；handler 保证在给定 DispatcherQueue 上执行。返回 IDisposable 取消订阅。</summary>
    public IDisposable Subscribe(DispatcherQueue queue, Action<LogEvent> handler)
    {
        var sub = new Subscription(this, queue, handler);
        lock (_gate) _subscriptions.Add(sub);
        return sub;
    }

    private void Unsubscribe(Subscription sub)
    {
        lock (_gate) _subscriptions.Remove(sub);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { _writer.Dispose(); } catch { /* 忽略 */ }
        }
    }

    private sealed class Subscription : IDisposable
    {
        private readonly AppLogService _owner;
        private readonly DispatcherQueue _queue;
        private readonly Action<LogEvent> _handler;

        public Subscription(AppLogService owner, DispatcherQueue queue, Action<LogEvent> handler)
        {
            _owner = owner;
            _queue = queue;
            _handler = handler;
        }

        /// <summary>跨线程回 UI：DispatcherQueue.TryEnqueue；队列已关则丢弃。</summary>
        public void Deliver(LogEvent e)
        {
            try
            {
                _queue.TryEnqueue(() => _handler(e));
            }
            catch { /* UI 已退出时丢弃 */ }
        }

        public void Dispose() => _owner.Unsubscribe(this);
    }
}
