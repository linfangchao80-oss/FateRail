using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using GenshinMulti.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace GenshinMulti.App;

public sealed partial class MainWindow
{
    private MultiGameQueueCoordinator _queueCoordinator = null!;

    private bool Busy =>
        _queueCoordinator.IsRunning ||
        RunHost.Instance.IsBusy ||
        RunHost.Instance.IsStopping ||
        rail?.Running == true ||
        RunHost.Instance.WaitCts != null;

    private static bool RailAssistantBusy() => StarRailGameTaskRunner.IsAssistantBusy();

    private void InitQueueCoordinator()
    {
        var host = new DesktopQueueHost(
            canStartNewQueue: isScheduled =>
                !(Busy || (_runsInFlight > 0 && !isScheduled) || (managing && isScheduled)),
            prepareUiAsync: _ => UiDispatch.RunAsync(DispatcherQueue, () =>
            {
                if (GlobalShell.Visibility == Visibility.Visible) SetGlobal(false);
                HideCenter();
                GenshinTab.IsChecked = true;
            }),
            reportWebTrace: TraceWebForKey,
            sanitizeDetail: SafeDetail);

        var genshinRunner = new GenshinGameTaskRunner(
            activateGenshinTabAsync: () => UiDispatch.RunAsync(DispatcherQueue, () =>
            {
                GenshinTab.IsChecked = true;
                if (RailHost.Visibility == Visibility.Visible)
                    throw new InvalidOperationException("星铁尚未退出");
            }),
            reportWebTrace: TraceWebForKey);

        var starRailRunner = new StarRailGameTaskRunner(
            uiQueue: DispatcherQueue,
            mountRailPanelAsync: (ids, taskId) => UiDispatch.RunFuncAsync(DispatcherQueue, () =>
            {
                var panel = new StarRailHandoff.App.RailPanel(ids, taskId);
                rail = panel;
                RailHost.Content = panel;
                return Task.FromResult(panel);
            }),
            activateRailTabAsync: () => UiDispatch.RunAsync(DispatcherQueue, () =>
            {
                RailTab.IsChecked = true;
                if (RailHost.Visibility != Visibility.Visible)
                    throw new InvalidOperationException("无法切换到星铁");
            }),
            reportHint: text => UiDispatch.Post(DispatcherQueue, () => ShowQueue(text)));

        _queueCoordinator = new MultiGameQueueCoordinator(
            new IGameTaskRunner[] { genshinRunner, starRailRunner },
            host);

        _queueCoordinator.SnapshotChanged += OnQueueSnapshotChanged;
    }

    private void OnQueueSnapshotChanged(QueueSnapshot snap)
    {
        UiDispatch.Post(DispatcherQueue, () => ApplyQueueSnapshot(snap));
    }

    private void ApplyQueueSnapshot(QueueSnapshot snap)
    {
        if (!string.IsNullOrEmpty(snap.HintText))
        {
            GameHint.Text = snap.HintText;
            ToolTipService.SetToolTip(GameHint, snap.HintText);
        }

        if (snap.IsRunning)
        {
            BothStop.IsEnabled = snap.CanStop;
            PauseButton.IsEnabled = snap.CanPause;
            SkipButton.IsEnabled = snap.CanSkip;
            PauseButton.Content = snap.IsPausing ? "正在暂停…" : snap.IsPaused ? "继续" : "暂停";
        }
        else
        {
            BothStop.IsEnabled = PauseButton.IsEnabled = SkipButton.IsEnabled = false;
            PauseButton.Content = "暂停";
        }
    }

    private void SetQueueUiLocked(bool locked)
    {
        ManualOrder.IsEnabled = BothStart.IsEnabled = GenshinTab.IsEnabled = RailTab.IsEnabled =
            NavView.IsEnabled = RailHost.IsHitTestVisible = GlobalButton.IsEnabled = !locked;
        Controls.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
        ManualOrder.Visibility = BothStart.Visibility = GlobalButton.Visibility =
            locked ? Visibility.Collapsed : Visibility.Visible;

        if (locked)
        {
            ApplyQueueSnapshot(_queueCoordinator.Snapshot);
        }
        else
        {
            BothStop.IsEnabled = PauseButton.IsEnabled = SkipButton.IsEnabled = false;
            PauseButton.Content = "暂停";
        }
    }

    private void ShowQueue(string text)
    {
        GameHint.Text = text;
        ToolTipService.SetToolTip(GameHint, text);
        App.ReportEvent(new LogEvent("INFO", "[双游] " + text));
    }

    private void BothStop_Click(object sender, RoutedEventArgs e)
    {
        if (!_queueCoordinator.IsRunning) return;
        BothStop.IsEnabled = false;
        _queueCoordinator.RequestStop();
    }

    private async void BothStart_Click(SplitButton sender, SplitButtonClickEventArgs args)
    {
        if (Busy || managing || _runsInFlight > 0) return;
        try
        {
            var selected = await PickManualAccounts("normal");
            if (selected == null) return;
            if (Busy || managing || _runsInFlight > 0) { GameHint.Text = "其他任务已开始，请稍后再试"; return; }
            var result = await RunDualAsync(null, "normal", selected.Value.Items, skipInterAccountGap: selected.Value.SkipGap);
            GameHint.Text = result.Message;
        }
        catch (Exception ex) { GameHint.Text = "联跑选择失败：" + ex.Message; }
    }

    private async void BothRerunToday_Click(object sender, RoutedEventArgs e)
    {
        if (Busy || managing || _runsInFlight > 0) return;
        try { await ChooseAndRun("rerun-today"); }
        catch (Exception ex) { GameHint.Text = "一键重跑今天失败：" + ex.Message; }
    }

    private async void BothRetryFailed_Click(object sender, RoutedEventArgs e)
    {
        if (Busy || managing || _runsInFlight > 0) return;
        try { await ChooseAndRun("failed"); }
        catch (Exception ex) { GameHint.Text = "补跑失败选择异常：" + ex.Message; }
    }

    private static HashSet<string> DefaultPicks(Automation a, ScheduleSettings plan, List<QueueAccount> roster)
    {
        var path = Path.Combine(Root, "StarRail", "out", "full-run-ui", "selected-uids.json");
        HashSet<string>? saved = null;
        if (File.Exists(path))
        {
            try { saved = JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(path)) ?? new(); }
            catch { saved = new(); }
        }
        return roster.Where(x => x.Enabled && !a.Excluded.Contains(x.Key) && (x.Rail
            ? (saved == null || saved.Contains(x.Key[2..])) && (plan.AccountIds == null && plan.RailUids.Length == 0 || plan.RailUids.Contains(x.Key[2..]))
            : plan.AccountIds == null || plan.AccountIds.Contains(x.Name, StringComparer.OrdinalIgnoreCase)))
            .Select(x => x.Key).ToHashSet();
    }

    private async Task ChooseAndRun(string mode)
    {
        var picked = await PickManualAccounts(mode);
        if (picked == null) return;
        if (Busy || managing || _runsInFlight > 0) { GameHint.Text = "其他任务已开始，请稍后再试"; return; }
        var (picks, skipGap) = picked.Value;
        var isForceLike = mode is "force" or "rerun-today";
        if (isForceLike)
        {
            var confirmTitle = mode == "rerun-today" ? "确认一键重跑今天" : "确认强制联跑";
            var gapText = skipGap ? "同时跳过账号间随机间隔。" : "账号之间仍保留随机间隔。";
            var needsCheck = picks.Any(x=>LoginHolds.Held(Root,x.Key));
            var ok = await Confirm(confirmTitle,
                (needsCheck ? "含暂停账号。将尝试已登记的新凭证或原凭证一次，验证成功才恢复自动运行。\n" : "") +
                $"即将重跑以下 {picks.Count} 个账号，忽略今日成功记录和同账号登录间隔；{gapText}\n" +
                string.Join("\n", picks.Select(x => x.Label)));
            if (!ok) return;
        }
        var result = await RunDualAsync(null, isForceLike ? "force" : mode, picks, skipInterAccountGap: skipGap);
        GameHint.Text = result.Message;
    }

    private async Task<(List<WorkItem> Items, bool SkipGap)?> PickManualAccounts(string mode = "normal")
    {
        var roster = QueueOrder(Automation.Load(Root));
        if (!roster.Any(x => x.Enabled)) { GameHint.Text = "请先添加星铁账号或启用原神账号"; return null; }
        var today = DayRun.Load(Root, DateTime.Today);
        var genshinDone = DailyRunner.ReadDoneState(Root, DateTime.Today.ToString("yyyyMMdd")).ToHashSet(StringComparer.Ordinal);
        var railDone = StarRailState.ReadEffectiveDoneUids(Root, DateTime.Today);
        var rerunToday = mode == "rerun-today";
        var force = mode == "force";
        var forceLike = force || rerunToday;
        var retry = mode == "failed";
        var titleText = rerunToday ? "重跑今天" : force ? "强制联跑" : retry ? "补跑失败" : "开始联跑";
        var holds = LoginHolds.Load(Root);
        roster.RemoveAll(x => holds.GetValueOrDefault(x.Key) is { RestoredAt: null } h && !(force && (h.Pending || h.Candidate==null)));
        if (retry) roster.RemoveAll(x => today.Rows.GetValueOrDefault(x.Key)?.Failed != true);
        if (!roster.Any(x => x.Enabled)) { GameHint.Text = "没有可执行账号，请检查启用状态和掉线账号"; return null; }
        var settings = AppSettingsService.Load(Root, out var error);
        var defaults = error == null ? DefaultPicks(Automation.Load(Root), settings.Schedule, roster) : new HashSet<string>();
        var order = Pick(ManualOrder.SelectedIndex, "原神 → 星穹铁道", "星穹铁道 → 原神");
        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(Txt(
            rerunToday ? "将忽略今日成功记录与同账号登录间隔，默认勾选今日全部启用账号重跑（不会修改定时名单）。" :
            force ? "仅强制运行本次明确勾选的账号，会忽略登录间隔和今日成功记录。" :
            retry ? "只补跑本次勾选的失败账号。" :
            "仅用于本次联跑。今日已成功的账号会跳过，不会修改定时名单。"));
        body.Children.Add(Row(Txt("执行顺序"), order));
        CheckBox? skipGapBox = null;
        if (forceLike)
        {
            skipGapBox = new CheckBox
            {
                Content = "同时跳过账号间随机间隔（不等待多号冷却）",
                IsChecked = true
            };
            body.Children.Add(skipGapBox);
        }
        var dialog = new ContentDialog
        {
            Title = rerunToday ? "一键重跑今天 · 选择账号" : force ? "强制联跑 · 选择账号" : retry ? "补跑 · 选择账号" : "选择联跑账号",
            XamlRoot = RootGrid.XamlRoot,
            CloseButtonText = "取消",
            PrimaryButtonText = "开始联跑",
            Content = new ScrollViewer
            {
                MaxHeight = Math.Max(200, Math.Min(460, RootGrid.ActualHeight - 235)),
                Content = body
            }
        };
        App.ApplyDialogTheme(dialog);
        var entries = new List<(QueueAccount ac, CheckBox box)>();
        var labels = new Dictionary<bool, TextBlock>();
        void Refresh()
        {
            foreach (var (railGame, title) in labels)
            {
                var group = entries.Where(e => e.ac.Rail == railGame && e.ac.Enabled).ToArray();
                title.Text = (railGame ? "星穹铁道" : "原神") + $"  {group.Count(e => e.box.IsChecked == true)} / {group.Length}";
            }
            var n = entries.Count(e => e.box.IsChecked == true);
            dialog.PrimaryButtonText = $"{titleText}（{n}）";
            dialog.IsPrimaryButtonEnabled = n > 0;
        }
        var hasDefaults = defaults.Count > 0;
        foreach (var group in roster.GroupBy(x => x.Rail))
        {
            var game = group.Key;
            void Mark(bool value)
            {
                foreach (var e in entries.Where(e => e.ac.Rail == game && e.ac.Enabled)) e.box.IsChecked = value;
                Refresh();
            }
            labels[game] = Txt("", 16);
            body.Children.Add(Row(labels[game], Btn("全选", () => Mark(true)), Btn("清空", () => Mark(false))));
            foreach (var ac in group)
            {
                var rowState = today.Rows.GetValueOrDefault(ac.Key)?.State;
                bool done = rowState == "成功" ||
                    (ac.Rail ? ac.Key.Length > 2 && railDone.Contains(ac.Key[2..]) : genshinDone.Contains(ac.Name));
                bool failed = today.Rows.GetValueOrDefault(ac.Key)?.Failed == true;
                string suffix = holds.GetValueOrDefault(ac.Key)?.Pending==true ? "（验证新凭证，忽略登录间隔）" : holds.GetValueOrDefault(ac.Key) is {RestoredAt:null} ? "（待登录，仅尝试原凭证一次）" : !ac.Enabled ? "（已禁用）" : done ? "（今日成功）" : failed ? "（今日失败）" : ac.RenewOnly ? "（仅续期）" : "";
                bool defaultChecked = rerunToday
                    ? (hasDefaults ? defaults.Contains(ac.Key) : ac.Enabled)
                    : !force && !done && defaults.Contains(ac.Key);
                var box = new CheckBox
                {
                    Content = Txt(ac.Label + suffix),
                    IsEnabled = ac.Enabled,
                    IsChecked = defaultChecked
                };
                entries.Add((ac, box));
                box.Click += (_, _) => Refresh();
                body.Children.Add(box);
            }
        }
        Refresh();
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
        var picks = entries.Where(e => e.box.IsChecked == true && e.ac.Enabled)
            .OrderBy(e => e.ac.Rail == (order.SelectedIndex == 1) ? 0 : 1).Select(e => e.ac.Item).ToList();
        if (picks.Count == 0) return null;
        ManualOrder.SelectedIndex = order.SelectedIndex;
        return (picks, skipGapBox?.IsChecked == true);
    }

    internal async Task<(int Code, string Message)> RunDualAsync(
        ScheduleSettings? plan,
        string mode = "normal",
        List<WorkItem>? requested = null,
        bool fromWeb = false,
        bool skipInterAccountGap = false)
    {
        await Task.Run(()=>StarRailHandoff.App.RunAllLogParser.ReplayRecent(App.ProjectRoot,DateTime.Now,
            msg=>App.ReportEvent(new LogEvent("WARN",msg))));
        var previous = rail;
        var wasRail = RailHost.Visibility == Visibility.Visible;
        var preferredPrefixes = ManualOrder.SelectedIndex == 1
            ? new[] { "R:", "G:" }
            : new[] { "G:", "R:" };

        var runMode = mode switch
        {
            "resume" => QueueRunMode.Resume,
            "verify" => QueueRunMode.Recovery,
            "failed" => QueueRunMode.RetryFailed,
            "force" => QueueRunMode.Force,
            "web" => QueueRunMode.Web,
            _ => QueueRunMode.Normal
        };

        var request = new QueueStartRequest(
            ProjectRoot: App.ProjectRoot,
            Mode: runMode,
            SchedulePlan: plan,
            RequestedItems: requested,
            PreferredGamePrefixes: preferredPrefixes,
            PreferredStarRailTaskId: previous?.ManualTask ?? "main",
            FromWeb: fromWeb,
            SkipInterAccountGap: skipInterAccountGap);

        // 同步预检与互斥占位在首个 await 之前完成，保留 Web 提交端 IsCompletedSuccessfully 同步拒单语义。
        var runTask = _queueCoordinator.RunAsync(request);
        if (runTask.IsCompletedSuccessfully && runTask.Result.Code == 1)
            return (runTask.Result.Code, runTask.Result.Message);

        SetQueueUiLocked(true);
        QueueRunResult result = new(1, "队列异常结束");
        try
        {
            result = await runTask;
        }
        finally
        {
            SetQueueUiLocked(false);
            if (rail?.Running != true && (plan != null || mode == "failed" || mode == "resume" || requested != null))
            {
                rail = previous;
                RailHost.Content = previous;
                (wasRail ? RailTab : GenshinTab).IsChecked = true;
            }
            ShowQueue(result.Message);
            if (CenterShell.Visibility == Visibility.Visible) Draw(0);
        }

        if (result.Code == 0 && result.PendingPostActionCode > 0)
        {
            try { ApplyPower(result.PendingPostActionCode); }
            catch (Exception ex) { ShowQueue("结束操作失败 " + ex.Message); return (1, GameHint.Text); }
        }

        return (result.Code, result.Message);
    }
}
