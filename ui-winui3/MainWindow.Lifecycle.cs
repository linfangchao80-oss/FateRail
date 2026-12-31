using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GenshinMulti.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace GenshinMulti.App;

public sealed partial class MainWindow
{
    private bool _reallyExit;
    private bool _scheduledMode;
    private bool _exitStarted;

    // ── 窗口模式退出码路由（第6项）────────────────────────────────────────
    // --run / --scheduled 的真实结果（0 成功 / 1 失败·跳过 / 3 定时等待被取消）要成为进程退出码；
    // 普通 GUI 关窗 / 托盘退出保持 0。并发约定（最小但安全，全部状态在 _exitGate 内判定）：
    //   · 运行结果经 ExitNow(code) 记录，「首个记录值」为准——之后任何无参 ExitNow()（Closed 事件 /
    //     收尾二次调用）只读不写，真实退出码绝不会被随后的 0 覆盖；
    //   · 运行在途且结果未定就收到退出请求（关窗 / 托盘退出 / FinishScheduled 收尾）时，真正收尾
    //     推迟到运行结果经 ExitNow(code) 回来（CliModes 收尾必达），避免运行中 Closed 抢先把 0 定死、
    //     同时保住 CliModes 的 report / last-status 收尾写盘；推迟期间按既有取消语义取消在途运行与
    //     --scheduled 等待（复用 RunHost.CancelAndWaitAsync 的取消信号，取消语义不变：定时等待
    //     被取消仍由 CliModes 收 3）。仍无结果则 120 秒兜底强退（防收尾悬挂把进程吊死）。
    private readonly object _exitGate = new();
    private int _pendingExitCode;
    private bool _hasPendingExitCode;
    private bool _deferralArmed;
    private int _runsInFlight;          // 在途窗口模式运行数（>0 且无结果时退出必须等真实 code）
    private static int _hardExitIssued; // 多路兜底定时器共享的 Environment.Exit 单发闸

    // ── 冒烟自测启动钩子（--center-smoke / --dual-smoke） ──────────────
    private void ScheduleSmokeTestsIfRequested()
    {
        if(App.HasArg("--center-smoke")) DispatcherQueue.TryEnqueue(async()=>{
            try{
                await Task.Delay(550);
                OpenCenter(this,null!);
                for(int i=0;i<7;i++){
                    Draw(i); await Task.Delay(250);
                    if(CenterShell.Visibility!=Visibility.Visible)
                        throw new InvalidOperationException("总览页 "+i+" 未显示 CenterShell");
                    if(CenterNav.SelectedItem is not NavigationViewItem nav || nav.Tag?.ToString()!=i.ToString())
                        throw new InvalidOperationException("总览页 "+i+" 左侧导航选中态不匹配");
                    if(CenterBody.Children.Count<2 || CenterBody.Children.Last() is TextBlock)
                        throw new InvalidOperationException("总览页 "+i+" 加载失败 "+(CenterBody.Children.LastOrDefault() as TextBlock)?.Text);
                }
                System.IO.File.WriteAllText(System.IO.Path.Combine(App.ProjectRoot,"center-smoke.txt"),"PASS "+RootGrid.ActualTheme);
            }catch(Exception ex){App.CrashLog("center smoke",ex);}
            await Task.Delay(1800); ExitNow(0);
        });
        if (App.HasArg("--dual-smoke")) DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                await Task.Delay(900);
                RailTab.IsChecked = true;
                for(int i=0;i<100 && rail?.RosterReady!=true;i++) await Task.Delay(150);
                var loaded = rail?.RosterReady == true && rail.ActualWidth > 0 && RailHost.Visibility == Visibility.Visible;
                GenshinTab.IsChecked = true;
                await Task.Delay(400);
                var back = NavView.Visibility == Visibility.Visible && ContentFrame.Content != null;
                RailTab.IsChecked = true;
                await Task.Delay(400);
                var again = RailHost.Visibility == Visibility.Visible;
                if (App.HasArg("--rail-ui-check") && rail!=null)
                {
                    again &= await rail.CheckViewsAsync();
                    SetGlobal(true);
                    await Task.Delay(500);
                    if(GlobalFrame.Content is Views.SchedulePage page) await Task.WhenAll(page.StatusRead,page.StartupRead);
                    else again=false;
                    SelectGlobalTab(true);
                    await Task.Delay(350);
                    again &= BotFrame.Content is Views.QqBotPage { NotificationsReady:true } && BotFrame.ActualWidth>0 && GlobalFrame.Visibility==Visibility.Collapsed;
                    ShowWeb();again &= WebBody.Children.Count==4 && WebViewHost.Visibility==Visibility.Visible;
                    SelectGlobalTab(false);
                    again &= GlobalFrame.Visibility==Visibility.Visible && BotFrame.Visibility==Visibility.Collapsed;
                    SetGlobal(false);
                    GenshinTab.IsChecked=true;
                    var saved=GlobalFrame.Content;
                    SetGlobal(true);
                    again &= ReferenceEquals(GlobalFrame.Content,saved);
                    SelectGlobalTab(true);
                    again &= BotFrame.Content is Views.QqBotPage { NotificationsReady:true } && GlobalShell.Visibility==Visibility.Visible;
                    SelectGlobalTab(false);
                    if(saved is Views.SchedulePage current) await Task.WhenAll(current.StatusRead,current.StartupRead);
                    SetGlobal(false);
                    RailTab.IsChecked=true;
                }
                if (App.HasArg("--queue-smoke") && new AccountService().LoadConfig(App.ProjectRoot).Accounts.Count==0)
                {
                    BothStart_Click(BothStart, null!);
                    again &= !_queueCoordinator.IsRunning && BothStart.IsEnabled && !BothStop.IsEnabled && GameHint.Text.Contains("启用原神账号");
                    try { await rail!.PrepareQueueAsync(CancellationToken.None); again=false; }
                    catch(InvalidOperationException ex) { again &= ex.Message.Contains("勾选账号"); }
                }
                System.IO.File.WriteAllText(System.IO.Path.Combine(App.ProjectRoot,"dual-smoke.txt"),
                    $"Rail={loaded} Genshin={back} RailAgain={again} Hint={GameHint.Text}");
                ExitNow(loaded && back && again ? 0 : 1);
            }
            catch (Exception ex)
            {
                App.CrashLog("dual smoke", ex);
            }
        });
    }

    // ── 命令行窗口模式（App.OnLaunched 在 Activate 前后调用） ────────────

    /// <summary>--scheduled / --scheduled-dry-run：后台跑定时逻辑，收尾自行退出。</summary>
    public void StartScheduledMode(CliOptions? cli = null) => _ = RunScheduledGuardedAsync(cli);

    /// <summary>--run &lt;id|all&gt;：跑完自行退出。</summary>
    public void StartCliRunMode(CliOptions? cli = null) => _ = RunCliGuardedAsync(cli);

    private async Task RunScheduledGuardedAsync(CliOptions? cli)
    {
        lock (_exitGate) _runsInFlight++;
        int code = 1;   // 兜底=失败：异常收尾绝不能伪装成 0（结果未定时退出会等这个值）
        try
        {
            var command=cli??App.Cli;
            for(int i=0;i<=20;i++)
            {
                code=await CliModes.RunScheduledWindowAsync(command);
                if(command.ScheduledDryRun || code is not (0 or 2))break;
                var a=Automation.Load(App.ProjectRoot);
                var schedule=AppSettingsService.Load(App.ProjectRoot).Schedule;
                var ledger=DayRun.Load(App.ProjectRoot,DateTime.Today);
                if(ledger.Active || a.Due(schedule,ledger,DateTime.Now,false)==null || a.After!=0)break;
            }
        }
        catch (Exception ex)
        {
            App.CrashLog("--scheduled", ex);
            code = 1;   // catch 置 1：异常收尾不得伪装成 0
        }
        finally
        {
            // 真实结果（0/1/3）先记进退出路由再收尾（原为无参 ExitNow()，结果被丢弃恒退 0）
            if (App.Cli.IsScheduledMode)             ExitNow(code);
            lock (_exitGate) _runsInFlight--;
        }
    }

    private async Task RunCliGuardedAsync(CliOptions? cli)
    {
        lock (_exitGate) _runsInFlight++;
        int code = 1;   // 兜底=失败：异常收尾绝不能伪装成 0（结果未定时退出会等这个值）
        try
        {
            code = await CliModes.RunCliWindowAsync(cli ?? App.Cli);
        }
        catch (Exception ex)
        {
            App.CrashLog("--run", ex);
            code = 1;   // catch 置 1：异常收尾不得伪装成 0
        }
        finally
        {
            // 真实结果（0/1）先记进退出路由再收尾（原为无参 ExitNow()，结果被丢弃恒退 0）
            ExitNow(code);
            lock (_exitGate) _runsInFlight--;
        }
    }

    /// <summary>真正退出（绕过「最小化到托盘」与运行中关窗确认）。无参版使用已记录的运行结果，
    /// 无结果按 0（普通关窗 / 托盘退出）；带 code 版（--run / --scheduled 收尾）把真实退出码记为最终值。
    /// 阶段H 缺陷修复（2026-12-10）：此前是 Close() → Application.Current.Exit() →
    /// Environment.Exit(0) 同步三连，在 WASDK 2.7.2 下收尾瞬间 CoreMessaging.dll 抛
    /// STATUS_FAIL_FAST_EXCEPTION（0xC0000602）——业务实际成功，但计划任务「上次结果」
    /// 显示崩溃码且每次窗口模式退出都产生 WER APPCRASH（App Error 事件 P4=CoreMessaging.dll）。
    /// 根因（2026-12-10 实测定界）：Environment.Exit / ExitProcess 在 XAML/CoreMessaging
    /// 尚在拆卸（或 DispatcherQueue 回调尚未返回）时同步强杀，CoreMessaging 在
    /// DLL_PROCESS_DETACH 路径 fail_fast。只留「Environment.Exit(0) 一步」实测仍复现，
    /// 所以正确收尾是「先自然收尾、再兜底强退」：
    ///   1) Close() + Application.Current.Exit() 让窗口与 XAML 应用自然拆完（正常路径下
    ///      Application.Start 返回，Main 转交最终退出码，进程退出码 = 运行结果；
    ///      普通 GUI 无运行结果即 0）；
    ///   2) 兜底：PS 引擎/WinRT 残留前台线程可能拖住进程（2026-12-09 headless 教训），
    ///      延迟 2.5 秒后从【后台线程】强退——此时 XAML/CoreMessaging 已收尾完毕，
    ///      ExitProcess 不再撞上拆卸路径，不再触发 FailFast；强退码 = 最终退出码
    ///      （闭包捕获 finalCode，首记为准，随后任何 0 都无法覆盖；经单发闸保证
    ///      全程至多一次 Environment.Exit，不引入多次强退竞争）。
    /// 可能来自线程池线程（--run / --scheduled 的 await 之后）：Close / Exit 必须回 UI 线程，
    /// 否则抛 RPC_E_WRONG_THREAD（0x8001010E）导致「跑完不退出」。</summary>
    public void ExitNow() => ExitNowCore(null);

    /// <summary>带运行结果退出：code 即最终进程退出码（首记为准；
    /// 0 成功 / 1 失败·跳过 / 3 定时等待被取消，映射由 CliModes 计算，这里只传递不改义）。</summary>
    public void ExitNow(int code) => ExitNowCore(code);

    private void ExitNowCore(int? code)
    {
        int finalCode;
        bool defer = false, armBackstop = false;
        lock (_exitGate)
        {
            if (_exitStarted) return;   // 收尾只走一次（Closed 事件与显式退出可能先后到达）
            // 首记为准：结果一旦记录，之后任何退出请求（含 Closed 事件的无参 ExitNow）只读不写，
            // 真实退出码不会被随后的 0 覆盖（闭包/兜底定时器读到的都是这个最终值）。
            if (code is int c && !_hasPendingExitCode)
            {
                _pendingExitCode = c;
                _hasPendingExitCode = true;
            }
            if (_runsInFlight > 0 && !_hasPendingExitCode)
            {
                // 运行在途、结果未定：推迟真正收尾，等 ExitNow(code) 带回真实结果再退出——
                // 避免运行中 Closed 抢先把 0 定死，并让 CliModes 的 report / last-status 收尾写完
                defer = true;
                if (!_deferralArmed) { _deferralArmed = true; armBackstop = true; }
            }
            else
            {
                _exitStarted = true;
            }
            finalCode = _pendingExitCode;
        }

        if (armBackstop) ArmDeferralBackstop();
        if (defer)
        {
            // 显式退出意图先落地：推迟收尾只等真实退出码，期间任何关窗请求
            // （AppWindow_Closing 检查 _reallyExit/_exitStarted）都不再取消、不隐藏到托盘。
            _reallyExit = true;
            // 关窗/退出 = 取消在途运行与 --scheduled 等待（与「运行中关窗确认」共用
            // RunHost.CancelAndWaitAsync 的取消信号；取消语义不变：定时等待被取消仍由
            // CliModes 收 3，--run 中止仍按既有 report 计算结果收尾）。
            try { _ = RunHost.Instance.CancelAndWaitAsync(); } catch { /* 忽略 */ }
            try
            {
                if (_queueCoordinator?.IsRunning == true)
                    _ = _queueCoordinator.RequestStop();
            }
            catch { /* 忽略 */ }
            return;
        }

        App.SetWindowExitCode(finalCode);   // Application.Start 返回后由 Main 转交进程退出码
        _reallyExit = true;
        void DoExit()
        {
            try { Close(); } catch { /* 窗口已关忽略 */ }
            try { Application.Current.Exit(); } catch { /* 退出阶段忽略 */ }
            // 兜底强退（后台线程 + 延迟，见方法注释）：日志服务 AutoFlush=true，零证据损失
            _ = Task.Delay(TimeSpan.FromSeconds(2.5)).ContinueWith(
                _ => HardExit(finalCode), TaskScheduler.Default);
        }

        if (System.Threading.Volatile.Read(ref webServer) != null ||
            System.Threading.Volatile.Read(ref httpsServer) != null)
        {
            _ = DisposeWebThenExitAsync(finalCode, DoExit);
            return;
        }

        if (DispatcherQueue.HasThreadAccess) DoExit();
        else if (!UiDispatch.Post(DispatcherQueue, DoExit)) DoExit();  // 队列已关则原地硬退
    }

    private async Task DisposeWebThenExitAsync(int finalCode, Action doExit)
    {
        try
        {
            await DisposeWebServersAsync();
        }
        catch (Exception ex)
        {
            App.CrashLog("退出释放 Web 服务", ex);
        }
        if (DispatcherQueue.HasThreadAccess) doExit();
        else if (!UiDispatch.Post(DispatcherQueue, doExit)) doExit();  // 队列已关则原地硬退
    }

    /// <summary>推迟收尾的兜底：120 秒仍没等到运行结果就按当前已知码强退（防收尾悬挂把进程吊死）。</summary>
    private void ArmDeferralBackstop()
    {
        _ = Task.Delay(TimeSpan.FromSeconds(120)).ContinueWith(_ =>
        {
            int code;
            lock (_exitGate) code = _pendingExitCode;
            HardExit(code);
        }, TaskScheduler.Default);
    }

    /// <summary>进程强退单发闸：2.5 秒收尾兜底与推迟收尾兜底共用，绝不出现多次 Environment.Exit 竞争。</summary>
    private static void HardExit(int code)
    {
        if (System.Threading.Interlocked.Exchange(ref _hardExitIssued, 1) == 0)
            Environment.Exit(code);
    }

    /// <summary>窗口真正关闭后的进程收尾（阶段H）：WinUI3 不会随最后一个窗口自动退进程，
    /// 统一交 <see cref="ExitNow"/> 的安全收尾（Close→App.Exit→延迟兜底强退）。</summary>
    private void MainWindow_Closed(object sender, WindowEventArgs args) => ExitNow();

    /// <summary>
    /// 单实例转发来的命令行（App.OnAppActivated → UI 线程）：
    /// 含 --run / --scheduled 等窗口模式参数 → 按现有窗口模式逻辑跑（复用 StartCliRunMode /
    /// StartScheduledMode，跑完自行退出）；普通重复启动 → 置前已有窗口（ShowFromTray 同语义）。
    /// </summary>
    public void HandleForwardedActivation(string[] args)
    {
        try
        {
            // 重新解析转发来的参数（本进程启动时的 App.Cli 不含它们）
            var cli = CliOptions.Parse(args);
            if ((cli.IsScheduledMode || cli.RunId != null) &&
                (_runsInFlight>0 || _queueCoordinator.IsRunning || rail?.Running == true || RunHost.Instance.IsBusy || GameGate.RailOpen))
            {
                App.ReportEvent(new LogEvent("WARN","双游互斥：已有任务或星铁正在运行，跳过本次原神请求"));
                return;
            }
            if (cli.IsScheduledMode)
            {
                // 补开日志双写开关（App.ReportEvent 读 App.Cli.ScheduledLogToFile，
                // 转发场景下它属于转发来的 cli：这里同步到本进程开关，日志语义与直接拉起一致）
                App.Cli.EnableScheduledLog();
                App.ReportEvent(new LogEvent("STEP", "单实例转发：--scheduled，进入定时窗口模式"));
                StartScheduledMode(cli);
                return;
            }
            if (cli.RunId is not null)
            {
                App.ReportEvent(new LogEvent("STEP", "单实例转发：--run，进入命令行运行模式"));
                StartCliRunMode(cli);
                return;
            }

            // 转发来的 --shot：<page>：在已有窗口里导航到目标页（截图脚本与二次启动共用）。
            // 兼容旧截图脚本组合 `--shot settings --demo qq-error`（QQ 演示卡已随拆页迁到 qqbot）。
            var shot = App.GetArgValue(args, "--shot");
            var demoQq = string.Equals(App.GetArgValue(args, "--demo"), "qq-error", StringComparison.OrdinalIgnoreCase);
            if (demoQq) App.DemoQqError = true; // 转发场景：QqBotPage 由此识别演示模式
            if (demoQq &&
                (string.IsNullOrWhiteSpace(shot) ||
                 string.Equals(shot, "settings", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(shot, "settings-qq", StringComparison.OrdinalIgnoreCase)))
            {
                shot = "qqbot";
            }
            if (!string.IsNullOrWhiteSpace(shot))
            {
                App.ReportEvent(new LogEvent("STEP", $"单实例转发：--shot {shot}，导航到目标页"));
                SelectByTag(shot!);
            }

            // 普通重复启动：把已有窗口置前（最小化时还原）
            App.ReportEvent(new LogEvent("STEP", "单实例转发：普通启动，置前已有主窗口"));
            ShowFromTray();
        }
        catch (Exception ex)
        {
            App.CrashLog("单实例·转发参数处理", ex);
        }
    }
}
