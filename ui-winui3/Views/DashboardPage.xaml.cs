using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using GenshinMulti.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace GenshinMulti.App.Views;

/// <summary>
/// 首页总览（阶段C 新增，只读）：七张卡片全部走真实数据源——
/// ① 运行状态（RunHost 进度事件）；② 账号概况（accounts.json）；
/// ③ 凭证健康度（out\creds 快照 + 阈值）；④ 每日奖励·今日（out\state + 今日运行报告）；
/// ⑤ 定时任务（计划任务查询）；⑥ QQ 机器人（app-settings.json + 安全存储）；
/// ⑦ 最近运行记录（logs\lastrun* / exe 目录 lastrun.json / out\runs）。
/// 所有文件 IO 与 PowerShell 查询都在 Task.Run 里跑，回 UI 线程只做展示；
/// 数据缺失一律显示「暂无」，绝不崩、绝不用旧数据冒充今日数据。
/// 安全红线：账号手机号一律掩码（131****1847），Secret/明文凭证绝不出现。
/// </summary>
public sealed partial class DashboardPage : Page
{
    private bool _loading;
    private RunHostProgress? _lastProgress;

    private void Global_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) => App.ActiveWindow?.SetGlobal(true);
    public DashboardPage()
    {
        this.InitializeComponent();
    }

    private static async Task GuardAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception ex) { App.CrashLog("首页 fire-and-forget", ex); }
    }

    private static SolidColorBrush Brush(string key)
        => (SolidColorBrush)Application.Current.Resources[key];

    /// <summary>账号标识掩码：11 位数字（手机号）→ 131****1847；其余原样（如「大师」）。</summary>
    private static string MaskId(string? id)
    {
        if (string.IsNullOrEmpty(id)) return "（空）";
        var t = id.Trim();
        return t.Length == 11 && t.All(char.IsDigit) ? $"{t[..3]}****{t[^4..]}" : t;
    }

    // ── 生命周期 ─────────────────────────────────────────────────────

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        RunHost.Instance.ProgressChanged += OnRunProgress;
        RunHost.Instance.RunningChanged += OnRunningChanged;
        UpdateRunCard(RunHost.Instance.IsBusy ? _lastProgress : null);
        if (App.Cli.IsScheduledMode && AppSettingsService.Load(App.ProjectRoot).Schedule.RailOnly) return;
        _ = GuardAsync(RefreshAsync());
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        RunHost.Instance.ProgressChanged -= OnRunProgress;
        RunHost.Instance.RunningChanged -= OnRunningChanged;
    }

    private void OnRunProgress(RunHostProgress p)
    {
        _lastProgress = p;
        UpdateRunCard(p);
    }

    private void OnRunningChanged(bool running)
        => UpdateRunCard(running ? _lastProgress : null);

    private void UpdateRunCard(RunHostProgress? p)
    {
        if (p is null || !p.Running)
        {
            RunStatusPill.Text = "空闲";
            RunStatusPill.Foreground = Brush("TextTertiaryBrush");
            RunDetailText.Text = "暂无运行中的任务（执行入口在「账号」页）";
            return;
        }
        RunStatusPill.Text = "运行中";
        RunStatusPill.Foreground = Brush("WarnBrush");
        var idx = p.Index is { } i && p.Total is { } n ? $"（{i}/{n}）" : "";
        var started = p.StartedAt is { } t ? $" · 开始于 {t:HH:mm:ss}" : "";
        RunDetailText.Text = $"{p.AccountText} · {p.StageText}{idx}{started}";
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
        => _ = GuardAsync(RefreshAsync());

    // ── 采集（后台线程） + 展示（UI 线程） ─────────────────────────────

    private async Task RefreshAsync()
    {
        if (_loading) return;
        _loading = true;
        DashProgress.IsActive = true;
        DashRefreshButton.IsEnabled = false;
        var ui=DispatcherQueue;
        try
        {
            var snap = await Task.Run(Collect).ConfigureAwait(false);
            await TryUiAsync(ui,() => Apply(snap), "展示刷新结果");
        }
        catch (Exception ex)
        {
            App.CrashLog("首页数据采集", ex);
            await TryUiAsync(ui,() =>
            {
                DashStatusText.Text = "加载失败";
                DashStatusText.Foreground = Brush("DangerBrush");
                CredDetailText.Text = "加载失败：" + ex.Message;
            }, "展示加载失败状态");
        }
        finally
        {
            await TryUiAsync(ui,() =>
            {
                _loading = false;
                DashProgress.IsActive = false;
                DashRefreshButton.IsEnabled = true;
                DashUpdatedAt.Text = $"更新于 {DateTime.Now:HH:mm:ss}";
            }, "刷新收尾复位");
        }
    }

    /// <summary>
    /// 「运行结束瞬间退出」防御（2026-12-10 22:46:44 crash.log 真实缺陷）：--run 等快速退出路径上，
    /// RefreshAsync 的后台续体（await Task.Run(Collect) 之后）可能在窗口关闭 / XAML 拆卸后才回到
    /// 调度点——此时 Page.DispatcherQueue 已为 null，直接交 UiDispatch.RunAsync 会在其首行
    /// queue.HasThreadAccess 解引用出 NullReferenceException（本次缺陷堆栈顶帧即此）。
    /// 因此调度前先判断 UI 是否仍可用：不可用则只记一条低级别日志并跳过 UI 更新，绝不抛；
    /// action 自身的真实异常（含数据错误）仍原样向上传播，由既有 catch 落 crash.log，绝不吞掉。
    /// </summary>
    private async Task TryUiAsync(Microsoft.UI.Dispatching.DispatcherQueue queue,Action action, string stage)
    {
        if (queue is null)
        {
            App.ReportEvent(new LogEvent("INFO", $"首页刷新·{stage}：窗口/页面已关闭，跳过 UI 更新"));
            return;
        }
        var dispatched = false;
        try
        {
            await UiDispatch.RunAsync(queue, () => { dispatched = true; action(); });
        }
        catch (InvalidOperationException) when (!dispatched)
        {
            // UiDispatch 对「队列已关闭」的既有失败语义（InvalidOperationException 失败态）：
            // UI 已不可用，跳过更新即可——不算数据错误，不进 crash.log。
            // when (!dispatched)：action 若已开始执行并抛出异常（含 IOE）一律原样向上传播。
            App.ReportEvent(new LogEvent("INFO", $"首页刷新·{stage}：DispatcherQueue 已关闭，跳过 UI 更新"));
        }
    }

    /// <summary>后台采集全部卡片数据（一次 Task.Run，避免 PS 引擎并发调用）。</summary>
    private static DashSnapshot Collect()
    {
        var root = App.ProjectRoot;
        var s = new DashSnapshot();

        // PS 调用前置（快照列表 / 计划任务查询都走 lib 模块）
        RunHost.EnsureModules();

        // ── ② 账号概况 + ③ 凭证健康度（同一份配置/快照） ──
        var svc = new AccountService();
        var cfg = svc.LoadConfig(root);
        s.AccountTotal = cfg.Accounts.Count;
        s.AccountEnabled = cfg.Accounts.Count(a => a.Enabled);

        try
        {
            var snapshots = svc.LoadSnapshots(root);
            var list = svc.BuildStatusList(cfg, snapshots);
            foreach (var st in list)
            {
                switch (st.ExpiredText)
                {
                    case "正常": s.CredOk++; break;
                    case "接近过期": s.CredWarn++; break;
                    case "已过期": s.CredExpired++; break;
                    default: s.CredMissing++; break;
                }
            }
            s.CredDetail = $"共 {list.Count} 个账号；阈值：{cfg.Policy.CredentialWarnHours:0.#}h 预警 / {cfg.Policy.CredentialExpireHours:0.#}h 过期（快照目录 out\\creds）";
        }
        catch (Exception ex)
        {
            s.CredError = "快照读取失败：" + ex.Message.Split('\n')[0].TrimEnd('\r', ' ');
        }

        // ── ⑦ 最近运行记录（④ 今日奖励也复用它的报告） ──
        var (batch, single, source, when) = LoadLatestBatch(root);
        s.LastRunSource = source;
        if (batch is not null)
        {
            s.LastRunPill = batch.Cancelled ? "已中止" : $"成功 {batch.Success} / 失败 {batch.Failed}";
            s.LastRunPillKey = batch.Cancelled ? "WarnBrush"
                : batch.Failed > 0 ? "WarnBrush" : "SuccessBrush";
            s.LastRunHeader =
                $"运行 ID {batch.RunId} · {batch.StartedAt:yyyy-MM-dd HH:mm}–{batch.EndedAt:HH:mm} · " +
                $"成功 {batch.Success} / 部分 {batch.Partial} / 失败 {batch.Failed} / 跳过 {batch.Skipped} · 耗时 {batch.TotalMinutes:0.#} 分钟" +
                (string.IsNullOrWhiteSpace(batch.Note) ? "" : $" · {batch.Note}");
            foreach (var r in batch.Reports)
                s.LastRunRows.Add(RowText(r));
        }
        else if (single is not null)
        {
            s.LastRunPill = QqNotifyBuilder.ResultText(single.Result);
            s.LastRunPillKey = single.Result == "success" ? "SuccessBrush" : "DangerBrush";
            s.LastRunHeader = $"单账号报告 · {source} · {when:yyyy-MM-dd HH:mm}";
            s.LastRunRows.Add(RowText(single));
        }
        else
        {
            s.LastRunPill = "暂无记录";
            s.LastRunPillKey = "TextTertiaryBrush";
        }

        // ── ④ 每日奖励 · 今日（只认今日数据，绝不用旧报告冒充） ──
        var todayKey = DateTime.Now.ToString("yyyyMMdd");
        var rowsToday = RunHistory.Latest(root, cfg.Accounts.Select(a => a.Id), todayKey, batch);
        var doneToday = DailyRunner.ReadDoneState(root, todayKey).ToHashSet(StringComparer.Ordinal);
        if (!LoginHolds.TryLoad(root,out var holds)) s.TodayRows.Add(LoginHolds.Warning);
            else foreach(var pair in holds.Where(p=>p.Value.RestoredAt==null))
                s.TodayRows.Add((pair.Key.StartsWith("R:")?"星铁":"原神")+GroupReport.Tail(pair.Key[2..])+
                    (pair.Value.Pending?" · 待验证":" · 需重新登录"));
            s.TodayHasRecords = s.TodayRows.Count>0 || rowsToday.Count > 0 || doneToday.Count > 0;

        if (s.TodayHasRecords)
        {
            int claimed = 0, notClaimed = 0, skipped = 0, unknown = 0;
            foreach (var acct in cfg.Accounts)
            {
                if (!rowsToday.TryGetValue(acct.Id, out var rep))
                {
                    // 今日状态文件里有、但没留下报告：如实显示「已跑过 · 未执行判定」
                    var ran = doneToday.Contains(acct.Id);
                    s.TodayRows.Add($"{QqNotifyBuilder.ResultEmoji(ran ? "success" : null)} {MaskId(acct.Id)} ({acct.Uid})：" +
                                    $"{(ran ? "今日已跑过（无判定记录）" : "未执行")} · 每日奖励 未执行");
                    skipped++;
                    continue;
                }

                s.TodayRows.Add(RowText(rep));
                switch (rep.DailyReward?.State)
                {
                    case DailyRewardState.Completed: claimed++; break;
                    case DailyRewardState.NotClaimed:
                    case DailyRewardState.Error: notClaimed++; break;
                    case DailyRewardState.Unknown: unknown++; break;
                    default: skipped++; break;
                }
            }
            s.TodayPill = $"已领取 {claimed} / 未领取 {notClaimed} / 跳过 {skipped} / 未知 {unknown}";
            s.TodayPillKey = notClaimed > 0 ? "DangerBrush" : claimed > 0 ? "SuccessBrush" : "TextTertiaryBrush";
        }

        // ── ⑤ 定时任务（PS 查询，后台线程） ──
        try
        {
            var st = ScheduleService.GetStatus();
            var sched = AppSettingsService.Load(root).Schedule;
            if (st.Registered && sched.Enabled)
            {
                s.SchedulePill = "已启用";
                s.SchedulePillKey = "SuccessBrush";
                var time=sched.FixedTime?sched.WindowStart:sched.WindowStart+" – "+sched.WindowEnd;
                var order=sched.OrderLabel();
                s.ScheduleDetail=$"每天 {time}   ·   {order}" + (st.NextRunTime is { } next ? $"   ·   下次触发 {next:MM-dd HH:mm}" : "");

            }
            else if (st.Registered)
            {
                s.SchedulePill = "已注册但未启用";
                s.SchedulePillKey = "WarnBrush";
                s.ScheduleDetail = $"计划任务在册（State={st.State}），但设置里未启用定时。";
            }
            else if (sched.Enabled)
            {
                s.SchedulePill = "已启用但未注册";
                s.SchedulePillKey = "DangerBrush";
                s.ScheduleDetail = "设置里已启用定时，但计划任务未注册（到「全局设置」点「应用」）。";
            }
            else
            {
                s.SchedulePill = "未启用";
                s.SchedulePillKey = "TextTertiaryBrush";
                s.ScheduleDetail = "计划任务 GenshinMulti-Daily 未注册。";
            }
        }
        catch (Exception ex)
        {
            s.SchedulePill = "状态未知";
            s.SchedulePillKey = "WarnBrush";
            s.ScheduleDetail = "状态查询失败：" + ex.Message.Split('\n')[0].TrimEnd('\r', ' ');
        }

        // ── ⑥ QQ 机器人（只读状态；配置入口在「QQ 机器人」页） ──
        try
        {
            var q = AppSettingsService.Load(root, out _).QqNotify;
            var hasSecret = SecretStore.HasQqSecret(root);
            var (text, brushKey) = SettingsUiHelpers.ComputeQqStatus(q, hasSecret);
            s.QqPill = text;
            s.QqPillKey = brushKey;
            var secretStored = hasSecret;
            var secretInJson = !string.IsNullOrWhiteSpace(q.ClientSecret);
            var secretText = secretStored ? "已配置（安全存储）"
                : secretInJson ? "已配置（app-settings.json，保存时迁入安全存储）"
                : "未配置";
            var catCount = (q.Categories ?? new QqNotifyCategorySettings()).EnabledCount();
            s.QqDetail =
                $"AppId={SettingsUiHelpers.MaskId(q.AppId)} · 群 OpenId={SettingsUiHelpers.MaskId(q.GroupOpenId)} · " +
                $"Secret={secretText} · 接口={q.BaseUrl} · 跑完推送={(q.Enabled ? $"开（{catCount}/{QqNotifyCategorySettings.TotalCount} 分类）" : "关")}";
        }
        catch (Exception ex)
        {
            s.QqPill = "读取失败";
            s.QqPillKey = "WarnBrush";
            s.QqDetail = ex.Message.Split('\n')[0].TrimEnd('\r', ' ');
        }

        return s;
    }

    /// <summary>一行账号结果：emoji + 掩码 ID (UID) + 结果 · 每日奖励 + 失败原因（超长截断）。</summary>
    private static string RowText(RunReport r)
    {
        var line = $"{QqNotifyBuilder.ResultEmoji(r.Result)} {MaskId(r.AccountId)} ({r.Uid})：{QqNotifyBuilder.ResultText(r.Result)}" +
                   $" · 每日奖励 {QqNotifyBuilder.DailyRewardPushText(r.DailyReward)}";
        if (!string.IsNullOrWhiteSpace(r.FailureReason))
        {
            var reason = r.FailureReason.Trim();
            if (reason.Length > 60) reason = reason[..60] + "…";
            line += $"（{reason}）";
        }
        return line;
    }

    /// <summary>按写入时间尝试各份摘要，均无效时回退到最近的有效运行目录。</summary>
    private static (BatchReport? Batch, RunReport? Single, string Source, DateTime When) LoadLatestBatch(string root)
    {
        // 1) lastrun*.json 候选（取最新写入的一份）
        var candidates = new List<string>
        {
            Path.Combine(root, "logs", "lastrun-run1.json"),
            Path.Combine(root, "logs", "lastrun.json"),
            Path.Combine(AppPaths.BaseDirectory, "lastrun.json"),
        };
        var summaries = new List<(string File, DateTime When)>();
        foreach (var file in candidates)
        {
            try
            {
                if (File.Exists(file)) summaries.Add((file, File.GetLastWriteTime(file)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        foreach (var item in summaries.OrderByDescending(item => item.When))
        {
            var (batch, single) = RunHistory.ReadSummary(item.File);
            if (batch != null || single != null)
                return (batch, single, Path.GetFileName(item.File), item.When);
        }
        // 2) out\runs 最新目录兜底
        try
        {
            var runsRoot = Path.Combine(root, "out", "runs");
            if (Directory.Exists(runsRoot))
            {
                foreach (var dir in Directory.EnumerateDirectories(runsRoot)
                             .OrderByDescending(d => d, StringComparer.Ordinal))
                {
                    var reports = Directory.EnumerateFiles(dir, "*.json")
                        .Select(RunHistory.ReadReport)
                        .Where(r => r is not null)
                        .Cast<RunReport>()
                        .ToList();
                    if (reports.Count > 0)
                    {
                        var batch = new BatchReport
                        {
                            RunId = Path.GetFileName(dir),
                            StartedAt = Directory.GetCreationTime(dir),
                            EndedAt = Directory.GetLastWriteTime(dir),
                            Reports = reports,
                            Success = reports.Count(r => r.Result == "success"),
                            Partial = reports.Count(r => r.Result == "partial"),
                            Failed = reports.Count(r => r.Result == "failed"),
                            Skipped = reports.Count(r => r.Result is "skipped" or "cancelled"),
                            TotalMinutes = Math.Round(reports.Sum(r => r.ElapsedSec) / 60.0, 1),
                        };
                        return (batch, null, "out\\runs\\" + batch.RunId, Directory.GetLastWriteTime(dir));
                    }
                }
            }
        }
        catch { /* 全部失败 → 暂无记录 */ }

        return (null, null, "", DateTime.MinValue);
    }

    // ── 展示（UI 线程） ───────────────────────────────────────────────

    private void Apply(DashSnapshot s)
    {
        // ① 运行状态卡由进度事件实时维护，这里不动

        // ② 账号概况
        AccountPill.Text = $"{s.AccountEnabled} / {s.AccountTotal} 启用";
        AccountPill.Foreground = Brush(s.AccountEnabled > 0 ? "SuccessBrush" : "TextTertiaryBrush");
        AccountSummaryText.Text = s.AccountTotal == 0
            ? "accounts.json 里暂无账号。"
            : $"共 {s.AccountTotal} 个账号，其中 {s.AccountEnabled} 个已启用、{s.AccountTotal - s.AccountEnabled} 个已禁用。";

        // ③ 凭证健康度
        CredPillsPanel.Children.Clear();
        if (s.CredError is not null)
        {
            CredDetailText.Text = s.CredError;
        }
        else
        {
            AddCredPill("正常", s.CredOk, "SuccessBrush");
            AddCredPill("接近过期", s.CredWarn, "WarnBrush");
            AddCredPill("已过期", s.CredExpired, "DangerBrush");
            AddCredPill("快照缺失", s.CredMissing, "DangerBrush");
            CredDetailText.Text = s.CredDetail;
        }

        // ④ 每日奖励 · 今日
        DailyRewardPanel.Children.Clear();
        if (!s.TodayHasRecords)
        {
            DailyRewardPill.Text = "暂无记录";
            DailyRewardPill.Foreground = Brush("TextTertiaryBrush");
            DailyRewardEmptyText.Visibility = Visibility.Visible;
            DailyRewardEmptyText.Text = "今日暂无运行记录";
        }
        else
        {
            DailyRewardPill.Text = s.TodayPill;
            DailyRewardPill.Foreground = Brush(s.TodayPillKey);
            DailyRewardEmptyText.Visibility = Visibility.Collapsed;
            foreach (var line in s.TodayRows)
                DailyRewardPanel.Children.Add(Line(line));
        }

        // ⑤ 定时任务
        SchedulePill.Text = s.SchedulePill;
        SchedulePill.Foreground = Brush(s.SchedulePillKey);
        ScheduleDetailText.Text = s.ScheduleDetail;

        // ⑥ QQ 机器人
        QqDashPill.Text = s.QqPill;
        QqDashPill.Foreground = Brush(s.QqPillKey);
        QqDashDetailText.Text = s.QqDetail;

        // ⑦ 最近运行记录
        LastRunPanel.Children.Clear();
        if (s.LastRunRows.Count == 0)
        {
            LastRunPill.Text = "暂无记录";
            LastRunPill.Foreground = Brush("TextTertiaryBrush");
            LastRunEmptyText.Visibility = Visibility.Visible;
            LastRunEmptyText.Text = "暂无运行报告（跑一次后这里会出现记录）";
            LastRunHeader.Text = "";
        }
        else
        {
            LastRunPill.Text = s.LastRunPill;
            LastRunPill.Foreground = Brush(s.LastRunPillKey);
            LastRunEmptyText.Visibility = Visibility.Collapsed;
            LastRunHeader.Text = $"来源：{s.LastRunSource} · {s.LastRunHeader}";
            foreach (var line in s.LastRunRows)
                LastRunPanel.Children.Add(Line(line));
        }

        DashStatusText.Text = "就绪";
        DashStatusText.Foreground = Brush("SuccessBrush");
    }

    private void AddCredPill(string label, int count, string brushKey)
    {
        var border = new Border
        {
            Style = (Style)Application.Current.Resources["PillStyle"],
            Padding = new Thickness(10, 3, 10, 3),
        };
        border.Child = new TextBlock
        {
            Text = $"{label} {count}",
            Style = (Style)Application.Current.Resources["PillTextStyle"],
            Foreground = Brush(count == 0 && label != "正常" ? "TextTertiaryBrush" : brushKey),
        };
        CredPillsPanel.Children.Add(border);
    }

    private static TextBlock Line(string text) => new()
    {
        Text = text,
        Style = (Style)Application.Current.Resources["MonoTextStyle"],
        TextWrapping = TextWrapping.WrapWholeWords,
    };

    /// <summary>一次后台采集的结果（全部是可直接展示的文本，无敏感明文）。</summary>
    private sealed class DashSnapshot
    {
        public int AccountTotal;
        public int AccountEnabled;

        public int CredOk;
        public int CredWarn;
        public int CredExpired;
        public int CredMissing;
        public string CredDetail = "";
        public string? CredError;

        public bool TodayHasRecords;
        public string TodayPill = "";
        public string TodayPillKey = "TextTertiaryBrush";
        public List<string> TodayRows = new();

        public string SchedulePill = "";
        public string SchedulePillKey = "TextTertiaryBrush";
        public string ScheduleDetail = "";

        public string QqPill = "";
        public string QqPillKey = "TextTertiaryBrush";
        public string QqDetail = "";

        public string LastRunPill = "";
        public string LastRunPillKey = "TextTertiaryBrush";
        public string LastRunSource = "";
        public string LastRunHeader = "";
        public List<string> LastRunRows = new();
    }
}






