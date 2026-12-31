using System.Linq;
using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using GenshinMulti.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace GenshinMulti.App.Views;

public sealed partial class SchedulePage : Page
{
    private AppSettings _settings = new();
    private string _loadedSettingsRev = "";



    public SchedulePage()
    {
        this.InitializeComponent();
    }

    /// <summary>fire-and-forget 兜底：未观察的 Task 异常绝不静默崩进程，落 crash.log 后吞掉。</summary>
    private static async Task GuardAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception ex) { App.CrashLog("定时任务页 fire-and-forget", ex); }
    }

    // ── 加载 ───────────────────────────────────────────────────────────

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        try
        {
            LoadSettingsIntoUi();
            LoadAccountChoices();
            StatusRead = GuardAsync(RefreshScheduleStatusAsync());
            StartupRead=GuardAsync(RefreshStartupAsync());
            // 定时任务 P0 修复实证：--selftest-schedule-p0 时产出 ui-winui3\evidence-schedule-p0.txt
            RunScheduleP0SelfTestIfRequested();
        }
        catch (Exception ex)
        {
            App.CrashLog("定时任务页加载", ex);
        }
    }

    private void PlanChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RailPlan != null) UpdatePlanControls();
    }
    private void UpdatePlanControls()
    {
        var railOnly=GamePlan.SelectedIndex==3;
        GenshinPlan.Visibility=railOnly ? Visibility.Collapsed : Visibility.Visible;
        RailPlan.Visibility=GamePlan.SelectedIndex>0 ? Visibility.Visible : Visibility.Collapsed;
        ScheduleApplyButton.IsEnabled=!ScheduleProgress.IsActive && (railOnly || _choicesLoaded);
    }
    private void ExactChanged(object sender, RoutedEventArgs e)
    {
        SchedEndPanel.Visibility = ExactTime.IsChecked==true ? Visibility.Collapsed : Visibility.Visible;
        ValidateScheduleWindowLive();
    }
    private CheckBox[] RailItems => RailChoices.Children.OfType<CheckBox>().ToArray();
    private CheckBox[] EnabledRailItems => RailItems.Where(c => c.IsEnabled).ToArray();
    private string[] RailIds => EnabledRailItems.Where(c=>c.IsChecked==true).Select(c=>(string)c.Tag).ToArray();
    private void RailAll(object sender,RoutedEventArgs e) => PickRail(true);
    private void RailNone(object sender,RoutedEventArgs e) => PickRail(false);
    private void PickRail(bool value)
    {
        foreach(var item in EnabledRailItems) item.IsChecked=value;
        UpdateRailCount();
    }
    private int _choiceColumns = 2;

    private void ScheduleRootGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var cols = e.NewSize.Width >= 660 ? 2 : 1;
        if (cols == _choiceColumns) return;
        _choiceColumns = cols;
        LayoutChoiceGrid(AccountChoices);
        LayoutChoiceGrid(RailChoices);
    }

    private void LayoutChoiceGrid(Grid grid)
    {
        if (grid == null) return;
        int cols = _choiceColumns;
        grid.ColumnDefinitions.Clear();
        for (int c = 0; c < cols; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Clear();
        int count = grid.Children.Count;
        int rows = (count + cols - 1) / cols;
        for (int r = 0; r < rows; r++)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int i = 0; i < count; i++)
        {
            if (grid.Children[i] is FrameworkElement fe)
            {
                Grid.SetRow(fe, i / cols);
                Grid.SetColumn(fe, i % cols);
            }
        }
    }

    private void UpdateRailCount()
    {
        var enabled = EnabledRailItems.Length;
        RailCount.Text = RailItems.Length == 0 ? "暂无星铁账号，请先完成登记。" :
            enabled == 0 ? $"共 {RailItems.Length} 个星铁账号（均已禁用）" :
            enabled == RailItems.Length ? $"已选 {RailIds.Length} / {enabled} 个星铁账号" :
            $"已选 {RailIds.Length} / {enabled} 个启用星铁账号（共 {RailItems.Length} 个）";
        if (RailCountPill != null)
            RailCountPill.Text = RailItems.Length == 0 ? "0 个" : $"已选 {RailIds.Length}/{enabled}";
    }
    private static System.Collections.Generic.Dictionary<string, bool> LoadRailEnabledMap(string root)
    {
        var map = new System.Collections.Generic.Dictionary<string, bool>(StringComparer.Ordinal);
        var path = Path.Combine(root, "StarRail", "accounts.json");
        if (!File.Exists(path)) return map;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var doc = System.Text.Json.JsonDocument.Parse(fs);
        if (!doc.RootElement.TryGetProperty("accounts", out var arr) || arr.ValueKind != System.Text.Json.JsonValueKind.Array)
            return map;
        foreach (var row in arr.EnumerateArray())
        {
            if (!row.TryGetProperty("uid", out var uidEl)) continue;
            var uid = uidEl.ToString().Trim();
            if (uid.Length == 0) continue;
            var enabled = !row.TryGetProperty("enabled", out var en) || en.ValueKind != System.Text.Json.JsonValueKind.False;
            map[uid] = enabled;
        }
        return map;
    }
    private void LoadRailChoices()
    {
        RailChoices.Children.Clear();
        try
        {
            using var doc=System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(App.ProjectRoot,"StarRail","accounts.json")));
            var seen=new System.Collections.Generic.HashSet<string>();
            foreach(var row in doc.RootElement.GetProperty("accounts").EnumerateArray())
            {
                var uid=row.GetProperty("uid").ToString();
                if(!System.Text.RegularExpressions.Regex.IsMatch(uid,@"\A[0-9]+\z") || !seen.Add(uid))
                    throw new InvalidDataException("UID 无效或重复");
                var enabled=!row.TryGetProperty("enabled", out var en) || en.ValueKind != System.Text.Json.JsonValueKind.False;
                var label=row.GetProperty("name").ToString()+" · "+uid+(enabled ? "" : "（已禁用）");
                var box=new CheckBox { Tag=uid, Content=label, IsEnabled=enabled,
                    IsChecked=enabled && _settings.Schedule.RailUids.Contains(uid), MinWidth=0 };
                box.Click+=(_,_)=>UpdateRailCount();
                RailChoices.Children.Add(box);
            }
            LayoutChoiceGrid(RailChoices);
            UpdateRailCount();
        }
        catch(Exception ex) { RailChoices.Children.Clear(); RailCount.Text="读取星铁账号失败："+ex.Message; if (RailCountPill != null) RailCountPill.Text="读取失败"; }
    }

    private bool _changingStartup;
    internal Task StartupRead { get; private set; } = Task.CompletedTask;
    internal bool IsSavingPlan=>ScheduleProgress.IsActive;
    private string? loadedDraft;
    private bool stalePlan;
    private string Draft()=>System.Text.Json.JsonSerializer.Serialize(new{
        enabled=ScheduleEnabledToggle.IsOn,start=ScheduleStartBox.Text,end=ScheduleEndBox.Text,
        fixedTime=ExactTime.IsChecked,mode=GamePlan.SelectedIndex,bgi=ScheduleRunBgiToggle.IsOn,
        ids=SelectedIds,rail=RailIds
    });
    private bool CheckCurrentPlan()
    {
        if(!stalePlan)return true;
        SetFeedback(ScheduleFeedback,"网页已更新计划。此处保留了未保存的编辑，请记下改动，退出并重新打开全局设置后再应用。",false);
        return false;
    }
    internal void WebPlanSaved()
    {
        stalePlan=true;
        if(loadedDraft!=null && loadedDraft!=Draft()){CheckCurrentPlan();return;}
        LoadSettingsIntoUi();
        LoadAccountChoices();
        StatusRead=GuardAsync(RefreshScheduleStatusAsync());
        SetFeedback(ScheduleFeedback,"已同步网页保存的定时计划",true);
    }
    internal void RefreshGlobal()
    {
        if (!ScheduleProgress.IsActive)
        {
            LoadSettingsIntoUi();
            LoadAccountChoices();
            StatusRead=GuardAsync(RefreshScheduleStatusAsync());
        }
        if(!_changingStartup) StartupRead=GuardAsync(RefreshStartupAsync());
    }
    private async Task RefreshStartupAsync(bool? request = null)
    {
        if (_changingStartup) return;
        _changingStartup = true;
        StartupToggle.IsEnabled = false;
        try
        {
            var actual = await Task.Run(() => StartupService.State(request));
            StartupToggle.IsOn = actual;
            StartupFeedback.Visibility = Visibility.Collapsed;
            if (request.HasValue && request.Value != actual)
                throw new InvalidOperationException("系统没有应用更改，请检查任务计划程序。");
            StartupToggle.IsEnabled = true;
        }
        catch (Exception ex)
        {
            string message = ex.Message;
            try
            {
                StartupToggle.IsOn = await Task.Run(() => StartupService.State());
                StartupToggle.IsEnabled = true;
            }
            catch
            {
                StartupToggle.IsEnabled = false;
                message += " 请重新进入设置页重试。";
            }
            StartupFeedback.Visibility = Visibility.Visible;
            SetFeedback(StartupFeedback, "自启动设置失败：" + message, false);
        }
        finally { _changingStartup = false; }
    }

    private void StartupToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_changingStartup && sender is ToggleSwitch { IsEnabled: true } toggle)
            _ = GuardAsync(RefreshStartupAsync(toggle.IsOn));
    }

    private void LoadSettingsIntoUi()
    {
        _settings = AppSettingsService.Load(App.ProjectRoot, out var err);
        _loadedSettingsRev = ConfigRevision.ComputeSettings(_settings);

        var s = _settings.Schedule;
        GamePlan.SelectedIndex = s.RailOnly ? 3 : !s.BothGames ? (!s.Enabled && s.AccountIds==null ? 1 : 0) : s.RailFirst ? 2 : 1;
        UpdatePlanControls();
        ExactTime.IsChecked = s.FixedTime;
        SchedEndPanel.Visibility=s.FixedTime ? Visibility.Collapsed : Visibility.Visible;
        LoadRailChoices();
        ScheduleEnabledToggle.IsOn = s.Enabled;
        ScheduleStartBox.Text = s.WindowStart;
        ScheduleEndBox.Text = s.WindowEnd;
        ScheduleRunBgiToggle.IsOn = s.RunBgi;

        if (err is not null)
        {
            App.Log.Report(new LogEvent("WARN", "定时任务页加载：" + err));
            SetFeedback(ScheduleFeedback, "读取配置异常（已暂用默认值，禁止保存覆写）：" + err, false);
        }
    }

    // ── 定时任务 ───────────────────────────────────────────────────────

    private bool _choicesLoaded;

    private void LoadAccountChoices()
    {
        try
        {
            _choicesLoaded=false;
            AccountChoices.Children.Clear();
            var cfg = new AccountService().LoadConfig(App.ProjectRoot);
            var ids = _settings.Schedule.AccountIds;
            AccountChoices.Children.Clear();
            foreach (var a in cfg.Accounts)
            {
                var item = new CheckBox
                {
                    Tag = a.Id,
                    Content = a.Id + (string.IsNullOrWhiteSpace(a.Note) ? "" : $" · {a.Note}")
                        + (!a.Enabled ? "（已禁用）" : !a.RunBetterGi ? "（仅续期）" : ""),
                    IsEnabled = a.Enabled,
                    IsChecked = a.Enabled && (ids == null || ids.Contains(a.Id, StringComparer.OrdinalIgnoreCase)),
                    MinWidth = 0,
                };
                item.Click += (_, _) => UpdateCount();
                AccountChoices.Children.Add(item);
            }
            LayoutChoiceGrid(AccountChoices);
            _choicesLoaded = true;
            ScheduleApplyButton.IsEnabled = true;
            UpdateCount();
        }
        catch (Exception ex)
        {
            UpdatePlanControls();
            SetFeedback(SelectionCount, "读取账号失败：" + ex.Message, false);
            if (GenshinCountPill != null) GenshinCountPill.Text = "读取失败";
        }
        loadedDraft=Draft();stalePlan=false;
    }

    private CheckBox[] Available => AccountChoices.Children.OfType<CheckBox>().Where(x => x.IsEnabled).ToArray();
    private string[] SelectedIds => Available.Where(x => x.IsChecked == true).Select(x => (string)x.Tag).ToArray();

    private void UpdateCount()
    {
        SelectionCount.Text = Available.Length == 0 ? "没有可用账号，请先在账号页添加或启用账号。"
            : SelectedIds.Length == Available.Length
                ? $"已选全部 {Available.Length} 个启用账号（自动包含后续新增启用账号），点击「应用」保存。"
                : $"已选 {SelectedIds.Length} / {Available.Length} 个可用账号，点击「应用」保存。";
        if (GenshinCountPill != null)
            GenshinCountPill.Text = Available.Length == 0 ? "0 个" : $"已选 {SelectedIds.Length}/{Available.Length}";
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e) => SelectAccounts(true);
    private void SelectNone_Click(object sender, RoutedEventArgs e) => SelectAccounts(false);
    private void SelectAccounts(bool value)
    {
        foreach (var item in Available) item.IsChecked = value;
        UpdateCount();
    }

    private void SetScheduleBusy(bool busy)
    {
        ScheduleApplyButton.IsEnabled = !busy && (_choicesLoaded || GamePlan.SelectedIndex==3);
        ChoiceContainer.IsEnabled = !busy;
        RailPlan.IsHitTestVisible=GamePlan.IsEnabled=ExactTime.IsEnabled=!busy;
        SelectAllButton.IsEnabled = SelectNoneButton.IsEnabled = !busy;
        ScheduleEnabledToggle.IsEnabled = ScheduleRunBgiToggle.IsEnabled = !busy;
        ScheduleStartBox.IsEnabled = ScheduleEndBox.IsEnabled = !busy;
        ScheduleUnregisterButton.IsEnabled = !busy;
        ScheduleProgress.IsActive = busy;
    }

    private static void SetFeedback(TextBlock target, string text, bool ok)
    {
        target.Text = text;
        target.Foreground = Brush(ok ? "SuccessBrush" : "DangerBrush");
    }

    private static SolidColorBrush Brush(string key)
        => (SolidColorBrush)Application.Current.Resources[key];

    internal Task StatusRead { get; private set; } = Task.CompletedTask;
    private int refreshVersion;
    private async Task RefreshScheduleStatusAsync()
    {
        var ui=DispatcherQueue;
        var version=++refreshVersion;
        try
        {
            var st = await Task.Run(() => ScheduleService.GetStatus()).ConfigureAwait(false); // PowerShell 查询放后台线程
            var sched = AppSettingsService.Load(App.ProjectRoot).Schedule;

            // await 后续体落线程池（WinUI3 无 SynchronizationContext），
            // 必须调度回 UI 线程再改控件（0x8001010E / RPC_E_WRONG_THREAD 崩溃教训）
            UiDispatch.Post(ui, () =>
            {
                if (version!=refreshVersion || XamlRoot==null) return;
                if (st.Registered && sched.Enabled)
                {
                    ScheduleStatusText.Text = "已启用";
                    ScheduleStatusText.Foreground = Brush("SuccessBrush");
                    ScheduleDetail.Text = st.NextRunTime is { } next
                        ? $"下次触发 {next:MM-dd HH:mm}（State={st.State}）"
                        : $"已注册（State={st.State}）";
                }
                else if (st.Registered)
                {
                    ScheduleStatusText.Text = "已注册但未启用";
                    ScheduleStatusText.Foreground = Brush("WarnBrush");
                    ScheduleDetail.Text = $"计划任务在册（State={st.State}），但设置里未启用定时。";
                }
                else if (sched.Enabled)
                {
                    ScheduleStatusText.Text = "已启用但未注册";
                    ScheduleStatusText.Foreground = Brush("DangerBrush");
                    ScheduleDetail.Text = "请点「应用」注册计划任务。" + (st.Error is null ? "" : "（查询：" + st.Error + "）");
                }
                else
                {
                    ScheduleStatusText.Text = "未启用";
                    ScheduleStatusText.Foreground = Brush("TextTertiaryBrush");
                    ScheduleDetail.Text = "计划任务 GenshinMulti-Daily 未注册。";
                }
            });
        }
        catch (Exception ex)
        {
            App.CrashLog("定时任务状态查询", ex);
            UiDispatch.Post(ui, () =>
            {
                if (version!=refreshVersion || XamlRoot==null) return;
                ScheduleStatusText.Text = "状态未知";
                ScheduleStatusText.Foreground = Brush("WarnBrush");
                ScheduleDetail.Text = "状态查询失败：" + ex.Message;
            });
        }
    }

    private void ScheduleStartBox_TextChanged(object sender, TextChangedEventArgs e)
        => ValidateScheduleWindowLive();

    private void ScheduleEndBox_TextChanged(object sender, TextChangedEventArgs e)
        => ValidateScheduleWindowLive();

    private void ValidateScheduleWindowLive()
    {
        var settings = new ScheduleSettings
        {
            FixedTime=ExactTime?.IsChecked==true,
            WindowStart = ScheduleStartBox.Text?.Trim() ?? "",
            WindowEnd = ScheduleEndBox.Text?.Trim() ?? "",
        };
        var (ok, error) = AppSettingsService.Validate(settings);
        if (ok)
        {
            ScheduleFeedback.Text = "";
        }
        else
        {
            SetFeedback(ScheduleFeedback, "校验：" + error, false);
        }
    }

    private async void ScheduleApplyButton_Click(object sender, RoutedEventArgs e)
    {
        if(!CheckCurrentPlan())return;
        var selected = SelectedIds;
        // 全选全部启用账号时保存为 null（自动包含后续新增启用账号）；关闭定时且选「仅原神」时保留具体数组避免旧默认回显冲突
        string[]? ids = Available.Length > 0 && selected.Length == Available.Length
            && (ScheduleEnabledToggle.IsOn || GamePlan.SelectedIndex != 0)
            ? null
            : selected;
        if (ExactTime.IsChecked==true && !AppSettingsService.TryParseTime(ScheduleEndBox.Text,out _)) ScheduleEndBox.Text="12:30";
        SetScheduleBusy(true);
        try
        {
            await ApplyScheduleAsync(
                ScheduleEnabledToggle.IsOn,
                ScheduleStartBox.Text,
                ScheduleEndBox.Text,
                ScheduleRunBgiToggle.IsOn, accountIds: ids);
        }
        catch (Exception ex)
        {
            App.CrashLog("定时任务·应用", ex);
            await UiDispatch.RunAsync(DispatcherQueue, () => SetFeedback(ScheduleFeedback, "应用失败：" + ex.Message, false));
        }
        finally
        {
            await UiDispatch.RunAsync(DispatcherQueue, () => SetScheduleBusy(false));
        }
    }

    /// <summary>
    /// 「应用定时」核心逻辑（按钮点击与程序内自测共用）：校验 →（启用时）一条龙前置检查
    /// → 注册 / 注销 → 落盘 → 刷新。语义严格对齐旧版 BtnApplySchedule_Click：
    /// ① Enabled=true 时先过 PreflightBetterGi（含 BetterGI 日常），不通过拒绝启用；
    /// ② Enabled=false 时调 ScheduleService.Unregister（幂等），保证「关掉 = 任务真的注销」；
    /// ③ 任一失败：红字反馈 + 弹框 + FAIL 日志，且不落盘 settings（避免出现
    ///    「设置说关了但计划任务还在跑」的不一致）；
    /// ④ 全部成功才 AppSettingsService.Save + 刷新状态。
    /// </summary>
    /// <param name="cfgOverride">自测注入的合成账号配置（模拟一条龙配置无效）；为空时读 accounts.json。</param>
    internal async Task<bool> ApplyScheduleAsync(bool enabled, string start, string end, bool runBgi, AppConfig? cfgOverride = null, string[]? accountIds = null)
    {
        var expectedRev = _loadedSettingsRev;
        var candidate = new ScheduleSettings
        {
            Enabled = enabled,
            WindowStart = (start ?? "").Trim(),
            WindowEnd = (end ?? "").Trim(),
            RunBgi = runBgi,
            AccountIds = accountIds,
            BothGames=cfgOverride==null && GamePlan.SelectedIndex is 1 or 2,
            RailOnly=cfgOverride==null && GamePlan.SelectedIndex==3,
            RailFirst=GamePlan.SelectedIndex==2,
            RailUids=RailIds,
            FixedTime=ExactTime.IsChecked==true,
        };

        // 1) 格式校验：非法就红字提示 + FAIL 日志，不落盘
        var (ok, error) = AppSettingsService.Validate(candidate);
        if (!ok)
        {
            await UiDispatch.RunAsync(DispatcherQueue, () => SetFeedback(ScheduleFeedback, "校验：" + error, false));
            App.Log.Report(new LogEvent("FAIL", "定时设置校验失败：" + error));
            return false;
        }

        // 归一化时间文本（同旧版：9:05 → 09:05），落盘与注册用同一份文本
        candidate.WindowStart = AppSettingsService.TimeText(AppSettingsService.ParseTime(candidate.WindowStart));
        candidate.WindowEnd = AppSettingsService.TimeText(AppSettingsService.ParseTime(candidate.WindowEnd));

        var baseline = await Task.Run(() => AppSettingsService.LoadForRead(App.ProjectRoot));
        if (baseline.Status is ConfigLoadStatus.Corrupted or ConfigLoadStatus.Locked or ConfigLoadStatus.Error)
        {
            var msg = "读取配置异常（已暂用默认值，禁止修改计划任务）：" + baseline.Error;
            await UiDispatch.RunAsync(DispatcherQueue, () => SetFeedback(ScheduleFeedback, msg, false));
            App.Log.Report(new LogEvent("FAIL", msg));
            return false;
        }

        if (cfgOverride == null &&
            !string.Equals(ConfigRevision.ComputeSettings(baseline.Value), expectedRev, StringComparison.Ordinal))
        {
            const string msg = "桌面设置已在其他位置（如网页端）更新，请重新打开全局设置后再应用。";
            await UiDispatch.RunAsync(DispatcherQueue, () => SetFeedback(ScheduleFeedback, msg, false));
            App.Log.Report(new LogEvent("FAIL", msg));
            return false;
        }

        string doneMsg;
        if (candidate.Enabled)
        {
            if (candidate.BothGames || candidate.RailOnly)
            {
                var railMap = LoadRailEnabledMap(App.ProjectRoot);
                var railRes = candidate.ResolveRailAccounts(railMap);
                if (candidate.RailUids.Length == 0 || railRes.SelectedUids.Count == 0 ||
                    railRes.DisabledUids.Count > 0 || railRes.MissingUids.Count > 0)
                {
                    SetFeedback(ScheduleFeedback, "请至少勾选一个已启用的星铁账号。若账号列表已更改，请重新进入本页。", false);
                    return false;
                }
            }
            if(cfgOverride==null && Automation.Load(App.ProjectRoot).Slots.Any(x=>x.Time==candidate.WindowStart ||
                x.Mode!=0 && candidate.RailUids.Length==0 || x.Mode!=3 && candidate.AccountIds is {Length:0}))
            {
                SetFeedback(ScheduleFeedback,"附加计划时间重复或名单为空，请先修改双游总览中的附加计划",false);
                return false;
            }
            // 2) 含 BetterGI 日常：先做一条龙前置检查，
            //    不通过直接拒绝启用：不注册、不落盘
            if (!candidate.RailOnly)
            {
                var accountService = new AccountService();
                var cfg = cfgOverride ?? accountService.LoadConfig(App.ProjectRoot);
                cfg.Accounts = new(candidate.SelectAccounts(cfg));
                if (accountIds == null)
                {
                    if (cfg.Accounts.Count == 0)
                    {
                        SetFeedback(ScheduleFeedback, "没有可用账号，请先在账号页添加或启用账号。", false);
                        return false;
                    }
                }
                else if (accountIds.Length == 0 || cfg.Accounts.Count != accountIds.Length)
                {
                    SetFeedback(ScheduleFeedback, "请至少勾选一个可用账号。若账号列表已更改，请重新进入本页。", false);
                    return false;
                }
                if (candidate.RunBgi)
                {
                    var (bgiOk, bgiReason) = await Task.Run(() => ScheduleService.PreflightBetterGi(cfg, accountService));
                    if (!bgiOk)
                    {
                        await UiDispatch.RunAsync(DispatcherQueue, () => SetFeedback(ScheduleFeedback, "✗ " + bgiReason, false));
                        App.Log.Report(new LogEvent("FAIL", "拒绝启用定时：" + bgiReason));
                        await ShowScheduleDialogAsync("前置检查未通过",
                            $"拒绝启用定时任务：{bgiReason}，请先在 BetterGI 里修好一条龙配置，或取消勾选「含 BetterGI 日常」。");
                        return false;
                    }
                    App.Log.Report(new LogEvent("OK", "一条龙前置检查通过（未发现启用的切号任务）"));
                }

            }
            // 3) 注册
            var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "GenshinMulti.App.exe");
            var (regOk, regMsg) = await Task.Run(() => ScheduleService.Register(exe, App.ProjectRoot, candidate.WindowStart, Automation.Load(App.ProjectRoot).Slots.Select(x=>x.Time)));
            if (!regOk)
            {
                await UiDispatch.RunAsync(DispatcherQueue, () => SetFeedback(ScheduleFeedback, "✗ " + regMsg, false));
                App.Log.Report(new LogEvent("FAIL", regMsg));
                await ShowScheduleDialogAsync("注册定时任务失败", regMsg);
                return false;
            }
            doneMsg = regMsg + " · " + candidate.OrderLabel();
            App.Log.Report(new LogEvent("OK", regMsg));
        }
        else
        {
            // 4) 关闭定时：注销（幂等，未注册也返回成功）——关掉就必须真的注销
            var (unregOk, unregMsg) = await Task.Run(() => ScheduleService.Unregister());
            if (!unregOk)
            {
                await UiDispatch.RunAsync(DispatcherQueue, () => SetFeedback(ScheduleFeedback, "✗ " + unregMsg, false));
                App.Log.Report(new LogEvent("FAIL", unregMsg));
                await ShowScheduleDialogAsync("注销定时任务失败", unregMsg);
                return false;
            }
            doneMsg = unregMsg;
            App.Log.Report(new LogEvent("OK", unregMsg));
        }

        // 5) 全部成功才落盘 + 刷新
        AppSettings? saved = null;
        var revToUse = cfgOverride == null ? expectedRev : ConfigRevision.ComputeSettings(baseline.Value);
        var newRev = await Task.Run(() => ConfigStore.UpdateSettingsChecked(App.ProjectRoot, revToUse, s =>
        {
            s.Schedule = candidate;
            saved = s.Clone();
        }));
        _settings = saved!;
        _loadedSettingsRev = newRev;
        await UiDispatch.RunAsync(DispatcherQueue,()=>{loadedDraft=Draft();});
        App.Log.Report(new LogEvent("STEP",
            $"定时任务已应用：Enabled={candidate.Enabled}，每天 {candidate.WindowStart} 拉起，窗口 " +
            $"{candidate.WindowStart}–{candidate.WindowEnd}，含 BetterGI 日常={candidate.RunBgi}"));
        await UiDispatch.RunAsync(DispatcherQueue, () => SetFeedback(ScheduleFeedback, doneMsg + "（设置已保存）", true));
        await RefreshScheduleStatusAsync();
        return true;
    }

    /// <summary>定时任务失败时的提示弹框（必须设 XamlRoot 且在 UI 线程；自测模式 1.5 秒自动关闭）。</summary>
    private async Task ShowScheduleDialogAsync(string title, string content)
    {
        await UiDispatch.RunFuncAsync(DispatcherQueue, () => ShowScheduleDialogCoreAsync(title, content));
    }

    private async Task<ContentDialogResult> ShowScheduleDialogCoreAsync(string title, string content)
    {
        var root = XamlRoot ?? (App.ActiveWindow?.Content as FrameworkElement)?.XamlRoot;
        if (root is null)
        {
            App.Log.Report(new LogEvent("STEP", $"定时任务弹框跳过（XamlRoot 未就绪）：「{title}」"));
            return ContentDialogResult.None;
        }

        var dlg = new ContentDialog
        {
            XamlRoot = root,
            Title = title,
            Content = content,
            CloseButtonText = "确定",
        };
        App.ApplyDialogTheme(dlg);
        App.Log.Report(new LogEvent("STEP", $"定时任务弹框已弹出：「{title}」"));
        if (App.HasArg("--selftest-schedule-p0"))
        {
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(1.5);
            timer.IsRepeating = false;
            timer.Tick += (_, _) => { try { dlg.Hide(); } catch { /* 自测收尾忽略 */ } };
            timer.Start();
        }
        return await dlg.ShowAsync();
    }

    private async void ScheduleUnregisterButton_Click(object sender, RoutedEventArgs e)
    {
        if(!CheckCurrentPlan())return;
        var expectedRev = _loadedSettingsRev;
        SetScheduleBusy(true);
        try
        {
            var baseline = await Task.Run(() => AppSettingsService.LoadForRead(App.ProjectRoot));
            if (baseline.Status is ConfigLoadStatus.Corrupted or ConfigLoadStatus.Locked or ConfigLoadStatus.Error)
            {
                var error = "读取配置异常（禁止注销计划任务）：" + baseline.Error;
                await UiDispatch.RunAsync(DispatcherQueue, () => SetFeedback(ScheduleFeedback, error, false));
                App.Log.Report(new LogEvent("FAIL", error));
                return;
            }
            if (!string.Equals(ConfigRevision.ComputeSettings(baseline.Value), expectedRev, StringComparison.Ordinal))
            {
                const string error = "桌面设置已在其他位置（如网页端）更新，请重新打开全局设置后再注销。";
                await UiDispatch.RunAsync(DispatcherQueue, () => SetFeedback(ScheduleFeedback, error, false));
                App.Log.Report(new LogEvent("FAIL", error));
                return;
            }

            var (ok, msg) = await Task.Run(() => ScheduleService.Unregister());
            if (!ok)
            {
                await UiDispatch.RunAsync(DispatcherQueue, () => SetFeedback(ScheduleFeedback, msg, false));
                return;
            }

            AppSettings? saved = null;
            var newRev = await Task.Run(() => ConfigStore.UpdateSettingsChecked(App.ProjectRoot, expectedRev, s =>
            {
                s.Schedule.Enabled = false;
                saved = s.Clone();
            }));
            _settings = saved!;
            _loadedSettingsRev = newRev;
            await UiDispatch.RunAsync(DispatcherQueue, () => {ScheduleEnabledToggle.IsOn = false;loadedDraft=Draft();});

            App.Log.Report(new LogEvent("STEP", "定时任务已注销：" + msg));
            await UiDispatch.RunAsync(DispatcherQueue, () => SetFeedback(ScheduleFeedback, msg, true));
            await RefreshScheduleStatusAsync();
        }
        catch (Exception ex)
        {
            App.CrashLog("定时任务·注销", ex);
            await UiDispatch.RunAsync(DispatcherQueue, () => SetFeedback(ScheduleFeedback, "注销失败：" + ex.Message, false));
        }
        finally
        {
            await UiDispatch.RunAsync(DispatcherQueue, () => SetScheduleBusy(false));
        }
    }

    // ── 定时任务 P0 修复实证（参数「横线横线 selftest-schedule-p0」） ──────
    // 三个用例直调 ApplyScheduleAsync（即 ScheduleApplyButton_Click 的核心逻辑）：
    //   [1] enabled=false → 必须调 ScheduleService.Unregister（幂等）且系统无残留；
    //   [2] enabled=true + runBgi=true + 一条龙配置无效 → 必须拒绝启用（不注册、不落盘、有 FAIL 日志）；
    //   [3] enabled=true + runBgi=false → 注册成功后立即注销清理。
    // 全程绝不触发 Start-ScheduledTask、绝不启动原神 / BetterGI、绝不执行「全部执行」。
    // 证据写 <工程根>\ui-winui3\evidence-schedule-p0.txt；app-settings.json 走
    // 「备份 → 测试 → 恢复 → 校验 SHA256」闭环，计划任务收尾回到基线状态。

    private bool _scheduleP0Started;

    private async void RunScheduleP0SelfTestIfRequested()
    {
        if (_scheduleP0Started || !App.HasArg("--selftest-schedule-p0")) return;
        _scheduleP0Started = true;

        try { await RunScheduleP0SelfTestAsync(); }
        catch (Exception ex) { App.CrashLog("定时 P0 自测", ex); }

        // 无人值守：写完证据自动退出（ExitNow 自带 UI 线程调度）
        await Task.Delay(800);
        if (App.ActiveWindow is { } win) win.ExitNow();
        else Environment.Exit(0);
    }

    private async Task RunScheduleP0SelfTestAsync()
    {
        var sb = new StringBuilder();
        var allPass = true;
        var settingsPath = AppSettingsService.SettingsPath(App.ProjectRoot);
        var evidencePath = Path.Combine(App.ProjectRoot, "ui-winui3", "evidence-schedule-p0.txt");
        var backupDir = Path.Combine(App.ProjectRoot, "_verify", "schedule");
        var backupPath = Path.Combine(backupDir, "app-settings.pre-selftest.json");
        var tmpRoot = Path.Combine(Path.GetTempPath(), "gm-sched-p0-" + Guid.NewGuid().ToString("N"));
        byte[]? baselineBytes = null;
        var baselineSha = "";
        var restored = false;

        void Line(string s) => sb.AppendLine(s);
        void Assert(string name, bool cond, string detail)
        {
            if (!cond) allPass = false;
            Line($"  断言 {name}: {(cond ? "PASS" : "FAIL")}  {detail}");
        }

        var logFrom = App.Log.History.Count;
        string[] TakeLog()
        {
            var hist = App.Log.History;
            var list = new List<string>();
            for (var i = logFrom; i < hist.Count; i++)
                list.Add($"[{hist[i].Time:HH:mm:ss}] [{hist[i].Level}] {hist[i].Message}");
            logFrom = hist.Count;
            return list.ToArray();
        }

        try
        {
            // ── 基线 ──
            var initial = await Task.Run(() => ScheduleService.GetStatus());
            baselineBytes = await Task.Run(() => File.ReadAllBytes(settingsPath));
            baselineSha = Sha256Hex(baselineBytes);
            Directory.CreateDirectory(backupDir);
            await Task.Run(() => File.WriteAllBytes(backupPath, baselineBytes));

            Line("═══ GenshinMulti WinUI3 定时任务 P0 修复实证（selftest-schedule-p0） ═══");
            Line($"时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}   PID={Environment.ProcessId}");
            Line($"工程根: {App.ProjectRoot}");
            Line("被测逻辑: SchedulePage.ApplyScheduleAsync（ScheduleApplyButton_Click 的核心逻辑）");
            Line($"[基线] 计划任务 GenshinMulti-Daily: Registered={initial.Registered}, State={initial.State}" +
                 (initial.Error is null ? "" : $", Error={initial.Error}"));
            Line($"[基线] app-settings.json SHA256: {baselineSha}");
            Line($"[基线] app-settings.json 备份: {backupPath}（{baselineBytes.Length} 字节）");
            Line("[基线] 期望 Registered=False（不存在）；收尾恢复到与基线一致。");
            Line("");

            // ── 用例 1：enabled=false → 必须 Unregister（幂等）且无残留 ──
            Line("── 用例 1：enabled=false → 必须调用 Unregister（幂等）且系统无残留 ──");
            var shaBefore1 = Sha256Hex(await Task.Run(() => File.ReadAllBytes(settingsPath)));
            var ret1 = await ApplyScheduleAsync(false, "11:30", "12:30", false);
            var logs1 = TakeLog();
            var st1 = await Task.Run(() => ScheduleService.GetStatus());
            var shaAfter1 = Sha256Hex(await Task.Run(() => File.ReadAllBytes(settingsPath)));
            Line("  调用: ApplyScheduleAsync(enabled=false, \"11:30\", \"12:30\", runBgi=false)");
            Line($"  返回: {ret1}");
            foreach (var l in logs1) Line("  日志 " + l);
            Line($"  用例后计划任务: Registered={st1.Registered}, State={st1.State}");
            Line($"  用例后 app-settings.json SHA256: {shaAfter1}（用例前 {shaBefore1}）");
            Assert("A1-1 调用了 ScheduleService.Unregister",
                ret1 && logs1.Any(l => l.Contains("无需注销") || l.Contains("已注销计划任务")),
                "成功返回且日志含 Unregister 的返回文案（「无需注销」或「已注销计划任务」）");
            Assert("A1-2 系统无 GenshinMulti-Daily 残留", !st1.Registered, $"Registered={st1.Registered}");
            Line("");

            // ── 用例 2：enabled=true + runBgi=true + 一条龙配置无效 → 必须拒绝 ──
            Line("── 用例 2：enabled=true + runBgi=true + 一条龙配置无效 → 必须拒绝启用 ──");
            var oneDragonDir = Path.Combine(tmpRoot, "User", "OneDragon");
            Directory.CreateDirectory(oneDragonDir);
            var oneDragonPath = Path.Combine(oneDragonDir, "日常.json");
            await Task.Run(() => File.WriteAllText(oneDragonPath,
                "{\"TaskOrder\":[\"guid-switch\"],\"TaskEnabledList\":{\"guid-switch\":true}," +
                "\"TaskDefinitions\":{\"guid-switch\":\"切换账户\"}}",
                new UTF8Encoding(false)));
            var badCfg = new AppConfig
            {
                Bettergi = new BettergiConfig { Root = tmpRoot, OneDragon = "日常" },
                Accounts = { new AccountConfig { Id = "p0-selftest", Enabled = true, RunBetterGi = true } },
            };
            Line("  注入合成配置（不动 accounts.json）: 1 个启用账号（RunBetterGi=true）；");
            Line($"  一条龙「日常」首项=「切换账户」（切号脚本，已启用），文件={oneDragonPath}");
            var shaBefore2 = Sha256Hex(await Task.Run(() => File.ReadAllBytes(settingsPath)));
            var ret2 = await ApplyScheduleAsync(true, "11:30", "12:30", true, badCfg);
            var logs2 = TakeLog();
            var st2 = await Task.Run(() => ScheduleService.GetStatus());
            var shaAfter2 = Sha256Hex(await Task.Run(() => File.ReadAllBytes(settingsPath)));
            Line($"  返回: {ret2}（期望 False = 拒绝启用）");
            foreach (var l in logs2) Line("  日志 " + l);
            Line($"  用例后计划任务: Registered={st2.Registered}, State={st2.State}");
            Line($"  用例后 app-settings.json SHA256: {shaAfter2}（用例前 {shaBefore2}）");
            Assert("A2-1 拒绝启用（返回 false）", !ret2, $"返回={ret2}");
            Assert("A2-2 未注册计划任务", !st2.Registered, $"Registered={st2.Registered}");
            Assert("A2-3 settings 未落盘", shaAfter2 == shaBefore2,
                $"SHA256 用例前后一致={shaAfter2 == shaBefore2}（{shaAfter2}）");
            Assert("A2-4 有 FAIL 日志",
                logs2.Any(l => l.Contains("[FAIL]") && l.Contains("拒绝启用定时")),
                "日志含 [FAIL] 拒绝启用定时：一条龙前置检查未通过…");
            Assert("A2-5 弹框已弹出",
                logs2.Any(l => l.Contains("弹框已弹出") && l.Contains("前置检查未通过")),
                "日志含「定时任务弹框已弹出：「前置检查未通过」」");
            Line("");

            // ── 用例 3：enabled=true + runBgi=false → 注册成功后立即注销 ──
            Line("── 用例 3：enabled=true + runBgi=false → 注册成功后立即注销清理 ──");
            var ret3 = await ApplyScheduleAsync(true, "11:30", "12:30", false);
            var logs3 = TakeLog();
            var st3 = await Task.Run(() => ScheduleService.GetStatus());
            Line($"  返回: {ret3}（期望 True = 注册成功）");
            foreach (var l in logs3) Line("  日志 " + l);
            Line($"  注册后计划任务: Registered={st3.Registered}, State={st3.State}, " +
                 $"NextRun={(st3.NextRunTime is { } n3 ? n3.ToString("yyyy-MM-dd HH:mm") : "-")}");
            Assert("A3-1 注册成功", ret3 && st3.Registered, $"返回={ret3}, Registered={st3.Registered}");
            var (cleanOk, cleanMsg) = await Task.Run(() => ScheduleService.Unregister());
            var st3b = await Task.Run(() => ScheduleService.GetStatus());
            Line($"  立即清理: ScheduleService.Unregister() → {cleanOk} {cleanMsg}");
            Line($"  清理后计划任务: Registered={st3b.Registered}, State={st3b.State}");
            Assert("A3-2 清理后无残留", cleanOk && !st3b.Registered,
                $"Unregister={cleanOk}, Registered={st3b.Registered}");
            Line("");
        }
        catch (Exception ex)
        {
            allPass = false;
            App.CrashLog("定时 P0 自测", ex);
            Line("自测异常（详见 logs\\crash.log）: " + ex);
            Line("");
        }
        finally
        {
            // ── 收尾清理（无论成败都执行）──
            Line("── 收尾清理（无论成败都执行）──");
            string finalTaskText;
            try
            {
                var (finalOk, finalMsg) = await Task.Run(() => ScheduleService.Unregister());
                var finalTask = await Task.Run(() => ScheduleService.GetStatus());
                finalTaskText = $"Registered={finalTask.Registered}, State={finalTask.State}";
                Line($"  计划任务兜底注销: {finalOk} {finalMsg}");
                Line($"  最终计划任务: {finalTaskText}");
                Line($"  计划任务清理证明: Get-ScheduledTask GenshinMulti-Daily 与基线一致（基线 Registered 见开头）");
                Assert("收尾-1 计划任务回到基线（无残留）", !finalTask.Registered,
                    $"最终 {finalTaskText}，期望 Registered=False（基线未注册）");
            }
            catch (Exception ex)
            {
                allPass = false;
                Line("  计划任务收尾异常: " + ex.Message);
            }

            try
            {
                if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true);
                Line($"  合成一条龙临时目录已删除: {tmpRoot}");
            }
            catch (Exception ex) { Line("  临时目录删除失败（不影响结论）: " + ex.Message); }

            try
            {
                if (baselineBytes is not null)
                {
                    await Task.Run(() => File.WriteAllBytes(settingsPath, baselineBytes)); // 恢复原值
                    var restoreSha = Sha256Hex(await Task.Run(() => File.ReadAllBytes(settingsPath)));
                    restored = true;
                    Line("  app-settings.json 闭环: 备份 → 测试 → 恢复 → 校验 SHA256");
                    Line($"    测试前基线 SHA256: {baselineSha}");
                    Line($"    恢复后     SHA256: {restoreSha}");
                    Assert("收尾-2 app-settings.json 恢复原值（SHA256 一致）", restoreSha == baselineSha,
                        $"一致={restoreSha == baselineSha}");
                }
            }
            catch (Exception ex)
            {
                allPass = false;
                Line("  恢复 app-settings.json 失败: " + ex.Message);
            }

            Line("");
            Line($"结论: {(allPass ? "全部断言 PASS" : "存在 FAIL 断言（见上）")}");
            Line("说明: 用例 3 注册的计划任务指向本测试 exe，触发时间 11:30，已立即注销；");
            Line("      全程未触发 Start-ScheduledTask，未启动原神 / BetterGI，未执行「全部执行」/ run / scheduled。");
            Line($"[自测] restored={restored}");

            try
            {
                await Task.Run(() => File.WriteAllText(evidencePath, sb.ToString(),
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)));
                App.Log.Report(new LogEvent("STEP",
                    "定时 P0 自测完成，证据已写入：" + evidencePath + "，结论：" + (allPass ? "全部 PASS" : "有 FAIL")));
            }
            catch (Exception ex)
            {
                App.CrashLog("定时 P0 自测·证据落盘", ex);
            }
        }
    }

    /// <summary>SHA256 十六进制（自测里核对 app-settings.json 是否被落盘改动）。</summary>
    private static string Sha256Hex(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes));
}









