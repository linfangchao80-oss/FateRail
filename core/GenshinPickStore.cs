using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace GenshinMulti;

/// <summary>原神账号勾选清单（out\full-run-ui\selected-ids.json）的读取、原子保存与改名迁移。</summary>
public static class GenshinPickStore
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static string GetPath(string projectRoot)
        => Path.Combine(projectRoot, "out", "full-run-ui", "selected-ids.json");

    public static HashSet<string>? TryLoad(string projectRoot, Action<string>? onWarning = null)
    {
        var path = GetPath(projectRoot);
        if (!File.Exists(path)) return null;
        try
        {
            var raw = JsonFile.Read(path);
            if (string.IsNullOrWhiteSpace(raw))
            {
                onWarning?.Invoke($"原神账号勾选记录为空，已按未选中处理：{path}");
                return new HashSet<string>(StringComparer.Ordinal);
            }
            var list = JsonSerializer.Deserialize<List<string>>(raw);
            if (list is null)
            {
                onWarning?.Invoke($"原神账号勾选记录解析为空，已按未选中处理：{path}");
                return new HashSet<string>(StringComparer.Ordinal);
            }
            return new HashSet<string>(list.Where(x => !string.IsNullOrWhiteSpace(x)), StringComparer.Ordinal);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            onWarning?.Invoke($"读取原神账号勾选记录失败（已按未选中处理）：{ex.Message}");
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }

    public static void SaveAtomic(string projectRoot, IEnumerable<string> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var path = Path.GetFullPath(GetPath(projectRoot));
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        var clean = ids
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();
        var json = JsonSerializer.Serialize(clean);
        var tmp = Path.Combine(dir, $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tmp, json, Utf8NoBom);
            File.Move(tmp, path, overwrite: true);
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

    public static HashSet<string> ResolveEffectivePicks(HashSet<string>? stored, IReadOnlyList<AccountConfig> accounts)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        var enabledIds = accounts
            .Where(a => a is not null && a.Enabled && !string.IsNullOrWhiteSpace(a.Id))
            .Select(a => a.Id);

        if (stored is null)
            return new HashSet<string>(enabledIds, StringComparer.Ordinal);

        return new HashSet<string>(enabledIds.Where(stored.Contains), StringComparer.Ordinal);
    }

    public static void MigrateRenamedId(string projectRoot, string oldId, string newId)
    {
        if (string.IsNullOrEmpty(oldId) || string.IsNullOrEmpty(newId) || string.Equals(oldId, newId, StringComparison.Ordinal))
            return;
        var path = GetPath(projectRoot);
        if (!File.Exists(path)) return;
        JsonFile.Update(path, () =>
        {
            var stored = TryLoad(projectRoot);
            if (stored is null || !stored.Remove(oldId)) return;
            stored.Add(newId);
            SaveAtomic(projectRoot, stored);
        });
    }
}