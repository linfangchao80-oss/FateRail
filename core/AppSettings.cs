using System.Linq;
using System;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace GenshinMulti;

public enum ConfigLoadStatus { Ok, Missing, Locked, Corrupted, Error }
public sealed record ConfigLoadResult<T>(T Value, ConfigLoadStatus Status, string? Error, string FilePath);

/// <summary>
/// app-settings.json 顶层。文件放在「工程根」（与 accounts.json 同级），
/// 只存 GUI 自身的偏好（托盘提示是否看过、定时设置），与 accounts.json 完全解耦，
/// 不碰任何账号 / BetterGI 配置。
/// </summary>
public sealed class AppSettings
{
    /// <summary>托盘「已最小化到托盘」气泡是否已经提示过一次。</summary>
    public bool TrayHintShown { get; set; }

    /// <summary>定时任务设置。</summary>
    public ScheduleSettings Schedule { get; set; } = new();

    /// <summary>QQ 官方机器人通知设置（跑完自动化后推送结果）。</summary>
    public QqNotifySettings QqNotify { get; set; } = new();

    /// <summary>可选：崩坏：星穹铁道可执行文件路径（StarRail.exe），为空时由脚本按环境变量/默认路径兜底。</summary>
    public string StarRailExe { get; set; } = "";

    /// <summary>可选：拉起原神（YuanShen.exe）时附加的全局统一命令行参数，为空按默认方式启动。</summary>
    public string GenshinLaunchArgs { get; set; } = "";

    [System.Text.Json.Serialization.JsonIgnore]
    internal bool LoadedFromFallback { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal ConfigLoadStatus LoadStatus { get; set; } = ConfigLoadStatus.Ok;

    [System.Text.Json.Serialization.JsonIgnore]
    internal string? LoadError { get; set; }

    public AppSettings Clone() => new()
    {
        TrayHintShown = TrayHintShown,
        Schedule = Schedule.Clone(),
        QqNotify = QqNotify.Clone(),
        StarRailExe = StarRailExe,
        GenshinLaunchArgs = GenshinLaunchArgs,
        LoadedFromFallback = LoadedFromFallback,
        LoadStatus = LoadStatus,
        LoadError = LoadError,
    };
}

/// <summary>定时星铁账号选择按当前启用状态归类的结果。</summary>
public sealed record RailChoiceResolution(
    IReadOnlyList<string> SelectedUids,
    IReadOnlyList<string> DisabledUids,
    IReadOnlyList<string> MissingUids);

/// <summary>定时设置：计划任务每天在 WindowStart 拉起程序，程序在 [WindowStart, WindowEnd] 内随机选一时刻跑一次。</summary>
public sealed class ScheduleSettings
{
    public bool Enabled { get; set; }
    /// <summary>随机触发时段起点 "HH:mm"（计划任务在此刻拉起程序）。默认 11:30。</summary>
    public string WindowStart { get; set; } = "11:30";
    /// <summary>随机触发时段终点 "HH:mm"（程序拉起后在此时段内随机延迟后开跑）。默认 12:30。</summary>
    public string WindowEnd { get; set; } = "12:30";
    public bool RunBgi { get; set; } = true;
    public bool RailOnly { get; set; }
    public string OrderLabel() => RailOnly ? "仅崩坏：星穹铁道" : !BothGames ? "仅原神" : RailFirst ? "星铁 → 原神" : "原神 → 星铁";
    public bool BothGames { get; set; }
    public bool RailFirst { get; set; }
    public bool FixedTime { get; set; }
    public string[] RailUids { get; set; } = Array.Empty<string>();

    // null 仅用于旧版配置，显式空数组绝不能回退为全部账号。
    public string[]? AccountIds { get; set; }

    public readonly record struct AccountSelection(
        AccountConfig[] Selected,
        string[] DisabledIds,
        string[] MissingIds,
        bool HasDuplicates,
        string[] UnlistedEnabledIds);

    public AccountSelection ResolveAccounts(AppConfig config)
    {
        if (AccountIds is null)
        {
            return new AccountSelection(
                config.Accounts.Where(a => a.Enabled).ToArray(),
                Array.Empty<string>(),
                Array.Empty<string>(),
                false,
                Array.Empty<string>());
        }

        var byId = new Dictionary<string, AccountConfig>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in config.Accounts)
        {
            if (!string.IsNullOrEmpty(a.Id) && !byId.ContainsKey(a.Id))
                byId[a.Id] = a;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var disabled = new List<string>();
        var missing = new List<string>();
        var hasDuplicates = false;

        foreach (var rawId in AccountIds)
        {
            var id = rawId ?? "";
            if (!seen.Add(id))
            {
                hasDuplicates = true;
                continue;
            }

            if (byId.TryGetValue(id, out var acct))
            {
                if (!acct.Enabled)
                    disabled.Add(acct.Id);
            }
            else
            {
                missing.Add(id);
            }
        }

        var selected = config.Accounts.Where(a => a.Enabled && seen.Contains(a.Id)).ToArray();
        var unlistedEnabled = config.Accounts.Where(a => a.Enabled && !seen.Contains(a.Id)).Select(a => a.Id).ToArray();
        return new AccountSelection(selected, disabled.ToArray(), missing.ToArray(), hasDuplicates, unlistedEnabled);
    }

    public RailChoiceResolution ResolveRailAccounts(IReadOnlyDictionary<string, bool> railEnabledByUid)
    {
        ArgumentNullException.ThrowIfNull(railEnabledByUid);
        var selected = new List<string>();
        var disabled = new List<string>();
        var missing = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (RailUids is null)
            return new RailChoiceResolution(selected, disabled, missing);

        foreach (var raw in RailUids)
        {
            var uid = (raw ?? "").Trim();
            if (uid.Length == 0 || !seen.Add(uid))
                continue;

            if (railEnabledByUid.TryGetValue(uid, out var enabled))
            {
                if (enabled) selected.Add(uid);
                else disabled.Add(uid);
            }
            else
            {
                missing.Add(uid);
            }
        }
        return new RailChoiceResolution(selected, disabled, missing);
    }

    public AccountConfig[] SelectAccounts(AppConfig config)
    {
        var ids = AccountIds?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return config.Accounts.Where(a => a.Enabled && (ids == null || ids.Contains(a.Id))).ToArray();
    }

    public ScheduleSettings Clone() => new()
    {
        Enabled = Enabled,
        WindowStart = WindowStart,
        WindowEnd = WindowEnd,
        RunBgi = RunBgi,
        RailOnly = RailOnly, BothGames = BothGames, RailFirst = RailFirst, FixedTime = FixedTime,
        RailUids = RailUids?.ToArray() ?? Array.Empty<string>(),
        AccountIds = AccountIds?.ToArray(),
    };
}

/// <summary>
/// app-settings.json 的读写入口。宽松读取返回「默认值 + 错误信息」，
/// 避免 GUI 因坏文件无法启动；严格读取和写入防护会抛出异常，保留原文件。
/// </summary>
public static class AppSettingsService
{
    public const string FileName = "app-settings.json";

    private const string DefaultStart = "11:30";
    private const string DefaultEnd = "12:30";

    internal static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
    };

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>&lt;工程根&gt;\app-settings.json。</summary>
    public static string SettingsPath(string projectRoot) => Path.Combine(projectRoot, FileName);

    public static AppSettings Load(string projectRoot) => Load(projectRoot, out _);

    /// <summary>读设置；文件缺失 / 损坏 / 字段非法都回落到默认值，并在 <paramref name="error"/> 里说明。</summary>
    public static AppSettings Load(string projectRoot, out string? error)
    {
        var res = LoadForRead(projectRoot);
        error = res.Error;
        return res.Value;
    }

    public static ConfigLoadResult<AppSettings> LoadForRead(string projectRoot)
    {
        var settings = new AppSettings();
        var path = "";

        try
        {
            path = SettingsPath(projectRoot);
            var json = JsonFile.Read(path);
            if (string.IsNullOrWhiteSpace(json))
            {
                Normalize(settings);
                var msg = $"app-settings.json 为空，已用默认值，原文件已保留：{path}";
                settings.LoadedFromFallback = true;
                settings.LoadStatus = ConfigLoadStatus.Corrupted;
                settings.LoadError = msg;
                return new ConfigLoadResult<AppSettings>(settings, ConfigLoadStatus.Corrupted, msg, path);
            }

            var loaded = JsonSerializer.Deserialize<AppSettings>(json, ReadOptions);
            if (loaded is null)
            {
                Normalize(settings);
                var msg = "app-settings.json 反序列化为空，已用默认值，原文件已保留。";
                settings.LoadedFromFallback = true;
                settings.LoadStatus = ConfigLoadStatus.Corrupted;
                settings.LoadError = msg;
                return new ConfigLoadResult<AppSettings>(settings, ConfigLoadStatus.Corrupted, msg, path);
            }

            settings.TrayHintShown = loaded.TrayHintShown;
            settings.Schedule = loaded.Schedule ?? new ScheduleSettings();
            settings.QqNotify = loaded.QqNotify ?? new QqNotifySettings();
            settings.StarRailExe = loaded.StarRailExe ?? "";
            settings.GenshinLaunchArgs = loaded.GenshinLaunchArgs ?? "";
            Normalize(settings);
            settings.LoadedFromFallback = false;
            settings.LoadStatus = ConfigLoadStatus.Ok;
            settings.LoadError = null;
            return new ConfigLoadResult<AppSettings>(settings, ConfigLoadStatus.Ok, null, path);
        }
        catch (FileNotFoundException)
        {
            Normalize(settings);
            settings.LoadedFromFallback = false;
            settings.LoadStatus = ConfigLoadStatus.Missing;
            settings.LoadError = null;
            return new ConfigLoadResult<AppSettings>(settings, ConfigLoadStatus.Missing, null, path);
        }
        catch (DirectoryNotFoundException)
        {
            Normalize(settings);
            settings.LoadedFromFallback = false;
            settings.LoadStatus = ConfigLoadStatus.Missing;
            settings.LoadError = null;
            return new ConfigLoadResult<AppSettings>(settings, ConfigLoadStatus.Missing, null, path);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            var msg = $"读取 app-settings.json 失败，文件可能已被锁定或无访问权限，已用默认值，原文件已保留：{ex.Message}";
            Normalize(settings);
            settings.LoadedFromFallback = true;
            settings.LoadStatus = ConfigLoadStatus.Locked;
            settings.LoadError = msg;
            return new ConfigLoadResult<AppSettings>(settings, ConfigLoadStatus.Locked, msg, path);
        }
        catch (JsonException ex)
        {
            var msg = $"app-settings.json 解析失败，已用默认值，原文件已保留：{ex.Message}";
            Normalize(settings);
            settings.LoadedFromFallback = true;
            settings.LoadStatus = ConfigLoadStatus.Corrupted;
            settings.LoadError = msg;
            return new ConfigLoadResult<AppSettings>(settings, ConfigLoadStatus.Corrupted, msg, path);
        }
        catch (Exception ex)
        {
            var msg = $"读取 app-settings.json 时发生错误，已用默认值，原文件已保留：{ex.Message}";
            Normalize(settings);
            settings.LoadedFromFallback = true;
            settings.LoadStatus = ConfigLoadStatus.Error;
            settings.LoadError = msg;
            return new ConfigLoadResult<AppSettings>(settings, ConfigLoadStatus.Error, msg, path);
        }
    }

    public static AppSettings LoadStrict(string projectRoot)
    {
        var res = LoadForRead(projectRoot);
        switch (res.Status)
        {
            case ConfigLoadStatus.Ok:
            case ConfigLoadStatus.Missing:
                return res.Value;
            case ConfigLoadStatus.Locked:
                throw new IOException(res.Error);
            case ConfigLoadStatus.Corrupted:
                throw new InvalidDataException(res.Error);
            case ConfigLoadStatus.Error:
                throw new InvalidOperationException(res.Error);
            default:
                throw new InvalidOperationException(res.Error);
        }
    }

    /// <summary>把非法/缺失的字段补成默认值。</summary>
    internal static void Normalize(AppSettings settings)
    {
        settings.StarRailExe = (settings.StarRailExe ?? "").Trim();
        settings.GenshinLaunchArgs = (settings.GenshinLaunchArgs ?? "").Trim();
        settings.QqNotify ??= new QqNotifySettings();
        settings.QqNotify.Categories ??= new QqNotifyCategorySettings();
        if (settings.Schedule is null) settings.Schedule = new ScheduleSettings();
        var s = settings.Schedule;

        if (!TryParseTime(s.WindowStart, out var start)) { s.WindowStart = DefaultStart; start = TimeSpan.FromMinutes(11 * 60 + 30); }
        if (!TryParseTime(s.WindowEnd, out var end)) { s.WindowEnd = DefaultEnd; end = TimeSpan.FromMinutes(12 * 60 + 30); }
        s.RailUids ??= Array.Empty<string>();
        if (!s.FixedTime && end <= start) { s.WindowStart = DefaultStart; s.WindowEnd = DefaultEnd; }

        s.WindowStart = TimeText(ParseTime(s.WindowStart));
        s.WindowEnd = TimeText(ParseTime(s.WindowEnd));
    }

    internal static void WriteNormalized(string projectRoot, AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var path = SettingsPath(projectRoot);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        Normalize(settings);
        JsonFile.Write(path, settings, WriteOptions);
        settings.LoadedFromFallback = false;
        settings.LoadStatus = ConfigLoadStatus.Ok;
        settings.LoadError = null;
    }

    public static AppSettings UpdateStrict(string projectRoot, Action<AppSettings> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        var path = SettingsPath(projectRoot);
        AppSettings? result = null;

        JsonFile.Update(path, () =>
        {
            var current = LoadStrict(projectRoot);
            mutate(current);
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            Normalize(current);
            JsonFile.Write(path, current, WriteOptions);
            current.LoadedFromFallback = false;
            current.LoadStatus = ConfigLoadStatus.Ok;
            current.LoadError = null;
            result = current;
        });

        return result!;
    }

    /// <summary>写设置（UTF-8 无 BOM、缩进 2 空格）。目录不存在时自动创建；拒绝覆盖读取失败或磁盘基线异常的文件。</summary>
    public static void Save(string projectRoot, AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var path = SettingsPath(projectRoot);

        JsonFile.Update(path, () =>
        {
            if (settings.LoadedFromFallback)
                throw new InvalidOperationException($"拒绝写入 app-settings.json：当前对象来自读取失败回退（{settings.LoadError}），原文件已保留。");

            _ = LoadStrict(projectRoot);

            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            Normalize(settings);
            JsonFile.Write(path, settings, WriteOptions);
            settings.LoadedFromFallback = false;
            settings.LoadStatus = ConfigLoadStatus.Ok;
            settings.LoadError = null;
        });
    }

    /// <summary>解析 HH:mm（容错 H:mm / HHmm）。</summary>
    public static bool TryParseTime(string? text, out TimeSpan value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var t = text.Trim();
        string[] formats = { "HH:mm", "H:mm", "HHmm", "Hmm" };
        if (DateTime.TryParseExact(t, formats, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var dt))
        {
            value = dt.TimeOfDay;
            return true;
        }

        return false;
    }

    /// <summary>同 TryParseTime，但失败时抛（内部用，调用前已校验过）。</summary>
    public static TimeSpan ParseTime(string? text)
    {
        if (TryParseTime(text, out var v)) return v;
        throw new FormatException($"时间格式非法：{text}（要求 HH:mm）");
    }

    /// <summary>TimeSpan → HH:mm。</summary>
    public static string TimeText(TimeSpan value)
        => $"{(int)value.TotalHours:00}:{value.Minutes:00}";

    /// <summary>校验定时设置：时间格式 + 时段起点 &lt; 终点。返回 (ok, 错误说明)。</summary>
    public static (bool Ok, string? Error) Validate(ScheduleSettings settings)
    {
        if (!TryParseTime(settings.WindowStart, out var start))
            return (false, $"时段起点「{settings.WindowStart}」格式非法，应为 HH:mm（例如 11:30）");

        if (!TryParseTime(settings.WindowEnd, out var end))
            return (false, $"时段终点「{settings.WindowEnd}」格式非法，应为 HH:mm（例如 12:30）");

        if (!settings.FixedTime && start >= end)
            return (false, $"时段起点 {TimeText(start)} 必须早于时段终点 {TimeText(end)}");

        return (true, null);
    }

    /// <summary>下一个窗口开始时刻（今天已过则明天），供状态文本显示。</summary>
    public static DateTime NextWindowStart(ScheduleSettings settings, DateTime now)
    {
        var start = ParseTime(settings.WindowStart);
        var today = now.Date + start;
        return now < today ? today : today.AddDays(1);
    }

    /// <summary>计算今天的窗口区间。</summary>
    public static (DateTime Start, DateTime End) TodayWindow(ScheduleSettings settings, DateTime now)
    {
        var start = now.Date + ParseTime(settings.WindowStart);
        var end = now.Date + ParseTime(settings.WindowEnd);
        return (start, end);
    }
}

