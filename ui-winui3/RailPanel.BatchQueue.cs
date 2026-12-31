using GenshinMulti.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace StarRailHandoff.App;

public sealed partial class RailPanel
{
    // ── 一键运行全部账号（批跑）────────────────────────────────────────────
    //
    // 做法（同时保证「界面关闭后批跑继续运行」与「输出落盘」两点）：
    //   以管理员权限（Process.Start + Verb=runas；本机 UAC 策略 ConsentPromptBehaviorAdmin=0
    //   静默提权）启动一个**独立**的 pwsh 后台进程，命令行形态：
    //     pwsh -NoProfile -ExecutionPolicy Bypass -Command
    //          "& { & '<ROOT>\core\Run-AllAccounts.ps1' -TaskId <任务> -TimeoutMinutes <N> [开关…] *>> '<ROOT>\out\full-run-ui\launcher.log' }"
    //   不重定向这个进程的 stdout/stderr（管道会随界面退出而中断）；全部输出由命令里自己的
    //   *>> 重定向追加写入 out\full-run-ui\launcher.log；批跑自身的 run.log / summary.json
    //   由 Run-AllAccounts.ps1 写到 out\full-run\<runId>\。界面只**轮询读取**这些文件，
    //   与批跑进程零耦合：界面关闭后批跑照常跑完。runId 时间戳由批跑脚本自己写进 run.log。

    /// <summary>界面专用目录：launcher.log（批跑输出落盘）+ state.json（重启恢复判定）。</summary>
    private bool _updatingPicks;
    private HashSet<string>? _picks;
    private string _preferredTask = "main";
    private string PickPath => Path.Combine(RunAllUiDir, "selected-uids.json");

    private void RestorePicks(List<AccountRow> rows)
    {
        if (_picks == null && File.Exists(PickPath))
        {
            try { _picks = JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(PickPath)) ?? new(); }
            catch { _picks = new(); AppendLog("[批跑] 勾选记录读取失败，请重新勾选。"); }
        }
        if (rows.Count > 0) _picks ??= rows.Where(r => r.Enabled).Select(r => r.Uid).ToHashSet();
        _updatingPicks = true;
        _suppressAccountEvents = true;
        try
        {
            foreach (var row in rows)
            {
                row.IsPicked = row.Enabled && _picks?.Contains(row.Uid) == true;
                row.CanPick = !_runAllActive && row.Enabled;
                row.CanRun = !_running && !_runAllActive;
                row.CanManage = !_running && !_runAllActive && !scheduleOnly && !_managing;
            }
            AccountsList.ItemsSource = rows;
            var currentUid = UidBox.Text?.Trim();
            var matched = string.IsNullOrEmpty(currentUid) ? null : rows.FirstOrDefault(r => r.Uid == currentUid);
            AccountsList.SelectedItem = matched;
        }
        finally
        {
            _suppressAccountEvents = false;
            _updatingPicks = false;
        }
        UpdateBatchControls();
    }

    private AccountRow[] ChosenRows() =>
        _accounts.Where(a => a.Enabled && _picks?.Contains(a.Uid) == true).ToArray();

    private void PickAll_Click(object sender, RoutedEventArgs e) => SetAllPicked(true);
    private void PickNone_Click(object sender, RoutedEventArgs e) => SetAllPicked(false);

    private void SetAllPicked(bool picked)
    {
        if (scheduleOnly || _updatingPicks || _runAllActive) return;
        _updatingPicks = true;
        try
        {
            foreach (var row in _accounts) row.IsPicked = picked && row.Enabled;
        }
        finally { _updatingPicks = false; }
        CommitPicksFromRows();
    }

    private void RowPickCheck_Click(object sender, RoutedEventArgs e)
    {
        if (scheduleOnly || _updatingPicks || _runAllActive) return;
        if (sender is CheckBox box && box.DataContext is AccountRow row)
        {
            if (!row.Enabled)
            {
                row.IsPicked = false;
                return;
            }
            row.IsPicked = box.IsChecked == true;
            CommitPicksFromRows();
        }
    }

    private void SavePicksQuietly()
    {
        try
        {
            Directory.CreateDirectory(RunAllUiDir);
            var temp = PickPath + "." + Environment.ProcessId + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_picks ?? new HashSet<string>()));
            File.Move(temp, PickPath, true);
        }
        catch (Exception ex) { AppendLog("[批跑] 勾选仅本次有效：" + ex.Message); }
    }

    private void CommitPicksFromRows()
    {
        _picks = _accounts.Where(a => a.Enabled && a.IsPicked).Select(a => a.Uid).ToHashSet();
        SavePicksQuietly();
        RefreshBatchTasks();
    }

    private void UpdateBatchControls()
    {
        var enabledCount = _accounts.Count(a => a.Enabled);
        var n = ChosenRows().Length;
        PickCount.Text = enabledCount == _accounts.Count
            ? $"已选 {n} / {_accounts.Count} 个账号"
            : $"已选 {n} / {enabledCount} 个启用账号";
        foreach (var row in _accounts)
        {
            row.CanPick = !_runAllActive && row.Enabled;
            row.CanRun = !_running && !_runAllActive;
            row.CanManage = !_running && !_runAllActive && !scheduleOnly && !_managing;
        }
        PickAll.IsEnabled = !_runAllActive && enabledCount > 0 && n < enabledCount;
        PickNone.IsEnabled = !_runAllActive && n > 0;
        RunAllTaskBox.IsEnabled = !_runAllActive && !_syncing && n > 0 && _runAllTaskIds.Count > 0;
        RunAllButton.IsEnabled = RunAllTaskBox.IsEnabled && !_running && GetRunAllTaskId() != null;
        RunAllButton.Content = _runAllActive ? "批量运行中…" : n == 0 ? "请先勾选批跑账号" :
            _syncing ? "正在同步任务…" : GetRunAllTaskId() == null ? "请先选择批量任务" :
            $"运行 {n} 个账号 · {RunAllTaskBox.SelectedItem}";
    }

    private void RefreshBatchTasks()
    {
        if (_syncing) { UpdateBatchControls(); return; }
        var selected = ChosenRows();
        var lists = selected.Where(a => _catalogs.ContainsKey(a.Uid)).Select(a => _catalogs[a.Uid]).ToList();
        var missing = selected.Length - lists.Count;
        var common = lists.Count != 0
            ? lists[0].Where(t => lists.All(list => list.Any(a => a.Id == t.Id))).ToList()
            : new List<Entry>();
        if (!_runAllTaskIds.SequenceEqual(common.Select(t => t.Id)) || GetRunAllTaskId() != _preferredTask)
            FillTasks(RunAllTaskBox, _runAllTaskIds, common, _preferredTask);
        BatchLabel.Text = selected.Length == 0 ? "尚未勾选账号" : missing != 0 ? $"{missing} 个账号同步失败，批跑时将跳过" :
            common.Count == 0 ? "所选账号无共同任务" : $"批量任务 · {common.Count(t => t.Id != "main")} 个单项";
        UpdateBatchControls();
    }

    private string RunAllUiDir => Path.Combine(_root, "out", "full-run-ui");
    private string RunAllStatePath => Path.Combine(RunAllUiDir, "state.json");
    private string RunAllLauncherLogPath => Path.Combine(RunAllUiDir, "launcher.log");

    /// <summary>任务下拉选择（只读取已同步的任务）。</summary>
    private void RunAllTaskBox_SelectionChanged(object sender, Microsoft.UI.Xaml.Controls.SelectionChangedEventArgs e)
    {
        var idx = RunAllTaskBox.SelectedIndex;
        if (idx >= 0 && idx < _runAllTaskIds.Count)
        {
            _preferredTask = _runAllTaskIds[idx];
            AppendLog($"[批跑][任务选择] {_preferredTask}");
        }
        UpdateBatchControls();
    }

    /// <summary>当前选中的批跑任务 id（无选择时禁止运行）。</summary>
    private string? GetRunAllTaskId()
    {
        var idx = RunAllTaskBox.SelectedIndex;
        return idx >= 0 && idx < _runAllTaskIds.Count && !string.IsNullOrEmpty(_runAllTaskIds[idx])
            ? _runAllTaskIds[idx] : null;
    }

    /// <summary>
    /// 「一键运行全部账号」：校验任务/超时输入 → 日志写启动行 → 以管理员权限启动独立后台
    /// pwsh 跑 core\Run-AllAccounts.ps1（-TaskId / -TimeoutMinutes / 复选框对应开关）→
    /// 记录启动时刻与 PID 进状态文件 → 进入「批跑运行中」状态开始轮询进度。
    /// 不弹任何对话框；启动失败只写日志。
    /// </summary>
    internal Task BatchNotification { get; private set; } = Task.CompletedTask;
    internal string? QueueId { get; private set; }
    internal bool BatchActive
    {
        get { lock (_batchExitLock) return _runAllActive; }
    }
    internal string QueueProblem {get;private set;}="";
    internal bool QueueComplete { get; private set; }
    internal int QueueFailed { get; private set; }
    internal string QueueSummary { get; private set; } = "";
    internal bool MatchesCandidate(string uid,string name) => _accounts.Any(a=>a.Uid==uid && a.Snapshot==name);
    internal bool QueueVerified {get;private set;}
    private string? _verifySnapshot;
    internal bool QueueLoginExpired { get; private set; }
    internal string? AssistantStep => _runAllLogState.CurrentAccount is { HandoffStarted: true, HandoffExit: null } a
        ? a.Milestone ?? "交棒开始" : null;
    internal string WebStage
    {
        get
        {
            if(!BatchActive)return Running?"星铁 · "+CurrentState:"";
            var cur=_runAllLogState.CurrentAccount;
            if(cur==null)return "星铁 · 正在准备";
            var stage=cur.Completed?"收尾退出":cur.HandoffStarted?"三月七小助手运行中":cur.EnterExit!=null?"检查进入结果":cur.SwitchExit!=null?"进入游戏":"切换账号";
            return $"星铁{GenshinMulti.GroupReport.Tail(cur.Uid)} · {stage}";
        }
    }
    internal string ProgressText => RunAllProgressText.Text;
    private string[] expected = Array.Empty<string>();
    internal async Task<string> PrepareQueueAsync(CancellationToken token)
    {
        for (int i=0; !RosterReady || _syncing; i++)
        {
            if (i >= 900) throw new InvalidOperationException("星铁清单或任务同步超时，请刷新");
            await Task.Delay(200,token);
        }
        token.ThrowIfCancellationRequested();
        var rows = ChosenRows();
        if (Running || _running || _runAllActive) throw new InvalidOperationException("星铁已有任务运行中");
        if(scheduleOnly && (rows.Length!=_picks?.Count || GetRunAllTaskId()!=requestedTask))
            throw new InvalidOperationException("星铁联跑名单已变化或完整运行不可用，请重新应用计划");
        if (rows.Length == 0) throw new InvalidOperationException("请先在星铁页勾选账号");
        var task = GetRunAllTaskId();
        if (task == null || !RunAllButton.IsEnabled || rows.Select(a=>a.Uid).Distinct().Count()!=rows.Length ||
            rows.Any(a=> !Regex.IsMatch(a.Uid,@"\A[0-9]+\z")))
            throw new InvalidOperationException("请检查星铁实例绑定和所选批量任务");
        if (!double.TryParse(RunAllTimeoutBox.Text,out var t) || !double.IsFinite(t) || t<=0)
            throw new InvalidOperationException("星铁超时分钟数无效");
        return task+"|"+string.Join(",",rows.Select(a=>a.Uid));
    }
    internal string? SingleUid;
    internal string LastDetail="";
    internal DateTimeOffset? LastQueueLoginAt { get; private set; }
    private int queueMinutes;
    private string _queueLoginSource = "gui";
    private string? _runAllStopFile;
    private readonly object _batchExitLock = new();
    private TaskCompletionSource<bool>? _batchExitTcs;
    private bool _standaloneStopSent;
    private readonly HashSet<string> _recordedLoginUids = new(StringComparer.Ordinal);
    private readonly HashSet<string> _recordedDoneUids = new(StringComparer.Ordinal);
    internal async Task StartQueueAsync(string uid,int minutes,string loginSource="gui",string? verifySnapshot=null)
    {
        QueueId = Guid.NewGuid().ToString("N");
        QueueComplete = false;QueueProblem="";
        QueueFailed = 0;
        QueueLoginExpired = false;
        QueueVerified = false;
        _verifySnapshot = verifySnapshot;
        LastQueueLoginAt = null;
        _queueLoginSource = string.IsNullOrWhiteSpace(loginSource) ? "gui" : loginSource;
        queueMinutes=minutes; SingleUid=uid; LastDetail=""; expected = new[]{uid};
        try { await LaunchBatchAsync(); }
        finally { if (!_runAllActive) QueueId=null; }
        if (!_runAllActive) throw new InvalidOperationException("星铁启动失败，请查看星铁日志");
    }
    internal async Task CancelQueueAsync(bool pause=false)
    {
        if (QueueId == null || !_runAllActive) return;
        File.WriteAllText(Path.Combine(RunAllUiDir,QueueId+".stop"),pause?"pause":"stop");
        await StopRunAllCurrentAsync();
    }

    private async void RunAllButton_Click(object sender, RoutedEventArgs e)
    {
        try{await LaunchBatchAsync();}catch(Exception ex){AppendLog("[批跑] "+ex.Message);}
    }
    private async Task LaunchBatchAsync()
    {
        if (_running || _runAllActive) return;
        var taskId = GetRunAllTaskId();
        if (_syncing || taskId == null) return;
        if (!double.TryParse(RunAllTimeoutBox.Text?.Trim(), out var timeoutMinutes) || timeoutMinutes <= 0)
        {
            AppendLog("[批跑] 超时（分钟）必须是正数（默认 60；到点只提示、绝不 kill）——未启动批跑");
            RunAllProgressText.Text = "参数无效：超时（分钟）必须是正数";
            return;
        }
        var selected = ChosenRows().Where(a=>QueueId==null || a.Uid==SingleUid).ToArray();
        if (QueueId == null)
        {
            var holds = GenshinMulti.LoginHolds.Load(GenshinMulti.App.App.ProjectRoot);
            var before = selected.Length;
            selected = selected.Where(a => holds.GetValueOrDefault("R:" + a.Uid) is not { RestoredAt: null }).ToArray();
            if (before != selected.Length) AppendLog($"[批跑] 跳过 {before-selected.Length} 个待重新登录账号");
            if (before > 0 && selected.Length == 0)
            {
                var heldHint = "所选账号均处于掉线暂停状态，请到「双游总览 → 掉线账号」重新采集并验证。";
                RunAllProgressText.Text = heldHint;
                AppendLog("[批跑] 未启动：" + heldHint);
                return;
            }
        }
        var uids = selected.Select(a => a.Uid).ToArray();
        if (uids.Length == 0 || uids.Distinct().Count() != uids.Length ||
            uids.Any(uid => !Regex.IsMatch(uid, @"\A[0-9]+\z")))
        {
            RunAllProgressText.Text = "所选账号或任务无效，请刷新清单";
            return;
        }
        var forceToday = QueueId == null && TglRailForceToday.IsChecked == true;
        var skipGap = QueueId == null && TglRailSkipGap.IsChecked == true;
        var gapMin = 0;
        var gapMax = 0;
        string? manualStopFile = null;

        // 仅星铁单页手动批跑在此过滤与计算账号间隔；双游队列（QueueId != null）由 MultiGameQueueCoordinator 统一控制，绝不双重等待。
        if (QueueId == null)
        {
            var projRoot = GenshinMulti.App.App.ProjectRoot;
            var filter = await Task.Run(() =>
                GenshinMulti.StarRailState.FilterBatchAccounts(projRoot, uids, DateTime.Today, DateTimeOffset.Now, forceToday, skipGap));
            if (filter.LoginHistoryWarning != null)
                AppendLog("[批跑][WARN] " + filter.LoginHistoryWarning);
            if (skipGap)
                AppendLog("[批跑][WARN] 已勾选「跳过间隔」（调试总开关）：账号间随机等待、同账号登录间隔与「今天已跑过」限制本次均不生效");
            else if (forceToday)
                AppendLog("[批跑][INFO] 已勾选「重跑今天」：忽略「今天已跑过」限制，仍遵守同账号登录间隔与账号间随机等待");
            if (filter.SkippedDisabled.Count > 0)
                AppendLog("[批跑] 跳过已禁用的账号：" + string.Join("、", filter.SkippedDisabled));
            if (filter.SkippedToday.Count > 0)
                AppendLog("[批跑] 跳过今天已跑过的账号：" + string.Join("、", filter.SkippedToday));
            if (filter.SkippedInterval.Count > 0)
                AppendLog("[批跑] 跳过登录间隔不足的账号：" + string.Join("；", filter.SkippedInterval.Select(x => $"{x.Uid}（{x.Message}）")));

            if (filter.RunnableUids.Count == 0)
            {
                var hint = filter.SkippedDisabled.Count > 0 && filter.SkippedToday.Count == 0 && filter.SkippedInterval.Count == 0
                    ? "所选账号均已禁用，请先启用账号后再运行。"
                    : filter.SkippedInterval.Count > 0 && filter.SkippedToday.Count == 0
                        ? "所选账号均在登录间隔冷却中；如需临时调试跳过，请勾选「跳过间隔」。"
                        : filter.SkippedToday.Count > 0 && filter.SkippedInterval.Count == 0
                            ? "所选账号今天均已跑过；如需重跑，请勾选「重跑今天」或「跳过间隔」。"
                            : "所选账号均因「已禁用」「今天已跑过」或「登录间隔不足」被跳过。";
                RunAllProgressText.Text = hint;
                AppendLog("[批跑] 未启动：" + hint);
                return;
            }

            var keep = filter.RunnableUids.ToHashSet(StringComparer.Ordinal);
            selected = selected.Where(a => keep.Contains(a.Uid)).ToArray();
            uids = selected.Select(a => a.Uid).ToArray();
            gapMin = filter.GapMinutesMin;
            gapMax = filter.GapMinutesMax;
        }

        using (var probe = GameGate.Enter(GenshinMulti.App.App.ProjectRoot,true,out var reason))
        {
            if (probe == null) { RunAllProgressText.Text = reason; AppendLog(reason); return; }
        }
        var accountCount = selected.Length;
        AppendLog("[批跑] 执行顺序：" + string.Join(" → ", selected.Select(a => a.Name)));
        var gapNote = QueueId != null ? "外层编排器控制" : gapMax > 0 ? $"{gapMin}–{gapMax}分钟" : "0（不等待）";
        AppendLog($"==== 运行已选账号：任务={taskId} 超时={timeoutMinutes}分钟，账号数={accountCount}，账号间隔={gapNote} ====");

        Directory.CreateDirectory(RunAllUiDir);
        if (QueueId == null)
            manualStopFile = Path.Combine(RunAllUiDir, $"manual-{Guid.NewGuid():N}.stop");
        lock (_batchExitLock) _runAllStopFile = manualStopFile;
        _recordedLoginUids.Clear();
        _lastWatchAccount = null;
        _recordedDoneUids.Clear();

        var unavailable = selected.Where(a => a.M7aBinding == "无效" ||
            !_catalogs.TryGetValue(a.Uid,out var tasks) || !tasks.Any(t => t.Id == taskId))
            .Select(a => a.Uid).ToArray();
        var args = BuildRunAllLaunchArguments(
            Path.Combine(_root, "core", "Run-AllAccounts.ps1"), taskId, uids, QueueId==null?timeoutMinutes:queueMinutes,
            RunAllLauncherLogPath, QueueId == null && RunAllKeepGameBox.IsChecked == true, RunAllNoFinalRenewalBox.IsChecked == true, QueueId, unavailable,
            ResolveStarRailGameExe(), gapMin, gapMax, manualStopFile, QueueId==null ? null : _verifySnapshot);
        var startedAtUtc = DateTime.UtcNow;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ResolvePwshPath(),
                Arguments = args,
                UseShellExecute = true,
                Verb = "runas", // 管理员权限（本机 UAC 策略「不提示」→ 静默提权）
                WorkingDirectory = _root,
            };
            BusyRing.IsActive=true;
            lock (_batchExitLock)
            {
                _runAllActive = true;
                _batchExitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _standaloneStopSent = false;
            }
            SetButtonsBusy(runningHandoff:false);
            Process? started=null;
            try { started=await Task.Run(()=>Process.Start(psi)); }
            finally
            {
                if (started == null)
                {
                    TaskCompletionSource<bool>? failedTcs;
                    lock (_batchExitLock)
                    {
                        _runAllActive = false;
                        failedTcs = _batchExitTcs;
                        _batchExitTcs = null;
                        _standaloneStopSent = false;
                    }
                    failedTcs?.TrySetResult(true);
                    BusyRing.IsActive = false;
                    SetButtonsBusy(runningHandoff: false);
                }
            }
            using var proc = started;
            if (proc is null)
            {
                AppendLog("[批跑] 启动失败：Process.Start 返回 null（未启动批跑）");
                return;
            }
            settleTicks=0;
            _runAllPid = proc.Id;
            _runAllProcStartUtc = null;
            try { _runAllProcStartUtc = proc.StartTime.ToUniversalTime(); }
            catch { /* 跨权限读不到启动时刻时降级为只看 PID 存活 */ }
            _runAllStartedAtUtc = startedAtUtc;
            _runAllTask = taskId;
            _runAllTimeout = timeoutMinutes;
            _runAllRunDir = null;
            _runAllLogState = new RunAllLogState();
            _runAllLogOffset = 0;
            _runAllLogRemainder = Array.Empty<byte>();
            WriteRunAllState(finished: false);
            lock (_batchExitLock)
            {
                _runAllActive = true;
                _batchExitTcs ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            BusyRing.IsActive = true;
            SetButtonsBusy(runningHandoff: false);
            RunAllProgressText.Text = $"正在启动 · 0 / {accountCount}";
            RunAllProgressBar.Maximum = accountCount;
            RunAllProgressBar.Value = 0;
            AppendLog($"[批跑] 已以管理员权限启动独立批跑进程 PID={_runAllPid}（界面关闭后批跑继续运行）；输出追加落盘 → {RunAllLauncherLogPath}");
            StartRunAllTimer();
        }
        catch (Exception ex)
        {
            AppendLog("[批跑] 启动失败：" + ex.Message);
            if (_runAllActive && (_runAllTimer == null || !_runAllTimer.IsRunning))
            {
                TaskCompletionSource<bool>? failedTcs;
                lock (_batchExitLock)
                {
                    _runAllActive = false;
                    failedTcs = _batchExitTcs;
                    _batchExitTcs = null;
                    _standaloneStopSent = false;
                }
                failedTcs?.TrySetResult(true);
                BusyRing.IsActive = false;
                SetButtonsBusy(runningHandoff: false);
            }
        }
    }

    internal Task WaitForBatchExitAsync()
    {
        lock (_batchExitLock)
        {
            if (!_runAllActive) return Task.CompletedTask;
            return _batchExitTcs?.Task ?? Task.CompletedTask;
        }
    }

    internal async Task RequestStandaloneSafeStopOnceAsync()
    {
        string? stopFile;
        string? queueId;
        lock (_batchExitLock)
        {
            if (_standaloneStopSent) return;
            _standaloneStopSent = true;
            stopFile = _runAllStopFile;
            queueId = QueueId;
        }

        var stopFileWritten = false;
        if (queueId == null && !string.IsNullOrWhiteSpace(stopFile))
        {
            try
            {
                var parent = Path.GetDirectoryName(stopFile);
                if (!string.IsNullOrWhiteSpace(parent))
                    Directory.CreateDirectory(parent);
                File.WriteAllText(stopFile, "stop");
                stopFileWritten = true;
            }
            catch (Exception ex)
            {
                SafeAppendLog("[停止][WARN] 写入独立批跑停止信号失败：" + ex.Message);
            }
        }

        try
        {
            if (DispatcherQueue is not null && !DispatcherQueue.HasThreadAccess)
            {
                var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (UiDispatch.Post(DispatcherQueue, () => _ = RunStopCurrentOnUiAsync(skipManualStopWrite: true, manualStopAlreadyWritten: stopFileWritten, done)))
                    await done.Task;
                else
                    GenshinMulti.App.App.ReportEvent(new GenshinMulti.LogEvent("WARN", "[停止][WARN] UI 调度器不可用，已跳过发送独立批跑停止指令"));
            }
            else
            {
                await RunStopCurrentOnUiAsync(skipManualStopWrite: true, manualStopAlreadyWritten: stopFileWritten);
            }
        }
        catch (Exception ex)
        {
            SafeAppendLog("[停止][WARN] 发送独立批跑停止指令异常：" + ex.Message);
        }
    }

    private async Task RunStopCurrentOnUiAsync(bool skipManualStopWrite, bool manualStopAlreadyWritten, TaskCompletionSource<bool>? done = null)
    {
        try
        {
            await StopRunAllCurrentAsync(skipManualStopWrite, manualStopAlreadyWritten);
            done?.TrySetResult(true);
        }
        catch (Exception ex)
        {
            SafeAppendLog("[停止][WARN] 发送独立批跑停止指令异常：" + ex.Message);
            done?.TrySetResult(false);
        }
    }

    private void SafeAppendLog(string message)
    {
        try
        {
            if (DispatcherQueue is not null && !DispatcherQueue.HasThreadAccess)
            {
                GenshinMulti.App.App.ReportEvent(new GenshinMulti.LogEvent("WARN", message));
                UiDispatch.Post(DispatcherQueue, () => AppendLog(message));
            }
            else
            {
                AppendLog(message);
            }
        }
        catch
        {
            try { GenshinMulti.App.App.ReportEvent(new GenshinMulti.LogEvent("WARN", message)); } catch { }
        }
    }

    /// <summary>
    /// 构造批跑进程命令行（UseShellExecute=true 走 Arguments 字符串）：
    /// -NoProfile -ExecutionPolicy Bypass -Command "& { & '&lt;脚本&gt;' -TaskId '&lt;任务&gt;' -TimeoutMinutes &lt;N&gt; [开关…] *>> '&lt;日志&gt;' }"
    /// 路径含中文/空格：统一用 PowerShell 单引号字符串（内部单引号写两个）。
    /// </summary>
    private static string BuildRunAllLaunchArguments(string scriptPath, string taskId, string[] uids,
        double timeoutMinutes, string launcherLog, bool keepGameRunning, bool noFinalRenewal, string? queueId, string[] unavailable,
        string? gameExe = null, int gapMinutesMin = 0, int gapMinutesMax = 0, string? stopFile = null, string? verifySnapshot = null)
    {
        static string Q(string value) => QuotePsSingle(value);
        var sb = new System.Text.StringBuilder();
        sb.Append("-NoProfile -ExecutionPolicy Bypass -Command \"& { & ").Append(Q(scriptPath));
        if (uids.Length == 0) throw new ArgumentException("未勾选账号");
        sb.Append(" -Accounts ").Append(Q(string.Join(",", uids)));
        sb.Append(" -TaskId ").Append(Q(taskId));
        sb.Append(" -TimeoutMinutes ").Append(timeoutMinutes.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(gameExe)) sb.Append(" -GameExe ").Append(Q(gameExe.Trim()));
        if (unavailable.Length > 0) sb.Append(" -Unavailable ").Append(Q(string.Join(",", unavailable)));
        if (queueId != null && verifySnapshot != null) sb.Append(" -VerifySnapshot ").Append(Q(verifySnapshot));
        if (queueId != null)
        {
            using var host = System.Diagnostics.Process.GetCurrentProcess();
            sb.Append(" -QueueId ").Append(Q(queueId)).Append(" -HostStamp ")
                .Append(Q($"{host.Id}:{host.StartTime.ToUniversalTime().Ticks}"));
        }
        // 防双重等待：QueueId 存在时绝不传递脚本内 Gap 参数
        if (queueId == null && gapMinutesMax > 0)
        {
            sb.Append(" -GapMinutesMin ").Append(Math.Max(0, gapMinutesMin).ToString(CultureInfo.InvariantCulture));
            sb.Append(" -GapMinutesMax ").Append(Math.Max(Math.Max(0, gapMinutesMin), gapMinutesMax).ToString(CultureInfo.InvariantCulture));
        }
        if (queueId == null && !string.IsNullOrWhiteSpace(stopFile))
            sb.Append(" -StopFile ").Append(Q(stopFile));
        if (keepGameRunning) sb.Append(" -KeepGameRunning");
        if (noFinalRenewal) sb.Append(" -NoFinalRenewal");
        sb.Append(" *>> ").Append(Q(launcherLog)).Append(" }\"");
        return sb.ToString();
    }

}
