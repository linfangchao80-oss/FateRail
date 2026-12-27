using System;
using System.Text;

namespace GenshinMulti;

/// <summary>按执行顺序编号，仅展示 UID 尾号与可验证的运行状态。</summary>
public static class QqNotifyBuilder
{
    /// <summary>结果码 → emoji。</summary>
    public static string ResultEmoji(string? result) => result switch
    {
        "success" => "✅",
        "partial" => "⚠️",
        "failed" => "❌",
        "cancelled" => "🛑",
        _ => "⏭",
    };

    /// <summary>把内部结果码翻译成中文，推送里不出现 success/failed 这类英文。</summary>
    public static string ResultText(string? result) => result switch
    {
        "success" => "成功",
        "partial" => "部分完成",
        "failed" => "失败",
        "cancelled" => "已取消",
        "skipped" => "已跳过",
        _ => result ?? "未知",
    };

    /// <summary>
    /// 推送里的每日奖励文本：
    /// 已领取 / 未领取（请手动检查）/ 报错：xxx / 跳过（xxx）/ 未知（无法确认）/ 未执行。
    /// </summary>
    public static string DailyRewardPushText(DailyRewardResult? dr)
    {
        if (dr is null) return "未执行";
        return dr.State switch
        {
            DailyRewardState.Completed => "已领取",
            DailyRewardState.NotClaimed => "未领取（请手动检查）",
            DailyRewardState.Error => dr.Text,                 // 报错：xxx
            DailyRewardState.Skipped => dr.Text,               // 跳过（一条龙「X」未启用「领取每日奖励」）
            DailyRewardState.Unknown => "未知（无法确认）",
            _ => dr.Text,
        };
    }

    public static string BuildAccountLine(RunReport r, int index=0, IReadOnlyDictionary<string,string>? notes=null)
    {
        string label = index > 0 ? $"第 {index} 个账号" : "单账号";
        string time = GroupReport.Duration(r.ElapsedSec);
        string title = $"{ResultEmoji(r.Result)} {label}{AccountNotes.Label(notes,r.AccountId)}{GroupReport.Tail(r.Uid)}：{ResultText(r.Result)}";
        string issue = GroupReport.GenshinIssue(r);
        if (r.Result is "skipped" or "cancelled") return $"{title} · {issue}";
        string reward = r.DailyReward?.State switch {
            DailyRewardState.Error => "领取报错", DailyRewardState.Skipped => "已跳过",
            _ => DailyRewardPushText(r.DailyReward)
        };
        string bgi = r.BgiResult switch {
            null => "未执行", { Started:false } => "未启动", { TimedOut:true } => "超时",
            { SawFinishedLine:true } => "完成", _ => "未见结束标记"
        };
        var sb = new StringBuilder($"{title} · 每日奖励 {reward}");
        if(time.Length>0) sb.Append($" · {time}");
        sb.Append($"\nBetterGI {bgi} · 凭证{(r.Renewed ? "已续期" : "未续期")}");
        if (!string.IsNullOrWhiteSpace(r.BgiResult?.CommissionInfo)) sb.Append($"\n{r.BgiResult.CommissionInfo}");
        if (issue.Length>0) sb.Append($"\n{issue}");
        return sb.ToString();
    }

    public static string BuildAccountText(RunReport report, IReadOnlyDictionary<string,string>? notes=null) =>
        $"【原神日常】{DateTime.Now:MM月dd日 HH:mm}\n{BuildAccountLine(report,0,notes)}";

    public static string BuildBatchText(BatchReport batch, IReadOnlyDictionary<string,string>? notes=null)
    {
        var (claimed, notClaimed, skipped, unknown) = CountDailyRewards(batch);
        string status = batch.Cancelled ? "已中止" : batch.Failed+batch.Partial>0 ? "有账号需检查" : "执行结束";
        string header = $"【原神日常】{status} · {batch.Reports.Count} 个账号\n" +
            $"{GroupReport.Window(batch.StartedAt,batch.EndedAt)} · 耗时 {batch.TotalMinutes:0.#} 分钟\n" +
            $"成功 {batch.Success} / 部分 {batch.Partial} / 失败 {batch.Failed} / 跳过 {batch.Skipped}\n" +
            $"📅 每日奖励：已领取 {claimed} / 未领取 {notClaimed} / 跳过 {skipped} / 未知 {unknown}";
        return GroupReport.Join(header,batch.Reports.Select((r,i)=>(r,i))
            .OrderByDescending(x=>x.r.Result is "failed" or "partial")
            .Select(x=>BuildAccountLine(x.r,x.i+1,notes)));
    }

    /// <summary>
    /// 每日奖励四桶计数：已领取=Completed；未领取=NotClaimed+Error（都没拿到奖励）；
    /// 跳过=Skipped+未判定（没跑 BGI / 仅切号 / 今天已跑过等）；未知=Unknown。
    /// </summary>
    public static (int Claimed, int NotClaimed, int Skipped, int Unknown) CountDailyRewards(BatchReport batch)
    {
        int claimed = 0, notClaimed = 0, skipped = 0, unknown = 0;
        foreach (var r in batch.Reports)
        {
            switch (r.DailyReward?.State)
            {
                case DailyRewardState.Completed: claimed++; break;
                case DailyRewardState.NotClaimed:
                case DailyRewardState.Error: notClaimed++; break;
                case DailyRewardState.Unknown: unknown++; break;
                default: skipped++; break; // Skipped 或 null（未判定）
            }
        }
        return (claimed, notClaimed, skipped, unknown);
    }
}
