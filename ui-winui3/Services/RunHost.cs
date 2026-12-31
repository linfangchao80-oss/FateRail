using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;

namespace GenshinMulti.App.Services;

/// <summary>运行卡片的一次进度快照（后台产生，经 DispatcherQueue 投递到 UI）。</summary>
public sealed class RunHostProgress
{
    /// <summary>是否有任务在跑。</summary>
    public bool Running { get; init; }

    /// <summary>当前账号行（如 "A (103654271)"）。</summary>
    public string AccountText { get; init; } = "空闲";

    /// <summary>当前阶段（如 "第 2/5 个 · 开始" / "BetterGI 日常运行中 · 已 8 分钟"）。</summary>
    public string StageText { get; init; } = "";

    /// <summary>批量进度：第几个（解析自 "(i/n)"，解析不到为 null → indeterminate）。</summary>
    public int? Index { get; init; }

    /// <summary>批量进度：总数。</summary>
    public int? Total { get; init; }

    /// <summary>本轮开始时间（供 UI 每秒刷新「已运行 mm:ss」）。</summary>
    public DateTime? StartedAt { get; init; }
}

/// <summary>
/// 执行主机：CTS / Orchestrator / DailyRunner 生命周期、进度事件、LastResults 缓存、
/// QQ 推送封装、紧急停止。页面只做 UI 与确认框，业务流程全在本类。
/// 线程模型：core 的 PS/IO 全在后台线程跑；事件经 <see cref="UiQueue"/> 投递回 UI 线程。
/// </summary>
public sealed class RunHost
{
    /// <summary>进程内单例（AccountsPage / MainWindow / CliModes 共用）。</summary>
    public static RunHost Instance { get; } = new();

    private static readonly Regex OrdinalRegex = new(@"(?<i>\d+)\s*/\s*(?<n>\d+)", RegexOptions.Compiled);
    private static readonly Regex MinutesRegex = new(@"已\s*(\d+)\s*分钟", RegexOptions.Compiled);

    private static readonly object ModuleGate = new();
    private static bool _modulesLoaded;

    private readonly object _gate = new();
    private readonly Dictionary<string, string> _uidById = new(StringComparer.Ordinal);
    private CancellationTokenSource? _cts;
    private Orchestrator? _activeOrchestrator;
    private Task? _currentTask;
    private bool _busy;
    private string? _currentBatchAccount;
    private DateTime? _startedAt;
    private int? _progressIndex;
    private int? _progressTotal;
    private string _accountText = "空闲";
    private string _stageText = "";

    /// <summary>UI 线程调度器（MainWindow 构造时注入）；为 null 时事件在调用线程直发。</summary>
    public DispatcherQueue? UiQueue { get; set; }

    /// <summary>
    /// 把 AccountStatus 变更调度回 UI 线程再执行（2026-12-09 P0 防御层）：
    /// 后台线程直接改 AccountStatus 会经 PropertyChanged 触发 XAML 绑定更新 →
    /// COMException 0x8001010E（RPC_E_WRONG_THREAD）。已在 UI 线程或无队列时保持原同步语义；
    /// 队列已关时原地执行（与旧行为一致，不二次抛）。
    /// 注：core（DailyRunner）内部的 IsRunning 置位无法从这里包，由 UI 层
    /// AccountsPage.AccountRowVm 的 ForwardToUi 统一兜底。
    /// </summary>
    private void OnUiStatus(Action action)
    {
        var q = UiQueue;
        if (q is null || q.HasThreadAccess)
        {
            action();
            return;
        }
        q.TryEnqueue(() => action());
    }

    /// <summary>--scheduled 等待期的取消源（RequestStop 会一并取消）。用完请置回 null。</summary>
    public CancellationTokenSource? WaitCts { get; set; }

    /// <summary>刷新会重建 AccountStatus，这里缓存「上次结果」用于回填（同旧 WPF _lastResults）。</summary>
    public Dictionary<string, string> LastResults { get; } = new(StringComparer.Ordinal);

    /// <summary>是否有任务在跑（关窗确认 / 按钮互斥用）。</summary>
    public bool IsBusy { get { lock (_gate) return _busy; } }

    /// <summary>当前任务（关窗时等待收尾用）。</summary>
    public Task? CurrentTask { get { lock (_gate) return _currentTask; } }

    /// <summary>进度事件（已在 UI 线程）。</summary>
    public event Action<RunHostProgress>? ProgressChanged;

    /// <summary>运行状态切换（已在 UI 线程）：true=开始，false=结束。</summary>
    public event Action<bool>? RunningChanged;

    // ── 基础设施 ─────────────────────────────────────────────────────

    /// <summary>任何 PS 调用前必须先 ImportModules(ROOT\lib)；只做一次。</summary>
    public static void EnsureModules()
    {
        lock (ModuleGate)
        {
            if (_modulesLoaded) return;
            PsEngine.Instance.ImportModules(Path.Combine(App.ProjectRoot, "lib"));
            _modulesLoaded = true;
        }
    }

    /// <summary>游戏/BGI 是否在运行（PS 调用，必须放后台线程；先 EnsureModules）。</summary>
    public static bool IsGameRunning()
        => PsEngine.Instance.Invoke<bool>("(Test-GenshinGameRunning).Running");

    /// <summary>QQ 推送封装（统一分类网关）：未启用、分类关闭或未配置均静默跳过并留痕，不入补发队列，绝不影响主流程。</summary>
    public async Task NotifyQqAsync(QqNotifyCategory category, string text)
    {
        try
        {
            var settings = AppSettingsService.Load(App.ProjectRoot, out _).QqNotify;
            // 阶段D：Secret 可能只在安全存储（DPAPI）里、app-settings.json 无明文——
            // 发送前先 Resolve 补全（返回克隆，不改原对象；QqNotifyService 仍直接吃字段，保持无状态）。
            var resolved = SecretStore.Resolve(App.ProjectRoot, settings);
            await QqDelivery.Send(App.ProjectRoot, resolved, category, text,
                msg => App.ReportEvent(new LogEvent("INFO", msg)));
        }
        catch (Exception ex)
        {
            App.ReportEvent(new LogEvent("WARN", $"QQ 推送异常（不影响主流程）：{ex.Message}"));
        }
    }

    /// <summary>QQ 定时补发轮询：仅重发历史待补发条目，不生成新消息。</summary>
    public async Task QueueExpiryAsync(string key)
    {
        try
        {
            var root=App.ProjectRoot;
            var cfg=SecretStore.Resolve(root,AppSettingsService.Load(root,out _).QqNotify);
            await QqDelivery.QueueExpiry(root,cfg,key,msg=>App.ReportEvent(new LogEvent("INFO",msg)));
        }
        catch(Exception ex){ App.ReportEvent(new LogEvent("WARN","掉线提醒入队异常 "+ex.GetType().Name)); }
    }

    public async Task FlushPendingQqAsync()
    {
        try
        {
            var settings = AppSettingsService.Load(App.ProjectRoot, out _).QqNotify;
            var resolved = SecretStore.Resolve(App.ProjectRoot, settings);
            if (LoginHolds.TryLoad(App.ProjectRoot,out var rows))
                foreach(var pair in rows.Where(x=>x.Value is {RestoredAt:null,AlertPending:true}))
                    await QueueExpiryAsync(pair.Key);
            await QqDelivery.FlushPendingAsync(App.ProjectRoot, resolved,
                msg => App.ReportEvent(new LogEvent("INFO", msg)));
        }
        catch (Exception ex)
        {
            App.ReportEvent(new LogEvent("WARN", $"QQ 补发轮询异常（不影响主流程）：{ex.Message}"));
        }
    }

    // ── 单账号执行 ───────────────────────────────────────────────────

    /// <summary>
    /// 跑一个账号的完整一轮（等价旧 WPF ExecuteAccountAsync）：
    /// Orchestrator.RunAccountAsync + 取消兜底清理 + LastResults 回填。
    /// QQ 推送与结果弹框由调用方（页面 / CliModes）按各自顺序处理。
    /// </summary>
    public async Task<RunReport> RunSingleAsync(AccountConfig acct, AppConfig cfg, AccountStatus? status,
        bool skipBetterGi, bool forceLoginInterval, string loginSource, bool switchOnly)
    {
        using var gameLease = GameGate.Enter(App.ProjectRoot,false,out var error);
        if (gameLease == null)
        {
            App.ReportEvent(new LogEvent("FAIL",error));
            return new RunReport {AccountId=acct.Id,Uid=acct.Uid,Result="failed",FailureReason=error};
        }
        RunReport report;
        try
        {
            lock (_uidById) _uidById[acct.Id] = acct.Uid;
            _currentBatchAccount = acct.Id;
            _startedAt = DateTime.Now;
            _progressIndex = null;
            _progressTotal = null;
            _accountText = $"{acct.Id} ({acct.Uid})";
            _stageText = "准备中…";
            SetBusy(true);
            RaiseProgress();

            if (status is not null) OnUiStatus(() => status.IsRunning = true);
            App.ReportEvent(new LogEvent("STEP", $"▶ 开始账号 {acct.Id} (UID {acct.Uid})"));

            var progress = new CoreProgress(this);
            var orchestrator = new Orchestrator(App.ProjectRoot);
            var cts = new CancellationTokenSource();
            lock (_gate)
            {
                _cts = cts;
                _activeOrchestrator = orchestrator;
            }

            try
            {
                var task = orchestrator.RunAccountAsync(acct, cfg, progress, cts.Token, skipBetterGi,
                    forceLoginInterval: forceLoginInterval, loginSource: loginSource, switchOnly: switchOnly);
                lock (_gate) _currentTask = task;
                report = await task;
            }
            catch (OperationCanceledException)
            {
                report = new RunReport
                {
                    AccountId = acct.Id,
                    Uid = acct.Uid,
                    Result = "cancelled",
                    FailureReason = "用户取消",
                };
                App.ReportEvent(new LogEvent("WARN", "⚠ 执行被用户取消"));

                // 取消后兜底清理：单账号也可能跑 BGI，先关 BetterGI 再关游戏避免抢前台干扰 Alt+F4
                if (!skipBetterGi)
                {
                    try { await orchestrator.EnsureBetterGiExitedAsync(progress); }
                    catch (Exception ex) { App.ReportEvent(new LogEvent("WARN", $"取消后退出 BetterGI 异常：{ex.Message}")); }
                }
                try { await orchestrator.EnsureGameExitedAsync(progress); }
                catch (Exception ex) { App.ReportEvent(new LogEvent("WARN", $"取消后退出游戏异常：{ex.Message}")); }
            }
            catch (Exception ex)
            {
                // 普通异常兜底（2026-12-10）：生成 failed 报告正常返回，绝不向外抛——
                // 否则尾段回填/复位全部跳过，busy 卡死、UI 无法再运行。错误详情完整落日志。
                report = new RunReport
                {
                    AccountId = acct.Id,
                    Uid = acct.Uid,
                    Result = "failed",
                    FailureReason = $"执行异常：{ex.Message}",
                };
                App.ReportEvent(new LogEvent("FAIL", $"账号 {acct.Id} 执行异常：{ex.Message}"));
                App.ReportEvent(new LogEvent("INFO", ex.ToString()));
            }
            finally
            {
                // DisposeLog 失败只记 WARN，不能跳过后面的引用复位
                try { orchestrator.DisposeLog(); }
                catch (Exception ex) { App.ReportEvent(new LogEvent("WARN", $"运行日志收尾 DisposeLog 异常：{ex.Message}")); }
                lock (_gate)
                {
                    _currentTask = null;
                    _activeOrchestrator = null;
                    if (ReferenceEquals(_cts, cts)) _cts = null;
                }
            }

            if (status is not null)
            {
                // await 之后本续体在线程池线程：AccountStatus 变更必须调度回 UI 线程（见 OnUiStatus）
                OnUiStatus(() =>
                {
                    status.LastResult = report.Result;
                    status.IsRunning = false;
                });
            }
            lock (LastResults) LastResults[acct.Id] = report.Result;

            App.ReportEvent(new LogEvent(report.Result == "success" ? "OK" : "WARN",
                $"账号 {acct.Id} 结果：{report.Result}" +
                (report.FailureReason is null ? "" : $"（{report.FailureReason}）")));

            _accountText = report.Result == "success"
                ? (switchOnly ? $"{acct.Id} ({acct.Uid}) 已切换并启动，请手动登录" : $"{acct.Id} ({acct.Uid}) 完成 ✓")
                : $"{acct.Id} ({acct.Uid}) — {report.Result}";
            _stageText = report.BgiResultText;
            SetBusy(false);
            RaiseProgress();
            return report;
        }
        finally
        {
            // 收尾复位（2026-12-10）：逐项防异常——RaiseProgress 抛出也不能让复位失效；
            // 正常路径下与尾段重复执行，均为幂等复位（不重复 LastResults）。
            try
            {
                if (status is not null) OnUiStatus(() => status.IsRunning = false);
            }
            catch (Exception ex) { App.ReportEvent(new LogEvent("WARN", $"收尾复位 IsRunning 异常：{ex.Message}")); }
            try { SetBusy(false); }
            catch (Exception ex) { App.ReportEvent(new LogEvent("WARN", $"收尾复位 Busy 异常：{ex.Message}")); }
            try { RaiseProgress(); }
            catch (Exception ex) { App.ReportEvent(new LogEvent("WARN", $"收尾进度事件异常：{ex.Message}")); }
        }
    }

    // ── 全部执行 ─────────────────────────────────────────────────────

    /// <summary>
    /// 跑一批账号（等价旧 WPF RunAllAsync + BatchWork）：DailyRunner.RunAllAsync +
    /// LastResults 回填 + 行 IsRunning 复位。QQ 推送与结果弹框由调用方处理。
    /// </summary>
    public async Task<BatchReport?> RunBatchAsync(IReadOnlyList<AccountStatus> accounts, AppConfig cfg,
        string projectRoot, BatchOptions options)
    {
        using var gameLease = GameGate.Enter(projectRoot,false,out var error);
        if (gameLease == null) { App.ReportEvent(new LogEvent("FAIL",error)); return null; }
        foreach (var a in accounts)
        {
            lock (_uidById) _uidById[a.Id] = a.Uid;
            OnUiStatus(() => a.IsRunning = true);
        }
        _currentBatchAccount = null;
        _startedAt = DateTime.Now;
        _progressIndex = null;
        _progressTotal = null;
        _accountText = "准备中…";
        _stageText = "";
        SetBusy(true);
        RaiseProgress();

        var progress = new CoreProgress(this);
        var runner = new DailyRunner(projectRoot, OnUiStatus);
        var cts = new CancellationTokenSource();
        lock (_gate) _cts = cts;

        BatchReport? batch = null;
        try
        {
            var task = runner.RunAllAsync(accounts, cfg, projectRoot, progress, cts.Token, options);
            lock (_gate) _currentTask = task;
            batch = await task;
        }
        catch (OperationCanceledException)
        {
            App.ReportEvent(new LogEvent("WARN", "全部执行被取消"));
        }
        catch (Exception ex)
        {
            App.ReportEvent(new LogEvent("FAIL", $"全部执行异常：{ex.Message}"));
            App.ReportEvent(new LogEvent("INFO", ex.ToString()));
        }
        finally
        {
            lock (_gate)
            {
                _currentTask = null;
                if (ReferenceEquals(_cts, cts)) _cts = null;
            }
            if (batch is not null)
            {
                foreach (var r in batch.Reports)
                    lock (LastResults) LastResults[r.AccountId] = r.Result;
            }
            foreach (var a in accounts) OnUiStatus(() => a.IsRunning = false);

            _accountText = batch is null
                ? "空闲"
                : batch.Cancelled
                    ? $"已中止（{batch.Success} 成功 / {batch.Failed} 失败）"
                    : $"批次完成：成功 {batch.Success} / 失败 {batch.Failed}";
            _stageText = "";
            SetBusy(false);
            RaiseProgress();
        }

        return batch;
    }

    // ── 停止 / 收尾 ──────────────────────────────────────────────────

    /// <summary>在途的停止收尾任务（重复停止幂等复用）及其对应的运行 Orchestrator。</summary>
    private readonly StopGate _stopGate=new();
    private Task? _stopTask;
    private Orchestrator? _stopTaskOrch;

    /// <summary>是否正在停止中（托盘重复点击时提示「已在停止」用）。</summary>
    public bool IsStopping
    {
        get { lock (_gate) return _stopTask is { IsCompleted: false }; }
    }

    /// <summary>
    /// 页面「停止」按钮入口（保持 void 签名，同步调用点无需改动）：
    /// 与 <see cref="RequestStopAsync"/> 共用同一协调入口（alwaysCleanup: false），
    /// 按钮入口记录清理失败，队列可等待并检查同一个任务。
    /// UI 侧调用后应把停止按钮置灰显示「正在停止…」。
    /// </summary>
    public async void RequestStop()
    {
        try { await RequestStopAsync(false); } catch(Exception ex){App.CrashLog("Stop",ex);}
    }

    /// <summary>
    /// 停止协调唯一入口（页面「停止」与托盘「紧急停止」共用），顺序固定：
    /// ① 锁内取 cts / WaitCts / activeOrchestrator 引用（锁内绝不 Cancel / await，防死锁重入）；
    /// ② 锁外先 Cancel 当前运行与 --scheduled 等待——取消信号必须先于进程清理发出，
    ///    使运行流程观察到 OperationCanceled 走取消清理并中止后续账号/续期，
    ///    而不是被「游戏进程消失」误判为 finished 成功后继续续期/下一账号；
    /// ③ 普通停止只操作本轮进程，用户主动全局急停保留 EmergencyStopAsync；
    ///    它不接收 ct，取消信号不会打断清理本身）。
    /// alwaysCleanup=true（托盘急停）：即使当前空闲也清理游戏/BGI；
    /// false（页面停止）：仅在有活动 Orchestrator 时清理（沿用旧语义）。
    /// 返回可等待任务（= 进程清理完成）；任务永不抛出，异常全部进 CrashLog/ReportEvent。
    /// 同一次运行的重复请求幂等：复用在途清理任务并记「已在停止」。
    /// </summary>
    public Task RequestStopAsync(bool alwaysCleanup = false)
    {
        try
        {
            return RequestStopCore(alwaysCleanup);
        }
        catch (Exception ex)
        {
            // 同步段兜底（如 ReportEvent 内部异常）：fire-and-forget 调用点绝不能被波及
            App.CrashLog("RunHost.RequestStop", ex);
            return Task.FromException(ex);
        }
    }

    private Task RequestStopCore(bool alwaysCleanup)
    {
        App.ReportEvent(new LogEvent("WARN", "收到停止请求…"));

        CancellationTokenSource? cts;
        CancellationTokenSource? waitCts;
        Orchestrator? orch;
        Task? inflight;
        Orchestrator? inflightOrch;
        lock (_gate)
        {
            cts = _cts;
            waitCts = WaitCts;
            orch = _activeOrchestrator;
            inflight = _stopTask;
            inflightOrch = _stopTaskOrch;
        }

        // ② 取消先行（锁外；CTS 从不 Dispose，Cancel 幂等且无 ObjectDisposed 风险）
        try { cts?.Cancel(); }
        catch (Exception ex) { App.ReportEvent(new LogEvent("WARN", $"取消当前任务异常：{ex.Message}")); }
        try { waitCts?.Cancel(); }
        catch (Exception ex) { App.ReportEvent(new LogEvent("WARN", $"取消定时等待异常：{ex.Message}")); }

        // 幂等：同一运行已有在途清理 → 复用（上面已再次发出取消，无害）
        if (!alwaysCleanup && inflight is { IsCompleted: false } && ReferenceEquals(inflightOrch, orch))
        {
            App.ReportEvent(new LogEvent("WARN", "已在停止中：复用在途的停止收尾"));
            return inflight;
        }

        if (!alwaysCleanup && orch is null)
            return Task.CompletedTask;   // 页面停止且空闲：只记日志（旧语义）

        // ③ 清理进程：有活动 Orchestrator 用它（复用其日志管道），否则新建一个只做清理
        var task = _stopGate.Start(orch,()=>RunStopCleanupAsync(orch, alwaysCleanup),alwaysCleanup);
        lock (_gate)
        {
            _stopTask = task;
            _stopTaskOrch = orch;
        }
        return task;
    }

    /// <summary>
    /// 停止收尾时只有显式全局急停可关闭未登记窗口。
    /// 普通停止将错误传回协调器，页面按钮单独处理异常。
    /// </summary>
    private async Task RunStopCleanupAsync(Orchestrator? activeOrch, bool globalEmergency)
    {
        var own = activeOrch is null;
        var orch = activeOrch ?? new Orchestrator(App.ProjectRoot);
        IProgress<LogEvent> progress = activeOrch is not null
            ? new CoreProgress(this)
            : (IProgress<LogEvent>)App.Log;
        try
        {
            if (globalEmergency) await orch.EmergencyStopAsync(progress);
            else await orch.StopOwnedAsync(progress);
        }
        catch (Exception ex)
        {
            App.CrashLog("RunHost.RequestStop/EmergencyStop", ex);
            App.ReportEvent(new LogEvent("WARN", $"紧急停止清理异常：{ex.Message}"));
            if(!globalEmergency) throw;
        }
        finally
        {
            if (own)
            {
                try { orch.DisposeLog(); }
                catch (Exception ex) { App.ReportEvent(new LogEvent("WARN", $"紧急停止日志收尾异常：{ex.Message}")); }
            }
        }
    }

    /// <summary>关窗前收尾：取消任务并把「当前任务」返回给调用方等待（最多 60 秒由调用方控制）。</summary>
    public Task CancelAndWaitAsync()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_gate)
        {
            cts = _cts;
            task = _currentTask;
        }
        try { cts?.Cancel(); } catch { /* 忽略 */ }
        try { WaitCts?.Cancel(); } catch { /* 忽略 */ }
        return task ?? Task.CompletedTask;
    }

    // ── 进度事件（照抄旧 UpdateCurrentAccountFromEvent / UpdateBgiCurrentText） ──

    private sealed class CoreProgress : IProgress<LogEvent>, ILoginExpirySink
    {
        private readonly RunHost _host;

        public CoreProgress(RunHost host) => _host = host;

        public void NotifyLoginExpired(string key) => _ = _host.QueueExpiryAsync(key);

        public void Report(LogEvent value)
        {
            if (value is null) return;
            App.ReportEvent(value);   // ui-winui3.log + --scheduled 副本 + LogsPage 订阅
            _host.OnCoreEvent(value);
        }
    }

    private void OnCoreEvent(LogEvent evt)
    {
        if (!string.IsNullOrEmpty(evt.AccountId))
            _currentBatchAccount = evt.AccountId;

        string? accountText = null;
        string? stageText = null;

        if (evt.Level == "BGI")
        {
            // BGI 子任务行：不刷屏，只更新运行卡片（旧 UpdateBgiCurrentText）
            var id = evt.AccountId ?? _currentBatchAccount ?? "";
            accountText = AccountLine(id);
            stageText = $"BetterGI: {evt.Message}";
        }
        else if (evt.Level == "INFO" && evt.Message.Contains("BetterGI 运行中", StringComparison.Ordinal))
        {
            var m = MinutesRegex.Match(evt.Message);
            var mins = m.Success ? m.Groups[1].Value : "?";
            var id = _currentBatchAccount ?? "";
            accountText = AccountLine(id);
            stageText = $"BetterGI 日常运行中 · 已 {mins} 分钟";
        }
        else if (!string.IsNullOrEmpty(evt.AccountId) &&
                 evt.Level == "STEP" && evt.Message.Contains("开始", StringComparison.Ordinal))
        {
            // DailyRunner 的 "(i/n) 账号 X … 开始执行" → 第 i/n 个
            var mm = OrdinalRegex.Match(evt.Message);
            if (mm.Success)
            {
                _progressIndex = int.Parse(mm.Groups["i"].Value);
                _progressTotal = int.Parse(mm.Groups["n"].Value);
                stageText = $"第 {mm.Groups["i"].Value}/{mm.Groups["n"].Value} 个 · 开始";
            }
            else
            {
                _progressIndex = null;
                _progressTotal = null;
                stageText = "开始";
            }
            accountText = AccountLine(evt.AccountId!);
        }
        else if (evt.Level is "STEP" or "OK" or "WARN" or "FAIL" or "ERROR")
        {
            var id = evt.AccountId ?? _currentBatchAccount;
            if (!string.IsNullOrEmpty(id)) accountText = AccountLine(id);
            stageText = evt.Message.Length > 42 ? evt.Message[..42] + "…" : evt.Message;
        }

        if (accountText is not null) _accountText = accountText;
        if (stageText is not null) _stageText = stageText;
        RaiseProgress();
    }

    private string AccountLine(string id)
    {
        string? uid = null;
        lock (_uidById) _uidById.TryGetValue(id, out uid);
        return string.IsNullOrEmpty(uid) ? id : $"{id} ({uid})";
    }

    private void RaiseProgress()
    {
        var evt = ProgressChanged;
        if (evt is null) return;

        var running = IsBusy;
        var snapshot = new RunHostProgress
        {
            Running = running,
            AccountText = _accountText,
            StageText = _stageText,
            Index = _progressIndex,
            Total = _progressTotal,
            StartedAt = _startedAt,
        };

        var q = UiQueue;
        if (q is not null)
            q.TryEnqueue(() => evt(snapshot));
        else
            evt(snapshot);
    }

    private void SetBusy(bool busy)
    {
        lock (_gate) _busy = busy;

        var evt = RunningChanged;
        if (evt is null) return;

        var q = UiQueue;
        if (q is not null)
            q.TryEnqueue(() => evt(busy));
        else
            evt(busy);
    }
}

