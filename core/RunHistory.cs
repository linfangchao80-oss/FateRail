using System.Text.Json;

namespace GenshinMulti;

/// <summary>按运行目录时间倒序查找。读到每个账号的有效结果后就停止。</summary>
internal static class RunHistory
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    internal static (BatchReport? Batch, RunReport? Single) ReadSummary(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(JsonFile.Read(path), new JsonDocumentOptions
            {
                AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip
            });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return default;
            foreach (var property in root.EnumerateObject())
            {
                if (property.Name.Equals("reports", StringComparison.OrdinalIgnoreCase))
                {
                    var batch = root.Deserialize<BatchReport>(Options);
                    if (batch?.Reports != null && batch.Reports.All(r => r != null))
                        return (batch, null);
                }
                else if (property.Name.Equals("accountId", StringComparison.OrdinalIgnoreCase))
                {
                    var single = root.Deserialize<RunReport>(Options);
                    if (single != null && !string.IsNullOrWhiteSpace(single.AccountId) &&
                        !string.IsNullOrWhiteSpace(single.Result) && single.Result != "pending")
                        return (null, single);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 让调用方继续尝试下一份摘要。
        }
        return default;
    }

    internal static RunReport? ReadReport(string path)
    {
        try
        {
            var report = JsonSerializer.Deserialize<RunReport>(JsonFile.Read(path), Options);
            if (report is null || string.IsNullOrWhiteSpace(report.Result) || report.Result == "pending")
                return null;
            var id = Path.GetFileNameWithoutExtension(path);
            if (string.IsNullOrEmpty(report.AccountId)) report.AccountId = id;
            return report.AccountId == id ? report : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal static Dictionary<string, RunReport> Latest(string root, IEnumerable<string> ids,
        string? day = null, BatchReport? batch = null)
    {
        var found = new Dictionary<string, RunReport>(StringComparer.Ordinal);
        var wanted = ids.ToHashSet(StringComparer.Ordinal);
        if (wanted.Count == 0) return found;
        var useBatch = batch?.Reports is not null && day != null && batch.DayKey == day;

        void IncludeBatch()
        {
            if (!useBatch) return;
            useBatch = false;
            foreach (var report in batch!.Reports)
                if (report is not null && report.Result != "skipped" && wanted.Contains(report.AccountId) &&
                    !string.IsNullOrWhiteSpace(report.Result) && report.Result != "pending")
                    found.TryAdd(report.AccountId, report);
        }

        try
        {
            var runs = Path.Combine(root, "out", "runs");
            var dirs = Directory.EnumerateDirectories(runs)
                .Where(d => day == null || Path.GetFileName(d).StartsWith(day + "-", StringComparison.Ordinal))
                .OrderByDescending(d => d, StringComparer.Ordinal);
            foreach (var dir in dirs)
            {
                // 同一批次优先采用落盘报告；批次摘要补充未写入单份文件的报告。
                if (useBatch && string.CompareOrdinal(batch!.RunId, Path.GetFileName(dir)) > 0)
                    IncludeBatch();
                if (found.Count == wanted.Count) break;
                try
                {
                    foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
                    {
                        var id = Path.GetFileNameWithoutExtension(file);
                        if (!wanted.Contains(id) || found.ContainsKey(id)) continue;
                        if (ReadReport(file) is { } report) found.Add(id, report);
                        if (found.Count == wanted.Count) return found;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 单个运行目录被锁定时继续查找较早的记录。
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 新安装可能还没有 runs 目录。
        }
        IncludeBatch();
        // “今天已跑过”等跳过原因仅在找不到实际执行结果时展示。
        if (day != null && batch?.DayKey == day && batch.Reports != null)
            foreach (var report in batch.Reports)
                if (report?.Result == "skipped" && wanted.Contains(report.AccountId))
                    found.TryAdd(report.AccountId, report);
        return found;
    }
}


