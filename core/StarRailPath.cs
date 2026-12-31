using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace GenshinMulti;

/// <summary>崩坏：星穹铁道主程序（StarRail.exe）路径规范化、校验、探测与保存。</summary>
public static class StarRailPath
{
    public static string NormalizeInput(string? input)
    {
        var path = (input ?? "").Trim().Trim('"').Trim();
        if (path.Length == 0) return "";
        if (Directory.Exists(path))
            path = Path.Combine(path, "StarRail.exe");
        if (Path.IsPathFullyQualified(path))
        {
            try { return Path.GetFullPath(path); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        return path;
    }

    public static string? Error(string? path, bool allowEmpty = true)
    {
        var clean = (path ?? "").Trim();
        if (clean.Length == 0)
            return allowEmpty ? null : "请先选择 StarRail.exe 路径。";
        if (!Path.IsPathFullyQualified(clean))
            return "星铁程序路径必须是完整绝对路径，请选择 StarRail.exe。";
        if (!string.Equals(Path.GetFileName(clean), "StarRail.exe", StringComparison.OrdinalIgnoreCase))
            return "文件名必须是 StarRail.exe，请重新选择崩坏：星穹铁道主程序。";
        if (!File.Exists(clean))
            return "所选 StarRail.exe 文件不存在，请检查路径后重试。";
        return null;
    }

    public static string Require(string? path, bool allowEmpty = false)
    {
        var normalized = NormalizeInput(path);
        if (Error(normalized, allowEmpty) is string error)
            throw new InvalidOperationException(error);
        return normalized;
    }

    public static string? Detect(string? saved)
    {
        if (!string.IsNullOrWhiteSpace(saved) && Error(saved, allowEmpty: false) == null)
            return NormalizeInput(saved);

        foreach (var process in Process.GetProcessesByName("StarRail"))
        {
            using (process)
            {
                try
                {
                    var exe = process.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(exe) && Error(exe, allowEmpty: false) == null)
                        return NormalizeInput(exe);
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
            }
        }

        string[] parents = { "", "游戏", "Games", "Program Files", "Program Files (x86)" };
        string[] subs =
        {
            "Star Rail Game",
            "Star Rail Games",
            @"Star Rail\Game",
            @"Star Rail\Games",
            @"miHoYo Launcher\games\Star Rail Game",
            @"HoYoPlay\games\Star Rail Game",
            @"崩坏：星穹铁道\Game",
            @"崩坏：星穹铁道\Games",
            "StarRail",
        };

        foreach (var d in DriveInfo.GetDrives())
        {
            if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
            foreach (var parent in parents)
            foreach (var sub in subs)
            {
                var exe = Path.Combine(d.Name, parent, sub, "StarRail.exe");
                if (File.Exists(exe)) return Path.GetFullPath(exe);
            }
        }
        return null;
    }

    public static AppSettings Save(string projectRoot, string? input, string? expectedRevision = null)
    {
        var normalized = NormalizeInput(input);
        if (normalized.Length > 0)
            Require(normalized, allowEmpty: false);

        if (!string.IsNullOrEmpty(expectedRevision))
        {
            AppSettings? updated = null;
            ConfigStore.UpdateSettingsChecked(projectRoot, expectedRevision, s =>
            {
                s.StarRailExe = normalized;
                updated = s;
            });
            return updated ?? AppSettingsService.LoadStrict(projectRoot);
        }

        return AppSettingsService.UpdateStrict(projectRoot, s => s.StarRailExe = normalized);
    }
}