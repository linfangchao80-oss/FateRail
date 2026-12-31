using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using GenshinMulti.App.Services;
using Xunit;

namespace GenshinMulti.Tests;

public sealed class U1UiThreadAndShutdownTests
{
    private sealed class SingleThreadUiInvoker : IUiThreadInvoker, IDisposable
    {
        private readonly object _gate = new();
        private readonly BlockingCollection<Action> _queue = new();
        private readonly ManualResetEventSlim _started = new(false);
        private readonly Thread _thread;
        private bool _closed;
        public int ThreadId { get; private set; }

        public SingleThreadUiInvoker(string name)
        {
            _thread = new Thread(() =>
            {
                ThreadId = Environment.CurrentManagedThreadId;
                _started.Set();
                foreach (var work in _queue.GetConsumingEnumerable())
                {
                    work();
                }
            })
            {
                IsBackground = true,
                Name = name,
            };
            _thread.Start();
            _started.Wait();
        }

        public bool HasThreadAccess => Environment.CurrentManagedThreadId == ThreadId;

        public bool TryEnqueue(Action action)
        {
            lock (_gate)
            {
                if (_closed) return false;
                try
                {
                    _queue.Add(action);
                    return true;
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
            }
        }

        public void Close()
        {
            lock (_gate)
            {
                if (_closed) return;
                _closed = true;
                _queue.CompleteAdding();
            }
            if (Environment.CurrentManagedThreadId != ThreadId)
                _thread.Join(5000);
        }

        public void Dispose()
        {
            Close();
            _started.Dispose();
            _queue.Dispose();
        }
    }

    [Fact]
    public async Task U1_01_HandoffRefresh_MarshalsSnapshotsAccountsCatalogsOnUiThread()
    {
        using var sb = new TestSandbox("U1", "U1-01");

        // 子场景 A：切页/最小化期间调度队列存活，交棒后台完成后快照/账号/目录同步全部落在专属 UI 线程
        using (var ui = new SingleThreadUiInvoker("U1-01-Alive"))
        {
            var diagnostics = new ConcurrentQueue<string>();
            var threadChecks = new ConcurrentQueue<(string Stage, int ThreadId)>();
            var syncedUids = new List<string>();
            var uids = new[] { "100000001", "100000002", "100000003" };
            var notifyCode = -1;
            var degrade = false;

            await Task.Run(async () =>
            {
                await Task.Yield();
                notifyCode = 0;
            });
            Assert.Equal(0, notifyCode);
            Assert.False(degrade);

            var snapOk = await UiThreadGuard.TryRunAsync(ui, "交棒后刷新星铁快照清单", () =>
            {
                threadChecks.Enqueue(("snapshots", Environment.CurrentManagedThreadId));
            }, msg => diagnostics.Enqueue(msg));
            Assert.True(snapOk);

            var acctOk = await UiThreadGuard.TryRunAsync(ui, "刷新星铁账号与快照清单", () =>
            {
                threadChecks.Enqueue(("accounts", Environment.CurrentManagedThreadId));
            }, msg => diagnostics.Enqueue(msg));
            Assert.True(acctOk);

            var initOk = await UiThreadGuard.TryRunAsync(ui, "任务同步初始化", () =>
            {
                threadChecks.Enqueue(("catalog-init", Environment.CurrentManagedThreadId));
            }, msg => diagnostics.Enqueue(msg));
            Assert.True(initOk);

            for (var i = 0; i < uids.Length; i++)
            {
                var uid = uids[i];
                var progressOk = await UiThreadGuard.TryRunAsync(ui, "任务同步进度更新", () =>
                {
                    threadChecks.Enqueue(($"catalog-progress-{uid}", Environment.CurrentManagedThreadId));
                }, msg => diagnostics.Enqueue(msg));
                Assert.True(progressOk);

                var fetched = await Task.Run(() => uid);
                var applyOk = await UiThreadGuard.TryRunAsync(ui, "任务同步回填", () =>
                {
                    threadChecks.Enqueue(($"catalog-apply-{fetched}", Environment.CurrentManagedThreadId));
                    syncedUids.Add(fetched);
                }, msg => diagnostics.Enqueue(msg));
                Assert.True(applyOk);
            }

            var finishOk = await UiThreadGuard.TryRunAsync(ui, "任务同步收尾", () =>
            {
                threadChecks.Enqueue(("catalog-finish", Environment.CurrentManagedThreadId));
            }, msg => diagnostics.Enqueue(msg));
            Assert.True(finishOk);

            var crossThreadCount = 0;
            foreach (var (stage, tid) in threadChecks)
            {
                if (tid != ui.ThreadId)
                {
                    crossThreadCount++;
                    sb.Log($"CROSS_THREAD stage={stage} actual={tid} expected={ui.ThreadId}");
                }
            }
            sb.Log($"ALIVE_OK checks={threadChecks.Count} crossThread={crossThreadCount} synced={syncedUids.Count} diags={diagnostics.Count}");

            Assert.Equal(0, crossThreadCount);
            Assert.Equal(uids, syncedUids);
            Assert.Empty(diagnostics);
        }

        // 子场景 B：关窗中途拒绝调度，立即停止后续目录同步且保留诊断记录、不抛异常
        using (var ui = new SingleThreadUiInvoker("U1-01-Closing"))
        {
            var diagnostics = new ConcurrentQueue<string>();
            var uids = new[] { "200000001", "200000002", "200000003" };
            var launched = 0;
            var syncing = true;
            Exception? unexpected = null;

            try
            {
                for (var i = 0; i < uids.Length; i++)
                {
                    var uid = uids[i];
                    var progressOk = await UiThreadGuard.TryRunAsync(ui, "任务同步进度更新", () => { }, msg => diagnostics.Enqueue(msg));
                    if (!progressOk)
                    {
                        syncing = false;
                        break;
                    }

                    Interlocked.Increment(ref launched);
                    if (i == 0)
                    {
                        ui.Close();
                    }

                    var applyOk = await UiThreadGuard.TryRunAsync(ui, "任务同步回填", () => { }, msg => diagnostics.Enqueue(msg));
                    if (!applyOk)
                    {
                        syncing = false;
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                unexpected = ex;
            }

            sb.Log($"CLOSING_OK launched={launched} syncing={syncing} diags={diagnostics.Count} unexpected={unexpected?.Message ?? "none"}");
            Assert.Null(unexpected);
            Assert.False(syncing);
            Assert.Equal(1, launched);
            Assert.Contains(diagnostics, d => d.Contains("[UI回调跳过]", StringComparison.Ordinal) && d.Contains("任务同步回填", StringComparison.Ordinal));
        }

        // 子场景 C：回调自身抛异常时（同线程快路径与后台入队路径）应原样向上传播，不误报调度拒绝
        using (var ui = new SingleThreadUiInvoker("U1-01-ActionThrow"))
        {
            var diagnostics = new ConcurrentQueue<string>();

            var bgEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                UiThreadGuard.TryRunAsync(ui, "后台入队回调异常", () => throw new InvalidOperationException("boom-bg"), msg => diagnostics.Enqueue(msg)));
            Assert.Equal("boom-bg", bgEx.Message);

            InvalidOperationException? sameThreadEx = null;
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(ui.TryEnqueue(async () =>
            {
                try
                {
                    await UiThreadGuard.TryRunAsync(ui, "同线程快路径回调异常", () => throw new InvalidOperationException("boom-ui"), msg => diagnostics.Enqueue(msg));
                }
                catch (InvalidOperationException ex)
                {
                    sameThreadEx = ex;
                }
                finally
                {
                    done.TrySetResult(true);
                }
            }));
            await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(sameThreadEx);
            Assert.Equal("boom-ui", sameThreadEx!.Message);
            Assert.Empty(diagnostics);
            sb.Log($"ACTION_THROW_OK bg={bgEx.Message} ui={sameThreadEx.Message} diags={diagnostics.Count}");
        }
    }

    [Fact]
    public async Task U1_02_LogsExportCatch_ClosedDispatcher_NoSecondaryThrowAndLogsDiagnostic()
    {
        using var sb = new TestSandbox("U1", "U1-02");

        // 模拟 LogsPage.Export_Click 异常进入 catch，此时 DispatcherQueue 已关闭
        using (var closedUi = new SingleThreadUiInvoker("U1-02-Closed"))
        {
            closedUi.Close();
            var diagnostics = new ConcurrentQueue<string>();
            var callbackRan = false;
            var posted = true;
            Exception? secondaryEx = null;

            try
            {
                try
                {
                    throw new InvalidOperationException("模拟导出写入失败");
                }
                catch (Exception ex)
                {
                    sb.Log($"EXPORT_CAUGHT primary={ex.Message}");
                    posted = UiThreadGuard.TryPost(
                        closedUi,
                        "日志导出失败提示",
                        () => callbackRan = true,
                        msg => diagnostics.Enqueue(msg));
                }
            }
            catch (Exception ex)
            {
                secondaryEx = ex;
            }

            sb.Log($"CLOSED_POST posted={posted} callbackRan={callbackRan} secondary={secondaryEx?.Message ?? "none"} diags={diagnostics.Count}");
            Assert.Null(secondaryEx);
            Assert.False(posted);
            Assert.False(callbackRan);
            Assert.Contains(diagnostics, d => d.Contains("[UI回调跳过]", StringComparison.Ordinal) && d.Contains("日志导出失败提示", StringComparison.Ordinal));
        }

        // invoker == null 边界
        {
            var diagnostics = new ConcurrentQueue<string>();
            var postCallbackRan = false;
            var runCallbackRan = false;

            var postOk = UiThreadGuard.TryPost(null, "日志导出失败提示", () => postCallbackRan = true, msg => diagnostics.Enqueue(msg));
            var runOk = await UiThreadGuard.TryRunAsync(null, "交棒后刷新星铁快照清单", () => runCallbackRan = true, msg => diagnostics.Enqueue(msg));

            sb.Log($"NULL_INVOKER postOk={postOk} runOk={runOk} diags={diagnostics.Count}");
            Assert.False(postOk);
            Assert.False(runOk);
            Assert.False(postCallbackRan);
            Assert.False(runCallbackRan);
            Assert.Equal(2, diagnostics.Count);
            Assert.All(diagnostics, d =>
            {
                Assert.Contains("[UI回调跳过]", d, StringComparison.Ordinal);
                Assert.Contains("调度队列不可用", d, StringComparison.Ordinal);
            });
        }

        // 存活队列：后台 TryPost 落在 UI 线程执行；UI 线程内 TryPost 同步执行
        using (var ui = new SingleThreadUiInvoker("U1-02-Alive"))
        {
            var diagnostics = new ConcurrentQueue<string>();
            var bgExecutedOn = -1;
            var bgDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var bgPosted = UiThreadGuard.TryPost(ui, "日志导出成功提示", () =>
            {
                bgExecutedOn = Environment.CurrentManagedThreadId;
                bgDone.TrySetResult(true);
            }, msg => diagnostics.Enqueue(msg));
            Assert.True(bgPosted);
            await bgDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(ui.ThreadId, bgExecutedOn);

            var syncRanInline = false;
            var syncThreadId = -1;
            var syncDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(ui.TryEnqueue(() =>
            {
                var ok = UiThreadGuard.TryPost(ui, "同线程投递", () =>
                {
                    syncThreadId = Environment.CurrentManagedThreadId;
                    syncRanInline = true;
                }, msg => diagnostics.Enqueue(msg));
                Assert.True(ok);
                Assert.True(syncRanInline);
                syncDone.TrySetResult(true);
            }));
            await syncDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(ui.ThreadId, syncThreadId);
            Assert.Empty(diagnostics);
            sb.Log($"ALIVE_POST_OK bgThread={bgExecutedOn} syncThread={syncThreadId} uiThread={ui.ThreadId}");
        }
    }
}
