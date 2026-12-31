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
    // ── B1/B2：切号进游戏 / 仅进入游戏（原逻辑不变）───────────────────────

    private async void SwitchEnterButton_Click(object sender, RoutedEventArgs e)
        => await RunPipelineAsync(switchFirst: true);

    private async void EnterOnlyButton_Click(object sender, RoutedEventArgs e)
        => await RunPipelineAsync(switchFirst: false);

    private async Task RunPipelineAsync(bool switchFirst)
    {
        void Reject(string message)
        {
            EntryNotice.Text = FailText.Text = message;
            StatusBadge.SetKind(FailText, StatusKind.Error);
            AppendLog("[进游戏] " + message);
        }
        if (_running || _runAllActive) { Reject("已有任务在运行，请等待当前任务结束。"); return; }
        var uid = UidBox.Text?.Trim() ?? "";
        var snapshot = "";
        var snapshotPath = "";
        if (switchFirst)
        {
            snapshot = SnapshotBox.SelectedItem as string ?? "";
            if (snapshot.Length == 0 || uid.Length == 0)
            {
                Reject("请先选择要切换的账号和凭证快照。");
                return;
            }
            snapshotPath = Path.Combine(_root, "out", "srcreds", snapshot);
            if (!File.Exists(snapshotPath)) { Reject("找不到凭证快照，请刷新后重新选择。"); return; }
        }
        else
        {
            if (GameGate.RailOpen) { Reject("星铁已在运行，请切换到游戏窗口。"); return; }
            string current = "";
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\miHoYo\崩坏：星穹铁道");
                var name = key?.GetValueNames().FirstOrDefault(n => n.StartsWith("App_LastUserID_", StringComparison.OrdinalIgnoreCase));
                if (key != null && name != null && key.GetValueKind(name) == Microsoft.Win32.RegistryValueKind.DWord &&
                    key.GetValue(name) is int value && value > 0)
                    current = value.ToString(CultureInfo.InvariantCulture);
            }
            catch (Exception ex) { AppendLog("[进游戏] 读取当前 UID 失败：" + ex.Message); }
            if (uid.Length == 0)
            {
                if (current.Length == 0) { Reject("未找到当前登录 UID，请先选择账号或填写目标 UID。"); return; }
                UidBox.Text = uid = current;
            }
            else if (current.Length != 0 && uid != current)
            {
                Reject("所选 UID 与当前账号不同，请用“切号进游戏”，或清空 UID 后进入当前账号。");
                return;
            }
        }
        if (!Regex.IsMatch(uid, @"^\d+$")) { Reject("目标 UID 必须是纯数字。"); return; }
        if(!CanRunAccount(uid)) return;
        var skipInterval = TglRailSkipGap.IsChecked == true;
        if (skipInterval)
        {
            AppendLog($"[进游戏][WARN] 已勾选「跳过间隔」：本次不检查同账号登录间隔（UID={uid}）");
        }
        else
        {
            var projRoot = GenshinMulti.App.App.ProjectRoot;
            var (hist, chk) = await Task.Run(() =>
            {
                var h = GenshinMulti.LoginHistoryService.Load(projRoot);
                return (h, GenshinMulti.StarRailState.CheckLoginInterval(h, uid, DateTimeOffset.Now));
            });
            if (!chk.Ok)
            {
                Reject($"登录间隔不足（UID={uid}）：{chk.Message}（当前设置 {hist.MinIntervalHours:0.#} 小时）。如需本次临时跳过，请勾选「跳过间隔」。");
                return;
            }
        }
        using var gate = GameGate.Enter(GenshinMulti.App.App.ProjectRoot,true,out var gateError);
        if (gate == null) { Reject(gateError); return; }
        EntryNotice.Text = switchFirst ? "正在切换账号并启动星铁…" : "正在启动星铁，进入游戏后会核对 UID…";
        _logUid=uid;
        _running = true;
        BusyRing.IsActive = true;
        SetButtonsBusy(runningHandoff: false);
        InWorldText.Text = "运行中…";
        UidText.Text = "—";
        FailText.Text = "—";
        StatusBadge.SetKind(InWorldText, StatusKind.Running);
        StatusBadge.SetKind(UidText, StatusKind.Neutral);
        StatusBadge.SetKind(FailText, StatusKind.Neutral);
        AppendLog($"==== 触发流水线：switchFirst={switchFirst} snapshot={snapshot} uid={uid} ====");

        var notifyStarted = DateTime.Now;
        int notifyCode = -1;
        string notifyStep = "进游戏";
        try
        {
            await Task.Run(async () =>
            {
                if (switchFirst)
                {
                    var code = await RunPwshAsync(new[]
                    {
                        "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                        Path.Combine(_root, "core", "Switch-Account.ps1"),
                        "-Snapshot", snapshotPath, "-TargetUid", uid
                    }, "Switch-Account");
                    AppendLog($"[Switch-Account] 结束 exit={code}");
                    if (code != 0)
                    {
                        notifyStep = "切号";
                        SetResult(inWorld: "—", uidText: "—",
                            fail: $"B1 切号失败（exit={code}），已停止，未启动游戏");
                        return;
                    }
                }

                var enterArgs = new List<string>
                {
                    "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                    Path.Combine(_root, "core", "Enter-Game.ps1"),
                    "-TargetUid", uid
                };
                var starRailExe = ResolveStarRailGameExe();
                if (!string.IsNullOrEmpty(starRailExe))
                {
                    enterArgs.Add("-GameExe");
                    enterArgs.Add(starRailExe);
                }
                var code2 = await RunPwshAsync(enterArgs.ToArray(), "Enter-Game");
                AppendLog($"[Enter-Game] 结束 exit={code2}");
                notifyCode = code2;
                ShowEnterGameResult();
            });
        }
        catch (Exception ex)
        {
            AppendLog("[异常] " + ex.Message);
            UiDispatch.TryPost(DispatcherQueue, "星铁进游戏异常提示", () => SetResult("—", "—", ex.Message));
        }
        finally
        {
            _logUid=null;
            _running = false;
            UiDispatch.TryPost(DispatcherQueue, "星铁进游戏收尾", () =>
            {
                BusyRing.IsActive = false;
                SetButtonsBusy(runningHandoff: false);
            });
        }
        if(notifyStep=="进游戏")
        {
            _pendingEntry=notifyCode==0 ? (uid,DateTimeOffset.Now) : null;
            if(notifyCode==7) FlushExpiryAlerts();
        }
        if(notifyStep=="进游戏" && (notifyCode==0 || notifyCode==7 || GameGate.RailOpen))
            GenshinMulti.App.App.ActiveWindow?.RailReminder.Arm(uid);
        await NotifySingle(uid,notifyStep,notifyCode,notifyStarted);
    }

    // ── C：交棒 / 停止 / 更新凭证 ─────────────────────────────────────────

    /// <summary>
    /// 交棒（⑦⑧⑨）：core\Handoff.ps1 -TaskId <所选> -TargetUid <UID> -TimeoutMinutes <N>。
    /// InWorld 未达成时走降级路径 b（-DegradeFromInWorld：仍交棒让小助手自己进去，UID 校验照常）。
    /// </summary>
    private (string Uid,DateTimeOffset At)? _pendingEntry;
    private bool CanRunAccount(string uid)
    {
        if(!GenshinMulti.LoginHolds.TryLoad(GenshinMulti.App.App.ProjectRoot,out var rows))
            FailText.Text=GenshinMulti.LoginHolds.Warning;
        else if(rows.GetValueOrDefault("R:"+uid) is {RestoredAt:null})
            FailText.Text=GenshinMulti.LoginHolds.Guidance;
        else return true;
        AppendLog(FailText.Text);
        return false;
    }

    private async void HandoffButton_Click(object sender, RoutedEventArgs e)
    {
        if (_running || _runAllActive) return;
        var uid = UidBox.Text?.Trim();
        if (string.IsNullOrEmpty(uid) || !Regex.IsMatch(uid, @"^\d+$"))
        {
            FailText.Text = "交棒前必须填写纯数字目标 UID（交棒会做 UID 强制校验）";
            return;
        }
        if(!CanRunAccount(uid)) return;
        if (!double.TryParse(TimeoutBox.Text?.Trim(), out var timeoutMinutes) || timeoutMinutes <= 0)
        {
            FailText.Text = "超时（分钟）必须是正数（默认 60；到点只提示、绝不 kill）";
            return;
        }
        var taskId = GetSelectedTaskId();
        if (taskId is null || _catalogUid != uid) { AppendLog("[交棒] 请先选择可用的任务"); return; }

        // 交棒前实例状态预提示（「未绑定 / 无效」仍允许点击交棒，由后端护栏拒绝并给出提示）
        var acct = FindAccountByUid(uid);
        if (acct is not null && acct.M7aBinding is "未绑定" or "无效")
        {
            AppendLog(acct.M7aBinding == "无效"
                ? $"[交棒] 预先提示：当前账号的小助手实例无效（{NonEmpty(acct.M7aIssue, "原因未知")}），后端护栏会拒绝并给出提示"
                : "[交棒] 预先提示：当前账号未绑定小助手实例，后端护栏会拒绝并给出提示（仍可点击交棒）");
        }

        // InWorld 降级路径 b：上一步 Enter-Game 未达 InWorld → 仍交棒（小助手自己进去）
        var degrade = !LastEnterGameInWorldConfirmed();
        if (degrade) AppendLog("[交棒] InWorld 未达成 → 降级路径 b：仍交棒给小助手自己进去（交棒前 UID 校验照常，不符即中止）");

        using var gate = GameGate.Enter(GenshinMulti.App.App.ProjectRoot,true,out var gateError);
        if (gate == null) { FailText.Text = gateError; AppendLog(gateError); return; }
        _logUid=uid;
        _running = true;
        BusyRing.IsActive = true;
        SetButtonsBusy(runningHandoff: true);
        HandoffTaskText.Text = taskId;
        HandoffExitText.Text = "运行中…";
        HandoffTimeText.Text = "—";
        HandoffReasonText.Text = "—";
        HandoffRunPathText.Text = "—";
        HandoffRenewText.Text = "—";
        HandoffInstanceText.Text = "—";
        StatusBadge.SetKind(HandoffExitText, StatusKind.Running);
        var instLabel = acct is null ? "（未知）" : DescribeInstanceForLog(acct);
        AppendLog($"==== 触发交棒：task={taskId} uid={uid} 实例={instLabel} timeout={timeoutMinutes}min degrade={degrade} ====");

        var notifyStarted = DateTime.Now;
        int notifyCode = -1;
        string notifyStep = "交棒";
        try
        {
            await Task.Run(async () =>
            {
                var args = new List<string>
                {
                    "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                    Path.Combine(_root, "core", "Handoff.ps1"),
                    "-TaskId", taskId, "-TargetUid", uid,
                    "-TimeoutMinutes", timeoutMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "-AllowRealM7ATask"
                };
                if (degrade) args.Add("-DegradeFromInWorld");
                else args.Add("-RenewAfterTask");
                var code = await RunPwshAsync(args.ToArray(), "Handoff");
                AppendLog($"[Handoff] 结束 exit={code}");
                notifyCode = code;
                ShowHandoffResult();
            });
            if (!degrade) await RefreshAfterHandoffAsync();
        }
        catch (Exception ex)
        {
            AppendLog("[异常] " + ex.Message);
            UiDispatch.TryPost(DispatcherQueue, "星铁交棒异常提示", () =>
            {
                HandoffReasonText.Text = ex.Message;
                // 异常路径上把「运行中…」残留清掉（纯显示修复，不改变任何业务判断）
                HandoffExitText.Text = "—";
            });
        }
        finally
        {
            _logUid=null;
            _running = false;
            UiDispatch.TryPost(DispatcherQueue, "星铁交棒收尾", () =>
            {
                BusyRing.IsActive = false;
                SetButtonsBusy(runningHandoff: false);
            });
            if(!scheduleOnly)_ = RefreshAssistantIdleAsync();
        }
        try {
            FlushExpiryAlerts();
            if(!degrade && notifyCode is 0 or 1 && _pendingEntry is {} entered && entered.Uid==uid &&
               !GenshinMulti.LoginHolds.Held(GenshinMulti.App.App.ProjectRoot,"R:"+uid))
            {
                GenshinMulti.StarRailState.RecordLogin(GenshinMulti.App.App.ProjectRoot,uid,entered.At,"gui");
                _pendingEntry=null;
            }
        } catch(Exception ex){AppendLog("[登录历史] "+ex.Message);}
        await NotifySingle(uid,notifyStep,notifyCode,notifyStarted);
    }

    private async Task RefreshAfterHandoffAsync()
    {
        var snapshotsOk = await UiDispatch.TryRunAsync(DispatcherQueue, "交棒后刷新星铁快照清单", LoadSnapshots);
        if (!snapshotsOk)
        {
            AppendLog("[UI 调度跳过] 交棒后刷新星铁快照清单：调度队列已关闭或不可用，已跳过账号清单刷新");
            return;
        }
        await LoadAccountsCoreAsync();
    }

    /// <summary>停止：m7a.exe --control current stop（绝不 kill 进程）。
    /// 后端要求指定目标实例：-Stop 必须带 -TargetUid（或清单有全局默认），
    /// 优先取 UidBox 的纯数字 UID，取不到则用账号下拉当前选中账号的 UID，都没有则不调用后端。</summary>
    private async void StopButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_runAllActive)
            {
                // 批跑运行中：只停「当前正在跑的账号」的小助手任务，不杀批跑进程（详见 StopRunAllCurrentAsync）
                await StopRunAllCurrentAsync();
                return;
            }
            var uid = UidBox.Text?.Trim();
            if (string.IsNullOrEmpty(uid) || !Regex.IsMatch(uid, @"^\d+$"))
            {
                // UidBox 空/非数字 → 回退账号下拉当前选中（两者本应保持同步）
                var sel = AccountBox.SelectedIndex;
                uid = sel >= 0 && sel < _accounts.Count ? _accounts[sel].Uid : null;
            }
            if (string.IsNullOrEmpty(uid) || !Regex.IsMatch(uid, @"^\d+$"))
            {
                AppendLog("[停止] 请先选择要停止的账号（UID 为空或非数字，账号下拉也未选中）——未调用后端");
                return;
            }
            var acct = FindAccountByUid(uid);
            var instLabel = acct is null ? "（未知）" : DescribeInstanceForLog(acct);
            AppendLog($"[停止] 对账号 uid={uid}（实例：{instLabel}）发送停止指令：m7a --control current stop（不 kill 进程）");
            await Task.Run(async () =>
            {
                var code = await RunPwshAsync(new[]
                {
                    "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                    Path.Combine(_root, "core", "Handoff.ps1"), "-Stop", "-TargetUid", uid
                }, "Stop");
                AppendLog($"[Stop] 结束 exit={code}");
            });
            if(!scheduleOnly)_ = RefreshAssistantIdleAsync();
        }
        catch (Exception ex)
        {
            GenshinMulti.App.App.CrashLog("星铁停止按钮", ex);
        }
    }

    /// <summary>
    /// 手动「更新凭证」：core\Handoff.ps1 -UpdateCred（先确认小助手完全退出才可用；
    /// 不得自动续期 —— 自动续期只在交棒流程内、小助手完全退出后发生，本按钮是补充入口）。
    /// </summary>
    private void SetButtonsBusy(bool runningHandoff)
    {
        var batchLocked = _runAllActive;
        SwitchEnterButton.IsEnabled = !batchLocked && !_running;
        EnterOnlyButton.IsEnabled = !batchLocked && !_running;
        HandoffButton.IsEnabled = !batchLocked && !runningHandoff && GetSelectedTaskId() != null;
        StopButton.IsEnabled = batchLocked || runningHandoff;
        var canManage = !batchLocked && !_running && !scheduleOnly && !_managing;
        AddRailAccount.IsEnabled=EditRailAccount.IsEnabled=CaptureRail.IsEnabled=UpdateCredButton.IsEnabled=canManage;
        UpdateSelectedAccountSummary();
        SetStarRailSettingsBusy(batchLocked || _running || _managing || scheduleOnly);
        UpdateBatchControls();
        if (runningHandoff) RunAllButton.IsEnabled = false;
        BindInstanceButton.IsEnabled = !batchLocked;
        UnbindInstanceButton.IsEnabled = !batchLocked;
        RunAllKeepGameBox.IsEnabled = !batchLocked && !_running && !scheduleOnly;
        RunAllNoFinalRenewalBox.IsEnabled = !batchLocked && !_running && !scheduleOnly;
        if (BtnRailBatchOpts != null) BtnRailBatchOpts.IsEnabled = !batchLocked && !_running && !scheduleOnly;
        TglRailSkipGap.IsEnabled = !batchLocked && !_running && !scheduleOnly;
        TglRailForceToday.IsEnabled = !batchLocked && !_running && !scheduleOnly;
        if (batchLocked) BusyRing.IsActive = true;
        // 标题栏的运行状态文字（纯显示）：批跑 > 单步运行 > 空闲
        // （切号进游戏运行中交棒按钮仍可点，runningHandoff=false，但任务确实在跑）
        SetRunStateText(batchLocked ? "批量运行中" : _running ? "运行中" : "空闲");
    }

    private static Task NotifySingle(string uid,string step,int code, DateTime started)
    {
        var label=GenshinMulti.AccountNotes.Label(GenshinMulti.AccountNotes.ForGroup(GenshinMulti.App.App.ProjectRoot,true),uid);
        string status = code==0 ? "成功" : $"失败（退出码 {code}）\n{RunAllLogParser.Detail(step,code)}";
        return RunHost.Instance.NotifyQqAsync(
            GenshinMulti.QqNotifyCategoryInfo.ForStarRailSingle(step, code),
            $"【崩坏：星穹铁道】{(step=="交棒"?"小助手任务":step)}{status}\n" +
            $"{GenshinMulti.GroupReport.Window(started,DateTime.Now)}{GenshinMulti.GroupReport.Tail(uid)}{label} · {GenshinMulti.GroupReport.Duration((DateTime.Now-started).TotalSeconds)}");
    }

    // ── 结果展示 ─────────────────────────────────────────────────────────

    /// <summary>读 Enter-Game 写出的结构化结果（out\enter-game-last-result.json）并刷新结果列。</summary>
    private void ShowEnterGameResult()
    {
        var path = Path.Combine(_root, "out", "enter-game-last-result.json");
        try
        {
            if (!File.Exists(path))
            {
                SetResult("—", "—", "未找到结果文件 out\\enter-game-last-result.json");
                return;
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var r = doc.RootElement;
            string S(string name) => r.TryGetProperty(name, out var v) ? v.ToString() : "—";
            var inWorld = S("InWorldConfirmed");
            var uidMatch = S("UidMatch");
            SetResult(
                inWorld: inWorld == "True" ? "已达成 InWorld" : "未达成 InWorld",
                uidText: $"期望 {S("TargetUid")} / 实际 {S("ActualUid")} / {(uidMatch == "True" ? "一致" : "不一致")}",
                fail: S("FailReason"));
            AppendLog($"[结果] pid={S("GamePid")} startTime={S("GameStartTime")} client={S("ClientWidth")}x{S("ClientHeight")} " +
                      $"elapsed={S("ElapsedSeconds")}s clicks={S("Clicks")} judge={S("Judge")}");
            AppendLog($"[取证] {S("EvidenceDir")}");
        }
        catch (Exception ex)
        {
            SetResult("—", "—", "解析结果文件失败：" + ex.Message);
        }
    }

    /// <summary>读 core\Handoff.ps1 写出的 out\handoff-last-result.json，填交棒结果列（含小助手实例）。</summary>
    private void ShowHandoffResult()
    {
        var path = Path.Combine(_root, "out", "handoff-last-result.json");
        try
        {
            if (!File.Exists(path))
            {
                SetHandoffResult("—", "—", "—", "未找到 out\\handoff-last-result.json", "—", "—", "—");
                return;
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var r = doc.RootElement;
            string S(string name) => r.TryGetProperty(name, out var v) ? v.ToString() : "—";

            var task = S("TaskName") == "" ? S("TaskId") : S("TaskName");
            var exit = S("ExitCode") == "" ? "—" : S("ExitCode");
            var dur = S("ElapsedSeconds") + "s（记录 " + S("RecordDurationSeconds") + "s）";
            var reasonError = "reason=" + S("Reason") + " / error=" + S("ErrorText");
            var runPath = S("RunJsonPath") + "\n" + S("RunLogPath");
            var renew = S("CredRenewed") == "True"
                ? "已续期：" + S("CredRenewalSnapshotPath")
                : "未续期：" + S("CredRenewalReason");
            if (r.TryGetProperty("CredentialStatus", out var property) && property.GetString() is string status)
                renew = new RunAllSummaryRow { CredentialStatus = status }.CredentialText;
            var instance = S("InstanceDisplayName");
            SetHandoffResult(task, exit, dur, reasonError, runPath, renew, instance);
            AppendLog($"[交棒结果] {S("Verdict")} —— {S("Action")}");
            // 新结论码 INSTANCE_INVALID（exit=16）：完整输出后端可操作的中文提示
            if (S("VerdictCode") == "INSTANCE_INVALID")
            {
                AppendLog($"[交棒][实例无效] {S("Action")}");
            }
        }
        catch (Exception ex)
        {
            SetHandoffResult("—", "—", "—", "解析结果文件失败：" + ex.Message, "—", "—", "—");
        }
    }

    /// <summary>InWorld 是否确认（读上一次 Enter-Game 结果；取不到按未达成 → 走降级路径 b）。</summary>
    private bool LastEnterGameInWorldConfirmed()
    {
        var path = Path.Combine(_root, "out", "enter-game-last-result.json");
        try
        {
            if (!File.Exists(path)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.TryGetProperty("InWorldConfirmed", out var v) && v.ToString() == "True";
        }
        catch { return false; }
    }

    private void SetResult(string inWorld, string uidText, string fail)
    {
        // 状态色只影响显示：文字内容仍由调用方按原逻辑给出。InWorld 已达成且无失败原因 = 成功，
        // 「运行中…」= 运行中，其余（未达成 / 失败原因）= 错误；UID 核对一致 = 成功，不一致 = 错误。
        var inWorldOk = inWorld == "已达成 InWorld";
        var inWorldRunning = inWorld == "运行中…";
        var inWorldKind = inWorldOk ? StatusKind.Success
            : inWorldRunning ? StatusKind.Running
            : inWorld == "—" ? StatusKind.Neutral : StatusKind.Error;
        var uidKind = uidText.Contains("一致") && !uidText.Contains("不一致") ? StatusKind.Success
            : uidText == "—" ? StatusKind.Neutral : StatusKind.Error;
        UiDispatch.TryPost(DispatcherQueue, "更新星铁进游戏结果", () =>
        {
            InWorldText.Text = inWorld;
            UidText.Text = uidText;
            FailText.Text = fail;
            EntryNotice.Text = !string.IsNullOrWhiteSpace(fail) && fail != "—" ? fail : inWorldOk && uidKind == StatusKind.Success ? "已进入游戏，UID 核对一致。" : "未确认进入游戏，请查看详情。";
            StatusBadge.SetKind(InWorldText, inWorldKind);
            StatusBadge.SetKind(UidText, uidKind);
            StatusBadge.SetKind(FailText, string.IsNullOrWhiteSpace(fail) || fail == "—" ? StatusKind.Neutral : StatusKind.Error);
        });
    }

    private void SetHandoffResult(string task, string exit, string dur, string reason, string runPath, string renew, string instance)
    {
        // 退出码 0 = 成功；「运行中…」= 运行中；其它 = 错误。
        var exitKind = exit == "0" ? StatusKind.Success
            : exit == "运行中…" ? StatusKind.Running
            : exit == "—" ? StatusKind.Neutral : StatusKind.Error;
        UiDispatch.TryPost(DispatcherQueue, "更新星铁交棒结果", () =>
        {
            HandoffTaskText.Text = task;
            HandoffExitText.Text = exit;
            HandoffTimeText.Text = dur;
            HandoffReasonText.Text = reason;
            HandoffRunPathText.Text = runPath;
            HandoffRenewText.Text = renew;
            HandoffInstanceText.Text = instance;
            StatusBadge.SetKind(HandoffExitText, exitKind);
        });
    }

}
