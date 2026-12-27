using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace GenshinMulti;

/// <summary>
/// 进程内 PowerShell 引擎封装（单例）。
/// 持有一个长期打开的 Runspace，避免每次调用 Import-Module 的重复开销。
/// 已验证可行的方案：InitialSessionState.CreateDefault + RunspaceFactory.CreateRunspace
/// + PowerShell.Create + Import-Module &lt;psm1 全路径&gt; + AddScript 调函数。
/// </summary>
public sealed class PsEngine : IDisposable
{
    private static readonly Lazy<PsEngine> LazyInstance =
        new(() => new PsEngine(), LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>全局单例。</summary>
    public static PsEngine Instance => LazyInstance.Value;

    /// <summary>Runspace 不是线程安全的，所有执行串行化；用 SemaphoreSlim 支持等待阶段响应取消。</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>取消后等待 PowerShell.BeginStop 优雅结束的宽限时长；超时则剥离并重建 Runspace。</summary>
    private static readonly TimeSpan StopGraceTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Dispose 等待在途脚本让出锁的上限，避免退出收尾死等。</summary>
    private static readonly TimeSpan DisposeWaitTimeout = TimeSpan.FromSeconds(5);

    /// <summary>已成功导入的模块路径列表（按导入顺序），重建 Runspace 时自动重导。</summary>
    private readonly List<string> _importedModules = new();

    private System.Management.Automation.Runspaces.Runspace? _runspace;
    private PowerShell? _activePs;
    private int _disposed;

    private PsEngine()
    {
    }

    /// <summary>长期持有的 Runspace，供后续步骤（点击/截图等）复用。只读。</summary>
    public System.Management.Automation.Runspaces.Runspace Runspace
    {
        get
        {
            _gate.Wait();
            try
            {
                return EnsureRunspaceNoLock();
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    /// <summary>运行空间是否已就绪。</summary>
    public bool IsInitialized
    {
        get
        {
            var rs = Volatile.Read(ref _runspace);
            return rs is { RunspaceStateInfo.State: RunspaceState.Opened };
        }
    }

    /// <summary>
    /// 是否已持有 Runspace 对象（不论是否 Opened）。rumi 2026-12-10 第 7 项：退出收尾
    /// 据此决定要不要 Dispose——false = 从未建过 Runspace，无可释放资源，绝不为「释放」
    /// 反过来触发 EnsureRunspace 创建单例资源。internal + InternalsVisibleTo(GenshinMulti.App)，
    /// 不新增公共 API。
    /// </summary>
    internal bool HasRunspace => Volatile.Read(ref _runspace) is not null;

    private System.Management.Automation.Runspaces.Runspace EnsureRunspaceNoLock()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var current = Volatile.Read(ref _runspace);
        if (current is not null)
        {
            var healthy = false;
            try
            {
                healthy = current.RunspaceStateInfo.State == RunspaceState.Opened
                          && current.RunspaceAvailability == RunspaceAvailability.Available;
            }
            catch
            {
                healthy = false;
            }

            if (healthy)
                return current;

            // 当前 Runspace 已损坏/关闭/不可用：丢弃并重建，保证后续账号不受影响。
            Volatile.Write(ref _runspace, null);
            SafeDisposeRunspace(current);
        }

        var iss = InitialSessionState.CreateDefault();

        // 关键坑：进程内宿主默认 ExecutionPolicy = Restricted（实测
        // InitialSessionState.CreateDefault().ExecutionPolicy == Restricted），
        // 直接 Import-Module <xxx.psm1> 会抛
        // "cannot be loaded because running scripts is disabled on this system"。
        // 交互式 pwsh 之所以正常，是因为读到了 LocalMachine 的 RemoteSigned。
        //
        // 2026-12-09：RemoteSigned → Bypass。原因：RemoteSigned 要求"本地脚本"以外的
        // 脚本必须有可信签名，而 zip 解压分发的文件带 MOTW（Zone.Identifier，ZoneId=3），
        // 会被当成"从网络下载"——lib\*.psm1 在 RemoteSigned 下 Import-Module 100% 失败
        // 且报错晦涩（"cannot be loaded because running scripts is disabled"）。
        // 安全推理：本 Runspace 是进程内私有（InitialSessionState.CreateDefault() +
        // RunspaceFactory.CreateRunspace，不是 external host，不受外部 -ExecutionPolicy
        // 参数影响），执行面只有我们自己随安装包分发的可信 lib\*.psm1 与内部 AddScript 片段；
        // Bypass 的作用域仅限这个 Runspace，不改注册表、不改 LocalMachine/User 策略，
        // 不影响用户交互式 PowerShell 的任何策略设置。
        // 配合 ImportModule 里的 MOTW 清除（见下），双保险：即使 ADS 删除失败，
        // Bypass 也不会被 MOTW 卡住。
        iss.ExecutionPolicy = Microsoft.PowerShell.ExecutionPolicy.Bypass;

        iss.ThreadOptions = PSThreadOptions.ReuseThread;
        var rs = RunspaceFactory.CreateRunspace(iss);
        try
        {
            rs.Open();
            foreach (var modulePath in _importedModules)
            {
                TryRemoveMotw(modulePath);
                ImportModuleNoLock(rs, modulePath);
            }
        }
        catch
        {
            // 打开或重导失败时释放刚创建的 Runspace，不泄漏句柄。
            SafeDisposeRunspace(rs);
            throw;
        }

        Volatile.Write(ref _runspace, rs);
        return rs;
    }

    /// <summary>
    /// 导入 lib 下的两个模块。<paramref name="libDir"/> 是 lib 目录的绝对路径；
    /// 这里只 Import-Module，不复制、不移动任何 .psm1 文件。
    /// </summary>
    public void ImportModules(string libDir)
    {
        if (string.IsNullOrWhiteSpace(libDir))
            throw new ArgumentException("libDir 不能为空。", nameof(libDir));

        var credModule = Path.Combine(libDir, "GenshinCred.psm1");
        var clickModule = Path.Combine(libDir, "GenshinClick.psm1");

        if (!File.Exists(credModule))
            throw new FileNotFoundException("找不到 GenshinCred.psm1。", credModule);
        if (!File.Exists(clickModule))
            throw new FileNotFoundException("找不到 GenshinClick.psm1。", clickModule);

        ImportModule(credModule);
        ImportModule(clickModule);
    }

    private void ImportModule(string modulePath)
    {
        // 导入前先清 MOTW（Zone.Identifier 备用数据流）：zip 解压分发的 psm1 会带
        // MOTW（ZoneId=3），即使 ExecutionPolicy 已是 Bypass（见 EnsureRunspaceNoLock 注释），
        // 也把这条"网络下载"标记清掉，双保险且让文件状态与"随包分发的可信模块"一致。
        // 静默容错：没有 MOTW 时删除本来就会失败（这不是错误）；文件系统不支持
        // 备用数据流、权限不足等情况同样吞掉——绝不能影响后续 Import-Module。
        TryRemoveMotw(modulePath);

        _gate.Wait();
        try
        {
            var rs = EnsureRunspaceNoLock();
            ImportModuleNoLock(rs, modulePath);
            RememberModuleNoLock(modulePath);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void ImportModuleNoLock(
        System.Management.Automation.Runspaces.Runspace rs, string modulePath)
    {
        using var ps = PowerShell.Create();
        ps.Runspace = rs;
        ps.AddCommand("Import-Module")
          .AddParameter("Name", modulePath)
          .AddParameter("Force", true)
          .AddParameter("ErrorAction", "Stop");

        try
        {
            ps.Invoke();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Import-Module 失败：{modulePath}{Environment.NewLine}{ex.Message}", ex);
        }

        ThrowIfErrors(ps, $"Import-Module {Path.GetFileName(modulePath)}");
    }

    private void RememberModuleNoLock(string modulePath)
    {
        if (!_importedModules.Any(p => string.Equals(p, modulePath, StringComparison.OrdinalIgnoreCase)))
            _importedModules.Add(modulePath);
    }

    /// <summary>
    /// 尝试删除 <paramref name="path"/> 的 ":Zone.Identifier" 备用数据流（MOTW）。
    /// 任何失败都静默（无 MOTW / 非 NTFS / 权限不足均属正常），绝不抛出。
    /// </summary>
    private static void TryRemoveMotw(string path)
    {
        // DeleteFile 系语义：<c>&lt;文件&gt;:Zone.Identifier</c> 指向数据流，
        // 删除的是流而不是文件本身。流不存在时删除本来就会失败——没有 MOTW
        // 本来就该这样，吞掉即可。
        //
        // 双保险：先托管 File.Delete，再 P/Invoke DeleteFileW。实测（2026-12-09，
        // .NET 8.0.34 运行时）部分宿主里托管 File.Delete 对 ADS 路径会返回
        // "Access to the path ... is denied"，而同一路径 Win32 DeleteFileW 可正常
        // 删流；两个都试一遍取并集，谁成功都行。
        try
        {
            File.Delete(path + ":Zone.Identifier");
        }
        catch
        {
            // 静默：不阻断 Import-Module，继续走 DeleteFileW。
        }

        try
        {
            DeleteFileW(path + ":Zone.Identifier");
        }
        catch
        {
            // 静默：不阻断 Import-Module。
        }
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool DeleteFileW(string lpFileName);

    /// <summary>
    /// 同步执行脚本，返回第一个结果并强转 T。
    /// 错误流（Streams.Error）聚合成一个异常抛出。
    /// </summary>
    public T Invoke<T>(string script) => Invoke<T>(script, CancellationToken.None);

    /// <summary>
    /// 同步执行脚本（支持取消中断），返回第一个结果并强转 T。
    /// 取消时安全调用 BeginStop 中断正在运行的管线；若超时未退则剥离并由下次调用重建 Runspace。
    /// </summary>
    public T Invoke<T>(string script, CancellationToken ct)
    {
        if (script is null) throw new ArgumentNullException(nameof(script));
        ct.ThrowIfCancellationRequested();

        List<PSObject> results;
        _gate.Wait(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            var rs = EnsureRunspaceNoLock();
            var ps = PowerShell.Create();
            var ownershipTransferred = false;
            try
            {
                ps.Runspace = rs;
                ps.AddScript(script);

                Interlocked.Exchange(ref _activePs, ps);
                var iar = ps.BeginInvoke();
                if (!WaitForCompletionOrCancel(iar, ct))
                {
                    SafeBeginStop(ps);
                    if (iar.AsyncWaitHandle.WaitOne(StopGraceTimeout))
                    {
                        try { ps.EndInvoke(iar); } catch { /* 预期 PipelineStoppedException */ }
                        ResetRunspaceIfUnhealthyNoLock();
                    }
                    else
                    {
                        ownershipTransferred = true;
                        var stuckRunspace = Interlocked.Exchange(ref _runspace, null);
                        OffloadStuckCleanup(ps, null, stuckRunspace);
                    }

                    ct.ThrowIfCancellationRequested();
                    throw new OperationCanceledException(ct);
                }

                try
                {
                    results = ps.EndInvoke(iar).ToList();
                }
                catch (PipelineStoppedException) when (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                {
                    ResetRunspaceIfUnhealthyNoLock();
                    throw new OperationCanceledException(ct);
                }
                catch (RuntimeException ex)
                {
                    // 终止性错误（throw）优先：此时 Streams.Error 里可能还残留着
                    // 更早的、无关紧要的早期错误，不能拿它盖住真正的异常信息。
                    throw new InvalidOperationException(
                        $"PowerShell 执行失败：{FirstLine(script)}{Environment.NewLine}{ex.Message}", ex);
                }

                ct.ThrowIfCancellationRequested();
                ThrowIfErrors(ps, script);
            }
            finally
            {
                Interlocked.CompareExchange(ref _activePs, null, ps);
                if (!ownershipTransferred)
                {
                    try { ps.Dispose(); } catch { /* 忽略 */ }
                }
            }
        }
        finally
        {
            _gate.Release();
        }

        if (results.Count == 0)
            throw new InvalidOperationException($"脚本没有返回任何结果：{FirstLine(script)}");

        return ConvertResult<T>(results[0], script);
    }

    /// <summary>
    /// 执行脚本，每产生一行输出就立即回调（PSDataCollection.DataAdding 流式），
    /// 不等到整段脚本结束。错误行通过 <paramref name="onError"/> 实时回调；
    /// 若未提供 onError，则在结束后把错误聚合成异常抛出。
    /// </summary>
    public void InvokeScript(string script, Action<string> onOutput, Action<string>? onError = null)
        => InvokeScript(script, onOutput, onError, CancellationToken.None);

    /// <summary>
    /// 流式执行脚本（支持取消中断）。取消时安全中断管线并确保不死锁、不影响后续调用。
    /// </summary>
    public void InvokeScript(string script, Action<string> onOutput, Action<string>? onError, CancellationToken ct)
    {
        if (script is null) throw new ArgumentNullException(nameof(script));
        if (onOutput is null) throw new ArgumentNullException(nameof(onOutput));
        ct.ThrowIfCancellationRequested();

        _gate.Wait(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            var rs = EnsureRunspaceNoLock();
            var ps = PowerShell.Create();
            var output = new PSDataCollection<PSObject>();
            var detached = 0;
            var ownershipTransferred = false;

            try
            {
                ps.Runspace = rs;
                ps.AddScript(script);
                ps.Streams.Error.DataAdding += (_, e) =>
                {
                    if (Volatile.Read(ref detached) != 0) return;
                    var text = SafeToString(e.ItemAdded);
                    if (text is null) return;

                    // 不再额外收集一份：错误本来就累积在 ps.Streams.Error 里，
                    // 再拼进本地列表会与结束时的 BuildErrorText 重复同一条错误。
                    if (onError is not null) onError(text);
                };

                output.DataAdding += (_, e) =>
                {
                    if (Volatile.Read(ref detached) != 0) return;
                    var text = SafeToString(e.ItemAdded);
                    if (text is not null) onOutput(text);
                };

                Interlocked.Exchange(ref _activePs, ps);
                // 输出目标传 PSDataCollection 才会触发 DataAdding（流式），
                // 因此这里用 BeginInvoke(input, output) 重载并等待完成或取消。
                var iar = ps.BeginInvoke<PSObject, PSObject>(null, output);
                if (!WaitForCompletionOrCancel(iar, ct))
                {
                    Interlocked.Exchange(ref detached, 1);
                    SafeBeginStop(ps);
                    if (iar.AsyncWaitHandle.WaitOne(StopGraceTimeout))
                    {
                        try { ps.EndInvoke(iar); } catch { /* 预期 PipelineStoppedException */ }
                        ResetRunspaceIfUnhealthyNoLock();
                    }
                    else
                    {
                        ownershipTransferred = true;
                        var stuckRunspace = Interlocked.Exchange(ref _runspace, null);
                        OffloadStuckCleanup(ps, output, stuckRunspace);
                    }

                    ct.ThrowIfCancellationRequested();
                    throw new OperationCanceledException(ct);
                }

                try
                {
                    ps.EndInvoke(iar);
                }
                catch (PipelineStoppedException) when (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                {
                    ResetRunspaceIfUnhealthyNoLock();
                    throw new OperationCanceledException(ct);
                }
                catch (RuntimeException ex)
                {
                    if (onError is null)
                        throw new InvalidOperationException(
                            $"PowerShell 执行失败：{FirstLine(script)}{Environment.NewLine}{ex.Message}", ex);
                    onError(ex.Message);
                }

                ct.ThrowIfCancellationRequested();

                // 只靠 Runspace 自己的 Streams.Error/HadErrors 判定：非终止性错误
                // 一定落在 ps.Streams.Error 里，不会因为不再另存一份而漏掉。
                if (onError is null)
                    ThrowIfErrors(ps, script);
            }
            finally
            {
                Interlocked.CompareExchange(ref _activePs, null, ps);
                if (!ownershipTransferred)
                {
                    try { output.Dispose(); } catch { /* 忽略 */ }
                    try { ps.Dispose(); } catch { /* 忽略 */ }
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 流式执行脚本：stdout 逐行回调 <paramref name="onOutput"/>，错误逐行回调
    /// <paramref name="onError"/>；结束后把 stdout 全部拼接，用 System.Text.Json 反序列化成
    /// <typeparamref name="T"/> 返回。适合「阻塞型 PowerShell 调用」——在 Runspace 内跑很久的
    /// 脚本（如 Start-GenshinAutoEnter），C# 侧可以边等边拿到过程输出，最后再解析 JSON 结果。
    /// </summary>
    public T InvokeScriptObject<T>(string script, Action<string> onOutput, Action<string>? onError = null)
        => InvokeScriptObject<T>(script, onOutput, onError, CancellationToken.None);

    /// <summary>
    /// 流式执行脚本并反序列化返回值（支持取消中断）。取消时安全中断管线并释放锁，
    /// 避免阻塞 Start-GenshinAutoEnter 等长耗时脚本期间的取消与后续清理。
    /// </summary>
    public T InvokeScriptObject<T>(string script, Action<string> onOutput, Action<string>? onError, CancellationToken ct)
    {
        if (script is null) throw new ArgumentNullException(nameof(script));
        if (onOutput is null) throw new ArgumentNullException(nameof(onOutput));
        ct.ThrowIfCancellationRequested();

        var sb = new System.Text.StringBuilder();
        var errors = new System.Collections.Generic.List<string>();

        _gate.Wait(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            var rs = EnsureRunspaceNoLock();
            var ps = PowerShell.Create();
            var output = new PSDataCollection<PSObject>();
            var detached = 0;
            var ownershipTransferred = false;

            try
            {
                ps.Runspace = rs;
                ps.AddScript(script);

                ps.Streams.Error.DataAdding += (_, e) =>
                {
                    if (Volatile.Read(ref detached) != 0) return;
                    var text = SafeToString(e.ItemAdded);
                    if (text is null) return;
                    lock (errors) errors.Add(text);
                    if (onError is not null) onError(text);
                };

                output.DataAdding += (_, e) =>
                {
                    if (Volatile.Read(ref detached) != 0) return;
                    var text = SafeToString(e.ItemAdded);
                    if (text is null) return;
                    lock (sb) sb.AppendLine(text);
                    onOutput(text);
                };

                Interlocked.Exchange(ref _activePs, ps);
                var iar = ps.BeginInvoke<PSObject, PSObject>(null, output);
                if (!WaitForCompletionOrCancel(iar, ct))
                {
                    Interlocked.Exchange(ref detached, 1);
                    SafeBeginStop(ps);
                    if (iar.AsyncWaitHandle.WaitOne(StopGraceTimeout))
                    {
                        try { ps.EndInvoke(iar); } catch { /* 预期 PipelineStoppedException */ }
                        ResetRunspaceIfUnhealthyNoLock();
                    }
                    else
                    {
                        ownershipTransferred = true;
                        var stuckRunspace = Interlocked.Exchange(ref _runspace, null);
                        OffloadStuckCleanup(ps, output, stuckRunspace);
                    }

                    ct.ThrowIfCancellationRequested();
                    throw new OperationCanceledException(ct);
                }

                try
                {
                    ps.EndInvoke(iar);
                }
                catch (PipelineStoppedException) when (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                {
                    ResetRunspaceIfUnhealthyNoLock();
                    throw new OperationCanceledException(ct);
                }
                catch (RuntimeException ex)
                {
                    throw new InvalidOperationException(
                        $"PowerShell 执行失败：{FirstLine(script)}{Environment.NewLine}{ex.Message}", ex);
                }

                ct.ThrowIfCancellationRequested();

                lock (errors)
                {
                    if (errors.Count > 0)
                        throw new InvalidOperationException(BuildErrorText(ps, script,
                            string.Join(Environment.NewLine, errors)));
                }
            }
            finally
            {
                Interlocked.CompareExchange(ref _activePs, null, ps);
                if (!ownershipTransferred)
                {
                    try { output.Dispose(); } catch { /* 忽略 */ }
                    try { ps.Dispose(); } catch { /* 忽略 */ }
                }
            }
        }
        finally
        {
            _gate.Release();
        }

        string json;
        lock (sb) json = sb.ToString().Trim();
        if (string.IsNullOrEmpty(json))
            throw new InvalidOperationException($"脚本没有返回任何输出：{FirstLine(script)}");

        return System.Text.Json.JsonSerializer.Deserialize<T>(json, JsonOpts)
            ?? throw new InvalidOperationException($"脚本输出无法反序列化为 {typeof(T).Name}：{FirstLine(script)}");
    }

    private static bool WaitForCompletionOrCancel(IAsyncResult iar, CancellationToken ct)
    {
        if (iar.IsCompleted) return true;
        if (!ct.CanBeCanceled)
        {
            iar.AsyncWaitHandle.WaitOne();
            return true;
        }
        if (ct.IsCancellationRequested) return false;
        return WaitHandle.WaitAny(new[] { iar.AsyncWaitHandle, ct.WaitHandle }) == 0;
    }

    private static void SafeBeginStop(PowerShell ps)
    {
        try
        {
            ps.BeginStop(null, null);
        }
        catch
        {
            // 管线可能已结束或正在释放：忽略，交由后续 WaitOne / 状态检查收口。
        }
    }

    private void ResetRunspaceIfUnhealthyNoLock()
    {
        var rs = Volatile.Read(ref _runspace);
        if (rs is null) return;

        var healthy = false;
        try
        {
            healthy = rs.RunspaceStateInfo.State == RunspaceState.Opened
                      && rs.RunspaceAvailability == RunspaceAvailability.Available;
        }
        catch
        {
            healthy = false;
        }

        if (healthy) return;

        Volatile.Write(ref _runspace, null);
        SafeDisposeRunspace(rs);
    }

    private static void SafeDisposeRunspace(System.Management.Automation.Runspaces.Runspace rs)
    {
        try
        {
            if (rs.RunspaceStateInfo.State == RunspaceState.Opened)
                rs.Close();
        }
        catch
        {
            // 关闭失败不抛出，避免覆盖原异常。
        }
        finally
        {
            try { rs.Dispose(); } catch { /* 忽略 */ }
        }
    }

    private static void OffloadStuckCleanup(
        PowerShell ps,
        PSDataCollection<PSObject>? output,
        System.Management.Automation.Runspaces.Runspace? stuckRunspace)
    {
        _ = Task.Run(() =>
        {
            try { ps.Stop(); } catch { /* 忽略 */ }
            try { ps.Dispose(); } catch { /* 忽略 */ }
            try { output?.Dispose(); } catch { /* 忽略 */ }
            if (stuckRunspace is not null)
                SafeDisposeRunspace(stuckRunspace);
        });
    }

    private static readonly System.Text.Json.JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
    };

    // DataAdding 事件的 ItemAdded 是 object（其静态类型为 object?），
    // 可能是 PSObject，也可能已经是 CLR 对象，这里统一处理。
    private static string? SafeToString(object? value)
    {
        if (value is null) return null;

        if (value is PSObject pso)
        {
            if (pso.BaseObject is null) return string.Empty;
            return pso.ToString();
        }

        return value.ToString();
    }

    private static T ConvertResult<T>(PSObject value, string script)
    {
        if (value.BaseObject is T typed)
            return typed;

        try
        {
            return (T)value.BaseObject;
        }
        catch (InvalidCastException)
        {
            try
            {
                return (T)Convert.ChangeType(value.BaseObject, typeof(T));
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"脚本返回值无法转换为 {typeof(T).Name}（实际 {value.BaseObject?.GetType().Name ?? "null"}）：" +
                    $"{FirstLine(script)}{Environment.NewLine}{ex.Message}", ex);
            }
        }
    }

    private static void ThrowIfErrors(PowerShell ps, string script)
    {
        if (!ps.HadErrors && ps.Streams.Error.Count == 0) return;
        throw new InvalidOperationException(BuildErrorText(ps, script, null));
    }

    private static string BuildErrorText(PowerShell ps, string script, string? extra)
    {
        var messages = ps.Streams.Error
            .Select(e => e?.ToString())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToList();

        if (extra is not null) messages.Add(extra);

        var head = $"PowerShell 执行失败：{FirstLine(script)}";
        return messages.Count == 0 ? head : head + Environment.NewLine + string.Join(Environment.NewLine, messages);
    }

    private static string FirstLine(string script)
    {
        var line = script.Split('\n').FirstOrDefault()?.Trim() ?? string.Empty;
        return line.Length > 160 ? line[..160] + "…" : line;
    }

    /// <summary>关闭 Runspace。</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        var active = Volatile.Read(ref _activePs);
        if (active is not null) SafeBeginStop(active);

        var acquired = false;
        try
        {
            acquired = _gate.Wait(DisposeWaitTimeout);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (acquired)
        {
            try
            {
                var rs = Interlocked.Exchange(ref _runspace, null);
                if (rs is not null) SafeDisposeRunspace(rs);
            }
            finally
            {
                _gate.Release();
            }
        }
        else
        {
            var rs = Interlocked.Exchange(ref _runspace, null);
            if (rs is not null)
                _ = Task.Run(() => SafeDisposeRunspace(rs));
        }
    }
}
