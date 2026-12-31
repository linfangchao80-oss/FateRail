using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace GenshinMulti;

/// <summary>
/// 保存每个账号最近一次成功登录的时间和可配置的间隔检查策略。
/// 时间统一用 <see cref="DateTimeOffset"/>（本地时区 +08:00），JSON 用 ISO 8601。
/// </summary>
public sealed class LoginHistory
{
    public int Version { get; set; } = 1;

    /// <summary>兼容旧版，缺少此字段时仍启用同账号登录间隔。</summary>
    public bool IntervalEnabled { get; set; } = true;

    /// <summary>两次登录的最小间隔（小时）。</summary>
    public double MinIntervalHours { get; set; } = 16;

    /// <summary>key = accountId。</summary>
    public Dictionary<string, LastLogin> LastLogin { get; set; } = new();
}

public sealed class LastLogin
{
    public DateTimeOffset LoginAt { get; set; }

    /// <summary>"gui" / "cli" / "scheduled" / "backfill"。</summary>
    public string? Source { get; set; }
}

/// <summary>
/// 登录历史的读写与判定（唯一入口）。写盘走「先写临时文件再 File.Move 覆盖」的原子写。
/// </summary>
public static class LoginHistoryService
{
    public const string FileName = "login-history.json";

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
    };

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>&lt;root&gt;\out\login-history.json。</summary>
    public static string Path(string projectRoot)
        => System.IO.Path.Combine(projectRoot, "out", FileName);

    /// <summary>
    /// 读登录历史。文件不存在返回新对象（MinIntervalHours=16）；
    /// 解析失败也返回新对象（并把错误记到 <paramref name="error"/>，由调用方打 WARN）。
    /// </summary>
    public static LoginHistory Load(string projectRoot) => Load(projectRoot, out _);

    public static LoginHistory Load(string projectRoot, out string? error)
        => LoadCore(projectRoot, out error, tolerateReadFailure: true);

    private static LoginHistory LoadCore(string projectRoot, out string? error, bool tolerateReadFailure)
    {
        error = null;
        var history = new LoginHistory();

        try
        {
            var path = Path(projectRoot);
            string json;
            try { json = JsonFile.Read(path); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return history;
            }
            if (string.IsNullOrWhiteSpace(json))
            {
                history.MinIntervalHours = 16;
                error = $"login-history.json 为空，已用默认值：{path}";
                return history;
            }

            LoginHistory? loaded;
            try
            {
                loaded = JsonSerializer.Deserialize<LoginHistory>(json, ReadOptions);
            }
            catch (JsonException ex)
            {
                history.MinIntervalHours = 16;
                error = $"login-history.json 解析失败，已用默认值：{ex.Message}";
                return history;
            }

            if (loaded is null)
            {
                history.MinIntervalHours = 16;
                error = "login-history.json 反序列化为空，已用默认值";
                return history;
            }

            history.Version = loaded.Version;
            history.IntervalEnabled = loaded.IntervalEnabled;
            history.MinIntervalHours = loaded.MinIntervalHours > 0 ? loaded.MinIntervalHours : 16;
            history.LastLogin = loaded.LastLogin ?? new Dictionary<string, LastLogin>();
            return history;
        }
        catch (Exception ex) when (tolerateReadFailure)
        {
            history.MinIntervalHours = 16;
            error = $"读 login-history.json 失败，已用默认值：{ex.Message}";
            return history;
        }
    }

    /// <summary>写登录历史（UTF-8 无 BOM、缩进、原子写：先写临时文件再 File.Move 覆盖）。</summary>
    public static void Save(string projectRoot, LoginHistory history)
    {
        var path = Path(projectRoot);
        var dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        JsonFile.Write(path, history, WriteOptions);
    }

    // 开关和小时数独立保存。锁内重读，避免覆盖同时写入的登录记录。
    internal static LoginHistory SetInterval(string root, bool? enabled = null, double? hours = null)
    {
        if (hours is double value && (!double.IsFinite(value) || value is < 1 or > 48))
            throw new ArgumentOutOfRangeException(nameof(hours));
        LoginHistory? saved = null;
        JsonFile.Update(Path(root), () =>
        {
            var history = LoadCore(root, out var error, tolerateReadFailure: false);
            if (error != null) throw new InvalidDataException(error);
            if (enabled.HasValue) history.IntervalEnabled = enabled.Value;
            if (hours.HasValue) history.MinIntervalHours = hours.Value;
            Save(root, history);
            saved = history;
        });
        return saved!;
    }

    /// <summary>记录一次成功登录并立刻落盘。</summary>
    public static void RecordLogin(string projectRoot, string accountId, DateTimeOffset at, string source)
    {
        JsonFile.Update(Path(projectRoot), () =>
        {
            var history = LoadCore(projectRoot, out var error, tolerateReadFailure: false);
            if (error != null)
            {
                // 仅在内容损坏时备份并恢复，读取异常直接向上传递。
                var path = Path(projectRoot);
                File.Copy(path, $"{path}.bak-{Guid.NewGuid():N}");
            }
            if (history.LastLogin.TryGetValue(accountId, out var last) && last?.LoginAt >= at) return;
            history.LastLogin[accountId] = new LastLogin { LoginAt = at, Source = source };
            Save(projectRoot, history);
        });
    }

    /// <summary>
    /// 判定某个账号此刻能否登录。
    /// </summary>
    /// <returns>
    /// Ok=true 表示可登录（从未登录过，或间隔已满）；Ok=false 表示间隔不足。
    /// HoursSince：距上次登录的小时数（从未登录过为 -1）。
    /// </returns>
    public static (bool Ok, double HoursSince, DateTimeOffset? LastAt, DateTimeOffset? EarliestNext, string Message)
        Check(LoginHistory history, string accountId, DateTimeOffset now)
    {
        if (history.LastLogin is null || !history.LastLogin.TryGetValue(accountId, out var last) || last is null)
        {
            return (true, -1, null, null, "");
        }

        var lastAt = last.LoginAt;
        var hours = (now - lastAt).TotalHours;
        if (!history.IntervalEnabled) return (true, hours, lastAt, null, "");
        var min = history.MinIntervalHours;
        var earliestNext = lastAt.AddHours(min);

        if (hours >= min)
        {
            return (true, hours, lastAt, earliestNext, "");
        }

        var remain = min - hours;
        var msg =
            $"上次登录 {lastAt:MM-dd HH:mm}，距今 {hours:F1}h，最早可登录 {earliestNext:MM-dd HH:mm}（还差 {remain:F1}h）";
        return (false, hours, lastAt, earliestNext, msg);
    }
}


