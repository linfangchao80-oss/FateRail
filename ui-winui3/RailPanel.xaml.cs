using GenshinMulti.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace StarRailHandoff.App;

/// <summary>状态种类：成功 / 警告 / 错误 / 运行中 / 中性。只决定文字颜色，不参与任何业务判断。</summary>
public enum StatusKind
{
    Neutral,
    Success,
    Warning,
    Error,
    Running,
}

/// <summary>
/// 结果文字的状态着色辅助（纯显示）。WinUI 3 没有 WPF 式样式触发器，所以由代码在更新文字的同时
/// 直接设置前景色。每次都同时改变颜色和文字内容，不只靠颜色传达状态。
/// </summary>
public static class StatusBadge
{
    /// <summary>清单状态标签的种类：绑定到 AccountRow 的只读派生属性，属性变化时由回调换底色。</summary>
    public static readonly DependencyProperty BadgeKindProperty = DependencyProperty.RegisterAttached(
        "BadgeKind", typeof(StatusKind), typeof(StatusBadge),
        new PropertyMetadata(StatusKind.Neutral, OnBadgeKindChanged));

    public static StatusKind GetBadgeKind(DependencyObject obj) => (StatusKind)obj.GetValue(BadgeKindProperty);

    public static void SetBadgeKind(DependencyObject obj, StatusKind value) => obj.SetValue(BadgeKindProperty, value);

    private static void OnBadgeKindChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Border border) border.Background = GetBadgeBackground((StatusKind)e.NewValue);
    }

    private static Brush? TryLookupThemeBrush(string key)
    {
        var themeKey = GenshinMulti.App.App.Light ? "Light" : "Dark";
        foreach (var merged in Application.Current.Resources.MergedDictionaries)
        {
            if (merged.ThemeDictionaries.TryGetValue(themeKey, out var obj) &&
                obj is ResourceDictionary dict &&
                dict.TryGetValue(key, out var val) &&
                val is Brush brush)
                return brush;
        }
        return Application.Current.Resources.TryGetValue(key, out var fallback) && fallback is Brush fb
            ? fb : null;
    }

    internal static Brush GetBadgeBackground(StatusKind kind)
    {
        var key = kind switch
        {
            StatusKind.Success => "SRSuccessBadgeBackgroundBrush",
            StatusKind.Warning => "SRWarningBadgeBackgroundBrush",
            StatusKind.Error => "SRErrorBadgeBackgroundBrush",
            StatusKind.Running => "SRAccentBadgeBackgroundBrush",
            _ => "SRNeutralBadgeBackgroundBrush",
        };
        return TryLookupThemeBrush(key) ?? new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    public static void SetKind(TextBlock element, StatusKind kind)
    {
        element.Foreground = GetTextBrush(kind);
    }

    internal static Brush GetTextBrush(StatusKind kind)
    {
        // 优先走 App.SetPalette 原地维护的全局兼容画刷，确保浅/深热切换立刻生效
        var sharedKey = kind switch
        {
            StatusKind.Success => "SuccessBrush",
            StatusKind.Warning => "WarnBrush",
            StatusKind.Error => "DangerBrush",
            StatusKind.Running => "AccentBrush",
            _ => "TextTertiaryBrush",
        };
        if (Application.Current.Resources.TryGetValue(sharedKey, out var shared) && shared is Brush sb)
            return sb;

        var srKey = kind switch
        {
            StatusKind.Success => "SRSuccessBrush",
            StatusKind.Warning => "SRWarningBrush",
            StatusKind.Error => "SRDangerBrush",
            StatusKind.Running => "SRAccentBrush",
            _ => "SRNeutralBrush",
        };
        return TryLookupThemeBrush(srKey) ?? new SolidColorBrush(Microsoft.UI.Colors.Gray);
    }
}

/// <summary>账号清单行（仅元数据，绝不含凭证内容；实现 INPC 供批跑勾选与行内快捷按钮实时刷新）。</summary>
public sealed class AccountRow : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private bool _isPicked;
    public bool IsPicked
    {
        get => _isPicked;
        set { if (_isPicked != value) { _isPicked = value; Notify(nameof(IsPicked)); } }
    }

    private bool _canPick = true;
    public bool CanPick
    {
        get => _canPick;
        set { if (_canPick != value) { _canPick = value; Notify(nameof(CanPick)); } }
    }

    private bool _canRun = true;
    public bool CanRun
    {
        get => _canRun;
        set { if (_canRun != value) { _canRun = value; Notify(nameof(CanRun)); } }
    }

    private bool _canManage = true;
    public bool CanManage
    {
        get => _canManage;
        set { if (_canManage != value) { _canManage = value; Notify(nameof(CanManage)); } }
    }

    public bool Enabled { get; init; } = true;
    public double RowOpacity => Enabled ? 1.0 : 0.62;
    public Visibility DisabledBadgeVisibility => Enabled ? Visibility.Collapsed : Visibility.Visible;
    public string ToggleLabel => Enabled ? "禁用" : "启用";
    public string ToggleTooltip => Enabled
        ? "禁用该账号（批跑、双游联跑和定时任务均跳过）"
        : "重新启用该账号";
    public string PickTooltip => Enabled
        ? "勾选以加入批量运行"
        : "该账号已禁用，无法加入批量运行";

    internal void NotifyThemeChanged()
    {
        Notify(nameof(StatusFill));
        Notify(nameof(M7aFill));
        Notify(nameof(CredDotBrush));
    }

    public string Uid { get; init; } = "";
    public string Name { get; init; } = "";
    public string Note { get; init; } = "";
    public Visibility NoteVisibility => string.IsNullOrWhiteSpace(Note) ? Visibility.Collapsed : Visibility.Visible;
    public string NoteLabel => string.IsNullOrWhiteSpace(Note) ? "＋ 添加备注" : Note;
    public string NoteHint => string.IsNullOrWhiteSpace(Note) ? "添加备注" : "编辑备注 · " + Note;
    public string Snapshot { get; init; } = "";
    public string CapturedAtUtc { get; init; } = "";
    public string CaptureLabel => DateTimeOffset.TryParse(CapturedAtUtc, CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal, out var time)
        ? time.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : CapturedAtUtc;
    public Brush StatusFill => StatusBadge.GetBadgeBackground(StatusKind);
    public Brush M7aFill => StatusBadge.GetBadgeBackground(M7aKind);
    public StatusKind CredKind => FileText == "缺失" || Status is "快照缺失" or "时间无效"
        ? StatusKind.Error
        : StaleText == "是" || Status == "建议重抓"
            ? StatusKind.Warning
            : Status == "正常" ? StatusKind.Success : StatusKind.Neutral;
    public Brush CredDotBrush => StatusBadge.GetTextBrush(CredKind);
    public string CredSummaryText => FileText == "缺失"
        ? "缺快照"
        : Status == "时间无效"
            ? "时间无效"
            : StaleText == "是" || Status == "建议重抓"
                ? (AgeText == "?" ? "偏旧" : $"偏旧 · {AgeText}h")
                : (AgeText == "?" ? (string.IsNullOrWhiteSpace(Status) ? "—" : Status) : $"正常 · {AgeText}h");
    public string CredTooltip =>
        $"快照：{Snapshot}\n捕获(UTC)：{CaptureLabel}\n距今：{AgeText} 小时 · 超 72h：{StaleText} · 文件：{FileText} · 状态：{Status}";
    public string AgeText { get; init; } = "?";
    public string StaleText { get; init; } = "—";
    public string FileText { get; init; } = "—";
    public string Status { get; init; } = "—";

    // ── 小助手实例绑定（Manage-Accounts -Action List -Json 的 M7a* 字段）──
    /// <summary>账号清单「小助手实例」列文本：显示名 + 状态。</summary>
    public string M7aText { get; init; } = "—";
    /// <summary>账号下拉显示文本：名称（UID）· 实例名。</summary>
    public string DisplayText { get; init; } = "";
    /// <summary>绑定状态：已绑定 / 全局默认 / 未绑定 / 无效（字段缺失时为空串）。</summary>
    public string M7aBinding { get; init; } = "";
    public string M7aDisplayName { get; init; } = "";
    public string M7aExe { get; init; } = "";
    public string M7aInstallDir { get; init; } = "";
    public string M7aDataDir { get; init; } = "";
    /// <summary>绑定无效时的中文原因（正常为空串）。</summary>
    public string M7aIssue { get; init; } = "";

    // ── 以下为只读派生属性：只决定清单里状态标签的颜色，不改变上面任何字段的取值 ──
    /// <summary>快照超过 72h 警告线：是 = 警告。</summary>
    public StatusKind StaleKind => StaleText == "是" ? StatusKind.Warning : StatusKind.Success;
    /// <summary>快照文件是否存在：缺失 = 错误。</summary>
    public StatusKind FileKind => FileText == "缺失" ? StatusKind.Error : StatusKind.Success;
    /// <summary>账号状态（后端取值：正常 / 建议重抓 / 快照缺失 / 时间无效）。</summary>
    public StatusKind StatusKind => Status switch
    {
        "正常" => StatusKind.Success,
        "建议重抓" => StatusKind.Warning,
        "快照缺失" or "时间无效" => StatusKind.Error,
        _ => StatusKind.Neutral,
    };
    /// <summary>小助手实例绑定状态（M7aText 以「无效：」开头表示绑定无效）。</summary>
    public StatusKind M7aKind => M7aBinding == "已绑定" || M7aBinding == "全局默认"
        ? StatusKind.Success
        : M7aBinding == "无效" ? StatusKind.Error : StatusKind.Warning;
}

/// <summary>
/// 薄壳主窗口：选快照 / 目标 UID / m7a 任务 → 触发 core\Switch-Account.ps1（B1）、
/// core\Enter-Game.ps1（B2）与 core\Handoff.ps1（C：交棒三月七）→ 实时日志 → 结果展示。
/// 所有自动化逻辑都在 PowerShell 侧；本薄壳只编排。
/// 硬性：不弹任何抢焦点的对话框（小助手运行期间会接管键鼠并切到游戏前台）。
/// </summary>
public sealed partial class RailPanel : UserControl
{
    private readonly string _root;
    private bool _running;
    private volatile string? _logUid;
    /// <summary>账号下拉的并行数据（与 AccountBox.Items 一一对应）。</summary>
    private readonly List<AccountRow> _accounts = new();
    /// <summary>程序化改动 AccountBox / UidBox 时抑制联动事件，防止循环触发。</summary>
    private bool _suppressAccountEvents;

    // ── 一键运行全部账号（批跑）：启动 / 进度 / 恢复 / 停止的编排；解析与判定是
    //    RunAllLogParser.cs / RunAllStateFile 的纯函数，这里只负责喂行与显示 ──
    /// <summary>批跑运行中（独立管理员后台进程存在且未结束）。为 true 时业务按钮全部禁用。</summary>
    private bool _runAllActive;
    /// <summary>本轮批跑后台 pwsh 进程 PID（写进 out\full-run-ui\state.json 供界面重启后恢复）。</summary>
    private int _runAllPid;
    /// <summary>批跑启动时刻（UTC）：用于在 out\full-run\ 里定位「启动之后出现」的本轮目录。</summary>
    private DateTime _runAllStartedAtUtc;
    /// <summary>批跑进程的 Process.StartTime（UTC，读得到才记录）：恢复时防 PID 复用。</summary>
    private DateTime? _runAllProcStartUtc;
    /// <summary>本轮 out\full-run\&lt;runId&gt; 目录（启动后轮询定位到，再回填进状态文件）。</summary>
    private string? _runAllRunDir;
    private string _runAllTask = "main";
    private double _runAllTimeout = 60;
    /// <summary>本轮 run.log 的结构化解析状态（增量喂行）。</summary>
    private RunAllLogState _runAllLogState = new();
    /// <summary>run.log 增量读取游标（字节偏移）与半行缓存（不整文件重读，避免与写入方冲突）。</summary>
    private long _runAllLogOffset;
    private byte[] _runAllLogRemainder = Array.Empty<byte>();
    /// <summary>RunAllTaskBox 的任务 id 列表（与下拉 items 一一对应；仅列出所有实例共同支持的任务）。</summary>
    private readonly List<string> _runAllTaskIds = new();
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _runAllTimer;

    private readonly bool scheduleOnly;
    public RailPanel() : this(null) {}
    internal string ManualTask=>_preferredTask;
    private readonly string requestedTask;
    internal RailPanel(string[]? scheduledUids,string taskId="main")
    {
        requestedTask=_preferredTask=taskId;
        scheduleOnly=scheduledUids!=null;
        _picks=scheduledUids?.ToHashSet();
        InitializeComponent();
        Sections.SizeChanged += (_, e) => Sections.OpenPaneLength = e.NewSize.Width < 900 ? 152 : 196;
        AccountView.SizeChanged += (_, e) => ApplyAccountLayout(e.NewSize.Width, e.NewSize.Height);
        Sections.SelectionChanged += (_, _) => ShowSection();
        Sections.SelectedItem=HomeTab;
        UpdateSummary();
        _root = FindProjectRoot();
        LoadSnapshots();
        AppendLog($"工程根：{_root}");
        RunAllButton.IsEnabled = HandoffButton.IsEnabled = false;
        // LoadAccountsAsync 结束后会自动重拉任务列表（账号清单刷新 → 任务列表刷新）
        _ = LoadAccountsAsync();
        if(!scheduleOnly)_ = RefreshAssistantIdleAsync();
        // 恢复：批跑还在跑就接上进度显示与日志转发；上一轮已结束/异常中断就显示最终结果
        RestoreRunAllState();
    }

    private void GoRoster(object sender,RoutedEventArgs e) => Sections.SelectedItem=RosterTab;
    private void GoLogs(object sender,RoutedEventArgs e) => Sections.SelectedItem=DetailsTab;
    private void GoSchedule(object sender,RoutedEventArgs e) => GenshinMulti.App.App.ActiveWindow?.SetGlobal(true);

    internal string CurrentState => RunStateText.Text;
    internal void RefreshThemeVisuals()
    {
        foreach (var row in _accounts) row.NotifyThemeChanged();
        UpdateSummary();
    }

    internal void ShowSection()
    {
        var item=Sections.SelectedItem;
        HomeView.Visibility=ReferenceEquals(item,HomeTab) ? Visibility.Visible : Visibility.Collapsed;
        AccountView.Visibility=ReferenceEquals(item,RosterTab) ? Visibility.Visible : Visibility.Collapsed;
        LogView.Visibility=ReferenceEquals(item,DetailsTab) ? Visibility.Visible : Visibility.Collapsed;
        if (SettingsView != null)
            SettingsView.Visibility=ReferenceEquals(item,SettingsTab) ? Visibility.Visible : Visibility.Collapsed;
        if (ReferenceEquals(item,HomeTab)) UpdateSummary();
        if (ReferenceEquals(item,SettingsTab)) LoadStarRailSettingsUi();
        if (ReferenceEquals(item,DetailsTab) && LogAutoScrollToggle.IsOn)
            DispatcherQueue.TryEnqueue(() => {
                LogScroll.UpdateLayout();
                LogScroll.ChangeView(null,LogScroll.ScrollableHeight,null,true);
            });
    }

    private void ApplyAccountLayout(double width, double height)
    {
        if (AccountMainGrid == null || RailSideColumn == null || AccountTable == null || RailSideCard == null) return;
        bool stacked = width < 960;
        RailSideColumn.Width = stacked ? new GridLength(0) : new GridLength(320);
        AccountMainGrid.ColumnSpacing = stacked ? 0 : 16;
        Grid.SetColumnSpan(AccountTable, stacked ? 2 : 1);
        Grid.SetRow(RailSideCard, stacked ? 1 : 0);
        Grid.SetColumn(RailSideCard, stacked ? 0 : 1);
        Grid.SetColumnSpan(RailSideCard, stacked ? 2 : 1);
        RailSideCard.MaxHeight = stacked ? 290 : double.PositiveInfinity;

        bool compact = height < 560;
        AccountView.Padding = compact ? new Thickness(24, 10, 24, 12) : new Thickness(24, 16, 24, 24);
        AccountView.RowSpacing = compact ? 8 : 14;
        if (RailPillsHeader != null)
            RailPillsHeader.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateSummary()
    {
        var total = _accounts.Count;
        var enabled = _accounts.Count(a => a.Enabled);
        var disabled = total - enabled;
        var bound = _accounts.Count(a => a.M7aBinding is "已绑定" or "全局默认");
        var invalidInst = _accounts.Count(a => a.M7aBinding == "无效");
        var missing = _accounts.Count(a => a.FileText == "缺失");
        var stale = _accounts.Count(a => a.StaleText == "是");
        var healthy = total - missing - stale;
        EmptyList.Visibility = total == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (RosterReady)
        {
            AccountSummary.Text = total == 0 ? "暂无已登记账号。请在「账号」页点击「新增账号」。" :
                disabled > 0
                    ? $"共 {total} 个账号（启用 {enabled} / 禁用 {disabled}），{bound} 个已绑定小助手或使用全局默认实例。"
                    : $"共 {total} 个账号，{bound} 个已绑定小助手或使用全局默认实例。";
            HealthSummary.Text = total == 0 ? "暂无可检查的凭证快照" :
                $"快照存在 {total - missing} 个     缺失 {missing} 个     超过 72 小时 {stale} 个";
            HealthSummary.Foreground = (Brush)Application.Current.Resources[missing > 0 ? "DangerBrush" : stale > 0 ? "WarnBrush" : "TextSecondaryBrush"];

            TxtRailCount.Text = disabled > 0
                ? $"共 {total} 个 · 启用 {enabled} 个 · 已绑 {bound} 个"
                : $"共 {total} 个 · 已绑 {bound} 个";
            TxtRailTotal.Text = disabled > 0 ? $"账号 {enabled}/{total}" : $"账号 {total} 个";
            ToolTipService.SetToolTip(PillRailTotal, disabled > 0
                ? $"已登记 {total} 个星铁账号（启用 {enabled} 个，已禁用 {disabled} 个）"
                : $"已登记 {total} 个星铁账号");

            TxtRailCred.Text = $"快照 {Math.Max(0, healthy)}/{total}";
            DotRailCred.Fill = StatusBadge.GetTextBrush(missing > 0 ? StatusKind.Error : stale > 0 ? StatusKind.Warning : total > 0 ? StatusKind.Success : StatusKind.Neutral);
            ToolTipService.SetToolTip(PillRailCred, $"星铁凭证快照：正常 {Math.Max(0, healthy)} 个，超 72h 偏旧 {stale} 个，缺失 {missing} 个");

            TxtRailM7a.Text = $"实例 {bound}/{total}";
            DotRailM7a.Fill = StatusBadge.GetTextBrush(invalidInst > 0 ? StatusKind.Error : bound < total ? StatusKind.Warning : total > 0 ? StatusKind.Success : StatusKind.Neutral);
            ToolTipService.SetToolTip(PillRailM7a, $"三月七小助手实例：{bound} 个可用，{invalidInst} 个无效，{Math.Max(0, total - bound - invalidInst)} 个未绑定");
        }
        UpdateIdlePill();
        var plan = GenshinMulti.AppSettingsService.Load(GenshinMulti.App.App.ProjectRoot).Schedule;
        var time = plan.FixedTime ? plan.WindowStart : plan.WindowStart + " – " + plan.WindowEnd;
        PlanSummary.Text = !plan.Enabled ? "未启用定时任务" : !plan.BothGames && !plan.RailOnly ? "当前计划仅运行原神" :
            $"每天 {time}     {plan.OrderLabel()}     已选 {plan.RailUids.Length} 个星铁账号";
    }

    private void UpdateIdlePill()
    {
        if (TxtRailIdle == null || DotRailIdle == null) return;
        if (!_assistantIdleChecked)
        {
            TxtRailIdle.Text = "小助手 检测中…";
            DotRailIdle.Fill = StatusBadge.GetTextBrush(StatusKind.Neutral);
            return;
        }
        TxtRailIdle.Text = _assistantIdle ? "小助手 空闲" : "小助手 运行中";
        DotRailIdle.Fill = StatusBadge.GetTextBrush(_assistantIdle ? StatusKind.Success : StatusKind.Warning);
        ToolTipService.SetToolTip(PillRailIdle, _assistantIdle ? "三月七小助手已完全退出，可执行交棒或捕获凭证" : "检测到三月七小助手未完全退出或状态未知");
    }

    internal async Task<bool> CheckViewsAsync()
    {
        foreach (var tab in new[]{RosterTab,DetailsTab,SettingsTab,HomeTab})
        {
            Sections.SelectedItem=tab;
            await Task.Delay(350);
            if(tab==RosterTab && GenshinMulti.App.App.HasArg("--account-dialog-check"))
            {
                previewCount=0;
                await ManageRailAsync(Operation.Add,true);
                await ManageRailAsync(Operation.Capture,true);
                if(_accounts.Count>0) { AccountBox.SelectedIndex=0; await ManageRailAsync(Operation.Update,true); }
                if(previewCount!=(_accounts.Count>0?3:2)) return false;
            }

            if(!ReferenceEquals(Sections.SelectedItem,tab)
                || (tab==RosterTab && (!AddRailAccount.IsLoaded || !CaptureRail.IsLoaded || !UpdateCredButton.IsLoaded))
                || (tab==RosterTab && AccountTable.ActualWidth<=0)
                || (tab==DetailsTab && LogScroll.ActualHeight<=0)
                || (tab==SettingsTab && (SettingsView.ActualWidth<=0 || !BrowseStarRailExeButton.IsLoaded || !SaveStarRailExeButton.IsLoaded)))
                return false;
        }
        return HomeView.ActualWidth>0 && RosterReady && AccountSummary.Text.Length>0;
    }

    internal bool RosterReady { get; private set; }
    public bool Running => BusyRing.IsActive || _managing;
    private static string FindProjectRoot() =>
        System.IO.Path.Combine(GenshinMulti.App.App.ProjectRoot,"StarRail");
    private void LoadSnapshots()
    {
        SnapshotBox.Items.Clear();
        var dir = Path.Combine(_root, "out", "srcreds");
        if (!Directory.Exists(dir)) return;
        foreach (var f in Directory.EnumerateFiles(dir, "*.lkcred")
                     .Select(Path.GetFileName)
                     .Where(n => n is not null && !n.StartsWith("_pre-restore", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            SnapshotBox.Items.Add(f);
        }
        SyncSnapshot();
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        LoadSnapshots();
        // LoadAccountsAsync 结束后会自动重拉任务列表（刷新按钮 → 任务列表刷新）
        _ = LoadAccountsAsync();
        if(!scheduleOnly)_ = RefreshAssistantIdleAsync();
    }

}







