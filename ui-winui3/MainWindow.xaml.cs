using System;
using System.Linq;
using GenshinMulti.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace GenshinMulti.App;

/// <summary>
/// 主窗口：自定义标题栏 + NavigationView（账号/日志/设置）+ 背景三级回退 + 托盘。
/// 兼任命令行窗口模式宿主：--scheduled（隐藏启动、跑完自行退出）与 --run（跑完退出）。
/// </summary>
public sealed partial class MainWindow : Window
{
    private StarRailHandoff.App.RailPanel? rail;
    private string genshinStatus="原神 · 就绪";
    private Brush? genshinDot;
    internal ElementTheme CurrentElementTheme => RootGrid.RequestedTheme;
    internal void RefreshRailStatus(StarRailHandoff.App.RailPanel panel)
    {
        if (!ReferenceEquals(panel,rail) || RailHost.Visibility!=Visibility.Visible) return;
        TxtStatus.Text="星铁 · "+panel.CurrentState;
        StatusDot.Fill=(Brush)Application.Current.Resources[panel.Running ? "AccentBrush" : "SuccessBrush"];
    }
    private bool _suppressGlobalNav;
    private void SetGlobalNavSelected(NavigationViewItem target)
    {
        if (GlobalNav == null || ReferenceEquals(GlobalNav.SelectedItem, target)) return;
        _suppressGlobalNav = true;
        try { GlobalNav.SelectedItem = target; }
        finally { _suppressGlobalNav = false; }
    }
    private void GlobalButton_Click(object sender,RoutedEventArgs e) => SetGlobal(GlobalShell.Visibility!=Visibility.Visible);
    private void GlobalNav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_suppressGlobalNav || GlobalShell.Visibility != Visibility.Visible) return;
        if (args.SelectedItem is not NavigationViewItem item || item.Tag is not string tag) return;
        switch (tag)
        {
            case "vault": ShowVault(); break;
            case "web": ShowWeb(); break;
            case "bot": SelectGlobalTab(true); break;
            default: SelectGlobalTab(false); break;
        }
    }
    private void SelectGlobalTab(bool qq)
    {
        WebBody.Children.Clear();WebViewHost.Visibility=Visibility.Collapsed;
        if(qq)
        {
            if(BotFrame.Content==null)BotFrame.Navigate(typeof(Views.QqBotPage));
            else if(BotFrame.Content is Views.QqBotPage bot)bot.RefreshFromDiskIfIdle();
        }
        SetGlobalNavSelected(qq ? GlobalBotItem : GlobalScheduleItem);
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

        ApplyBackdrop();          // 背景三级回退：Mica → Desktop Acrylic → XAML 回退层
        ApplyCustomTitleBar();
        InitThemeWatcher();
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
        ScheduleSmokeTestsIfRequested();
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
}
