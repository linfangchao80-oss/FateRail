using System.Collections.Concurrent;
using System.Diagnostics;

namespace GenshinMulti;

public sealed class StopGate
{
    readonly object sync=new();
    Task? pending;
    object? owner;
    bool emergency;
    public Task Start(object? current,Func<Task> action,bool global=false)
    {
        lock(sync)
        {
            var prior=ReferenceEquals(owner,current) && pending is {IsCompleted:false} ? pending : null;
            if(prior!=null && (!global || emergency))return prior;
            emergency=global;
            owner=current;
            var completion=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pending=completion.Task;
            _=Finish();
            return completion.Task;
            async Task Finish()
            {
                if(prior!=null)try{await prior.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);}catch(Exception){ /* still escalate */ }
                try {await action().ConfigureAwait(false);completion.TrySetResult();}
                catch(Exception ex){completion.TrySetException(ex);}
            }
        }
    }
}

public static class OwnedProcesses
{
    private static readonly ConcurrentDictionary<int,(long Start,string Path)> Started=new();
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    public static bool ForegroundIsGame(bool emergency)
    {
        var hwnd=GetForegroundWindow();
        if(hwnd==IntPtr.Zero) return false;
        foreach(var p in Process.GetProcessesByName("YuanShen"))
            using(p) if(p.MainWindowHandle==hwnd && (emergency || Matches(p))) return true;
        return false;
    }

    public static Task AwaitStop(Func<bool,Task> stop) => stop(false);

    internal static bool SameLaunch(long expectedTicks,string expectedPath,long ticks,string? path) =>
        expectedTicks==ticks && string.Equals(expectedPath,path,StringComparison.OrdinalIgnoreCase);

    public static void BeginAttempt()=>Started.Clear();

    public static bool Remember(Process? p,string path,long? launchTicks=null)
    {
        try {
            if(p!=null && !p.HasExited && (launchTicks==null || p.StartTime.ToUniversalTime().Ticks==launchTicks) && string.Equals(p.MainModule?.FileName,Path.GetFullPath(path),StringComparison.OrdinalIgnoreCase))
                {Started[p.Id]=(p.StartTime.ToUniversalTime().Ticks,p.MainModule!.FileName!);return true;}
        } catch(Exception) { /* No launch evidence means no forced cleanup. */ }
        return false;
    }

    public static bool Matches(Process p)
    {
        try {
            return Started.TryGetValue(p.Id,out var stamp) && !p.HasExited &&
                SameLaunch(stamp.Start,stamp.Path,p.StartTime.ToUniversalTime().Ticks,p.MainModule?.FileName);
        } catch(Exception) { return false; }
    }

    internal static bool TryStopOwned(Process p,Action<Process> stop)
    {
        if (!Matches(p)) return false;
        stop(p);
        return true;
    }

    public static void StopKnown(IEnumerable<string> names,string? ticketDir=null)
    {
        var namesSet=new HashSet<string>(names,StringComparer.OrdinalIgnoreCase);
        if(ticketDir!=null && Directory.Exists(ticketDir))
        {
            foreach(var path in Directory.GetFiles(ticketDir,"*.owner"))
            {
                var parts=File.ReadAllLines(path);
                if(parts.Length!=3 || !int.TryParse(parts[0],out int id) || !long.TryParse(parts[1],out long ticks)) continue;
                try {
                    using var p=Process.GetProcessById(id);
                    if(namesSet.Contains(p.ProcessName) && p.StartTime.ToUniversalTime().Ticks==ticks)
                        Remember(p,parts[2]);
                } catch(ArgumentException) { }
            }
        }
        // Refuse the whole cleanup before touching an owned game if a helper is unverified.
        foreach(var name in namesSet)
            foreach(var p in Process.GetProcessesByName(name))
                using(p) if(!p.HasExited && !Matches(p))
                    throw new InvalidOperationException("存在未确认归属的进程，停止清理");
        foreach(var id in Started.Keys)
        {
            try {
                using var p=Process.GetProcessById(id);
                if(namesSet.Contains(p.ProcessName)) TryStopOwned(p,owned=>owned.Kill(false));
            } catch(ArgumentException) { }
        }
        foreach(var name in namesSet)
            foreach(var p in Process.GetProcessesByName(name))
                using(p) if(!p.HasExited && !Matches(p))
                    throw new InvalidOperationException("有未确认归属的进程，停止切号，请人工检查");
    }
}
