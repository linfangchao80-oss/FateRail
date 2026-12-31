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
    /// <summary>
    /// 账号管理测试入口：等首次刷新完成后跑 --acct-selftest 自测或 --acct-showdlg 对话框截图模式。
    /// 两个开关都只在首次导航触发一次。
    /// </summary>
    private async Task RunAcctBootstrapAsync()
    {
        try
        {
            await RefreshAsync();
            if (_bootstrapped) return;
            _bootstrapped = true;

            if (App.HasArg("--acct-selftest"))
                await RunAccountSelfTestAsync();

            var showDlg = App.GetArgValue("--acct-showdlg");
            if (showDlg is not null)
                await RunShowDialogForShotAsync(showDlg);
        }
        catch (Exception ex)
        {
            App.CrashLog("账号管理测试入口", ex);
        }
    }

    // ── --acct-selftest / --acct-showdlg：隐藏测试开关（正常启动不触发） ──────

    /// <summary>
    /// 账号管理功能实证（--acct-selftest）：在当前工程根跑一遍
    /// 新增 ×2 → 编辑 → 启用禁用 → 自定义顺序 → 删除（不删快照）→ 删除（删快照）→
    /// 其它账号未动 → 捕获凭证 dry-run，证据增量写 --acct-evidence 指定的文件；
    /// 跑完自动退出。安全闸门：工程根必须有 selftest-enabled.txt（只由 %TEMP% 隔离测试环境创建），
    /// 否则拒绝运行——绝不误改用户真实 accounts.json。
    /// </summary>
    private async Task RunAccountSelfTestAsync()
    {
        var root = App.ProjectRoot;
        var evidencePath = App.GetArgValue("--acct-evidence") ?? Path.Combine(root, "evidence-acct-mgmt.txt");

        void Emit(string line)
        {
            try
            {
                File.AppendAllText(evidencePath, line + Environment.NewLine,
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }
            catch { /* 证据落盘失败不能影响自测 */ }
            App.ReportEvent(new LogEvent("INFO", $"[acct-selftest] {line}"));
        }

        try
        {
            await Task.Run(() => File.WriteAllText(evidencePath, "",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)));

            if (!File.Exists(Path.Combine(root, AccountMgmtSelfTest.MarkerFileName)))
            {
                Emit("拒绝运行：工程根缺少 selftest-enabled.txt 隔离标记（防止误在真实配置上自测）。");
                Emit("=== 总结：自测被安全闸门拒绝，0 项检查 ===");
                return;
            }

            await Task.Run(() => AccountMgmtSelfTest.Run(_accountService, root, Emit));

            // 捕获凭证 dry-run：提示 + 游戏检查 + 登录态 UID + 倒计时 + 调用入口（绝不真捕获）
            Emit("步骤 8/8 捕获凭证 dry-run（提示 → 游戏检查 → 登录态 UID → 倒计时 → 调用入口）");
            var target = _config?.Accounts.FirstOrDefault(a =>
                    !a.Id.StartsWith(AccountMgmtSelfTest.TestPrefix, StringComparison.Ordinal))
                ?? _config?.Accounts.FirstOrDefault();
            if (target is null)
            {
                Emit("  [FAIL] 没有可测账号");
            }
            else
            {
                var okCapture = await RunCaptureFlowAsync(target, interactive: false, dryRun: true,
                    countdownSeconds: 2, trace: m => Emit($"  {m}"));
                Emit(okCapture
                    ? "  [PASS] 捕获凭证流程已到达调用入口（提示+倒计时+调用入口验证完成，未真捕获）"
                    : "  [FAIL] 捕获凭证流程未到达调用入口");
            }

            var text = await Task.Run(() =>
                File.Exists(evidencePath) ? File.ReadAllText(evidencePath) : "");
            var passCount = text.Split("[PASS]").Length - 1;
            var failCount = text.Split("[FAIL]").Length - 1;
            Emit($"=== 功能实证总计：{passCount} 项 PASS / {failCount} 项 FAIL ===");
        }
        catch (Exception ex)
        {
            App.CrashLog("账号管理自测", ex);
            Emit($"[FAIL] 自测中断：{DescribeEx(ex)}");
        }
        finally
        {
            await Task.Delay(500);
            if (App.ActiveWindow is { } win) win.ExitNow();
            else Environment.Exit(0);
        }
    }

    /// <summary>
    /// --acct-showdlg &lt;add|edit|delete|order|capture&gt;：真实打开对应对话框供截图脚本抓图
    /// （对话框不做任何落盘；关闭后自动退出）。对话框必须在 UI 线程构造与显示。
    /// </summary>
    private async Task RunShowDialogForShotAsync(string kind)
    {
        await SettleAsync(15);
        await RunOnUiFuncAsync(async () =>
        {
            if (AccountList.Items.Count > 0) AccountList.SelectedIndex = 0;

            var cfg = _config;
            var existingAccounts = cfg?.Accounts.ToList() ?? new List<AccountConfig>();
            var first = cfg?.Accounts.FirstOrDefault();
            var globalRoot = cfg?.Bettergi?.Root ?? "";

            switch (kind.Trim().ToLowerInvariant())
            {
                case "add":
                {
                    var dlg = new AccountEditDialog(null, true, globalRoot, existingAccounts) { XamlRoot = XamlRoot };
                    App.ApplyDialogTheme(dlg);
                    await dlg.ShowAsync();
                    break;
                }
                case "edit":
                {
                    if (first is null) break;
                    var dlg = new AccountEditDialog(first, false, globalRoot, existingAccounts) { XamlRoot = XamlRoot };
                    App.ApplyDialogTheme(dlg);
                    await dlg.ShowAsync();
                    break;
                }
                case "delete":
                {
                    if (first is null) break;
                    var dlg = new DeleteAccountDialog(first) { XamlRoot = XamlRoot };
                    await dlg.ShowAsync();
                    break;
                }
                case "order":
                {
                    if (cfg is null) break;
                    var dlg = new AccountOrderDialog(cfg.Accounts, cfg.Policy) { XamlRoot = XamlRoot };
                    App.ApplyDialogTheme(dlg);
                    await dlg.ShowAsync();
                    break;
                }
                case "capture":
                {
                    var dlg = new ContentDialog
                    {
                        XamlRoot = XamlRoot,
                        Title = "捕获凭证",
                        Content = "请在游戏中手动登录账号 (UID …) 并正常退出游戏（保存登录记录），然后点「继续」。\n\n" +
                                  "程序会校验当前登录态 UID，然后倒计时捕获凭证快照。",
                        PrimaryButtonText = "继续",
                        CloseButtonText = "取消",
                        DefaultButton = ContentDialogButton.Close,
                    };
                    App.ApplyDialogTheme(dlg);
                    await dlg.ShowAsync();
                    break;
                }
            }
            return true;
        });

        if (App.ActiveWindow is { } win) win.ExitNow();
        else Environment.Exit(0);
    }
    // ── ui-selftest：P0 回归自测（按钮点击不崩、不卡死的自动化验证） ─────
    // 由命令行参数「横线横线 ui-selftest」触发（App.HasArg("--ui-selftest")）。
    // 原则：只走到前置检查 / 提示框 / 确认框即止，绝不进入真实执行——
    // 确认框在自测模式强制按「取消」返回（见 ConfirmCoreAsync），不可能启动游戏/自动化。
    // 每步记录：异常、crash.log 增量（要求 0）、ui-winui3.log 新增 [FAIL]/COMException（要求 0）、
    // 事后 BtnRunAll.IsEnabled（要求 True = 不再卡死）。结果写 logs\ui-selftest-result.txt。

    private bool _selfTestDone;

    private async Task RunUiSelfTestAsync()
    {
        if (_selfTestDone) return;
        _selfTestDone = true;

        var sb = new StringBuilder();
        sb.AppendLine($"[ui-selftest] 开始 {DateTime.Now:yyyy-MM-dd HH:mm:ss}  PID={Environment.ProcessId}");
        var crashLog = Path.Combine(App.ProjectRoot, "logs", "crash.log");
        var uiLog = Path.Combine(App.ProjectRoot, "logs", "ui-winui3.log");

        async Task Step(string name, Func<Task> action)
        {
            await SettleAsync();
            var crashBefore = File.Exists(crashLog) ? new FileInfo(crashLog).Length : 0;
            var uiBefore = File.Exists(uiLog) ? new FileInfo(uiLog).Length : 0;
            Exception? err = null;
            try { await action(); }
            catch (Exception ex) { err = ex; App.CrashLog($"ui-selftest/{name}", ex); }
            await SettleAsync();
            await Task.Delay(3500);   // 给对话框自动关闭与日志落盘留时间
            var crashAfter = File.Exists(crashLog) ? new FileInfo(crashLog).Length : 0;
            var uiAfter = File.Exists(uiLog) ? new FileInfo(uiLog).Length : 0;
            var btnEnabled = await RunOnUiFuncAsync(() => Task.FromResult(BtnRunAll.IsEnabled));
            var failCount = await Task.Run(() => CountNewFailLines(uiLog, uiBefore));
            sb.AppendLine($"--- 步骤：{name} ---");
            sb.AppendLine($"  异常: {(err is null ? "无" : DescribeEx(err))}");
            sb.AppendLine($"  crash.log 增量: {crashAfter - crashBefore} 字节（要求 0）  [记账快照 {crashBefore}->{crashAfter}]");
            sb.AppendLine($"  ui-winui3.log 新增 [FAIL]/COMException: {failCount} 条（要求 0）  [记账快照 {uiBefore}->{uiAfter}]");
            sb.AppendLine($"  事后 BtnRunAll.IsEnabled: {btnEnabled}（要求 True，证明按钮不卡死）");
        }

        // 1) 刷新（真实只读刷新：读配置/快照/定时状态，不碰游戏）
        await Step("刷新（RefreshAsync）", () => RunOnUiFuncAsync(async () => { await RefreshAsync(); return true; }));

        // 2) 全部执行（走到前置检查弹框即止；绝不进入 RunBatchAsync）
        //    自测入口同样从 UI 线程发起（与真实点击一致），后续 await 才落线程池——这是被测路径。
        await Step("全部执行（RunAllGuardedAsync，只走前置检查）",
            () => RunOnUiFuncAsync(async () => { await RunAllGuardedAsync(); return true; }));

        // 3) 行「一条龙」（走到确认框，自测强制取消；绝不进入 RunSingleAsync 执行段）
        await Step("单账号一条龙（RunSingleAsync，确认框强制取消）",
            () => RunOnUiFuncAsync(async () =>
            {
                if (_rows.Count > 0) await RunSingleAsync(_rows[0].Status);
                return true;
            }));

        // 4) 停止（空闲时 RequestStop 只写「收到停止请求」日志，安全；RoutedEventArgs 必须 UI 线程创建）
        await Step("停止（Stop_Click）",
            () => RunOnUiAsync(() => Stop_Click(this, new RoutedEventArgs())));

        var finalEnabled = await RunOnUiFuncAsync(() => Task.FromResult(BtnRunAll.IsEnabled));
        sb.AppendLine($"[ui-selftest] 收尾检查：BtnRunAll.IsEnabled={finalEnabled}（要求 True）");
        sb.AppendLine($"[ui-selftest] 结束 {DateTime.Now:yyyy-MM-dd HH:mm:ss}");

        var path = Path.Combine(App.ProjectRoot, "logs", "ui-selftest-result.txt");
        await Task.Run(() => File.WriteAllText(path, sb.ToString(),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)));
        App.ReportEvent(new LogEvent("STEP", "[ui-selftest] 完成，结果：" + path));

        // 无人值守：写完结果自动退出（ExitNow 自带 UI 线程调度）
        await Task.Delay(1000);
        if (App.ActiveWindow is { } win) win.ExitNow();
        else Environment.Exit(0);
    }

    /// <summary>等页面空闲（刷新/执行标志都复位），最多等 30 秒。</summary>
    private async Task SettleAsync(int timeoutSeconds = 30)
    {
        var deadline = DateTime.Now.AddSeconds(timeoutSeconds);
        while ((_refreshing || _executing) && DateTime.Now < deadline)
            await Task.Delay(250);
    }

    /// <summary>数日志文件某偏移之后新增的 [FAIL] / COMException / 0x8001010E 行数。</summary>
    private static int CountNewFailLines(string logPath, long fromOffset)
    {
        try
        {
            if (!File.Exists(logPath)) return 0;
            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length <= fromOffset) return 0;
            fs.Seek(fromOffset, SeekOrigin.Begin);
            using var sr = new StreamReader(fs);
            var count = 0;
            while (sr.ReadLine() is { } line)
                if (line.Contains("[FAIL]") || line.Contains("COMException") || line.Contains("0x8001010E"))
                    count++;
            return count;
        }
        catch { return -1; }
    }

    // ── --binding-stress：绑定跨线程压力自测（隐藏开关，双闸门，临时诊断用） ──────
    // 复现 2026-12-09 P0：后台线程连续改 AccountStatus.IsRunning，页面上真实 XAML 绑定
    // （AccountList 行模板 → AccountRowVm）实时更新。修复前 AccountRowVm 转发不调度 →
    // 在后台线程触发绑定更新 → COMException 0x8001010E（批量执行收尾崩溃现场栈）；
    // 修复后通知全部投递到 UI 线程执行，压力全程零异常、crash.log 零新增。
    // 门控：--binding-stress 参数 + 环境变量 GM_BINDING_STRESS=1 同时具备才运行，
    // 正常发布永远不会触发（不启动游戏/不跑 --run，只翻内存里的 IsRunning 标志）。
    // 移除方法：删掉本区 + OnNavigatedTo 里的「--binding-stress」挂钩即可。
    // 证据文件：环境变量 GM_BINDING_STRESS_OUT 指定（缺省 logs\binding-stress-result.txt）。
    private async Task RunBindingStressAsync()
    {
        var outPath = Environment.GetEnvironmentVariable("GM_BINDING_STRESS_OUT");
        if (string.IsNullOrWhiteSpace(outPath))
            outPath = Path.Combine(App.ProjectRoot, "logs", "binding-stress-result.txt");

        var sb = new StringBuilder();
        void Emit(string line)
        {
            sb.AppendLine(line);
            App.ReportEvent(new LogEvent("STEP", "[binding-stress] " + line));
        }

        var ok = false;
        try
        {
            Emit($"开始 {DateTime.Now:yyyy-MM-dd HH:mm:ss}  PID={Environment.ProcessId}  触发: --binding-stress + GM_BINDING_STRESS=1");

            // 等首次刷新完成（真实绑定：AccountList → AccountRowVm → AccountStatus）
            for (var i = 0; i < 150 && (_refreshing || _rows.Count == 0); i++)
                await Task.Delay(200);
            if (_rows.Count == 0)
                throw new InvalidOperationException("刷新超时：账号行为空，无法压力测试");
            Emit($"账号行数：{_rows.Count}（真实 XAML 绑定已建立）");

            // 证据基线：crash.log / ui-winui3.log 增量
            var root = App.ProjectRoot;
            var crashPath = Path.Combine(root, "logs", "crash.log");
            var uiLogPath = Path.Combine(root, "logs", "ui-winui3.log");
            long crashBefore = File.Exists(crashPath) ? new FileInfo(crashPath).Length : 0;
            long uiBefore = File.Exists(uiLogPath) ? new FileInfo(uiLogPath).Length : 0;

            // 探针：订阅每个行 VM 的 PropertyChanged，记录通知实际执行线程
            int delivered = 0, deliveredOnUi = 0;
            var probes = new List<(AccountRowVm Vm, PropertyChangedEventHandler H)>();
            foreach (var row in _rows)
            {
                PropertyChangedEventHandler h = (_, _) =>
                {
                    System.Threading.Interlocked.Increment(ref delivered);
                    if (DispatcherQueue.HasThreadAccess)
                        System.Threading.Interlocked.Increment(ref deliveredOnUi);
                };
                row.PropertyChanged += h;
                probes.Add((row, h));
            }

            // 后台线程压力：20 轮 × 每轮对每个 AccountStatus.IsRunning 置 true→false（轮间隔 100ms）
            var targets = _accounts.ToArray();
            int flips = 0, flipErrors = 0;
            string? firstErr = null;
            await Task.Run(async () =>
            {
                for (var round = 1; round <= 20; round++)
                {
                    foreach (var a in targets)
                    {
                        try { a.IsRunning = true; System.Threading.Interlocked.Increment(ref flips); }
                        catch (Exception ex) { System.Threading.Interlocked.Increment(ref flipErrors); firstErr ??= DescribeEx(ex); }
                        try { a.IsRunning = false; System.Threading.Interlocked.Increment(ref flips); }
                        catch (Exception ex) { System.Threading.Interlocked.Increment(ref flipErrors); firstErr ??= DescribeEx(ex); }
                    }
                    await Task.Delay(100);
                }
            });
            await Task.Delay(1000);   // 等 DispatcherQueue 把投递的通知全部执行完

            foreach (var (vm, h) in probes) vm.PropertyChanged -= h;

            long crashAfter = File.Exists(crashPath) ? new FileInfo(crashPath).Length : 0;
            long uiAfter = File.Exists(uiLogPath) ? new FileInfo(uiLogPath).Length : 0;
            int newFail = CountNewFailLines(uiLogPath, uiBefore);

            Emit($"IsRunning setter 调用（后台线程）：{flips} 次（20 轮 × {targets.Length} 账号 × 2）");
            Emit($"后台线程翻转捕获异常：{flipErrors} 次" + (firstErr is null ? "" : "；首个：" + firstErr));
            Emit($"行 VM 通知到达：{delivered} 条，其中 UI 线程执行：{deliveredOnUi} 条");
            Emit($"crash.log 增量：{crashAfter - crashBefore} 字节（要求 0）");
            Emit($"ui-winui3.log 增量 [FAIL]/COMException/0x8001010E 行：{newFail}（要求 0）；文件增量 {uiAfter - uiBefore} 字节");

            ok = flipErrors == 0 && crashAfter == crashBefore && newFail == 0 &&
                 delivered > 0 && deliveredOnUi == delivered;
            Emit(ok
                ? "结论：PASS — 通知全部投递到 UI 线程执行，压力全程零异常、crash.log 零新增"
                : "结论：FAIL — 存在跨线程触发或异常，详见上方数据");
        }
        catch (Exception ex)
        {
            Emit("自测中断：" + DescribeEx(ex));
            App.CrashLog("binding-stress", ex);
        }

        try
        {
            var dir = Path.GetDirectoryName(outPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(outPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch { /* 证据落盘失败不能二次抛 */ }

        try { App.Log.Dispose(); } catch { /* 退出阶段忽略 */ }
        Environment.Exit(ok ? 0 : 2);
    }

}
