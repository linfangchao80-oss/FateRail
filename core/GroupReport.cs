using System.Text;
using System.Text.RegularExpressions;

namespace GenshinMulti;

public static class GroupReport
{
    public static string Tail(string? uid) =>
        uid is { Length: >4 } && uid.All(char.IsAsciiDigit) ? $" · UID …{uid[^4..]}" : "";

    public static string Duration(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0 || seconds > 31536000) return "";
        var t = TimeSpan.FromSeconds(Math.Round(seconds));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}小时{t.Minutes}分" :
            t.Minutes > 0 ? $"{t.Minutes}分{t.Seconds}秒" : $"{Math.Max(1,t.Seconds)}秒";
    }

    public static string Window(DateTime start, DateTime end) =>
        start == default || end < start ? "" :
        $"{start:MM月dd日 HH:mm}–{(start.Date == end.Date ? end.ToString("HH:mm") : end.ToString("MM月dd日 HH:mm"))}";

    // Prefer whole account blocks and reserve space for the overflow note.
    public static string Join(string header, IEnumerable<string> blocks)
    {
        var sb = new StringBuilder(header.TrimEnd());
        int omitted = 0;
        foreach (var line in blocks)
        {
            if (sb.Length + line.Length > 1300 || Encoding.UTF8.GetByteCount(sb.ToString()) + Encoding.UTF8.GetByteCount(line) > 3400)
            { omitted++; continue; }
            sb.Append("\n\n").Append(line);
        }
        if (omitted > 0) sb.Append($"\n另有 {omitted} 个账号，详情见助手运行日志");
        return sb.ToString();
    }

    // Use only structured facts from this account's BetterGI log slice.
    public static string CommissionInfo(IEnumerable<string> lines)
    {
        string count = "", skipped = "", problem = "";
        bool talkFailed=false;
        foreach (var s in lines)
        {
            if (s.Contains("开始执行委托:")) problem = "";
            if (s.Contains("视野调整超时")) problem = "导航时视野调整超时";
            if (s.Contains("与凯瑟琳对话失败")) talkFailed=true;
            if (s.Contains("跳过该委托"))
            {
                var match = Regex.Match(s, """委托\s*["“]([\p{IsCJKUnifiedIdeographs}·！？，、]{1,24})["”]\s*重试\s*(\d{1,2})\s*次后仍未完成""");
                skipped = (match.Success ? $"「{match.Groups[1].Value}」重试 {match.Groups[2].Value} 次仍未完成" : "存在未完成的委托")
                    + (problem.Length > 0 ? $"（{problem}）" : "");
            }
            if (s.Contains("共执行") && s.Contains("个委托"))
            {
                var m=Regex.Match(s,@"共执行\s*(\d{1,2})/(\d{1,2})\s*个委托");
                if(m.Success) count="委托执行 "+m.Groups[1].Value+"/"+m.Groups[2].Value;
            }
        }
        return string.Join("，", new[]{count,skipped,talkFailed ? "日志记录与凯瑟琳对话失败" : ""}.Where(x=>x.Length>0));
    }

    public static string GenshinIssue(RunReport r)
    {
        var reason=r.FailureReason ?? "";
        var exit=Regex.Match(r.ExitDiagnostic??reason,@"退出码 -?[0-9]+ \(0x[A-F0-9]{8}\)");
        if(exit.Success && r.Result!="success" && !exit.Value.StartsWith("退出码 0 "))return "游戏提前退出 · "+exit.Value+"，请查看系统应用程序事件";
        if(reason.Contains("自动进入异常"))return "自动登录异常，请检查游戏进程与本机 PowerShell 日志";
        if (r.Result=="cancelled") return "任务已取消";
        if (reason.Contains("账号已禁用")) return "账号已禁用";
        if (reason.Contains("今天已跑过")) return "今天已执行，按计划跳过";
        if (reason.Contains("登录间隔不足")) return "登录间隔不足，请稍后再试";
        if (reason.Contains("UID") && (reason.Contains("不符") || reason.Contains("不一致")))
            return "登录身份与目标账号不一致，请核对游戏账号和凭证";
        if (reason.Contains("凭证已过期")) return "登录凭证已超过有效期，请重新登录并更新凭证";
        if (reason.Contains("快照") && reason.Contains("不存在")) return "找不到该账号的凭证快照，请重新捕获";
        if (reason.Contains("恢复失败")) return "恢复登录凭证失败，请检查快照和 Windows 用户是否匹配";
        if (reason.Contains("星铁正在运行")) return "星铁仍在运行，已阻止同时启动";
        if (reason.Contains("未能退出") || reason.Contains("实例仍在运行")) return "上个进程未退出，请检查游戏和 BetterGI";
        if (reason.Contains("续期")) return "未能安全更新凭证，请检查登录状态和续期日志";
        if (reason.Contains("登录页") || reason.Contains("登录失效")) return "停在登录页，请确认登录状态并更新凭证";
        if (reason.Contains("自动进入")) return "未能自动进入世界，请检查登录页和网络";
        var timeout = Regex.Match(reason, @"BetterGI 超时（([0-9.]{1,6}) 分钟）");
        if (r.BgiResult?.TimedOut==true || reason.Contains("BetterGI 超时"))
        {
            string duration = timeout.Success ? timeout.Groups[1].Value : r.BgiResult?.Minutes.ToString("0.#") ?? "";
            string label = "BetterGI 超时" + (duration.Length==0 ? "" : $"（{duration} 分钟）");
            return label + (reason.Contains("与凯瑟琳对话失败") ? "；每日奖励未完成：与凯瑟琳对话失败，请重新领取" : "，请检查最后执行的任务");
        }
        if (r.BgiResult?.Failure?.Contains("90 秒")==true) return "启动后 90 秒仍未检测到 BetterGI，请检查启动权限";
        if (r.BgiResult?.Started==false) return "BetterGI 未启动，请检查程序路径和一条龙配置";
        if (reason.Contains("启动失败")) return "游戏启动失败，请检查启动路径和权限";
        if (r.Result=="success") return "";
        if (r.DailyReward?.State==DailyRewardState.NotClaimed && string.IsNullOrWhiteSpace(r.BgiResult?.CommissionInfo))
            return "奖励检查显示未领取，日志未确认具体原因。请核对委托进度与领取记录";
        if (reason.Contains("凯瑟琳") || r.DailyReward?.Text.Contains("凯瑟琳")==true)
            return "与凯瑟琳对话失败，请重新领取奖励";
        return r.DailyReward?.State switch {
            DailyRewardState.NotClaimed => "请核对委托进度，再到冒险家协会领取奖励",
            DailyRewardState.Error => "领取奖励时报错，请检查 BetterGI 日志",
            DailyRewardState.Skipped => "请检查一条龙是否启用领取每日奖励",
            DailyRewardState.Unknown => "日志没有明确的奖励结果，请在游戏内核对",
            _ => "日志未提供可确认的具体原因，请查看本次运行记录"
        };
    }
}
