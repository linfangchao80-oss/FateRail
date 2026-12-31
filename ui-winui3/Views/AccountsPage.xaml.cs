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

/// <summary>
/// 账号页（主页）：环境体检胶囊 + 工具栏 + 账号列表 + 当前运行卡片。
/// 行为逐条对照旧 WPF MainWindow.xaml.cs（CollectStatus / UpdateChecks / UpdateCredCheck /
/// RunSingleAsync / BtnRunAll_Click / BtnCaptureCred_Click / UpdateCurrentAccountFromEvent）。
/// 业务流程在 <see cref="RunHost"/>，本页只做 UI 与确认框；PS 与文件 IO 全部放后台线程。
/// </summary>
public sealed partial class AccountsPage : Page
{
    private readonly AccountService _accountService = new();
    private readonly PsEngine _ps = PsEngine.Instance;

    private AppConfig? _config;
    private ObservableCollection<AccountStatus> _accounts = new();
    private readonly ObservableCollection<AccountRowVm> _rows = new();
    private readonly Dictionary<string, string> _lastResultsLocal = new(StringComparer.Ordinal);

    private bool _ready;          // InitializeComponent 完成前，开关事件直接忽略
    private bool _executing;      // 单账号/批量执行流程互斥
    private bool _refreshing;
    private bool _bootstrapped;   // --acct-selftest / --acct-showdlg 只在首次导航触发一次
    private bool _updatingPicks;
    private HashSet<string>? _picks;
    private DispatcherQueueTimer? _elapsedTimer;
    private DateTime? _runStartedAt;

    public AccountsPage()
    {
        this.InitializeComponent();

        RunHost.Instance.UiQueue = DispatcherQueue;
        _elapsedTimer = DispatcherQueue.CreateTimer();
        _elapsedTimer.Interval = TimeSpan.FromSeconds(1);
        _elapsedTimer.Tick += (_, _) => UpdateElapsed();

        _ready = true;
        UpdateRunLabels();

        // 兜底恢复（P0）：无论上次是什么原因（异常 / 强行关闭流程）留下的禁用态，
        // 页面重新可见时恢复正常；正在执行或后台任务在跑则保持禁用。
        this.Loaded += AccountsPage_Loaded;
    }

    /// <summary>兜底恢复按钮可用（见构造函数注释）。</summary>
    private void AccountsPage_Loaded(object sender, RoutedEventArgs e)
    {
        if (!_executing && !RunHost.Instance.IsBusy) SetButtonsEnabled(true);
    }

    // ── 生命周期 ────────────────────────────────────────────────────

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        RunHost.Instance.ProgressChanged += OnRunProgress;
        RunHost.Instance.RunningChanged += OnRunningChanged;
        _ = RefreshAsync();

        // ui-selftest：P0 回归自测（见 RunUiSelfTestAsync）
        if (App.HasArg("--ui-selftest")) _ = RunUiSelfTestAsync();

        // 账号管理自测/对话框截图模式（隐藏开关，正常启动不触发）
        if (App.HasArg("--acct-selftest") || App.GetArgValue("--acct-showdlg") is not null)
            _ = RunAcctBootstrapAsync();

        // --binding-stress：绑定跨线程压力自测（需 GM_BINDING_STRESS=1 双闸门，见方法注释）
        if (App.HasArg("--binding-stress"))
        {
            var gate = Environment.GetEnvironmentVariable("GM_BINDING_STRESS") ?? "(null)";
            App.ReportEvent(new LogEvent("STEP", $"[binding-stress] 参数命中；GM_BINDING_STRESS={gate}"));
            if (string.Equals(gate, "1", StringComparison.Ordinal))
                _ = RunBindingStressAsync();
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        RunHost.Instance.ProgressChanged -= OnRunProgress;
        RunHost.Instance.RunningChanged -= OnRunningChanged;
        _elapsedTimer?.Stop();
    }

    // ── 刷新（等价旧 RefreshStatusAsync / CollectStatus） ─────────────

    private async Task RefreshAsync(bool force = false)
    {
        // 入口可能来自线程池线程（RunSingleAsync / RowCred_Click 的 await 之后），
        // 标志位与按钮的读写必须调度回 UI 线程（0x8001010E / RPC_E_WRONG_THREAD 教训）。
        var entered = false;
        await RunOnUiAsync(() =>
        {
            if (_refreshing) return;
            if (_executing && !force) return;
            _refreshing = true;
            entered = true;
            SetButtonsEnabled(false);
        });
        if (!entered) return;
        App.ReportEvent(new LogEvent("INFO", "开始刷新状态"));

        CollectResult? result = null;
        try
        {
            result = await Task.Run(CollectStatus);

            // WinUI3 没有 SynchronizationContext（2026-12-09 实测 RPC_E_WRONG_THREAD 0x8001010E），
            // await 之后可能落在线程池线程：所有 UI 更新显式调度回 DispatcherQueue。
            await RunOnUiAsync(() =>
            {
                _config = result.Config;
                _accounts = result.Accounts;

                // 刷新会重建 AccountStatus，把最近跑出的结果回填，避免「上次结果」被冲掉
                foreach (var a in _accounts)
                {
                    if (RunHost.Instance.LastResults.TryGetValue(a.Id, out var last))
                        a.LastResult = last;
                    else if (_lastResultsLocal.TryGetValue(a.Id, out var old))
                        a.LastResult = old;
                    a.RefreshDisplay();
                }

                if (_picks is null)
                    _picks = result.StoredPicks;
                var effectivePicks = GenshinPickStore.ResolveEffectivePicks(_picks, _config.Accounts);
                if (_picks is null && _config.Accounts.Count > 0)
                    _picks = new HashSet<string>(effectivePicks, StringComparer.Ordinal);

                var selectedId = SelectedRow?.Id;
                _updatingPicks = true;
                try
                {
                    _rows.Clear();
                    foreach (var a in _accounts)
                    {
                        var ac = _config.Accounts.FirstOrDefault(x => x.Id == a.Id);
                        var isEnabled = ac?.Enabled ?? true;
                        _rows.Add(new AccountRowVm(a, DispatcherQueue)
                        {
                            Note = ac?.Note ?? "",
                            Enabled = isEnabled,
                            IsPicked = isEnabled && effectivePicks.Contains(a.Id),
                            CanPick = isEnabled && !_executing && !_refreshing,
                        });
                    }
                    AccountList.ItemsSource = _rows;
                    if (!string.IsNullOrEmpty(selectedId))
                        AccountList.SelectedItem = _rows.FirstOrDefault(r => r.Id == selectedId);
                }
                finally
                {
                    _updatingPicks = false;
                }

                UpdatePills(result.Facts);
                UpdateCredPill();
                UpdateSchedulePill(result.Schedule);

                var enabledCount = _config.Accounts.Count(a => a.Enabled);
                TxtAccountCount.Text = $"共 {_accounts.Count} 个 · 启用 {enabledCount} 个";
                UpdatePickControls(!_executing && !_refreshing);
            });

            foreach (var line in result.LogLines)
                App.ReportEvent(new LogEvent("INFO", line));
        }
        catch (Exception ex)
        {
            App.CrashLog("账号页刷新", ex);
            App.ReportEvent(new LogEvent("FAIL", $"刷新失败：{DescribeEx(ex)}"));
            await ShowInfoAsync("刷新失败", DescribeEx(ex));
        }
        finally
        {
            await RunOnUiAsync(() =>
            {
                _refreshing = false;
                if (!_executing) SetButtonsEnabled(true);
            });
        }
    }

    private sealed class CollectResult
    {
        public AppConfig Config { get; init; } = new();
        public EnvironmentFacts Facts { get; init; } = new();
        public ObservableCollection<AccountStatus> Accounts { get; init; } = new();
        public ScheduleTaskStatus Schedule { get; init; } = new();
        public HashSet<string>? StoredPicks { get; init; }
        public List<string> LogLines { get; init; } = new();
    }

    /// <summary>后台线程：加载配置/环境/快照/登录历史/定时状态（全部 PS 与文件 IO 都在这里）。</summary>
    private CollectResult CollectStatus()
    {
        var log = new List<string>();
        var root = App.ProjectRoot;
        RunHost.EnsureModules();

        var config = _accountService.LoadConfig(root);
        var facts = EnvProbe.CollectSafe(_accountService, root,
            m => App.ReportEvent(new LogEvent("WARN", m)));
        var snapshots = _accountService.LoadSnapshots(root);
        var accounts = _accountService.BuildStatusList(config, snapshots);

        // 登录历史（16h 间隔）回填「上次登录」列（照抄旧 CollectStatus）
        var loginHist = LoginHistoryService.Load(root);
        var now = DateTimeOffset.Now;
        foreach (var a in accounts)
        {
            var c = LoginHistoryService.Check(loginHist, a.Id, now);
            if (c.LastAt is null)
            {
                a.LastLoginText = "—";
                a.LastLoginBrush = "#888888";
                a.CanLoginNow = true;
            }
            else if (c.Ok)
            {
                a.LastLoginText = $"{c.LastAt:MM-dd HH:mm}";
                a.LastLoginBrush = "#208020";
                a.CanLoginNow = true;
            }
            else
            {
                var remain = loginHist.MinIntervalHours - c.HoursSince;
                a.LastLoginText = $"{c.LastAt:MM-dd HH:mm} (还差 {remain:F1}h)";
                a.LastLoginBrush = "#C87800";
                a.CanLoginNow = false;
            }
        }

        // 「上次结果」持久化回填：扫 out\runs\<runId>\<账号>.json 的 result 字段（每账号取最新一次）。
        // 刷新会重建 AccountStatus，不回填的话重启后本列一直空白（会话内结果由 RunHost/本地缓存覆盖，
        // 优先级高于这里的持久值）。
        var wanted = accounts.Select(a => a.Id);
        var persistedResults = RunHistory.Latest(root, wanted);
        foreach (var a in accounts)
            if (string.IsNullOrEmpty(a.LastResult) && persistedResults.TryGetValue(a.Id, out var persistedResult))
                a.LastResult = persistedResult.Result;

        ScheduleTaskStatus sched;
        try { sched = ScheduleService.GetStatus(); }
        catch (Exception ex) { sched = new ScheduleTaskStatus { Registered = false, Error = ex.Message }; }

        log.Add($"Test-IsElevated = {facts.Elevated}");
        log.Add($"Test-GenshinGameRunning.Running = {facts.GameRunning}");
        log.Add($"快照: {snapshots.Count} 个，账号: {accounts.Count} 行");

        var storedPicks = GenshinPickStore.TryLoad(root, msg => log.Add("[批跑勾选] " + msg));
        return new CollectResult
        {
            Config = config,
            Facts = facts,
            Accounts = accounts,
            Schedule = sched,
            StoredPicks = storedPicks,
            LogLines = log,
        };
    }

    // ── 环境体检胶囊（等价旧 UpdateChecks / UpdateCredCheck） ──────────

    private void UpdatePills(EnvironmentFacts f)
    {
        // 胶囊文案只留关键词（完整语义进 ToolTip）：1280 默认宽度下 5 个胶囊一排全可见
        // 权限：WindowsIdentity 判定（不占 PS 引擎）
        var elevated = CliModes.IsElevated();
        TxtPerm.Text = elevated ? "管理员" : "普通用户";
        ToolTipService.SetToolTip(PillPerm,
            elevated ? "权限：管理员" : "权限：普通用户（需要管理员权限才能操作游戏与注册表）");
        DotPerm.Fill = Brush(elevated ? "#4ADE80" : "#F87171");

        TxtGame.Text = f.GameRunning ? "游戏 运行中" : "游戏 未运行";
        ToolTipService.SetToolTip(PillGame, f.GameRunning ? "游戏/BGI：BGI 运行中" : "游戏/BGI：BGI 未运行");
        DotGame.Fill = Brush(f.GameRunning ? "#F87171" : "#4ADE80");

        // 分辨率胶囊：分辨率 + 全屏都要对才绿灯（对齐旧版 UpdateChecks 的
        // RegFullscreen 判定）：注册表值 1=全屏、0=窗口化（黄灯 + 文案「窗口化」）、
        // 其它/读不到=未知（黄灯）。ToolTip 说明「需要全屏 1920×1080」。
        var screenOk = f.ScreenWidth == 1920 && f.ScreenHeight == 1080;
        var fullScreenValue = (f.RegFullscreen ?? "").Trim();
        var windowed = fullScreenValue == "0";
        var fullscreenOk = fullScreenValue == "1";
        TxtScreen.Text = $"{f.ScreenWidth}×{f.ScreenHeight}" +
            (windowed ? " 窗口化" : fullscreenOk ? "" : " 全屏未知");
        ToolTipService.SetToolTip(PillScreen,
            $"分辨率：{f.ScreenWidth}×{f.ScreenHeight}（全屏注册表值={f.RegFullscreen}）；需要全屏 1920×1080" +
            (windowed ? "；当前是窗口化，请在原神里切到全屏" : ""));
        DotScreen.Fill = Brush(screenOk && fullscreenOk ? "#4ADE80" : "#FBBF24");
    }

    private void UpdateCredPill()
    {
        // 语义同旧 UpdateCredCheck：可用=正常；过期=接近过期+已过期；缺失=快照缺失
        var normal = _accounts.Count(a => a.ExpiredText == "正常");
        var warn = _accounts.Count(a => a.ExpiredText == "接近过期");
        var expired = _accounts.Count(a => a.ExpiredText == "已过期");
        var missing = _accounts.Count(a => a.ExpiredText == "快照缺失");

        TxtCred.Text = $"凭证 {normal}/{_accounts.Count}";
        ToolTipService.SetToolTip(PillCred,
            $"凭证：{normal} 个可用，{warn + expired} 个已过期，{missing} 个快照缺失");
        DotCred.Fill = Brush(expired > 0 || missing > 0 ? "#F87171"
            : warn > 0 ? "#FBBF24" : "#4ADE80");
    }

    private void UpdateSchedulePill(ScheduleTaskStatus status)
    {
        TxtSched.Text = status.Registered ? "定时 已注册" : "定时 未启用";
        ToolTipService.SetToolTip(PillSched, $"定时任务：{status.ShortText}");
        DotSched.Fill = Brush(status.Registered ? "#4ADE80" : "#7C8AA8");
    }

    private static SolidColorBrush Brush(string hex) => HexToBrushConverter.FromHex(hex);

    // ── 工具栏 ──────────────────────────────────────────────────────

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        try { await RefreshAsync(); }
        catch (Exception ex) { App.CrashLog("刷新按钮", ex); }
    }

    private void Toggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        UpdateRunLabels();
    }

    private void SwitchOnly_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        // 仅切号是单账号的互斥模式；批量/定时仍按各自原开关运行（同旧 ChkSwitchOnly_Changed）
        if (TglRunBgi is not null && !_executing)
            TglRunBgi.IsEnabled = TglSwitchOnly.IsChecked != true;
        UpdateRunLabels();
    }

    /// <summary>按当前开关刷新单账号按钮文案：切换 / 一条龙 / 切号（等价旧 UpdateRunLabels）。</summary>
    private void UpdateRunLabels()
    {
        if (!_ready) return;
        var switchOnly = TglSwitchOnly.IsChecked == true;
        var runBgi = !switchOnly && TglRunBgi.IsChecked == true;
        AccountStatus.SetIdleRunLabel(switchOnly ? "切换" : runBgi ? "一条龙" : "切号");
        foreach (var a in _accounts) a.RefreshDisplay();
    }

    private void PickAll_Click(object sender, RoutedEventArgs e) => SetAllPicked(true);
    private void PickNone_Click(object sender, RoutedEventArgs e) => SetAllPicked(false);

    private void SetAllPicked(bool picked)
    {
        if (_updatingPicks || _executing || _refreshing) return;
        _updatingPicks = true;
        try
        {
            foreach (var row in _rows)
                row.IsPicked = picked && row.Enabled;
        }
        finally
        {
            _updatingPicks = false;
        }
        CommitPicksFromRows();
    }

    private void RowPickCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingPicks || _executing || _refreshing) return;
        if (sender is CheckBox box && box.DataContext is AccountRowVm row)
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

    private void CommitPicksFromRows()
    {
        _picks = _rows.Where(r => r.Enabled && r.IsPicked).Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        try
        {
            GenshinPickStore.SaveAtomic(App.ProjectRoot, _picks);
        }
        catch (Exception ex)
        {
            App.ReportEvent(new LogEvent("WARN", $"[批跑勾选] 本地持久化失败（本次会话仍有效）：{ex.Message}"));
        }
        UpdatePickControls(!_executing && !_refreshing);
    }

    private void UpdatePickControls(bool interactive)
    {
        if (BtnRunAll is null) return;
        var enabledCount = _rows.Count(r => r.Enabled);
        var pickedCount = _rows.Count(r => r.Enabled && r.IsPicked);

        foreach (var row in _rows)
            row.CanPick = interactive && row.Enabled;

        if (TxtPickCount is not null)
            TxtPickCount.Text = enabledCount == 0 ? "无启用账号" : $"已选 {pickedCount} / {enabledCount} 个";
        if (BtnPickAll is not null)
            BtnPickAll.IsEnabled = interactive && enabledCount > 0 && pickedCount < enabledCount;
        if (BtnPickNone is not null)
            BtnPickNone.IsEnabled = interactive && pickedCount > 0;

        BtnRunAll.IsEnabled = interactive && pickedCount > 0;
        BtnRunAll.Content = _executing
            ? "批量执行中…"
            : pickedCount == 0
                ? "请先勾选批跑账号"
                : $"批量执行 ({pickedCount} 个账号)";
        ToolTipService.SetToolTip(BtnRunAll, pickedCount == 0
            ? "请先在账号列表首列勾选要批量执行的启用账号"
            : $"仅执行当前已勾选的 {pickedCount} 个启用账号（不影响定时任务与双游联跑）");
    }

    /// <summary>执行期间禁用工具栏（等价旧 SetButtonsEnabled）。</summary>
    private void SetButtonsEnabled(bool enabled)
    {
        if (BtnRefresh is null) return;
        BtnRefresh.IsEnabled = enabled;
        TglSkipGap.IsEnabled = enabled;
        TglForceToday.IsEnabled = enabled;
        TglSwitchOnly.IsEnabled = enabled;
        TglRunBgi.IsEnabled = enabled && TglSwitchOnly.IsChecked != true;

        // 账号管理按钮（新增/编辑/删除/启用禁用/捕获凭证/账号顺序）：
        // 总开关 + 「编辑/删除/启用禁用/捕获凭证」还需已选中行；未选中时显示提示行
        var row = SelectedRow;
        BtnAddAccount.IsEnabled = enabled;
        BtnEditAccount.IsEnabled = enabled && row is not null;
        BtnDeleteAccount.IsEnabled = enabled && row is not null;
        BtnToggleAccount.IsEnabled = enabled && row is not null;
        BtnCaptureCred.IsEnabled = enabled && row is not null;
        BtnAccountOrder.IsEnabled = enabled;
        TxtSelectionHint.Visibility = row is null ? Visibility.Visible : Visibility.Collapsed;

        UpdatePickControls(enabled);
    }

}





