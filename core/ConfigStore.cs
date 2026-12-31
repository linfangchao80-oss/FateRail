using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace GenshinMulti;

public sealed class ConfigConflictException : InvalidOperationException
{
    public ConfigConflictException(string message) : base(message) { }
    public ConfigConflictException(string message, Exception inner) : base(message, inner) { }
}

public static class ConfigRevision
{
    private static string Sha256Hex(string payload) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));

    public static string ComputeAutomation(Automation a)
    {
        ArgumentNullException.ThrowIfNull(a);
        var json = JsonSerializer.Serialize(new
        {
            a.Retries,
            a.Timeout,
            a.Retain,
            a.After,
            a.Theme,
            a.CatchUp,
            a.Applied,
            a.Makeup,
            a.Start,
            a.Alert,
            a.Summary,
            a.Details,
            a.PerGame,
            a.Direct,
            Prefix = a.Prefix ?? "",
            AccountTimeouts = (a.AccountTimeouts ?? new())
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => new { kv.Key, kv.Value })
                .ToList(),
            Order = a.Order ?? new(),
            Excluded = a.Excluded ?? new(),
            Slots = (a.Slots ?? new())
                .Select(x => x is null ? null : new { x.Time, x.Mode })
                .ToList(),
        });
        return Sha256Hex(json);
    }

    public static string ComputeSettings(AppSettings s)
    {
        ArgumentNullException.ThrowIfNull(s);
        var schedule = s.Schedule ?? new ScheduleSettings();
        var qq = s.QqNotify ?? new QqNotifySettings();
        var categories = qq.Categories ?? new QqNotifyCategorySettings();
        var json = JsonSerializer.Serialize(new
        {
            Schedule = new
            {
                schedule.Enabled,
                schedule.WindowStart,
                schedule.WindowEnd,
                schedule.RunBgi,
                schedule.RailOnly,
                schedule.BothGames,
                schedule.RailFirst,
                schedule.FixedTime,
                RailUids = schedule.RailUids ?? Array.Empty<string>(),
                AccountIds = schedule.AccountIds,
            },
            QqNotify = new
            {
                qq.Enabled,
                AppId = qq.AppId ?? "",
                GroupOpenId = qq.GroupOpenId ?? "",
                BaseUrl = qq.BaseUrl ?? "",
                TokenUrl = qq.TokenUrl ?? "",
                qq.ShowAccountNotes,
                Categories = new
                {
                    categories.QueueStart,
                    categories.SingleAccountSuccess,
                    categories.FailureAlert,
                    categories.PerGameReport,
                    categories.DualQueueSummary,
                    categories.ManualStopAndSkip,
                },
            },
            StarRailExe = s.StarRailExe ?? "",
            GenshinLaunchArgs = s.GenshinLaunchArgs ?? "",
        });
        return Sha256Hex(json);
    }

    public static string ComputeCombined(Automation a, AppSettings s) =>
        Sha256Hex($"A={ComputeAutomation(a)}|S={ComputeSettings(s)}");
}

public static class ConfigStore
{
    private static readonly JsonSerializerOptions AutomationWriteOptions = new();
    private static readonly int[] IoRetryDelaysMs = [20, 40, 60];

    public static string UpdateAutomationChecked(string root, string expectedRevision, Action<Automation> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        var path = Path.Combine(root, "automation.json");
        var newRevision = "";
        JsonFile.Update(path, () =>
        {
            var latest = Automation.Load(root);
            if (!string.Equals(ConfigRevision.ComputeAutomation(latest), expectedRevision, StringComparison.Ordinal))
                throw new ConfigConflictException("自动化设置已在其他位置（如网页端）更新，请刷新后再保存。");
            mutate(latest);
            Automation.ValidateOrThrow(latest);
            JsonFile.Write(path, latest, AutomationWriteOptions);
            newRevision = ConfigRevision.ComputeAutomation(latest);
        });
        return newRevision;
    }

    public static string UpdateSettingsChecked(string root, string expectedRevision, Action<AppSettings> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        var path = AppSettingsService.SettingsPath(root);
        var newRevision = "";
        JsonFile.Update(path, () =>
        {
            var latest = AppSettingsService.LoadStrict(root);
            if (!string.Equals(ConfigRevision.ComputeSettings(latest), expectedRevision, StringComparison.Ordinal))
                throw new ConfigConflictException("桌面设置已在其他位置（如网页端）更新，请刷新后再保存。");
            mutate(latest);
            AppSettingsService.WriteNormalized(root, latest);
            newRevision = ConfigRevision.ComputeSettings(latest);
        });
        return newRevision;
    }

    public static string UpdateBothChecked(string root, string expectedCombinedRevision, Action<Automation, AppSettings> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        var settingsPath = AppSettingsService.SettingsPath(root);
        var autoPath = Path.Combine(root, "automation.json");
        var newRevision = "";
        JsonFile.Update(settingsPath, () =>
        {
            JsonFile.Update(autoPath, () =>
            {
                var settings = AppSettingsService.LoadStrict(root);
                var auto = Automation.Load(root);
                if (!string.Equals(ConfigRevision.ComputeCombined(auto, settings), expectedCombinedRevision, StringComparison.Ordinal))
                    throw new ConfigConflictException("设置已在其他位置（如网页端）更新，请刷新后再保存。");

                bool hadSettings = File.Exists(settingsPath);
                byte[] oldSettingsBytes = hadSettings ? ReadBytesWithRetry(settingsPath) : Array.Empty<byte>();
                mutate(auto, settings);
                Automation.ValidateOrThrow(auto);
                AppSettingsService.Normalize(settings);
                AppSettingsService.WriteNormalized(root, settings);
                try
                {
                    JsonFile.Write(autoPath, auto, AutomationWriteOptions);
                }
                catch
                {
                    try { RollbackSettings(settingsPath, hadSettings, oldSettingsBytes); }
                    catch { }
                    throw;
                }
                newRevision = ConfigRevision.ComputeCombined(auto, settings);
            });
        });
        return newRevision;
    }

    private static void WithIoRetry(Action action)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt < IoRetryDelaysMs.Length)
            {
                Thread.Sleep(IoRetryDelaysMs[attempt]);
            }
        }
    }

    private static byte[] ReadBytesWithRetry(string path)
    {
        byte[]? bytes = null;
        WithIoRetry(() =>
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            bytes = buffer.ToArray();
        });
        return bytes!;
    }

    private static void RollbackSettings(string settingsPath, bool hadSettings, byte[] oldSettingsBytes)
    {
        if (!hadSettings)
        {
            WithIoRetry(() =>
            {
                if (File.Exists(settingsPath)) File.Delete(settingsPath);
            });
            return;
        }

        settingsPath = Path.GetFullPath(settingsPath);
        var dir = Path.GetDirectoryName(settingsPath)!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, Path.GetFileName(settingsPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            WithIoRetry(() => File.WriteAllBytes(tmp, oldSettingsBytes));
            WithIoRetry(() => File.Move(tmp, settingsPath, overwrite: true));
        }
        finally
        {
            try
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
            catch { }
        }
    }
}

