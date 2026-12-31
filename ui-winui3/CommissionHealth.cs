using System.IO;
using System.Text.RegularExpressions;

namespace GenshinMulti.App;

// 只统计日志实际提到的路径。区分历史读取次数、当前必需文件和可选分支。
internal sealed class CommissionHealth(string directory)
{
    private readonly HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
    private int records;

    internal void Observe(string line)
    {
        if (!line.Contains("AutoCommission", StringComparison.OrdinalIgnoreCase) ||
            !(line.Contains("Could not find", StringComparison.OrdinalIgnoreCase) ||
              line.Contains("找不到") || line.Contains("不存在"))) return;

        var match = Regex.Match(line, @"AutoCommission[\\/](assets[\\/][^'""\r\n:]{1,220}?\.json)", RegexOptions.IgnoreCase);
        if (!match.Success) return;
        var rel = match.Groups[1].Value.Replace('\\', '/');
        if (rel.Split('/').Any(p => p is "" or "." or ".." || p.Trim() != p)) return;
        records++;
        paths.Add(rel);
    }

    private bool Present(string rel)
    {
        try { return new FileInfo(Path.Combine(directory, rel)).Length > 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    internal string Summary(bool local)
    {
        var missing = new List<string>();
        var optional = 0;
        var dialogue = 0;
        foreach (var rel in paths)
        {
            if (Present(rel)) continue;
            // 仅战斗目录下一层的 -2/-3，且同名首条路线存在，才能降为提示。
            if (!rel.StartsWith("assets/process/", StringComparison.OrdinalIgnoreCase) &&
                Regex.IsMatch(rel, @"^assets/[^/]+/[^/]+-[23]\.json$", RegexOptions.IgnoreCase) &&
                Present(rel[..^7] + "-1.json"))
            {
                optional++;
                continue;
            }
            if (rel.StartsWith("assets/process/", StringComparison.OrdinalIgnoreCase) &&
                rel.EndsWith("/process.json", StringComparison.OrdinalIgnoreCase)) dialogue++;
            missing.Add(rel);
        }
        var text = $"历史读取异常 {records} 次 · 去重 {paths.Count} 条 · 可选路线探测 {optional} 条（不计缺失）";
        if (missing.Count == 0) return text + " · 日志涉及的路径中没有待核查项";
        text += $"\n仍需核查 {missing.Count} 条路径，其中对话入口 {dialogue} 条";
        if (dialogue != 0) text += "。对话地点可能是中途阶段，请结合最近一次续跑结果判断";
        return text + (local ? "\n" + string.Join("\n", missing.Order().Take(80)) : "。请在电脑端查看明细。");
    }
}
