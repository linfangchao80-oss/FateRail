using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using GenshinMulti.App.Services;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WinRT.Interop;

namespace GenshinMulti.App;

/// <summary>
/// 主窗口：自定义标题栏 + NavigationView（账号/日志/设置）+ 背景三级回退 + 托盘。
/// 兼任命令行窗口模式宿主：--scheduled（隐藏启动、跑完自行退出）与 --run（跑完退出）。
/// </summary>
public sealed partial class MainWindow : Window
{
    // 窗口几何常量（DIP 单位；换物理像素：px = dip × dpi / 96）。
    // 2026-12-09 可移植性修复：此前这些值被当成物理像素硬用，在「1024x768 可用区 + 150% 缩放」
    // 的远程/虚拟会话里窗口直接超出屏幕，且最小尺寸比工作区还大（用户永远调不小）。
    // 现在只作为「期望值」参与动态计算，实际最小/默认尺寸随工作区与 DPI 自适应。
    private const int MinWidth = 1080;
    private const int MinHeight = 720;
    private const int DefaultWidth = 1280;
    private const int DefaultHeight = 820;

    private bool _reallyExit;
    private bool _trayEnabled;
    private bool _scheduledMode;
    private bool _closeConfirming;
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

    // 窗口几何自证日志（logs\window-geometry.log）：启动一行，之后尺寸变化按需补一行
    private string _geoBase = "";
    private IntPtr _geoHwnd;
    private SizeInt32 _geoLastLogged;
    private DateTime _geoLastLogTime = DateTime.MinValue;

    private StarRailHandoff.App.RailPanel? rail;
    private string genshinStatus="原神 · 就绪";
    private Brush? genshinDot;
    internal void RefreshRailStatus(StarRailHandoff.App.RailPanel panel)
    {
        if (!ReferenceEquals(panel,rail) || RailHost.Visibility!=Visibility.Visible) return;
        TxtStatus.Text="星铁 · "+panel.CurrentState;
        StatusDot.Fill=(Brush)Application.Current.Resources[panel.Running ? "AccentBrush" : "SuccessBrush"];
    }
    private void GlobalButton_Click(object sender,RoutedEventArgs e) => SetGlobal(GlobalShell.Visibility!=Visibility.Visible);
    private void GlobalTab_Click(object sender,RoutedEventArgs e)
    {
        if(ReferenceEquals(sender,VaultTab))ShowVault();else if(ReferenceEquals(sender,WebTab))ShowWeb();else SelectGlobalTab(ReferenceEquals(sender,BotTab));
    }
    private void SelectGlobalTab(bool qq)
    {
        VaultTab.IsChecked=WebTab.IsChecked=false;WebBody.Children.Clear();WebViewHost.Visibility=Visibility.Collapsed;
        if(qq && BotFrame.Content==null)BotFrame.Navigate(typeof(Views.QqBotPage));
        BotTab.IsChecked=qq;
        ScheduleTab.IsChecked=!qq;
        GlobalFrame.Visibility=qq?Visibility.Collapsed:Visibility.Visible;
        BotFrame.Visibility=qq?Visibility.Visible:Visibility.Collapsed;
    }
    internal void SetGlobal(bool open)
    {
        HideCenter();
        if(open && GlobalFrame.Content is not Views.SchedulePage)
            GlobalFrame.Navigate(typeof(Views.SchedulePage));
        else if(open && GlobalFrame.Content is Views.SchedulePage page)
            page.RefreshGlobal();
        GameSurface.Visibility=open ? Visibility.Collapsed : Visibility.Visible;
        if(open)SelectGlobalTab(false);
        if(!open){WebBody.Children.Clear();WebViewHost.Visibility=Visibility.Collapsed;}
        GlobalShell.Visibility=open ? Visibility.Visible : Visibility.Collapsed;
        GlobalLabel.Text=open ? "返回游戏" : "全局设置";
        if(!open && RailHost.Visibility==Visibility.Visible) rail?.ShowSection();
    }
    private void ChangeGame(object sender, RoutedEventArgs args)
    {
        if(GlobalShell.Visibility==Visibility.Visible) SetGlobal(false);
        bool toRail = ReferenceEquals(sender, RailTab);
        if (toRail == (RailHost.Visibility == Visibility.Visible)) return;
        try
        {
            if (toRail ? RunHost.Instance.IsBusy : rail?.Running == true)
                throw new InvalidOperationException("当前任务进行中，请结束后切换");
            if (toRail && rail == null)
            {
                var dir = System.IO.Path.Combine(App.ProjectRoot, "StarRail");
                if (!System.IO.File.Exists(System.IO.Path.Combine(dir,"core","Manage-Accounts.ps1")))
                    throw new InvalidOperationException("缺少 StarRail 模块，请检查文件夹");
                rail = new StarRailHandoff.App.RailPanel();
                RailHost.Content = rail;
            }
            NavView.Visibility = toRail ? Visibility.Collapsed : Visibility.Visible;
            RailHost.Visibility = toRail ? Visibility.Visible : Visibility.Collapsed;
            if(toRail && rail!=null)
            {
                rail.ShowSection();
                RefreshRailStatus(rail);
            }
            else
            {
                TxtStatus.Text=genshinStatus;
                StatusDot.Fill=genshinDot ?? (Brush)Application.Current.Resources["SuccessBrush"];

            }
            GameHint.Text = toRail ? "星穹铁道  /  三月七小助手" : "原神  /  BetterGI";
        }
        catch(Exception ex)
        {
            (toRail ? GenshinTab : RailTab).IsChecked = true;
            GameHint.Text = ex.Message;
            App.ReportEvent(new LogEvent("WARN", ex.ToString()));
        }
    }
    public MainWindow()
    {
        App.SetPalette();
        this.InitializeComponent();
        TxtTitleVersion.Text = $"{App.DisplayVersion} · 原神 & 星铁";
        RootGrid.RequestedTheme=App.Light?ElementTheme.Light:ElementTheme.Dark;
        ManualOrder.SelectedIndex = AppSettingsService.Load(App.ProjectRoot).Schedule.RailFirst ? 1 : 0;
        this.Title = "星缘巡航"; GenshinTab.Checked += ChangeGame; RailTab.Checked += ChangeGame;
        AppWindow.SetIcon(System.IO.Path.Combine(AppPaths.BaseDirectory, "Assets", "app-icon.ico"));

        // 执行主机的 UI 调度器（进度事件 / 运行状态都经它回 UI 线程）
        RunHost.Instance.UiQueue = DispatcherQueue;
        RunHost.Instance.ProgressChanged+=ObserveGenshin;
        InitQueueCoordinator();

        // --scheduled：构造期就隐藏（隐藏窗口不占任务栏；WASM 1.7 的 AppWindow 无 IsShownInTaskbar，
        // Hide() 已满足「不闪屏、不进任务栏」），之后 OnLaunched 也不 Activate——定时任务不闪屏
        if (App.Cli.IsScheduledMode || App.StartInTray)
        {
            _scheduledMode = App.Cli.IsScheduledMode;
            AppWindow.Hide();
        }

        ApplyBackdrop();          // 背景三级回退：Mica → Desktop Acrylic → XAML 渐变兜底
        if(App.Light)
            RootGrid.Background=new SolidColorBrush(Windows.UI.Color.FromArgb(255,242,246,252));
        ApplyCustomTitleBar();
        ApplyWindowGeometry();     // 按工作区自适应 + DPI 感知：动态目标/最小尺寸、居中（见方法注释的算式）
        InitTray();
        GenshinTab.Click+=(_,_)=>HideCenter();
        RailTab.Click+=(_,_)=>HideCenter();
        if(App.Cli.IsScheduledMode && !App.Cli.ScheduledDryRun)DispatcherQueue.TryEnqueue(()=>_=RestoreWebAsync());
        if(!App.Cli.IsScheduledMode && App.Cli.RunId==null && !Environment.GetCommandLineArgs().Skip(1).Any(x=>x!="--startup-tray"))
            { DispatcherQueue.TryEnqueue(InitCenter); StartReminders(); }

        // 运行中关窗确认（--no-tray 也要拦）：无论托盘是否启用都订阅
        AppWindow.Closing += AppWindow_Closing;

        // 阶段H（2026-12-10）：补齐「关窗即退出」——实测 WinUI3 关掉最后一个窗口后
        // 进程并不自动结束（H.NotifyIcon 消息窗 + XAML 调度器仍把进程吊住），
        // 与旧 WPF 语义（关窗=退出，AppWindow_Closing 注释里也承诺 --no-tray 直接退出）不符。
        // 窗口真正关闭（含托盘退出/运行中确认退出后的 Close）后走 ExitNow 安全收尾；
        // 关窗隐藏到托盘走的是 Closing 取消路径，不会触发 Closed，不受影响。
        this.Closed += MainWindow_Closed;

        // 初始页 + --shot <page> 自动导航（截图脚本用）。
        // 阶段C 默认页改为「首页」后，账号页的隐藏测试开关（--ui-selftest / --acct-selftest /
        // --acct-showdlg / --binding-stress）不再落在默认页上——它们的既有脚本有的不带 --shot，
        // 这里兼容：命中任一测试开关时自动导航到账号页，保持旧脚本行为不变。
        if(App.HasArg("--center-smoke")) DispatcherQueue.TryEnqueue(async()=>{
            try{
                await Task.Delay(550);
                OpenCenter(this,null!);
                for(int i=0;i<5;i++){
                    Draw(i); await Task.Delay(250);
                    if(CenterBody.Children.Count<2 || CenterBody.Children.Last() is TextBlock)throw new InvalidOperationException("总览页 "+i+" 加载失败 "+(CenterBody.Children.LastOrDefault() as TextBlock)?.Text);
                }
                System.IO.File.WriteAllText(System.IO.Path.Combine(App.ProjectRoot,"center-smoke.txt"),"PASS "+RootGrid.ActualTheme);
            }catch(Exception ex){App.CrashLog("center smoke",ex);}
            await Task.Delay(1800); ExitNow(0);
        });
        if (App.HasArg("--dual-smoke")) DispatcherQueue.TryEnqueue(async () =>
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
        });
        var shot = App.ShotPage;
        if (string.IsNullOrWhiteSpace(shot) &&
            (App.HasArg("--ui-selftest") || App.HasArg("--acct-selftest") ||
             App.HasArg("--binding-stress") || App.GetArgValue("--acct-showdlg") is not null))
        {
            shot = "accounts";
        }
        // 旧截图脚本 `--shot settings --demo qq-error` 抓的是 QQ 演示卡（screenshot-settings-qq.png）；
        // 阶段C QQ 区迁到 QqBotPage 后把该组合映射到 qqbot，脚本与产物名都不用改。
        if (string.Equals(App.GetArgValue("--demo"), "qq-error", StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(shot) ||
             string.Equals(shot, "settings", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(shot, "settings-qq", StringComparison.OrdinalIgnoreCase)))
        {
            shot = "qqbot";
        }
        if (!string.IsNullOrWhiteSpace(shot))
        {
            DispatcherQueue.TryEnqueue(() => SelectByTag(shot!));
        }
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
        if (DispatcherQueue.HasThreadAccess) DoExit();
        else if (!UiDispatch.Post(DispatcherQueue, DoExit)) DoExit();  // 队列已关则原地硬退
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

    // ── 背景三级回退（SETUP-NOTES §5，本机 Win10 19045 落在 Acrylic 一级） ──
    // 2026-12-09 实测教训：DesktopAcrylicController.IsSupported()==True 不等于「真有质感」——
    // GameViewer/Virtual Display/MuMu 等虚拟显示适配器接管显示时 DWM 不做模糊合成，
    // Acrylic 只画不透明纯色兜底（实测 #2C2C2C 平灰，纯色死板，用户观感「变难看」）。
    // 所以「生效」判定 = IsSupported() 且模糊合成大概率可用，否则退化为 XAML 渐变（绝不纯色）。
    private void ApplyBackdrop()
    {
        var blurLikely = BackdropRendersTexture();
        if (blurLikely && MicaController.IsSupported())
        {
            SystemBackdrop = new MicaBackdrop();
            ClearFallbackBackground();
            return;
        }
        if (blurLikely && DesktopAcrylicController.IsSupported())
        {
            SystemBackdrop = new DesktopAcrylicBackdrop();
            ClearFallbackBackground();
            return;
        }
        // 兜底/退化：保留 XAML 渐变背景 + 圆角卡片（RootGrid.Background 不清空）
        SystemBackdrop = null;
    }

    /// <summary>
    /// Acrylic/Mica 是否真会渲染出模糊质感，而不是不透明纯色兜底。
    /// 任一「已知会退化」条件命中就返回 false（宁可保底渐变，也不出现纯色平灰）：
    /// 1) 系统「透明效果」关闭（HKCU ... Themes\Personalize\EnableTransparency=0）；
    /// 2) 远程桌面会话（DWM 不合成模糊）；
    /// 3) 装有虚拟显示适配器（GameViewer / Virtual Display / MuMu / Spacedesk / Parsec），
    ///    2026-12-09 本机实测此环境下 Acrylic 渲染为 #2C2C2C 不透明平灰。
    /// </summary>
    private static bool BackdropRendersTexture()
    {
        try
        {
            using (var personalize = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                       @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
            {
                if (personalize?.GetValue("EnableTransparency") is int transparency && transparency == 0)
                    return false;
            }

            if (GetSystemMetrics(SmRemoteSession) != 0) return false;

            using (var videoClass = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                       @"System\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
            {
                if (videoClass is not null)
                {
                    foreach (var sub in videoClass.GetSubKeyNames())
                    {
                        var desc = videoClass.OpenSubKey(sub)?.GetValue("DriverDesc") as string;
                        if (desc is null) continue;
                        if (desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                            desc.Contains("GameViewer", StringComparison.OrdinalIgnoreCase) ||
                            desc.Contains("MuMu", StringComparison.OrdinalIgnoreCase) ||
                            desc.Contains("Spacedesk", StringComparison.OrdinalIgnoreCase) ||
                            desc.Contains("Parsec", StringComparison.OrdinalIgnoreCase))
                            return false;
                    }
                }
            }
        }
        catch
        {
            // 探测失败按「不生效」处理：保底渐变，绝不把纯色平灰交给用户
            return false;
        }
        return true;
    }

    private const int SmRemoteSession = 0x1000;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    /// <summary>SystemBackdrop 生效时清掉 XAML 渐变，让 Mica/Acrylic 透出来。</summary>
    private void ClearFallbackBackground() => RootGrid.Background = null;

    // ── 自定义标题栏 ────────────────────────────────────────────────────
    private void ApplyCustomTitleBar()
    {
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        try
        {
            // AppWindow 级也置位（与 Window.ExtendsContentIntoTitleBar 等价，双保险）
            AppWindow.TitleBar.ExtendsContentIntoTitleBar = true;
            // Win10 只支持 Standard（Tall 在 Win10 会抛异常，绝不能设）
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
        }
        catch
        {
            // 纯外观增强，Win10 个别属性可能不支持：静默兜底，不影响功能、不写 crash.log
        }

        ApplyTitleBarMetrics();       // RightInset 窗口创建初期可能还是 0，下面会再算
        ApplyTitleBarButtonColors();  // 系统按钮与 Acrylic 深色背景协调

        // 系统按钮占位（LeftInset/RightInset）在首次布局/激活后才稳定：尺寸变化与激活时重算
        AppWindow.Changed += (sender, args) =>
        {
            if (args.DidSizeChange || args.DidVisibilityChange) ApplyTitleBarMetrics();
        };
        Activated += (_, _) => DispatcherQueue.TryEnqueue(ApplyTitleBarMetrics);
    }

    /// <summary>
    /// 按系统按钮占位（LeftInset/RightInset，含系统按钮宽度）让开标题栏内容：
    /// 胶囊靠 Padding 停在「最小化/最大化/关闭」左侧，不再被压住。
    /// 标题栏高度与 tb.Height 对齐（不足 48 用 48），RowDefinition 同步，避免内容与按钮错层。
    /// </summary>
    private void ApplyTitleBarMetrics()
    {
        try
        {
            var tb = AppWindow.TitleBar;
            // 16 是内容边距；Left/RightInset 已含系统按钮宽度 + 边框（Win10 左侧通常为 0）
            AppTitleBar.Padding = new Thickness(tb.LeftInset + 16, 0, tb.RightInset + 16, 0);

            var h = Math.Max(48d, tb.Height);
            if (!double.IsNaN(h) && h > 0)
            {
                AppTitleBar.Height = h;
                TitleRow.Height = new GridLength(h);
            }
        }
        catch
        {
            // 静默兜底（纯布局增强，失败不影响功能、不写 crash.log）
        }
    }

    /// <summary>
    /// 系统按钮配色：透明底 + 浅色前景，与深色 Acrylic/Mica 背景协调。
    /// 逐项 try/catch：Win10 个别属性可能抛 NotSupportedException/ArgumentException，失败不崩。
    /// </summary>
    private void ApplyTitleBarButtonColors()
    {
        var bg = Microsoft.UI.Colors.Transparent;
        var fg = App.Light?Microsoft.UI.Colors.Black:Windows.UI.Color.FromArgb(255, 230, 235, 245);
        TryTitleBar(() => AppWindow.TitleBar.ButtonBackgroundColor = bg);
        TryTitleBar(() => AppWindow.TitleBar.ButtonInactiveBackgroundColor = bg);
        TryTitleBar(() => AppWindow.TitleBar.ButtonHoverBackgroundColor = bg);
        TryTitleBar(() => AppWindow.TitleBar.ButtonPressedBackgroundColor = bg);
        TryTitleBar(() => AppWindow.TitleBar.ButtonForegroundColor = fg);
        TryTitleBar(() => AppWindow.TitleBar.ButtonInactiveForegroundColor = fg);
        TryTitleBar(() => AppWindow.TitleBar.ButtonHoverForegroundColor = fg);
        TryTitleBar(() => AppWindow.TitleBar.ButtonPressedForegroundColor = fg);
    }

    /// <summary>单个标题栏外观属性的兜底（静默：纯外观、Win10 兼容性差异，不写 crash.log）。</summary>
    private static void TryTitleBar(Action set)
    {
        try { set(); } catch { /* 旧系统个别属性不支持，忽略 */ }
    }

    // ── 窗口几何：按可用工作区自适应 + DPI 感知、居中、动态最小尺寸 ─────────
    // 算式（全部先按 DIP 计算，再乘 scale=dpi/96 换回物理像素给 AppWindow）：
    //   minDipW  = min(1080, max(720, waDipW-16))，再钳到 ≤ waDipW   （绝不越过工作区）
    //   minDipH  = min(720,  max(560, waDipH-16))，再钳到 ≤ waDipH
    //   targetW  = min(1280, max(minDipW, waDipW-24))，再钳到 ≤ waDipW （留 24 DIP 余量）
    //   targetH  = min(820,  max(minDipH, waDipH-24))，再钳到 ≤ waDipH
    //   居中后 X ∈ [wa.X+8, wa.X+wa.W-8-W]（放不下 8 边距时贴边），同理 Y。
    // 工作区极端小时（连 720x560 DIP 都放不下）min 已被钳到工作区大小，目标即工作区本身。
    private void ApplyWindowGeometry()
    {
        _geoHwnd = WindowNative.GetWindowHandle(this);
        uint dpi = GetDpiForWindowSafe(_geoHwnd);
        double scale = dpi / 96.0;

        int waX = 0, waY = 0, waPxW = 1920, waPxH = 1080;
        try
        {
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            var wa = area.WorkArea;
            waX = wa.X; waY = wa.Y; waPxW = wa.Width; waPxH = wa.Height;
        }
        catch (Exception ex)
        {
            App.CrashLog("取显示器工作区失败（用 1920x1080 兜底，不致命）", ex);
        }

        double waDipW = waPxW * 96.0 / dpi;
        double waDipH = waPxH * 96.0 / dpi;

        // 动态最小尺寸（DIP）：工作区够大仍是 1080x720；工作区小就跟着退，
        // 且绝不允许最小尺寸超过可用工作区（否则钳制会把窗口拉出屏幕）。
        double minDipW = Math.Min(MinWidth, Math.Max(720, waDipW - 16));
        double minDipH = Math.Min(MinHeight, Math.Max(560, waDipH - 16));
        minDipW = Math.Min(minDipW, waDipW);
        minDipH = Math.Min(minDipH, waDipH);

        // 目标尺寸（DIP）：默认 1280x820，但留 24 DIP 余量且不小于动态最小尺寸
        double targetDipW = Math.Min(DefaultWidth, Math.Max(minDipW, waDipW - 24));
        double targetDipH = Math.Min(DefaultHeight, Math.Max(minDipH, waDipH - 24));
        targetDipW = Math.Min(targetDipW, waDipW);
        targetDipH = Math.Min(targetDipH, waDipH);

        int targetPxW = (int)Math.Round(targetDipW * scale);
        int targetPxH = (int)Math.Round(targetDipH * scale);
        int minPxW = (int)Math.Round(minDipW * scale);
        int minPxH = (int)Math.Round(minDipH * scale);

        AppWindow.Resize(new SizeInt32(targetPxW, targetPxH));

        try
        {
            // 居中（物理像素对齐）：X >= wa.X+8 且 X+W <= wa.X+wa.W-8，Y 同理；放不下就贴边
            int x = CenterInWorkArea(waX, waPxW, targetPxW);
            int y = CenterInWorkArea(waY, waPxH, targetPxH);
            AppWindow.Move(new PointInt32(x, y));
        }
        catch (Exception ex)
        {
            App.CrashLog("窗口居中失败（不致命）", ex);
        }

        _geoBase = FormattableString.Invariant($"pid={Environment.ProcessId} dpi={dpi} scale={scale:0.###} waPx=({waX},{waY}) {waPxW}x{waPxH} waDip={waDipW:0.#}x{waDipH:0.#} minDip={minDipW:0.#}x{minDipH:0.#} targetDip={targetDipW:0.#}x{targetDipH:0.#} minPx={minPxW}x{minPxH} targetPx={targetPxW}x{targetPxH}");
        _geoLastLogged = AppWindow.Size;
        AppendGeometryLog("[startup]", _geoLastLogged);

        AppWindow.Changed += (sender, args) =>
        {
            if (!args.DidSizeChange) return;

            // 最大化时不干预（否则与最大化互相打架）
            if (sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized })
            {
                LogGeometrySizeChange(sender.Size);
                return;
            }

            // 只在「用户正在拖拽/键盘缩放」时按动态最小尺寸回弹；
            // 程序化 / 外部 SetWindowPos 不拦：验证脚本与自动化才能把窗口设到任意可用小尺寸，
            // 也不会再出现「钳制把窗口强行拉出屏幕」的可移植性缺陷。
            if (!IsUserSizingWindow())
            {
                LogGeometrySizeChange(sender.Size);
                return;
            }

            var s = sender.Size;
            if (s.Width < minPxW || s.Height < minPxH)
                sender.Resize(new SizeInt32(Math.Max(s.Width, minPxW), Math.Max(s.Height, minPxH)));
        };
    }

    /// <summary>居中并夹在工作区内：返回 ≥ waPos+8 且 ≤ waPos+waSize-8-size 的坐标（放不下就贴边）。</summary>
    private static int CenterInWorkArea(int waPos, int waSize, int size)
    {
        int min = waPos + 8;
        int max = waPos + waSize - 8 - size;
        if (max < min) return waPos;
        return Math.Clamp(waPos + (waSize - size) / 2, min, max);
    }

    /// <summary>GetDpiForWindow（Win10 1607+）；失败按 96（100%）处理，绝不抛。</summary>
    private static uint GetDpiForWindowSafe(IntPtr hwnd)
    {
        try
        {
            uint dpi = GetDpiForWindow(hwnd);
            return dpi == 0 ? 96u : dpi;
        }
        catch
        {
            return 96u;
        }
    }

    /// <summary>
    /// 当前是否处于「用户调整窗口大小」循环（拖边框 / Alt+Space→大小）。
    /// GUI_INMENUMODE 组的 GUI_INMOVESIZE=0x2：线程在移动/缩放循环中；再以左键按住兜底。
    /// </summary>
    private static bool IsUserSizingWindow()
    {
        var info = new GuiThreadInfo { cbSize = Marshal.SizeOf<GuiThreadInfo>() };
        if (GetGUIThreadInfo(0, ref info) && (info.flags & 0x2) != 0) return true;
        return (GetAsyncKeyState(0x01) & 0x8000) != 0;
    }

    /// <summary>尺寸变化补记几何日志（同尺寸去重 + 250ms 节流，拖拽过程不会刷屏）。</summary>
    private void LogGeometrySizeChange(SizeInt32 s)
    {
        if (s.Width == _geoLastLogged.Width && s.Height == _geoLastLogged.Height) return;
        if ((DateTime.Now - _geoLastLogTime).TotalMilliseconds < 250) return;
        _geoLastLogged = s;
        AppendGeometryLog("[size-change]", s);
    }

    /// <summary>追加一行几何自证日志（logs\window-geometry.log）；写失败静默，绝不影响窗口。</summary>
    private void AppendGeometryLog(string tag, SizeInt32 size)
    {
        try
        {
            string rectText = "?";
            if (_geoHwnd != IntPtr.Zero && GetWindowRect(_geoHwnd, out var rect))
                rectText = $"{rect.Right - rect.Left}x{rect.Bottom - rect.Top}";
            var line = FormattableString.Invariant($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {tag} {_geoBase} finalPx={size.Width}x{size.Height} rectPx={rectText}");
            var dir = Path.Combine(App.ProjectRoot, "logs");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "window-geometry.log"), line + Environment.NewLine);
        }
        catch
        {
            // 日志失败不影响功能（自证日志，非业务日志）
        }
    }

    // ── Win32（DPI / 缩放循环探测 / 窗口矩形，全部 user32） ─────────────────
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int cbSize;
        public int flags;
        public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
        public NativeRect rcCaret;
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GuiThreadInfo pgui);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

    // ── 导航 ───────────────────────────────────────────────────────────
    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem item && item.Tag is string tag)
            NavigateTo(tag);
    }

    private void SelectByTag(string tag)
    {
        // 演示别名归一到主导航项（settings-qq → qqbot，阶段C 拆页后 QQ 演示入口在 QQ 机器人页）：
        // 必须同步改 NavView.SelectedItem，否则 XAML 里 IsSelected=True 的初始 SelectionChanged
        // 会把页面覆盖回首页（2026-12-09 实测竞态；演示模式由 QqBotPage 识别 App.ShotPage）。
        if(tag=="schedule" || (tag=="settings" && App.HasArg("--selftest-schedule-p0"))) { SetGlobal(true); return; }
        var navTag = NormalizeTag(tag);
        if(string.Equals(navTag,"qqbot",StringComparison.OrdinalIgnoreCase)){SetGlobal(true);SelectGlobalTab(true);return;}
        foreach (var obj in NavView.MenuItems)
        {
            if (obj is NavigationViewItem item && item.Tag is string t &&
                string.Equals(t, navTag, StringComparison.OrdinalIgnoreCase))
            {
                NavView.SelectedItem = item;
                return;
            }
        }
        NavigateTo(tag);
    }

    /// <summary>--shot 别名归一：settings-qq → qqbot（QQ 机器人页）。</summary>
    private static string NormalizeTag(string tag)
        => string.Equals(tag, "settings-qq", StringComparison.OrdinalIgnoreCase) ? "qqbot" : tag;

    private void NavigateTo(string tag)
    {
        var page = NormalizeTag(tag) switch
        {
            "dashboard" => typeof(Views.DashboardPage),
            "logs" => typeof(Views.LogsPage),



            "settings" => typeof(Views.SettingsPage),
            _ => typeof(Views.AccountsPage),
        };
        if (ContentFrame.CurrentSourcePageType != page)
            ContentFrame.Navigate(page);
    }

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

    // ── 托盘（H.NotifyIcon.WinUI）────────────────────────────────────────
    // 首次显示窗口前没有 Loaded 事件。登录期间 Explorer 可能尚未就绪，短暂重试。
    internal async void StartTrayOnly()
    {
        for (int attempt = 0; attempt < 15; attempt++)
        {
            try
            {
                if (!TrayIcon.IsCreated) TrayIcon.ForceCreate(false);
                if (TrayIcon.IsCreated)
                {
                    App.ReportEvent(new LogEvent("INFO", $"开机自启动：托盘图标已创建，主窗口可见={AppWindow.IsVisible}"));
                    return;
                }
            }
            catch (Exception ex)
            {
                if (attempt == 14) App.CrashLog("自启动托盘初始化", ex);
            }
            await Task.Delay(1000);
        }
        App.ReportEvent(new LogEvent("WARN", "系统托盘暂不可用，可双击桌面快捷方式打开助手。"));
    }

    private void InitTray()
    {
        _trayEnabled = !App.HasArg("--no-tray");
        if (!_trayEnabled)
        {
            TrayIcon.Visibility = Visibility.Collapsed;
            return;
        }
        // 双击图标显示主窗口（H.NotifyIcon.WinUI 2.3.x 无 TrayMouseDoubleClick CLR 事件，
        // 走 DoubleClickCommand；右键菜单三动作走 ContextFlyout/TrayMenu）
        // 2026-12-11：命令回调来自库内部消息/定时器线程（IL 实证 OnMouseEvent 无 Dispatcher 封送），
        // 统一经 UiDispatch.Post 回 UI 线程（已在 UI 线程时同步执行，行为不变）
        TrayIcon.DoubleClickCommand = new RelayCommand(() => UiDispatch.Post(DispatcherQueue, ShowFromTray));
        // 图标只在托盘真正启用时才设置：H.NotifyIcon 会把图像转成 System.Drawing.Icon，
        // PNG 会抛 ArgumentException 且 async void 异常会直接杀进程（2026-12-09 实测），
        // 必须给 .ico（Assets\app-icon.ico）。
        TrayIcon.Icon = new System.Drawing.Icon(System.IO.Path.Combine(AppPaths.BaseDirectory, "Assets", "app-icon.ico"));
        // 关窗不退出，收进托盘（托盘右键「退出」才真退）；Closing 订阅在构造函数里（--no-tray 也拦运行中关窗）

        // 2026-12-11 缺陷修复：托盘右键菜单项必须挂 Command，否则点击全部无反应（见方法注释）
        WireTrayMenuCommands();
    }

    /// <summary>
    /// 给托盘右键菜单三个 <see cref="MenuFlyoutItem"/> 挂 <c>Command</c>（2026-12-11 缺陷修复，必读）。
    /// H.NotifyIcon.WinUI 2.4.1 的 <c>ContextMenuMode</c> 默认 <c>PopupMenu</c>：右键菜单不是把 XAML
    /// MenuFlyout 真正显示出来，而是逐项读取 Text/IsEnabled 生成 Win32 PopupMenu（TrackPopupMenuEx）
    /// 模拟；点击回调只执行 MenuFlyoutItem.<c>Command</c>（IL 实证：PopulateMenu 闭包 b__1 =
    /// get_Command()==null 即返回，否则 ICommandExtensions.TryExecute(CommandParameter)），
    /// <b>从不引发 XAML Click 事件</b>。此前三个菜单项只挂 Click、Command 恒为 null，点
    /// 「退出/显示主窗口/紧急停止」全部无反应（2026-12-11 实证缺陷：点「退出」无日志、不退出）。
    /// Click 绑定保留：若未来切换 ContextMenuMode（ActiveWindow/SecondWindow 走真正 XAML 菜单）
    /// 仍可用；与 Command 双触发也幂等（ExitNowCore 单发闸 / _closeConfirming / IsStopping 防重）。
    /// 回调线程是库内部消息/定时器线程，统一 UiDispatch.Post 回 UI 线程（已在 UI 线程则同步执行）。
    /// 顺序约定（对应 MainWindow.xaml TrayMenu 定义顺序，跳过 separator）：①显示主窗口 ②紧急停止 ③退出。
    /// </summary>
    private void WireTrayMenuCommands()
    {
        try
        {
            if (RootGrid.Resources["TrayMenu"] is not MenuFlyout trayMenu) return;
            var actions = new Action[]
            {
                () => UiDispatch.Post(DispatcherQueue, ShowFromTray),
                () => UiDispatch.Post(DispatcherQueue, () => _ = TrayEmergencyStopCoreAsync()),
                TrayExitCore,   // 自带 UI 线程封送（见方法开头），不必再包一层
            };
            int i = 0;
            foreach (var obj in trayMenu.Items)
            {
                if (obj is not MenuFlyoutItem item) continue;   // MenuFlyoutSeparator 跳过
                if (i < actions.Length) item.Command = new RelayCommand(actions[i]);
                i++;
            }
            if (i != actions.Length)
                App.ReportEvent(new LogEvent("WARN",
                    $"托盘菜单项 {i} 个与预期 {actions.Length} 个不符，Command 接线可能不完整"));
        }
        catch (Exception ex)
        {
            App.CrashLog("托盘菜单 Command 接线", ex);
        }
    }

    /// <summary>
    /// 关窗行为（对齐旧 WPF MainWindow_Closing / ExitAfterCancelAsync）：
    /// 正在运行 → 先拦下这次关闭 → ContentDialog 确认 → 取消任务 → 最多等 60 秒收尾 → 再真正关闭；
    /// 非运行时：托盘启用 → 隐藏到托盘；--no-tray → 直接退出。
    /// </summary>
    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        // 退出意图已确立（显式退出）或收尾已开始：本次 Close 必须真正关闭——
        // 不再取消、不再隐藏到托盘（否则托盘「退出」被本处理器吞掉，表现为「退出无反应」）。
        if (_reallyExit || _exitStarted) return;

        // --scheduled：窗口本来就不可见，收尾时不需要任何确认
        if (_scheduledMode)
        {
            _reallyExit = true;
            return;
        }

        if (RunHost.Instance.IsBusy)
        {
            args.Cancel = true;
            if (_closeConfirming) return;
            _closeConfirming = true;
            _ = ConfirmExitWhileRunningAsync();
            return;
        }

        if (!_trayEnabled) return;   // --no-tray：直接退

        args.Cancel = true;
        sender.Hide();
        App.ReportEvent(new LogEvent("INFO", "已最小化到托盘（双击托盘图标可恢复，右键可退出）"));
    }

    /// <summary>运行中关窗/托盘退出：确认 → 取消 → 等当前任务收尾（最多 60 秒）→ 关闭。</summary>
    private async Task ConfirmExitWhileRunningAsync()
    {
        try
        {
            ContentDialogResult answer;
            try
            {
                var dlg = new ContentDialog
                {
                    XamlRoot = RootGrid.XamlRoot,
                    Title = "确认退出",
                    Content = "原神任务正在执行中，确定退出？退出会先取消全部任务（含批次/定时等待）并优雅关闭游戏与 BetterGI。",
                    PrimaryButtonText = "退出",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close,
                };
                answer = await dlg.ShowAsync();
            }
            catch (Exception ex)
            {
                // 确认框无法显示（窗口已隐藏到托盘 / XamlRoot 边界 / 线程问题）时绝不能
                // 静默吞掉退出请求——用户已明确点了「退出」，视为确认并继续收尾。
                App.CrashLog("退出确认框无法显示（按确认退出处理）", ex);
                App.ReportEvent(new LogEvent("WARN", "退出确认框无法显示，按确认退出处理"));
                answer = ContentDialogResult.Primary;
            }
            _closeConfirming = false;
            if (answer != ContentDialogResult.Primary) return;

            App.ReportEvent(new LogEvent("WARN", "退出前取消任务并等待当前账号收尾（最多 60 秒）…"));
            var pending = RunHost.Instance.CancelAndWaitAsync();
            var finished = await Task.WhenAny(pending, Task.Delay(TimeSpan.FromSeconds(60)));
            if (finished != pending)
                App.ReportEvent(new LogEvent("WARN", "等待 60 秒仍未结束，强制关闭界面（游戏可能仍在退出中）"));
            else
                App.ReportEvent(new LogEvent("OK", "任务已收尾，关闭界面"));

            _reallyExit = true;
            // ShowAsync / Task.WhenAny 之后续体在线程池线程，Close 必须回 UI 线程
            // （否则 RPC_E_WRONG_THREAD，窗口永远关不掉）
            await UiDispatch.RunAsync(DispatcherQueue, () => Close());
        }
        catch (Exception ex)
        {
            _closeConfirming = false;
            App.CrashLog("运行中关窗确认", ex);
        }
    }

    private void ShowFromTray()
    {
        AppWindow.Show();
        Activate();
    }

    private void TrayShow_Click(object sender, RoutedEventArgs e) => ShowFromTray();

    /// <summary>
    /// 托盘「紧急停止」：取消整个自动化（当前运行/批次 + --scheduled 等待）→ 清理游戏与 BetterGI。
    /// 与页面「停止」共用 RunHost 停止协调入口（取消信号先行，避免急停后误判完成继续
    /// 续期/下一账号）；这里 await 进程清理完成后再报「已停止」。
    /// 重复点击幂等：已在停止中只提示，不重复发起。
    /// </summary>
    private void TrayEmergencyStop_Click(object sender, RoutedEventArgs e) => _ = TrayEmergencyStopCoreAsync();

    /// <summary>托盘「紧急停止」的实际入口（Click 与 Command 两条触发路径共用）。</summary>
    private async Task TrayEmergencyStopCoreAsync()
    {
        if(_queueCoordinator.IsRunning)BothStop_Click(this,null!);
        if (RunHost.Instance.IsStopping)
        {
            App.ReportEvent(new LogEvent("WARN", "紧急停止：已在停止中，忽略重复请求"));
            SetStatus("已在停止…", new SolidColorBrush(Microsoft.UI.Colors.Orange));
            return;
        }
        SetStatus("紧急停止中：取消全部账号与等待，关闭游戏/BetterGI…",
            new SolidColorBrush(Microsoft.UI.Colors.Orange));
        try
        {
            // 统一入口：取消当前运行与 --scheduled 等待 → 优雅清理游戏/BGI（绝不 Kill）
            await RunHost.Instance.RequestStopAsync(alwaysCleanup: true);
            App.ReportEvent(new LogEvent("OK", "紧急停止完成：已取消全部账号与等待，并关闭游戏/BetterGI"));
            SetStatus("已停止全部自动化并关闭游戏/BetterGI", new SolidColorBrush(Microsoft.UI.Colors.OrangeRed));
        }
        catch (Exception ex)
        {
            // RequestStopAsync 内部已兜底不抛；这里是 fire-and-forget 调用的最后防线，异常必须可见
            App.CrashLog("托盘·紧急停止", ex);
            App.ReportEvent(new LogEvent("FAIL", $"紧急停止失败：{ex.Message}"));
            SetStatus("停止失败", new SolidColorBrush(Microsoft.UI.Colors.OrangeRed));
        }
    }

    private void TrayExit_Click(object sender, RoutedEventArgs e) => TrayExitCore();

    /// <summary>托盘「退出」的实际入口（Click 与 Command 两条触发路径共用）。</summary>
    private void TrayExitCore()
    {
        // 防御：H.NotifyIcon 托盘菜单命令可能在非 UI 线程回调（库内部消息窗/定时器线程），
        // 确认框 / Close / Application.Exit 都必须在 UI 线程，否则 RPC_E_WRONG_THREAD
        // 会让「退出」点击表现为无反应。已在 UI 线程时同步执行，行为不变。
        if (!DispatcherQueue.HasThreadAccess)
        {
            UiDispatch.Post(DispatcherQueue, TrayExitCore);
            return;
        }
        // 入口自证日志（2026-12-11 修复验证点）：点托盘「退出」后日志必出此行；
        // 若没有此行说明触发链仍未通（与退出收尾是否执行无关，便于定位）。
        App.ReportEvent(new LogEvent("STEP", "托盘：收到退出请求"));
        // 运行中退出复用「运行中关窗」确认逻辑（对齐旧 RequestExit）
        if (RunHost.Instance.IsBusy)
        {
            if (!_closeConfirming)
            {
                _closeConfirming = true;
                _ = ConfirmExitWhileRunningAsync();
            }
            return;
        }
        // 阶段H（2026-12-10）：托盘退出统一走 ExitNow 收尾（Close→App.Exit→延迟兜底强退），
        // 与 --run/--scheduled 同一条经过实测（退出码 0、无 CoreMessaging FailFast）的路径；
        // 原来只 Close() 在 PS 引擎残留前台线程时会「窗口关了进程不退」。
        ExitNow();
    }

    /// <summary>更新标题栏状态胶囊。可能被线程池线程调用（await 之后），
    /// 统一经 DispatcherQueue 投递回 UI 线程（已在 UI 线程则同步执行，行为不变）。</summary>
    public void SetStatus(string text, Brush? dotBrush = null)
    {
        UiDispatch.Post(DispatcherQueue, () =>
        {
            genshinStatus="原神 · "+text;
            if(dotBrush!=null) genshinDot=dotBrush;
            if(RailHost.Visibility==Visibility.Visible) return;
            TxtStatus.Text = genshinStatus;
            if (dotBrush is not null) StatusDot.Fill = dotBrush;
        });
    }

    /// <summary>
    /// 极简 ICommand（WinUI3 的命令接口就是 System.Windows.Input.ICommand，
    /// Microsoft.UI.Xaml.Input.ICommand 在 WinUI3 不存在——实测 CS0234）。
    /// 命令永不变更可用性，CanExecuteChanged 空实现。
    /// </summary>
    private sealed class RelayCommand : System.Windows.Input.ICommand
    {
        private readonly Action _execute;

        public RelayCommand(Action execute) => _execute = execute;

        public bool CanExecute(object? parameter) => true;

        public void Execute(object? parameter) => _execute();

        public event EventHandler? CanExecuteChanged { add { } remove { } }
    }
}











