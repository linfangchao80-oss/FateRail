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
using System.Threading.Tasks;

namespace StarRailHandoff.App;

public sealed partial class RailPanel
{
    // ── 批跑进度轮询（每 2.5 秒读 run.log 新增部分）────────────────────────

    private void StartRunAllTimer()
    {
        _runAllTimer ??= CreateRunAllTimer();
        _runAllTimer.Start();
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer CreateRunAllTimer()
    {
        var t = DispatcherQueue.CreateTimer();
        t.Interval = TimeSpan.FromSeconds(2.5);
        t.Tick += (_, _) => OnRunAllTick();
        return t;
    }

    private void StopRunAllTimer() => _runAllTimer?.Stop();

    /// <summary>批跑轮询：定位本轮目录 → 增量读 run.log 转发/解析 → 更新进度 → 结束判定。</summary>
    private RunAllAccountProgress? _lastWatchAccount;
    private GenshinMulti.ActivityWatch _idleWatch = new();
    private readonly Stopwatch _stepClock = new();
    private bool _idleStopSent;
    private TimeSpan _idleLimit;

    private async Task CheckStandaloneProgressAsync()
    {
        var current=_runAllLogState.CurrentAccount;
        if (QueueId!=null || current==null || AssistantStep is not string step) return;
        if (!ReferenceEquals(current,_lastWatchAccount))
        {
            _idleLimit=TimeSpan.FromMinutes(GenshinMulti.Automation.Load(GenshinMulti.App.App.ProjectRoot).RailIdle);
            _lastWatchAccount=current;
            _idleWatch=new();
            _stepClock.Restart();
            _idleStopSent=false;
        }
        if(_idleStopSent || !_idleWatch.Stalled(_stepClock.Elapsed,step,_idleLimit)) return;
        _idleStopSent=true;
        AppendLog("[批跑] 长时间没有任务进展，停止本批并保留现场");
        _=RunHost.Instance.NotifyQqAsync(GenshinMulti.QqNotifyCategory.FailureAlert,
            "星铁"+GenshinMulti.GroupReport.Tail(current.Uid)+" · 长时间无进展，请检查登录状态和助手。尚未确认掉线。");
        try {
            // The worker controls the assistant. The desktop also fences the batch.
            string? stop;
            lock(_batchExitLock) stop=_runAllStopFile;
            if(!string.IsNullOrEmpty(stop)) await File.WriteAllTextAsync(stop,"stop");
            else await StopRunAllCurrentAsync();
        }
        catch(Exception) { AppendLog("[批跑] 未确认助手停止，请人工检查，不继续切号"); }
    }

    private void MarkExpired(string uid)
    {
        if (!Regex.IsMatch(uid,@"\A[0-9]{1,20}\z") || (QueueId!=null && uid!=SingleUid)) return;
        try
        {
            var project=GenshinMulti.App.App.ProjectRoot;
            GenshinMulti.LoginHolds.MarkExpired(project,"R:"+uid);
            _=RunHost.Instance.QueueExpiryAsync("R:"+uid);
        }
        catch(Exception){AppendLog("无法保存掉线记录，请检查权限和备份");}
    }

    private bool readingTick;
    private int settleTicks;
    private async void OnRunAllTick()
    {
        if(readingTick || !_runAllActive)return;
        readingTick=true;
        try
        {
            if (_runAllRunDir is null)
            {
                var dir = await Task.Run(()=>FindRunDirAfter(_runAllStartedAtUtc));
                if (dir is not null && File.Exists(Path.Combine(dir, "run.log")))
                {
                    _runAllRunDir = dir;
                    AppendLog($"[批跑] 本轮目录：{dir}");
                    WriteRunAllState(finished: false); // 定位到后回填 runDir
                }
            }

            ForwardNewRunLogLines();
            await CheckStandaloneProgressAsync();
            UpdateRunAllProgressUi();

            var alive = IsTrackedProcessAlive(_runAllPid, out var actualStartUtc);
            var timeMatch = RunAllStateFile.StartTimesMatch(_runAllProcStartUtc, actualStartUtc);
            // 结束判定：run.log 出现「==== 批跑结束」行，或后台进程已退出（含 PID 被复用的时刻不符）
            if (_runAllLogState.Ended && alive && timeMatch && ++settleTicks<=8)return;
            if (!_runAllLogState.Ended && (!alive || !timeMatch) && ++settleTicks<=3)return;
            if (_runAllLogState.Ended || !alive || !timeMatch)
            {
                ForwardNewRunLogLines(); // 进程刚退出时补读最后一段（结束行可能刚落盘）
                FinishRunAllRun(_runAllLogState.Ended);
            }
        }
        catch (Exception ex)
        {
            AppendLog("[批跑][轮询] " + ex.Message);
        }finally{readingTick=false;}
    }

    /// <summary>读 run.log 新增行：解析进状态 + 带 [批跑] 前缀转发进日志面板。</summary>
    private void ForwardNewRunLogLines()
    {
        var any = false;
        foreach (var line in ReadNewRunLogLines())
        {
            RunAllLogParser.ParseLine(_runAllLogState, line);
            AppendLog("[批跑] " + line);
            any = true;
        }
        if (any) PersistStarRailBatchProgress();
    }

    /// <summary>
    /// 幂等持久化星铁批跑进度（交棒有明确结果且未过期才记 out\login-history.json，交棒 exit=0 即记 StarRail\out\state\yyyyMMdd.json）：
    /// 轮询期间实时落盘，收尾（含中途手动停止/异常中断）再按 summary.json 兜底一次，确保已完成账号绝不丢失记录。
    /// </summary>
    private void PersistStarRailBatchProgress(IReadOnlyList<RunAllSummaryRow>? summaryRows = null)
    {
        try
        {
            var projRoot = GenshinMulti.App.App.ProjectRoot;
            var dayKey = (_runAllStartedAtUtc == default ? DateTime.Now : _runAllStartedAtUtc.ToLocalTime()).ToString("yyyyMMdd");
            var source = QueueId != null ? _queueLoginSource : "gui";

            foreach (var acc in _runAllLogState.Accounts)
            {
                if (string.IsNullOrWhiteSpace(acc.Uid)) continue;
                if (acc.LoginExpired || summaryRows?.Any(r=>r.Uid==acc.Uid && r.CredentialStatus=="LOGIN_EXPIRED")==true)
                {
                    MarkExpired(acc.Uid);
                    continue;
                }
                if ((acc.EnterAt.HasValue || acc.HandoffExit=="0") && _recordedLoginUids.Add(acc.Uid))
                {
                    var at = acc.EnterAt.HasValue
                        ? new DateTimeOffset(DateTime.SpecifyKind(acc.EnterAt.Value, DateTimeKind.Local))
                        : new DateTimeOffset(_runAllStartedAtUtc).ToLocalTime();
                    GenshinMulti.StarRailState.RecordLogin(projRoot, acc.Uid, at, source);
                    if (QueueId != null && string.Equals(acc.Uid, SingleUid, StringComparison.Ordinal))
                        LastQueueLoginAt = at;
                }
                if (acc.HandoffExit == "0" && _recordedDoneUids.Add(acc.Uid))
                {
                    GenshinMulti.StarRailState.AddDoneState(projRoot, dayKey, acc.Uid);
                }
            }

            if (summaryRows != null)
            {
                foreach (var r in summaryRows)
                {
                    if (string.IsNullOrWhiteSpace(r.Uid)) continue;
                    if (r.CredentialStatus=="LOGIN_EXPIRED" || _runAllLogState.Accounts.Any(a=>a.Uid==r.Uid && a.LoginExpired))
                    {
                        MarkExpired(r.Uid);
                        continue;
                    }
                    var entered = r.Step=="交棒" && r.Exit is 0 or 1;
                    if (entered && _recordedLoginUids.Add(r.Uid))
                    {
                        var enter=_runAllLogState.Accounts.FirstOrDefault(a=>a.Uid==r.Uid)?.EnterAt ?? r.EnterAt;
                        var at=enter.HasValue ? new DateTimeOffset(DateTime.SpecifyKind(enter.Value,DateTimeKind.Local)) : new DateTimeOffset(_runAllStartedAtUtc).ToLocalTime();
                        GenshinMulti.StarRailState.RecordLogin(projRoot, r.Uid, at, source);
                        if (QueueId != null && string.Equals(r.Uid, SingleUid, StringComparison.Ordinal) && LastQueueLoginAt == null)
                            LastQueueLoginAt = at;
                    }
                    if (!r.Failed && r.Step == "交棒" && _recordedDoneUids.Add(r.Uid))
                    {
                        GenshinMulti.StarRailState.AddDoneState(projRoot, dayKey, r.Uid);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppendLog("[批跑][状态持久化][WARN] " + ex.Message);
        }
    }

    /// <summary>
    /// 在 out\full-run\ 下找「启动时刻之后出现」的最新 yyyyMMdd-HHmmss 目录 = 本轮目录。
    /// 旧轮次（失败即停的）目录创建时刻更早，不会被误认；目录名与创建时刻双重校验。
    /// </summary>
    private string? FindRunDirAfter(DateTime startedAtUtc)
    {
        var baseDir = Path.Combine(_root, "out", "full-run");
        if (!Directory.Exists(baseDir)) return null;
        var nameRe = new Regex(@"^\d{8}-\d{6}$");
        var startedLocal = startedAtUtc.ToLocalTime();
        string? best = null;
        foreach (var d in Directory.EnumerateDirectories(baseDir))
        {
            var name = Path.GetFileName(d);
            if (!nameRe.IsMatch(name)) continue;
            if (Directory.GetCreationTimeUtc(d)<startedAtUtc.AddSeconds(-15))continue;
            if (QueueId != null)
            {
                var marker = Path.Combine(d,"queue.id");
                if (!File.Exists(marker) || File.ReadAllText(marker).Trim()!=QueueId) continue;
            }
            DateTime createdUtc;
            try { createdUtc = Directory.GetCreationTimeUtc(d); } catch { continue; }
            if (createdUtc < startedAtUtc.AddSeconds(-15)) continue;
            if (DateTime.TryParseExact(name, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var byName) && byName < startedLocal.AddSeconds(-30)) continue;
            if (best is null || string.CompareOrdinal(name, Path.GetFileName(best)) > 0) best = d;
        }
        return best;
    }

    /// <summary>
    /// 增量读取本轮 run.log 的新增行（只读新字节，不整文件重读；FileShare.ReadWrite 共享打开，
    /// 不与写入方冲突）。还没有换行符的半行留在缓存里等下一轮，避免转发被截断的行。
    /// </summary>
    private List<string> ReadNewRunLogLines()
    {
        var lines = new List<string>();
        if (_runAllRunDir is null) return lines;
        var path = Path.Combine(_runAllRunDir, "run.log");
        if (!File.Exists(path)) return lines;

        byte[] chunk;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (fs.Length < _runAllLogOffset)
            {
                // 文件被截断重建（正常流程不会发生）：从头再来
                _runAllLogOffset = 0;
                _runAllLogRemainder = Array.Empty<byte>();
            }
            if (fs.Length == _runAllLogOffset) return lines;
            fs.Seek(_runAllLogOffset, SeekOrigin.Begin);
            chunk = new byte[fs.Length - _runAllLogOffset];
            var read = 0;
            while (read < chunk.Length)
            {
                var n = fs.Read(chunk, read, chunk.Length - read);
                if (n <= 0) break;
                read += n;
            }
            if (read < chunk.Length) Array.Resize(ref chunk, read);
            _runAllLogOffset += read;
        }

        var all = new byte[_runAllLogRemainder.Length + chunk.Length];
        Buffer.BlockCopy(_runAllLogRemainder, 0, all, 0, _runAllLogRemainder.Length);
        Buffer.BlockCopy(chunk, 0, all, _runAllLogRemainder.Length, chunk.Length);

        // UTF-8 的多字节序列内部不可能出现 0x0A：按最后一个换行切分即保证不切断字符
        var lastNl = Array.LastIndexOf(all, (byte)'\n');
        if (lastNl < 0)
        {
            _runAllLogRemainder = all;
            return lines;
        }
        var complete = new byte[lastNl + 1];
        Buffer.BlockCopy(all, 0, complete, 0, complete.Length);
        _runAllLogRemainder = all[(lastNl + 1)..];

        var text = System.Text.Encoding.UTF8.GetString(complete);
        if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..]; // 容忍 BOM
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length > 0) lines.Add(line);
        }
        return lines;
    }

    /// <summary>界面重启后接入进行中的批跑：整份 run.log 全量解析，只把最近 40 行转发进日志面板。</summary>
    private void AttachRunAllLog()
    {
        if (_runAllRunDir is null) return;
        var path = Path.Combine(_runAllRunDir, "run.log");
        if (!File.Exists(path)) return;
        List<string> all = new();
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            using var sr = new StreamReader(fs, System.Text.Encoding.UTF8);
            all.AddRange(sr.ReadToEnd().Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0));
            _runAllLogOffset = fs.Length;
        }
        _runAllLogRemainder = Array.Empty<byte>();
        foreach (var line in all) RunAllLogParser.ParseLine(_runAllLogState, line);
        var tail = all.Skip(Math.Max(0, all.Count - 40)).ToList();
        AppendLog($"[批跑] —— 重新接入进行中的批跑，下面转发 run.log 最近 {tail.Count} 行（完整日志：{path}）");
        foreach (var line in tail) AppendLog("[批跑] " + line);
    }

    /// <summary>进度文本 + 确定进度条（完成口径：该账号出现「③ 交棒结束」）。</summary>
    private void UpdateRunAllProgressUi()
    {
        var st = _runAllLogState;
        var total = st.Total > 0 ? st.Total : Math.Max(st.Accounts.Count, 1);
        RunAllProgressBar.Maximum = total;
        RunAllProgressBar.Value = Math.Min(st.CompletedCount, total);
        RunAllProgressText.Text = !string.IsNullOrEmpty(st.GapText)
            ? st.GapText
            : st.CurrentAccount is { } cur && cur.Total > 0
                ? $"正在运行第 {cur.Index}/{cur.Total} 个：{cur.Name}"
                : "批跑运行中（准备中）";
    }

    /// <summary>
    /// 本轮结束：读 summary.json 输出每个账号的结果汇总（缺失时用 run.log 汇总段落回退）→
    /// 进度文本写最终结果 → 中途失败/异常中断在日志明确提示 → 刷新账号清单与小助手空闲状态。
    /// </summary>
    private void FinishRunAllRun(bool endMarkerSeen)
    {
        StopRunAllTimer();

        var rows = ReadSummaryRows(_runAllRunDir);
        if (rows.Count == 0) rows = _runAllLogState.SummaryRows;
        PersistStarRailBatchProgress(rows);
        foreach (var r in rows)
            AppendLog($"[批跑] 汇总 {r.Index}. {r.Name}（UID={r.Uid}）实例={r.Instance} 步骤={r.Step} exit={r.Exit} 结果={r.Result} 凭证={r.CredentialText}");

        var finalText = rows.Count > 0
            ? RunAllLogParser.BuildFinalResultFromSummary(rows)
            : RunAllLogParser.BuildFinalResultText(_runAllLogState);
        if (_runAllLogState.Stopped || !endMarkerSeen)
            finalText = "批跑中止 · " + finalText;
        AppendLog("[批跑] " + finalText);
        if (!endMarkerSeen)
            AppendLog("[批跑] 批跑异常中断：后台进程已退出，run.log 里没有「==== 批跑结束」标记，请查看日志排查");

        RunAllProgressText.Text = finalText;
        WriteRunAllState(finished: true);
        var queued = QueueId != null;
        if (queued)
        {
            // A matching terminal report and permission to launch the next game are separate checks.
            QueueComplete = RunAllLogParser.ReportComplete(rows, expected, endMarkerSeen, _runAllLogState.Stopped);
            if(!QueueComplete)QueueProblem=!endMarkerSeen?"缺少批跑结束标记":_runAllLogState.Stopped?"脚本主动安全中止": "汇总与所选账号或任务步骤不一致";
            QueueVerified=QueueComplete && rows.Count==1 && rows[0].Uid==SingleUid &&
                rows[0].CredentialStatus=="VERIFIED" && !_runAllLogState.Accounts.Any(a=>a.LoginExpired);
            QueueFailed = rows.Count(r => r.Failed);
            QueueLoginExpired = QueueComplete && rows.Any(r => r.Uid == SingleUid && r.Failed &&
                (r.CredentialStatus == "LOGIN_EXPIRED" || _runAllLogState.Accounts.Any(a => a.Uid == r.Uid && a.LoginExpired)));
            QueueSummary = $"星铁成功 {rows.Count - QueueFailed}，失败 {QueueFailed}";
            QueueId = null;
        }
        LastDetail = RunAllLogParser.QqBatch(rows,
            queued ? expected.Length : _runAllLogState.Total, endMarkerSeen, queued ? QueueComplete : !_runAllLogState.Stopped,
            _runAllLogState,_runAllStartedAtUtc.ToLocalTime(),DateTime.Now,
            GenshinMulti.AccountNotes.ForGroup(GenshinMulti.App.App.ProjectRoot,true));
        BatchNotification=queued ? Task.CompletedTask : RunHost.Instance.NotifyQqAsync(GenshinMulti.QqNotifyCategory.PerGameReport, LastDetail);
        string? stopFileToDelete;
        TaskCompletionSource<bool>? batchExitTcs;
        lock (_batchExitLock)
        {
            stopFileToDelete = _runAllStopFile;
            _runAllStopFile = null;
            _runAllActive = false;
            batchExitTcs = _batchExitTcs;
            _batchExitTcs = null;
            _standaloneStopSent = false;
        }
        if (!string.IsNullOrEmpty(stopFileToDelete))
        {
            try { if (File.Exists(stopFileToDelete)) File.Delete(stopFileToDelete); } catch { }
        }
        batchExitTcs?.TrySetResult(true);
        BusyRing.IsActive = false;
        SetButtonsBusy(runningHandoff: false);
        // 批跑收尾续期会把清单指向最新快照 → 结束后刷新账号清单与小助手空闲状态
        if(!queued){
            _ = LoadAccountsAsync();
            _ = RefreshAssistantIdleAsync();
        }
    }

    /// <summary>读本轮 summary.json（兼容空文件 / 单对象 / 数组三种形态；损坏返回空表）。</summary>
    private static List<RunAllSummaryRow> ReadSummaryRows(string? runDir)
    {
        if (runDir is null) return new List<RunAllSummaryRow>();
        var path = Path.Combine(runDir, "summary.json");
        try
        {
            if (File.Exists(path)) return RunAllLogParser.TryParseSummaryJson(File.ReadAllText(path));
        }
        catch { /* 读不到就当没有汇总数据 */ }
        return new List<RunAllSummaryRow>();
    }

    // ── 批跑状态文件（out\full-run-ui\state.json）与界面重启恢复 ─────────────

    /// <summary>写状态文件：pid / 启动时刻 / runDir（定位到后回填）/ task / timeout / finished。</summary>
    private void WriteRunAllState(bool finished)
    {
        try
        {
            Directory.CreateDirectory(RunAllUiDir);
            string? stopFile;
            lock (_batchExitLock) stopFile = _runAllStopFile;
            File.WriteAllText(RunAllStatePath, RunAllStateFile.Serialize(new RunAllStateInfo
            {
                Pid = _runAllPid,
                StartedAtUtc = _runAllStartedAtUtc,
                ProcessStartUtc = _runAllProcStartUtc,
                RunDir = _runAllRunDir,
                Task = _runAllTask,
                Timeout = _runAllTimeout,
                Finished = finished,
                StopFile = stopFile,
            }));
        }
        catch (Exception ex) { AppendLog("[批跑][状态] " + ex.Message); }
    }

    /// <summary>读状态文件（缺失 / 损坏返回 null：当作没有运行中的批跑）。</summary>
    private RunAllStateInfo? ReadRunAllState()
    {
        try
        {
            if (!File.Exists(RunAllStatePath)) return null;
            return RunAllStateFile.TryParse(File.ReadAllText(RunAllStatePath));
        }
        catch { return null; }
    }

    /// <summary>
    /// PID 是否存活，并取其启动时刻（跨权限读不到启动时刻时返回 null：降级为只看存活）。
    /// 不用进程名判断——机器上会有多个 pwsh。
    /// </summary>
    private static bool IsTrackedProcessAlive(int pid, out DateTime? startUtc)
    {
        startUtc = null;
        if (pid <= 0) return false;
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited) return false;
            try { startUtc = p.StartTime.ToUniversalTime(); }
            catch { /* 读不到启动时刻（权限不同）时不做复用校验 */ }
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// 界面启动时恢复：批跑还在跑 → 进入「批跑运行中」并接上进度显示与日志转发；
    /// 上一轮已结束 → 显示最终结果并写「上一轮批跑：&lt;结果&gt;（目录 …）」；
    /// 上一轮异常中断 → 如实显示。判定 = 状态文件（PID 存活 + 启动时刻一致 + 未标记结束）。
    /// </summary>
    private void FlushExpiryAlerts()
    {
        var project=GenshinMulti.App.App.ProjectRoot;
        if (!GenshinMulti.LoginHolds.TryLoad(project,out var rows)) return;
        foreach(var kv in rows.Where(x=>x.Key.StartsWith("R:") && x.Value is {RestoredAt:null,AlertPending:true}))
            _=RunHost.Instance.QueueExpiryAsync(kv.Key);
    }

    private void RestoreRunAllState()
    {
        try
        {
            RunAllLogParser.ReplayRecent(GenshinMulti.App.App.ProjectRoot,DateTime.Now,AppendLog);
            FlushExpiryAlerts();
            var info = ReadRunAllState();
            if (info is null)
            {
                // 没有状态文件（从未启动过 / 文件损坏）：有已结束的上一轮就显示它的结果
                var lastDir = FindLatestFinishedRunDir();
                if (lastDir is not null) ShowLastRunResult(lastDir, "上一轮批跑");
                return;
            }

            var alive = IsTrackedProcessAlive(info.Pid, out var actualStartUtc);
            var timeMatch = RunAllStateFile.StartTimesMatch(info.ProcessStartUtc ?? info.StartedAtUtc, actualStartUtc);
            var hasEnd = info.RunDir is not null && RunLogHasEndMarker(info.RunDir);
            var presence = RunAllStateFile.Judge(info, alive, timeMatch, hasEnd);

            switch (presence)
            {
                case RunAllPresence.Running:
                    _runAllPid = info.Pid;
                    _runAllStartedAtUtc = info.StartedAtUtc;
                    _runAllProcStartUtc = info.ProcessStartUtc ?? info.StartedAtUtc;
                    _runAllTask = info.Task;
                    _runAllTimeout = info.Timeout;
                    _runAllRunDir = info.RunDir is not null && File.Exists(Path.Combine(info.RunDir, "run.log"))
                        ? info.RunDir : null;
                    lock (_batchExitLock)
                    {
                        _runAllActive = true;
                        _batchExitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        _standaloneStopSent = false;
                        _runAllStopFile = info.StopFile;
                    }
                    AppendLog($"[批跑] 检测到正在进行的批跑（PID={info.Pid} 任务={info.Task}），已接入进度显示与日志转发"
                              + (_runAllRunDir is null ? "" : $"；本轮目录：{_runAllRunDir}"));
                    if (_runAllRunDir is null)
                    {
                        _runAllRunDir = FindRunDirAfter(_runAllStartedAtUtc);
                        if (_runAllRunDir is not null) AppendLog($"[批跑] 本轮目录：{_runAllRunDir}");
                    }
                    AttachRunAllLog();
                    UpdateRunAllProgressUi();
                    BusyRing.IsActive = true;
                    SetButtonsBusy(runningHandoff: false);
                    StartRunAllTimer();
                    break;
                case RunAllPresence.Finished:
                    var finishedDir = info.RunDir ?? FindLatestFinishedRunDir();
                    if (finishedDir is not null) ShowLastRunResult(finishedDir, "上一轮批跑");
                    else AppendLog("[批跑] 上一轮批跑已结束（找不到日志目录）");
                    break;
                case RunAllPresence.Aborted:
                    if(info.RunDir!=null) RestoreExpired(info.RunDir,ReadSummaryRows(info.RunDir));
                    AppendLog("[批跑] 上一轮批跑异常中断（进程已不在，日志没有结束标记）"
                              + (info.RunDir is null ? "" : $"（目录 {info.RunDir}）"));
                    RunAllProgressText.Text = "上一轮批跑异常中断";
                    break;
            }
        }
        catch (Exception ex)
        {
            AppendLog("[批跑][恢复] " + ex.Message);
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

    /// <summary>展示上一轮结果：进度文本写最终结果，日志写「上一轮批跑：&lt;结果&gt;（目录 …）」。</summary>
    private void ShowLastRunResult(string runDir, string prefix)
    {
        var rows = ReadSummaryRows(runDir);
        string finalText;
        if (rows.Count > 0)
        {
            finalText = RunAllLogParser.BuildFinalResultFromSummary(rows);
        }
        else
        {
            // summary.json 缺失时读 run.log 末尾自己推（整份解析是纯函数，输入行文本）
            var lines = new List<string>();
            try
            {
                var logPath = Path.Combine(runDir, "run.log");
                if (File.Exists(logPath))
                    lines.AddRange(File.ReadAllText(logPath).Split('\n').Select(l => l.TrimEnd('\r')));
            }
            catch { }
            finalText = RunAllLogParser.BuildFinalResultText(RunAllLogParser.ParseLines(lines));
        }
        RestoreExpired(runDir,rows);
        SyncFinishedRunDirIfToday(runDir, rows);
        RunAllProgressText.Text = finalText;
        AppendLog($"{prefix}：{finalText}（目录 {runDir}）");
    }

    /// <summary>run.log 末尾是否有「==== 批跑结束」标记（只读文件末尾 8KB，共享打开）。</summary>
    private void RestoreExpired(string runDir,IReadOnlyList<RunAllSummaryRow> rows)
    {
        if (!DateTime.TryParseExact(Path.GetFileName(runDir),"yyyyMMdd-HHmmss",CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal,out var start)) return;
        var uids=rows.Where(r=>r.CredentialStatus=="LOGIN_EXPIRED").Select(r=>r.Uid).ToHashSet();
        var log=Path.Combine(runDir,"run.log");
        if(File.Exists(log))
            foreach(var acc in RunAllLogParser.ParseLines(File.ReadAllLines(log)).Accounts)
                if(acc.LoginExpired) uids.Add(acc.Uid);
        foreach(var uid in uids)
            GenshinMulti.LoginHolds.ReplayRailExpiry(GenshinMulti.App.App.ProjectRoot,uid,start);
        FlushExpiryAlerts();
    }

    internal static bool RunLogHasEndMarker(string runDir)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(runDir)) return false;
            var path = Path.Combine(runDir, "run.log");
            if (!File.Exists(path)) return false;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var len = (int)Math.Min(fs.Length, 8192);
            fs.Seek(fs.Length - len, SeekOrigin.Begin);
            var buf = new byte[len];
            var read = fs.Read(buf, 0, len);
            return System.Text.Encoding.UTF8.GetString(buf, 0, read)
                .Contains("==== 批跑结束", StringComparison.Ordinal);
        }
        catch { return false; }
    }

    /// <summary>out\full-run\ 下最近一个「已正常结束」的 yyyyMMdd-HHmmss 目录。</summary>
    private string? FindLatestFinishedRunDir()
    {
        var baseDir = Path.Combine(_root, "out", "full-run");
        if (!Directory.Exists(baseDir)) return null;
        var nameRe = new Regex(@"^\d{8}-\d{6}$");
        foreach (var d in Directory.EnumerateDirectories(baseDir)
                     .OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal))
        {
            if (!nameRe.IsMatch(Path.GetFileName(d))) continue;
            if (RunLogHasEndMarker(d)) return d;
        }
        return null;
    }

    /// <summary>
    /// 批跑运行中的「停止」：向**当前正在跑的账号**绑定的小助手实例发停止指令
    /// （core\Handoff.ps1 -Stop -TargetUid &lt;当前账号UID&gt;，实例由 Handoff.ps1 自己解析）。
    /// 当前账号 UID 取 run.log 最新「######## [n/total] …（UID=…）」行；还处在切号/进游戏
    /// 阶段（小助手任务未启动）时只提示不动作。批跑「任一步失败即停止」，停止当前任务后批跑
    /// 会在该账号停下、不继续后面的账号——绝不强杀批跑进程。
    /// </summary>
    /// <summary>界面关闭期间后台批跑结束、重新打开界面时，补齐当天已完成账号的幂等状态同步。</summary>
    private void SyncFinishedRunDirIfToday(string runDir, IReadOnlyList<RunAllSummaryRow> rows)
    {
        try
        {
            var dirName = Path.GetFileName(runDir) ?? "";
            var todayKey = DateTime.Today.ToString("yyyyMMdd");
            if (!dirName.StartsWith(todayKey, StringComparison.Ordinal)) return;
            var projRoot = GenshinMulti.App.App.ProjectRoot;
            var logPath = Path.Combine(runDir, "run.log");
            if (File.Exists(logPath))
            {
                var parsed = RunAllLogParser.ParseLines(File.ReadAllText(logPath).Split('\n').Select(l => l.TrimEnd('\r')));
                foreach (var acc in parsed.Accounts)
                {
                    if (string.IsNullOrWhiteSpace(acc.Uid)) continue;
                    if (acc.LoginExpired || rows.Any(r=>r.Uid==acc.Uid && r.CredentialStatus=="LOGIN_EXPIRED")) continue;
                    if (acc.EnterAt.HasValue)
                        GenshinMulti.StarRailState.RecordLogin(projRoot, acc.Uid, new DateTimeOffset(DateTime.SpecifyKind(acc.EnterAt.Value, DateTimeKind.Local)), "gui");
                    if (acc.HandoffExit == "0")
                        GenshinMulti.StarRailState.AddDoneState(projRoot, todayKey, acc.Uid);
                }
            }
            foreach (var r in rows)
            {
                if (!string.IsNullOrWhiteSpace(r.Uid) && !r.Failed && r.Step == "交棒" && r.CredentialStatus!="LOGIN_EXPIRED")
                    GenshinMulti.StarRailState.AddDoneState(projRoot, todayKey, r.Uid);
            }
        }
        catch { }
    }

    private Task StopRunAllCurrentAsync() => StopRunAllCurrentAsync(skipManualStopWrite: false, manualStopAlreadyWritten: false);

    private async Task StopRunAllCurrentAsync(bool skipManualStopWrite, bool manualStopAlreadyWritten)
    {
        var wroteManualStop = manualStopAlreadyWritten;
        string? stopFile;
        lock (_batchExitLock) stopFile = _runAllStopFile;
        if (!skipManualStopWrite && QueueId == null && !string.IsNullOrEmpty(stopFile))
        {
            try
            {
                Directory.CreateDirectory(RunAllUiDir);
                File.WriteAllText(stopFile, "stop");
                wroteManualStop = true;
            }
            catch (Exception ex) { AppendLog("[停止][WARN] 写入批跑停止信号失败：" + ex.Message); }
        }
        var cur = _runAllLogState.CurrentAccount;
        var uid = cur?.Uid;
        var handoffRunning = cur is not null && cur.HandoffStarted && !cur.Completed;
        if (string.IsNullOrEmpty(uid) || !handoffRunning)
        {
            AppendLog(wroteManualStop
                ? "[停止] 已发送批跑停止信号，将在当前间隔或步骤结束后安全停止（已完成的账号记录会保留）"
                : "[停止] 当前没有正在运行的小助手任务可停止"
                  + (cur is null ? "（run.log 里还没有账号进度标记）" : "（当前账号还在切号/进游戏阶段，或交棒已结束）"));
            return;
        }
        AppendLog($"[停止] 已请求停止当前账号的任务（第 {cur!.Index}/{cur.Total} 个：{cur.Name} UID={uid}）；批跑将在该账号停止后结束，不会继续后面的账号（此前已完成账号的记录会保留）");
        await Task.Run(async () =>
        {
            var code = await RunPwshAsync(new[]
            {
                "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                Path.Combine(_root, "core", "Handoff.ps1"), "-Stop", "-TargetUid", uid
            }, "Stop");
            AppendLog($"[Stop] 结束 exit={code}");
        });
    }

}
