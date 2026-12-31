using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using GenshinMulti.App.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace GenshinMulti.App.Views;

public sealed partial class AccountsPage
{
    // ── 单账号执行（等价旧 RunSingleAsync → ExecuteAccountAsync） ──────

    private async void RowRun_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if ((sender as Button)?.DataContext is not AccountRowVm row) return;

            if (_executing || RunHost.Instance.IsBusy)
            {
                await ShowInfoAsync("提示", "已有任务在运行中。");
                return;
            }
            await RunSingleAsync(row.Status);
        }
        catch (Exception ex)
        {
            App.CrashLog("单账号执行", ex);
            App.ReportEvent(new LogEvent("FAIL", $"单账号执行失败：{DescribeEx(ex)}"));
            await ShowInfoAsync("执行失败", DescribeEx(ex));
        }
    }

    private async Task RunSingleAsync(AccountStatus status)
    {
        var root = App.ProjectRoot;

        // 开关值快照成本地变量后再走异步流程：await 之后续体落在线程池线程，
        // 再读 TglXxx.IsChecked 会抛 COMException 0x8001010E（RPC_E_WRONG_THREAD）
        // ——2026-12-09 崩溃日志实证。快照读取本身也经 UI 线程执行（方法可从任意线程进入）。
        var snap = await RunOnUiFuncAsync(() => Task.FromResult((
            SwitchOnly: TglSwitchOnly.IsChecked == true,
            SkipGap: TglSkipGap.IsChecked == true,
            RunBgi: TglSwitchOnly.IsChecked != true && TglRunBgi.IsChecked == true)));
        var switchOnly = snap.SwitchOnly;
        var runBgi = snap.RunBgi;
        var skipInterval = snap.SkipGap;

        // 置位与按钮禁用同样调度回 UI 线程（方法可能已被非 UI 线程调用）
        await RunOnUiAsync(() =>
        {
            _executing = true;
            SetButtonsEnabled(false);
        });

        try
        {
            _config = await Task.Run(() => _accountService.LoadConfig(root));
            var cfg = _config!;
            if (GenshinPath.Error(cfg.Game) is string pathError)
            {
                await ShowInfoAsync("原神游戏路径不可用", pathError);
                return;
            }

            // 前置检查 1：管理员
            if (!CliModes.IsElevated())
            {
                await ShowInfoAsync("权限不足", "需要以管理员身份运行本程序才能操作游戏与注册表。");
                return;
            }

            // 前置检查 2：游戏/BGI 不能在跑（PS 在后台线程）
            var facts = await Task.Run(() => EnvProbe.CollectSafe(_accountService, root,
                m => App.ReportEvent(new LogEvent("WARN", m))));
            if (facts.GameRunning)
            {
                await ShowInfoAsync("游戏运行中", "检测到原神/BetterGI 正在运行，请先完全退出后再执行。");
                return;
            }

            // 前置检查 3：凭证已过期/快照缺失拦截
            if (status.ExpiredText == "已过期" || status.ExpiredText == "快照缺失")
            {
                await ShowInfoAsync("凭证不可用",
                    $"账号 {status.Id} 凭证{status.ExpiredText}，无法执行（请先续期或检查快照）。");
                return;
            }

            // 前置检查 4：同账号登录间隔（跳过间隔 = 调试总开关，放行并 WARN；
            // skipInterval 用方法入口快照值，此处不再碰 XAML 控件）
            if (skipInterval)
            {
                App.ReportEvent(new LogEvent("WARN",
                    $"已勾选「跳过账号间隔（含同账号限制）」：本次不检查 同账号登录间隔（账号 {status.Id}）"));
            }
            else
            {
                var chk = await Task.Run(() =>
                {
                    var hist = LoginHistoryService.Load(root);
                    return (hist, LoginHistoryService.Check(hist, status.Id, DateTimeOffset.Now));
                });
                if (!chk.Item2.Ok)
                {
                    var remain = chk.hist.MinIntervalHours - chk.Item2.HoursSince;
                    await ShowInfoAsync("登录间隔不足",
                        $"账号 {status.Id} 上次登录 {chk.Item2.LastAt:MM-dd HH:mm}，距今 {chk.Item2.HoursSince:F1}h。\n\n" +
                        $"最早可登录 {chk.Item2.EarliestNext:MM-dd HH:mm}（还差 {remain:F1}h）。\n\n" +
                         $"当前设置的最小登录间隔为 {chk.hist.MinIntervalHours:0.#} 小时。\n\n" +
                        "如需本次临时跳过（调试用），请勾选工具栏的「跳过间隔」。");
                    return;
                }
            }

            // switchOnly / runBgi 用方法入口快照值（await 后不能碰 XAML 控件）
            var acct = cfg.Accounts.First(a => a.Id == status.Id);

            // 前置检查 5：一条龙不能启用切号脚本（跑 BGI 时）
            if (runBgi)
            {
                var (bgiRoot, oneDragon) = Orchestrator.ResolveBetterGi(acct, cfg);
                var (ok, reason) = await Task.Run(() => _accountService.ValidateOneDragon(bgiRoot, oneDragon));
                if (!ok)
                {
                    await ShowInfoAsync("一条龙配置无效",
                        $"账号 {acct.Id} 的 BetterGI 一条龙「{oneDragon}」前置检查失败：\n\n{reason}\n\n" +
                        "请在 BetterGI 里关闭该一条龙的「账户切换」项，或换一条一条龙。");
                    return;
                }
            }

            // 确认框（三段式文案照抄旧 RunSingleAsync；默认按钮=否）
            var oneDragonName = Orchestrator.ResolveBetterGi(acct, cfg).OneDragon;
            var confirmText = switchOnly
                ? $"即将为账号 {status.Id} (UID {status.Uid}) 恢复凭证并启动游戏。\n\n" +
                  "仅切换账号：不自动登录、不跑 BetterGI、不自动退出游戏。手动登录并退出后可确认更新凭证。继续？"
                : runBgi
                    ? $"即将对账号 {status.Id} (UID {status.Uid}) 执行「切号 + 登录 + BetterGI 一条龙 + 退出 + 续期」。\n\n" +
                      $"一条龙：{oneDragonName}\n\n这会真实操作游戏和注册表，并运行 BetterGI。继续？"
                    : $"即将对账号 {status.Id} (UID {status.Uid}) 执行「切号 + 登录 + 退出 + 续期」（不跑 BetterGI）。\n\n" +
                      "这会真实操作游戏和注册表。继续？";
            // 显式单账号执行不受批跑禁用过滤影响；但禁用账号必须在确认阶段明确提示，
            // 避免用户误以为批跑也会带它（用现有确认对话框文案，不新增界面）。
            if (!acct.Enabled)
                confirmText = "该账号已禁用，本次仅手动执行（「全部执行」/定时批跑仍会排除它）。\n\n" + confirmText;
            var confirm = await ConfirmAsync(switchOnly ? "确认仅切换账号" : "确认执行", confirmText);
            if (confirm != ContentDialogResult.Primary) return;

            // 执行（RunHost 负责 CTS/Orchestrator/进度/LastResults）
            var report = await RunHost.Instance.RunSingleAsync(acct, cfg, status,
                skipBetterGi: !runBgi, forceLoginInterval: skipInterval, loginSource: "gui", switchOnly: switchOnly);

            _lastResultsLocal[acct.Id] = report.Result;

            // 刷新（续期后凭证年龄变了）
            await RefreshAsync(force: true);

            // QQ 推送（统一分类网关：未配置或分类关闭静默跳过；失败只写日志）
            await RunHost.Instance.NotifyQqAsync(
                QqNotifyCategoryInfo.ForGenshinSingle(report),
                QqNotifyBuilder.BuildAccountText(report,AccountNotes.ForGroup(App.ProjectRoot,false)));

            // 结果弹框（switchOnly 成功给「请手动完成登录」文案）
            var resultText = switchOnly && report.Result == "success"
                ? $"已为账号 {acct.Id} (UID {acct.Uid}) 恢复凭证并启动游戏。\n\n" +
                  "请手动登录并正常退出游戏。退出后助手会提示你确认更新凭证。"
                : $"账号 {acct.Id} (UID {acct.Uid}) 执行结束：{report.Result}" +
                  (report.FailureReason is null ? "" : $"\n{report.FailureReason}");
            if(switchOnly && report.Result=="success") await RunOnUiAsync(()=>App.ActiveWindow?.GenshinReminder.Arm(acct.Uid));
            await ShowInfoAsync(switchOnly && report.Result == "success" ? "仅切换账号完成" : "执行结果", resultText);
        }
        finally
        {
            await RunOnUiAsync(() =>
            {
                _executing = false;
                // 兜底复位：任何路径（含各前置检查的提前 return）都必须恢复按钮，
                // 否则界面进入「所有按钮永远禁用」卡死态；后台真在跑则保持禁用。
                if (!_refreshing && !RunHost.Instance.IsBusy) SetButtonsEnabled(true);
            });
        }
    }

    // ── 全部执行（等价旧 BtnRunAll_Click → RunAllAsync → BatchWork） ──

    private async void RunAll_Click(object sender, RoutedEventArgs e)
        => await RunAllGuardedAsync();

    /// <summary>「全部执行」主体（可等待版本：事件处理器与 ui-selftest 自测共用）。</summary>
    private async Task RunAllGuardedAsync()
    {
        // 开关值快照（见 RunSingleAsync 头注释）：读取经 UI 线程执行——
        // await Task.Run(ScheduleService.GetStatus()) 之后再读 TglXxx.IsChecked /
        // 调 SetButtonsEnabled 都会抛 RPC_E_WRONG_THREAD——2026-12-09 崩溃日志实证。
        var snap = await RunOnUiFuncAsync(() => Task.FromResult((
            ForceToday: TglForceToday.IsChecked == true,
            SkipGap: TglSkipGap.IsChecked == true,
            RunBgi: TglRunBgi.IsChecked == true,
            PickedIds: _rows.Where(r => r.Enabled && r.IsPicked).Select(r => r.Id).ToHashSet(StringComparer.Ordinal))));
        var forceToday = snap.ForceToday;
        var skipGap = snap.SkipGap;
        var runBgi = snap.RunBgi;
        var pickedIds = snap.PickedIds;

        try
        {
            if (_executing || RunHost.Instance.IsBusy)
            {
                await ShowInfoAsync("提示", "已有任务在运行中。");
                return;
            }

            var root = App.ProjectRoot;

            // 互斥：计划任务正在跑（State == Running）时不允许手动「全部执行」
            var schedStatus = await Task.Run(() =>
            {
                try { return ScheduleService.GetStatus(); }
                catch (Exception ex) { return new ScheduleTaskStatus { Registered = false, Error = ex.Message }; }
            });
            if (schedStatus.IsRunning)
            {
                App.ReportEvent(new LogEvent("WARN", "手动执行被阻止：计划任务正在运行"));
                await ShowInfoAsync("定时任务正在运行",
                    "定时任务正在运行，请等待或先停止。\n\n" +
                    $"（计划任务：{ScheduleService.TaskName}，State={schedStatus.State}）");
                return;
            }

            // 这里已经 await Task.Run(...)（续体在线程池线程）：置位与按钮禁用必须调度回 UI 线程
            await RunOnUiAsync(() =>
            {
                _executing = true;
                SetButtonsEnabled(false);
            });

            _config = await Task.Run(() => _accountService.LoadConfig(root));
            var cfg = _config!;
            if (GenshinPath.Error(cfg.Game) is string pathError)
            {
                await ShowInfoAsync("原神游戏路径不可用", pathError);
                return;
            }

            // 前置检查（同单账号）
            if (!CliModes.IsElevated())
            {
                await ShowInfoAsync("权限不足", "需要以管理员身份运行本程序才能操作游戏与注册表。");
                return;
            }
            var facts = await Task.Run(() => EnvProbe.CollectSafe(_accountService, root,
                m => App.ReportEvent(new LogEvent("WARN", m))));
            if (facts.GameRunning)
            {
                await ShowInfoAsync("游戏运行中", "检测到原神/BetterGI 正在运行，请先完全退出后再执行。");
                return;
            }
            if (_accounts.Count == 0)
            {
                await ShowInfoAsync("提示", "没有可执行的账号。");
                return;
            }

            // 仅对本页首列已勾选的启用账号执行局部批跑（不影响定时任务与双游联跑）
            var targetAccounts = _accounts
                .Where(a => pickedIds.Contains(a.Id))
                .ToList();
            if (targetAccounts.Count == 0)
            {
                await ShowInfoAsync("请先勾选批跑账号", "请先在账号列表首列勾选至少一个已启用的账号后再批量执行。");
                return;
            }

            // 统计：可跑 / 今天已跑 / 过期（仅针对已勾选账号；
            // forceToday / skipGap 用方法入口快照值，此处不再碰 XAML 控件）
            var ignoreToday = forceToday || skipGap;
            var dayKey = DateTime.Now.ToString("yyyyMMdd");
            var done = ignoreToday
                ? new List<string>()
                : await Task.Run(() => DailyRunner.ReadDoneState(root, dayKey));

            var expired = targetAccounts
                .Where(a => a.ExpiredText is "已过期" or "快照缺失")
                .Select(a => a.Id)
                .ToList();
            // 账号禁用过滤（与 DailyRunner.BuildPlan 同规则：cfg 按 id 对照、缺失配置按启用）：
            // 批跑会排除这些账号，确认框统计与 BuildPlan 同步，避免误报可跑数量。
            var disabled = targetAccounts
                .Where(a => cfg.Accounts.FirstOrDefault(c => c.Id == a.Id) is { Enabled: false })
                .Select(a => a.Id)
                .ToList();
            var runnable = targetAccounts.Count(a => !expired.Contains(a.Id) && !disabled.Contains(a.Id));
            var doneCount = targetAccounts.Count(a => done.Contains(a.Id, StringComparer.Ordinal));
            var toRun = targetAccounts.Count(a =>
                !expired.Contains(a.Id) && !disabled.Contains(a.Id) &&
                (ignoreToday || !done.Contains(a.Id, StringComparer.Ordinal)));

            if (toRun == 0)
            {
                var disabledNote = disabled.Count > 0
                    ? $"\n\n另有 {disabled.Count} 个账号已禁用，批跑会跳过：{string.Join(", ", disabled)}"
                    : "";
                if (doneCount > 0 && !ignoreToday)
                {
                    await ShowInfoAsync("今天都跑过了",
                        $"已勾选账号今天都跑过了（{doneCount}/{targetAccounts.Count} 个账号已在 out\\state\\{dayKey}.json 里）。\n\n" +
                        "如需重跑，请勾选「重跑今天」，或勾选「跳过间隔」（调试总开关，会一并绕过）。" + disabledNote);
                }
                else
                {
                    await ShowInfoAsync("无可执行账号",
                        $"已勾选账号中没有可执行的账号（可跑 {runnable} 个，其中已过期 {expired.Count} 个、已禁用 {disabled.Count} 个）。");
                }
                return;
            }

            // 确认框（文案结构照抄旧 BtnRunAll_Click；默认按钮=否；
            // runBgi 用方法入口快照值，此处不再碰 XAML 控件）
            var gapMin = skipGap ? 0 : Math.Max(0, cfg.Policy.EffectiveGapMin);
            var gapMax = skipGap ? 0 : Math.Max(gapMin, cfg.Policy.EffectiveGapMax);
            var avgGap = (gapMin + gapMax) / 2.0;
            var perAccount = runBgi ? 35.0 : 3.5;
            var estimate = toRun * perAccount + Math.Max(0, toRun - 1) * avgGap;

            var sb = new StringBuilder();
            if (runBgi)
            {
                sb.AppendLine($"即将依次执行已勾选的 {toRun} 个账号" +
                    (skipGap ? "（跳过账号间隔）" : "（顺序随机，间隔 " + gapMin + "–" + gapMax + " 分钟）") +
                    "。");
                sb.AppendLine($"含 BetterGI 日常，每号约 {perAccount:0} 分钟，预计总耗时约 {estimate / 60:0.0} 小时。");
            }
            else
            {
                sb.AppendLine($"即将依次执行已勾选的 {toRun} 个账号" +
                    (skipGap ? "（跳过账号间隔）" : "（顺序随机，间隔 " + gapMin + "–" + gapMax + " 分钟）") +
                    $"，预计总耗时约 {estimate:0} 分钟。");
            }
            sb.AppendLine();
            sb.AppendLine("会真实操作游戏和注册表。继续？");
            if (doneCount > 0 && ignoreToday)
            {
                // 「仍会再跑」只统计启用账号：禁用账号即使今天已跑过也不会被批跑（与 BuildPlan 同步）
                var doneRerun = targetAccounts.Count(a =>
                    done.Contains(a.Id, StringComparer.Ordinal) && !disabled.Contains(a.Id));
                if (doneRerun > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine(forceToday && !skipGap
                        ? $"注意：{doneRerun} 个账号今天已跑过，因勾选「重跑今天」仍会再跑。"
                        : $"注意：{doneRerun} 个账号今天已跑过，因勾选「跳过间隔」（调试总开关）仍会再跑。");
                }
            }
            if (expired.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"以下账号凭证已过期/缺失，会被跳过：{string.Join(", ", expired)}");
            }
            if (disabled.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"以下账号已禁用，会被跳过：{string.Join(", ", disabled)}");
            }

            // 同账号登录间隔：勾选「跳过间隔」时一并跳过（调试模式），否则列出被拦账号
            if (!skipGap)
            {
                var blocked = await Task.Run(() =>
                {
                    var hist = LoginHistoryService.Load(root);
                    var now = DateTimeOffset.Now;
                    var list = new List<string>();
                    foreach (var a in targetAccounts)
                    {
                        var c = LoginHistoryService.Check(hist, a.Id, now);
                        if (!c.Ok)
                            list.Add($"{a.Id}（距今 {c.HoursSince:F1}h）");
                    }
                    return list;
                });
                if (blocked.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine($"注意：账号 {string.Join("、", blocked)} 将因 登录间隔不足被跳过" +
                                  "（勾选「跳过间隔」可临时绕过）");
                }
            }
            else
            {
                sb.AppendLine();
                sb.AppendLine("已勾选「跳过间隔」（调试总开关）：账号间隔、同账号登录间隔、" +
                              "「今天已跑过」限制本次均不生效。");
            }

            var confirm = await ConfirmAsync("确认批量执行", sb.ToString());
            if (confirm != ContentDialogResult.Primary) return;

            // 执行：BatchOptions 参数语义严格照抄旧版，仅传入已勾选账号子集
            var options = new BatchOptions(
                RandomizeOrder: cfg.Policy.RandomizeOrder,
                GapMinutesMin: gapMin,
                GapMinutesMax: gapMax,
                Seed: 0,
                IgnoreTodayState: ignoreToday,
                MaxGapOverride: skipGap ? TimeSpan.Zero : null,
                SkipBetterGi: !runBgi,
                ForceLoginInterval: skipGap,
                AccountOrder: cfg.Policy.AccountOrder,
                UseAccountOrder: cfg.Policy.UseAccountOrder);

            var batch = await RunHost.Instance.RunBatchAsync(targetAccounts, cfg, root, options);
            if (batch is null) return;

            foreach (var r in batch.Reports) _lastResultsLocal[r.AccountId] = r.Result;

            // 刷新 + QQ 推送（未配置静默）
            await RefreshAsync(force: true);
            await RunHost.Instance.NotifyQqAsync(
                QqNotifyCategory.PerGameReport,
                QqNotifyBuilder.BuildBatchText(batch,AccountNotes.ForGroup(App.ProjectRoot,false)));

            // 结果弹框：成功/部分/失败/跳过 + 运行 ID + 总耗时 + 每日奖励四桶
            var (claimed, notClaimed, drSkipped, unknown) = QqNotifyBuilder.CountDailyRewards(batch);
            await ShowInfoAsync("全部执行完成",
                $"执行完成：成功 {batch.Success} / 部分 {batch.Partial} / " +
                $"失败 {batch.Failed} / 跳过 {batch.Skipped}" +
                (batch.Cancelled ? "（用户中止）" : "") +
                $"\n\n运行 ID = {batch.RunId}\n总耗时 {batch.TotalMinutes} 分钟" +
                $"\n每日奖励：已领取 {claimed} / 未领取 {notClaimed} / 跳过 {drSkipped} / 未知 {unknown}");
        }
        catch (Exception ex)
        {
            // 2026-12-09 教训：COMException.Message 可能为空，只打 ex.Message 会留下
            // 「[FAIL] 全部执行失败：」空消息；统一带异常类型名，RPC_E_WRONG_THREAD 给可读提示。
            App.CrashLog("全部执行", ex);
            App.ReportEvent(new LogEvent("FAIL", $"全部执行失败：{DescribeEx(ex)}"));
            await ShowInfoAsync("全部执行失败", DescribeEx(ex));
        }
        finally
        {
            await RunOnUiAsync(() =>
            {
                _executing = false;
                // 兜底复位：任何路径（含各前置检查的提前 return）都必须恢复按钮，
                // 否则界面进入「所有按钮永远禁用」卡死态；后台真在跑则保持禁用。
                if (!_refreshing && !RunHost.Instance.IsBusy) SetButtonsEnabled(true);
            });
        }
    }

    // ── 停止 / 当前运行卡片 ─────────────────────────────────────────

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        // 立刻禁用按钮并显示「正在停止…」，UI 线程不等待取消完成
        BtnStop.IsEnabled = false;
        BtnStop.Content = "正在停止…";
        RunHost.Instance.RequestStop();
    }

    private void OnRunningChanged(bool running)
    {
        SetButtonsEnabled(!running);
        BtnStop.IsEnabled = running;
        BtnStop.Content = "停止";
        RunRing.IsActive = running;
        if (running)
        {
            _runStartedAt = DateTime.Now;
            _elapsedTimer?.Start();
            RunProgress.IsIndeterminate = true;
        }
        else
        {
            _elapsedTimer?.Stop();
            RunProgress.IsIndeterminate = false;
        }
    }

    /// <summary>进度事件（照抄旧 UpdateCurrentAccountFromEvent / UpdateBgiCurrentText 的显示语义）。</summary>
    private void OnRunProgress(RunHostProgress p)
    {
        TxtCurrentAccount.Text = p.AccountText;
        TxtRunStage.Text = string.IsNullOrEmpty(p.StageText) ? "—" : p.StageText;

        if (p.Index is { } idx && p.Total is { } total && total > 0)
        {
            RunProgress.IsIndeterminate = false;
            RunProgress.Value = 100.0 * idx / total;
        }
        else if (p.Running)
        {
            RunProgress.IsIndeterminate = true;
        }
        else
        {
            RunProgress.IsIndeterminate = false;
            RunProgress.Value = 0;
        }

        if (p.StartedAt is { } started) _runStartedAt = started;
        if (p.Running) _elapsedTimer?.Start();
        UpdateElapsed();
    }

    private void UpdateElapsed()
    {
        if (_runStartedAt is null || !RunHost.Instance.IsBusy)
        {
            TxtRunTime.Text = "已运行 00:00";
            return;
        }
        var elapsed = DateTime.Now - _runStartedAt.Value;
        TxtRunTime.Text = $"已运行 {(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}";
    }

}
