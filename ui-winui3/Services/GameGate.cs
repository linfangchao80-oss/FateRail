using System.Diagnostics;
using System.IO;

namespace GenshinMulti.App.Services;

internal static class GameGate
{
    internal static bool Running(params string[] names)
    {
        foreach (var name in names)
        {
            var list = Process.GetProcessesByName(name);
            foreach(var p in list) p.Dispose();
            if (list.Length != 0) return true;
        }
        return false;
    }

    internal static bool GenshinOpen => Running("YuanShen","GenshinImpact","BetterGI");
    internal static bool RailOpen => Running("StarRail");

    internal static FileStream? Enter(string root, bool rail, out string error)
    {
        FileStream? lease = null;
        try
        {
            var dir = Directory.CreateDirectory(Path.Combine(root,"out"));
            lease = File.Open(Path.Combine(dir.FullName,"game.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            if (rail ? GenshinOpen : RailOpen)
                throw new InvalidOperationException(rail ? "请先退出原神和 BetterGI" : "请先退出星穹铁道");
            error = "";
            return lease;
        }
        catch(Exception e)
        {
            lease?.Dispose();
            error = e is IOException ? "另一任务占用中或无法锁定 out/game.lock" : e.Message;
            return null;
        }
    }

    // A complete report may contain account failures. Process checks still gate the next launch.
    internal static bool HasAccountErrors(BatchReport batch) =>
        batch.Reports.Any(r => r.Result is "failed" or "partial");

    internal static int NextClearCount(int clear, bool genshinOrBgi, bool rail, bool busy) =>
        genshinOrBgi || rail || busy ? 0 : clear + 1;

    internal static bool CanContinue(BatchReport? batch, int count) =>
        batch is { Cancelled:false, CancelledCount:0 }
        && count > 0 && batch.Reports.Count == count
        && batch.Reports.All(r => r.Result is "success" or "failed" or "partial" ||
            (r.Result == "skipped" && r.FailureReason is "账号已禁用" or "今天已跑过" or "登录间隔不足" or LoginHolds.Guidance));
}
