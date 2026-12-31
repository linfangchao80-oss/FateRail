using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace GenshinMulti;

#region ── 账号 / 应用配置（从 accounts.json 反序列化） ─────────────────────

/// <summary>accounts.json 里的单个账号条目。</summary>
public sealed class AccountConfig
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("uid")] public string Uid { get; set; } = "";
    [JsonPropertyName("snapshot")] public string Snapshot { get; set; } = "";
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
    [JsonPropertyName("note")] public string Note { get; set; } = "";

    /// <summary>账号级 BetterGI 副本配置；root 与 oneDragon 均为空串表示用全局。</summary>
    [JsonPropertyName("bettergi")] public BettergiConfig? Bettergi { get; set; }

    /// <summary>false 时该账号只切号+续期，不跑 BetterGI 日常（纯新手账号用）。</summary>
    [JsonPropertyName("runBetterGi")] public bool RunBetterGi { get; set; } = true;
}

/// <summary>accounts.json 顶层：game / bettergi / policy / accounts。</summary>
public sealed class AppConfig
{
    [JsonPropertyName("version")] public int Version { get; set; } = 1;
    [JsonPropertyName("game")] public GameConfig Game { get; set; } = new();
    [JsonPropertyName("bettergi")] public BettergiConfig Bettergi { get; set; } = new();
    [JsonPropertyName("policy")] public PolicyConfig Policy { get; set; } = new();
    [JsonPropertyName("accounts")] public List<AccountConfig> Accounts { get; set; } = new();
}

public sealed class GameConfig
{
    [JsonPropertyName("exe")] public string Exe { get; set; } = "";
    [JsonPropertyName("workDir")] public string WorkDir { get; set; } = "";
}

public sealed class BettergiConfig
{
    [JsonPropertyName("root")] public string Root { get; set; } = "";
    [JsonPropertyName("oneDragon")] public string OneDragon { get; set; } = "";
}

public sealed class PolicyConfig
{
    // 2026-12-10 第8批注明（字段一律保留，勿删、勿改 schema）：
    //   dailyWindow / maxAccountsPerDay 是【旧 PowerShell 编排器（Run-MultiDaily.ps1）专用】；
    //   新版 WinUI3 定时调度走 app-settings.json 的 Schedule 段（ScheduleService），
    //   maxAccountsPerDay 在新主线（WinUI3/CLI --run all）不生效。保留字段仅为兼容随包
    //   保留的旧脚本与其 accounts.json 配置读取。
    [JsonPropertyName("dailyWindow")] public DailyWindowConfig DailyWindow { get; set; } = new();
    [JsonPropertyName("credentialWarnHours")] public double CredentialWarnHours { get; set; } = 48;
    [JsonPropertyName("credentialExpireHours")] public double CredentialExpireHours { get; set; } = 72;

    // 第 2 步（全部执行）用到的调度策略
    [JsonPropertyName("randomizeOrder")] public bool RandomizeOrder { get; set; } = true;
    [JsonPropertyName("gapEnabled")] public bool GapEnabled { get; set; } = true;
    [JsonIgnore] public int EffectiveGapMin => GapEnabled ? GapMinutesMin : 0;
    [JsonIgnore] public int EffectiveGapMax => GapEnabled ? GapMinutesMax : 0;
    [JsonPropertyName("gapMinutesMin")] public int GapMinutesMin { get; set; } = 5;
    [JsonPropertyName("gapMinutesMax")] public int GapMinutesMax { get; set; } = 20;
    // 旧 Run-MultiDaily.ps1 专用上限（新版 WinUI3 主线不生效），保留兼容旧脚本；见上方说明
    [JsonPropertyName("maxAccountsPerDay")] public int MaxAccountsPerDay { get; set; }

    // 自定义账号执行顺序（优先于 randomizeOrder）
    /// <summary>为 true 时按 accountOrder 指定的顺序执行（全部执行 + 定时任务均生效）。</summary>
    [JsonPropertyName("useAccountOrder")] public bool UseAccountOrder { get; set; }

    /// <summary>自定义执行顺序（账号 id 列表）；未列出的账号排在最后。</summary>
    [JsonPropertyName("accountOrder")] public List<string> AccountOrder { get; set; } = new();
}

/// <summary>每日时间窗（accounts.json policy.dailyWindow；旧 PowerShell 编排器 Run-MultiDaily.ps1 专用，新版 WinUI3 不读）。</summary>
public sealed class DailyWindowConfig
{
    [JsonPropertyName("startHour")] public int StartHour { get; set; } = 8;
    [JsonPropertyName("endHour")] public int EndHour { get; set; } = 12;
}

#endregion

#region ── 快照信息 ────────────────────────────────────────────────────────

/// <summary>单个凭证快照的元数据（来自 Get-GenshinCredSnapshotList）。</summary>
public sealed class SnapshotInfo
{
    public string Name { get; set; } = "";
    public string? Uid { get; set; }
    public double AgeHours { get; set; }
    public bool IsExpired { get; set; }
    public int ValueCount { get; set; }
}

#endregion

#region ── 账号状态（列表绑定） ──────────────────────────────────────────────

/// <summary>账号列表里一行的展示状态（INotifyPropertyChanged 供 WPF 绑定）。</summary>
public sealed class AccountStatus : INotifyPropertyChanged
{
    public string Id { get; init; } = "";
    public string Uid { get; init; } = "";
    public string Snapshot { get; init; } = "";

    private string _ageHoursText = "";
    public string AgeHoursText
    {
        get => _ageHoursText;
        set { if (_ageHoursText != value) { _ageHoursText = value; OnPropertyChanged(); } }
    }

    private string _expiredText = "";
    public string ExpiredText
    {
        get => _expiredText;
        set { if (_expiredText != value) { _expiredText = value; OnPropertyChanged(); } }
    }

    private string _statusBrush = "#888888";
    public string StatusBrush
    {
        get => _statusBrush;
        set { if (_statusBrush != value) { _statusBrush = value; OnPropertyChanged(); } }
    }

    private string _lastResult = "";
    public string LastResult
    {
        get => _lastResult;
        set { if (_lastResult != value) { _lastResult = value; OnPropertyChanged(); } }
    }

    private bool _isRunning;
    public bool IsRunning
    {
        get => _isRunning;
        set
        {
            if (_isRunning != value)
            {
                _isRunning = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanRun));
                OnPropertyChanged(nameof(StatusDisplay));
            }
        }
    }

    private string _lastLoginText = "";
    public string LastLoginText
    {
        get => _lastLoginText;
        set { if (_lastLoginText != value) { _lastLoginText = value; OnPropertyChanged(); } }
    }

    private string _lastLoginBrush = "#888888";
    public string LastLoginBrush
    {
        get => _lastLoginBrush;
        set { if (_lastLoginBrush != value) { _lastLoginBrush = value; OnPropertyChanged(); } }
    }

    private bool _canLoginNow = true;
    public bool CanLoginNow
    {
        get => _canLoginNow;
        set { if (_canLoginNow != value) { _canLoginNow = value; OnPropertyChanged(); } }
    }

    /// <summary>是否允许点击「执行」（未在运行且未禁用）。</summary>
    public bool CanRun => !IsRunning;

    /// <summary>单账号按钮在空闲时显示的文案（「一条龙」/「切号」/「切换」），由主界面按开关设置。</summary>
    public static string IdleRunLabel { get; private set; } = "切号";

    /// <summary>主界面在开关变化时调用，设置空闲按钮文案。行刷新由调用方触发。</summary>
    public static void SetIdleRunLabel(string label)
    {
        if (IdleRunLabel == label) return;
        IdleRunLabel = label;
    }

    /// <summary>供主界面遍历时调用：刷新本行的按钮文案。</summary>
    public void RefreshDisplay() => OnPropertyChanged(nameof(StatusDisplay));

    /// <summary>运行中时显示「运行中…」，否则按当前模式显示「一条龙」/「切号」/「切换」。</summary>
    public string StatusDisplay => IsRunning ? "运行中…" : IdleRunLabel;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

#endregion

#region ── 单账号一轮运行报告 ────────────────────────────────────────────────

/// <summary>一个账号跑完一轮的结果报告。</summary>
public sealed class RunReport
{
    public bool LoginExpired { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public bool ExpiryAlertSubmitted { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public bool? FirstExpiry { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public DateTimeOffset? LoggedInAt {get;set;}
    public string? ExitDiagnostic {get;set;}
    public string AccountId { get; set; } = "";
    public string Uid { get; set; } = "";
    public string Result { get; set; } = "pending"; // success / partial / failed / skipped / cancelled
    public string? FailureReason { get; set; }
    public Dictionary<string, double> Stages { get; set; } = new();
    public int RestoreWritten { get; set; }
    public int RestoreChanged { get; set; }
    public bool Renewed { get; set; }
    public int Clicks { get; set; }
    public double ElapsedSec { get; set; }
    public string? FinalStage { get; set; }
    public string? FinalUid { get; set; }

    /// <summary>第 6 步 BetterGI 一条龙的结果（skip-bgi 时为 null）。</summary>
    public BgiResult? BgiResult { get; set; }

    /// <summary>BgiResult 的人读文本："成功 28.5min" / "超时" / "失败：xxx" / "跳过"。</summary>
    public string BgiResultText { get; set; } = "跳过";

    /// <summary>
    /// 本轮「领取每日奖励」的检测结果（只在跑了 BGI 并做了日志判定时非 null；
    /// skipBetterGi / BGI 启动失败 / 仅切换账号时为 null）。
    /// </summary>
    public DailyRewardResult? DailyReward { get; set; }

    /// <summary>
    /// 每日奖励人读文本："已领取" / "未领取" / "报错：xxx" /
    /// "跳过（一条龙未启用「领取每日奖励」）" / "无法确认"；未判定时 "未执行"。
    /// </summary>
    public string DailyRewardText { get; set; } = "未执行";
}

#endregion

#region ── BetterGI 结果 ─────────────────────────────────────────────────────

/// <summary>单账号一轮里第 6 步（BetterGI 一条龙）的执行结果。</summary>
public sealed class BgiResult
{
    internal bool LaunchUnconfirmed {get;set;}
    public string CommissionInfo { get; set; } = "";
    /// <summary>是否成功启动（exe 存在且进程起来、oneDragon 名非空）。</summary>
    public bool Started { get; set; }

    /// <summary>BGI 日志里是否出现了「一条龙和配置组任务结束」。</summary>
    public bool SawFinishedLine { get; set; }

    /// <summary>游戏是否由 BGI 收工动作关闭（游戏进程消失）。</summary>
    public bool GameExitedByBgi { get; set; }

    /// <summary>是否超时（60 分钟仍未完成）。</summary>
    public bool TimedOut { get; set; }

    /// <summary>从启动到完成/超时的分钟数（保留 1 位小数）。</summary>
    public double Minutes { get; set; }

    /// <summary>结束时 BetterGI 进程是否仍在运行。</summary>
    public bool BgiStillRunningAfter { get; set; }

    /// <summary>启动失败原因（exe 不存在 / 进程没起来等）。</summary>
    public string? Failure { get; set; }

    /// <summary>
    /// 本次一条龙里「领取每日奖励」的检测结果（只扫描本次运行的增量日志）。
    /// 未启动成功（Started=false）时为 null——BGI 没跑，不做判定。
    /// </summary>
    public DailyRewardResult? DailyReward { get; set; }
}

#endregion

#region ── 日志事件 ─────────────────────────────────────────────────────────

/// <summary>编排器发出的一条日志（也用于 UI 追加与文件双写）。</summary>
public sealed class LogEvent
{
    public DateTime Time { get; set; } = DateTime.Now;
    public string Level { get; set; } = "INFO"; // INFO/WARN/ERROR/STEP/OK/FAIL/BGI
    public string Message { get; set; } = "";
    public string? AccountId { get; set; }

    public LogEvent() { }

    public LogEvent(string level, string message, string? accountId = null)
    {
        Level = level;
        Message = message;
        AccountId = accountId;
    }
}

#endregion
