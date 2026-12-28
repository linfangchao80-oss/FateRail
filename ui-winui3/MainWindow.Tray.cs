using System;
using System.Threading.Tasks;
using GenshinMulti.App.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace GenshinMulti.App;

public sealed partial class MainWindow
{
    private bool _trayEnabled;
    private bool _closeConfirming;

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
