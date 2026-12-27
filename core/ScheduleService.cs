using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace GenshinMulti;

/// <summary>计划任务当前状态（查询结果，异常/未注册都归到 <see cref="Registered"/> = false）。</summary>
public sealed class ScheduleTaskStatus
{
    public bool Registered { get; set; }
    public string State { get; set; } = "";
    public DateTime? NextRunTime { get; set; }
    public string RunLevel { get; set; } = "";
    public string ActionExecute { get; set; } = "";
    public string ActionArguments { get; set; } = "";
    public string ActionWorkingDirectory { get; set; } = "";
    public string? Error { get; set; }

    public bool IsRunning => Registered && string.Equals(State, "Running", StringComparison.OrdinalIgnoreCase);

    /// <summary>「已注册 08:00」/「未启用」这类短文本，给前置检查面板用。</summary>
    public string ShortText => Registered
        ? $"已注册{ (NextRunTime is { } n ? " " + n.ToString("MM-dd HH:mm") : "") }"
        : "未启用";
}

/// <summary>被计划任务拉起时的「随机延迟」计算结果。</summary>
public sealed class StartDelayPlan
{
    /// <summary>in-window（窗口内）/ before-window（早于窗口）/ after-window（已过窗口）。</summary>
    public string Mode { get; set; } = "in-window";

    /// <summary>需要等待的时长（TimeSpan.Zero = 立即执行）。</summary>
    public TimeSpan Delay { get; set; }

    /// <summary>给人读的说明（写日志用）。</summary>
    public string Reason { get; set; } = "";

    public bool Immediate => Delay <= TimeSpan.Zero;
}

/// <summary>
/// Windows 计划任务（<c>GenshinMulti-Daily</c>）的注册 / 查询 / 注销。
/// 全部走进程内的 <see cref="PsEngine"/>（不另起 pwsh 进程）；
/// 任务动作直接是「我们的 exe + --run all --scheduled」，exe 自带
/// requireAdministrator manifest，配合 RunLevel Highest 启动即管理员。
/// 本类只操作这一个任务名，绝不触碰其它计划任务（千机链 / GenshinMuMuOrchestrator 等）。
/// </summary>
public static class ScheduleService
{
    /// <summary>固定任务名（只允许这一个）。</summary>
    public const string TaskName = "GenshinMulti-Daily";

    /// <summary>被计划任务拉起时的命令行参数。</summary>
    public const string ScheduledArguments = "--run all --scheduled";

    /// <summary>执行时间上限（跟 Register-ScheduledTask 的 -ExecutionTimeLimit 一致）。</summary>
    public const int ExecutionTimeLimitHours = 24;

    private static PsEngine Ps => PsEngine.Instance;

    /// <summary>PowerShell 单引号字符串转义。</summary>
    private static string Q(string? s) => "'" + (s ?? "").Replace("'", "''") + "'";

    // ── 查询 ────────────────────────────────────────────────────────

    /// <summary>
    /// 查任务状态。未注册 / 无权限 / 模块不可用都返回 Registered=false（不抛异常）。
    /// </summary>
    public static ScheduleTaskStatus GetStatus()
    {
        var status = new ScheduleTaskStatus();
        try
        {
            // 关键坑：不能用 Get-ScheduledTask -TaskName X（未注册时它抛终止性错误，
            // 即便 try/catch 抓住，错误记录仍会进 Streams.Error，PsEngine.Invoke 会把它
            // 当失败抛出来）。这里改成「枚举 + Where-Object」，全程不产生任何错误记录。
            var script = $$"""
                $out = @{ found = $false; state = ''; nextRun = ''; runLevel = ''; execute = ''; arguments = ''; workDir = '' }
                $t = @(Get-ScheduledTask -ErrorAction Ignore) |
                     Where-Object { $_.TaskName -eq {{Q(TaskName)}} -and "$($_.TaskPath)" -eq '\' } |
                     Select-Object -First 1
                if ($null -ne $t) {
                    $out.found = $true
                    $out.state = [string]$t.State
                    $out.runLevel = [string]$t.Principal.RunLevel
                    $a = @($t.Actions) | Select-Object -First 1
                    if ($null -ne $a) {
                        $out.execute = [string]$a.Execute
                        $out.arguments = [string]$a.Arguments
                        $out.workDir = [string]$a.WorkingDirectory
                    }
                    $i = Get-ScheduledTaskInfo -TaskName {{Q(TaskName)}} -ErrorAction Ignore
                    if ($null -ne $i -and $null -ne $i.NextRunTime) {
                        $out.nextRun = $i.NextRunTime.ToString('yyyy-MM-dd HH:mm:ss')
                    }
                }
                '{0}|{1}|{2}|{3}|{4}|{5}' -f [int]$out.found, $out.state, $out.nextRun, $out.runLevel, $out.execute, $out.arguments
                """;

            var line = Ps.Invoke<string>(script);
            var parts = (line ?? "").Split('|');
            if (parts.Length < 6) { status.Error = $"查询结果无法解析：{line}"; return status; }

            status.Registered = parts[0].Trim() == "1";
            status.State = parts[1].Trim();
            status.RunLevel = parts[3].Trim();
            status.ActionExecute = parts[4].Trim();
            status.ActionArguments = parts[5].Trim();

            if (DateTime.TryParse(parts[2].Trim(), out var next))
                status.NextRunTime = next;

            return status;
        }
        catch (Exception ex)
        {
            // Runspace 没起来 / ScheduledTasks 模块缺失等：一律视为未注册，并留下原因
            status.Registered = false;
            status.Error = ex.Message;
            return status;
        }
    }

    /// <summary>计划任务是否正在运行（手动「全部执行」前互斥检查用）。</summary>
    public static bool IsRunning() => GetStatus().IsRunning;

    // ── 注册 / 注销 ─────────────────────────────────────────────────

    /// <summary>
    /// 注册（或覆盖）每日任务：触发器 -Daily -At &lt;WindowStart&gt;，动作 = exe + --run all --scheduled。
    /// </summary>
    /// <param name="exePath">exe 全路径。</param>
    /// <param name="workDir">工作目录（exe 所在目录）。</param>
    /// <param name="windowStart">"HH:mm"。</param>
    public static (bool Ok, string Message) Register(string exePath, string workDir, string windowStart, IEnumerable<string>? extra = null)
    {
        if (!File.Exists(exePath))
            return (false, $"找不到可执行文件：{exePath}");

        var script = $$"""
            $ErrorActionPreference = 'Stop'
            $action = New-ScheduledTaskAction -Execute {{Q(exePath)}} -Argument {{Q(ScheduledArguments)}} -WorkingDirectory {{Q(workDir)}}
            $trigger = @({{string.Join(",",(extra??Array.Empty<string>()).Prepend(windowStart).Distinct().Select(t=>"(New-ScheduledTaskTrigger -Daily -At "+Q(t)+")"))}})
            $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Hours {{ExecutionTimeLimitHours}})
            Register-ScheduledTask -TaskName {{Q(TaskName)}} -Action $action -Trigger $trigger -Settings $settings -RunLevel Highest -Force | Out-Null
            'OK'
            """;

        try
        {
            var result = Ps.Invoke<string>(script);
            if (string.Equals(result?.Trim(), "OK", StringComparison.Ordinal))
                return (true, $"已注册计划任务 {TaskName}（每天 {windowStart} 拉起程序）");

            return (false, $"Register-ScheduledTask 未返回 OK：{result}");
        }
        catch (Exception ex)
        {
            return (false, $"注册计划任务失败：{ex.Message}");
        }
    }

    /// <summary>注销任务。任务本来就不存在时也算成功（幂等）。</summary>
    public static (bool Ok, string Message) Unregister()
    {
        // 同 GetStatus：不用 -TaskName 直接查（未注册会留错误记录），改为枚举匹配。
        var script = $$"""
            $t = @(Get-ScheduledTask -ErrorAction Ignore) |
                 Where-Object { $_.TaskName -eq {{Q(TaskName)}} -and "$($_.TaskPath)" -eq '\' } |
                 Select-Object -First 1
            if ($null -eq $t) { 'ABSENT'; return }
            Unregister-ScheduledTask -TaskName {{Q(TaskName)}} -Confirm:$false -ErrorAction Stop
            'UNREGISTERED'
            """;

        try
        {
            var sb = new StringBuilder();
            Ps.InvokeScript(script, line => sb.AppendLine(line));
            var text = sb.ToString();
            if (text.Contains("ABSENT", StringComparison.Ordinal))
                return (true, $"计划任务 {TaskName} 本来就不存在（无需注销）");
            if (text.Contains("UNREGISTERED", StringComparison.Ordinal))
                return (true, $"已注销计划任务 {TaskName}");
            return (false, $"Unregister-ScheduledTask 输出异常：{text.Trim()}");
        }
        catch (Exception ex)
        {
            return (false, $"注销计划任务失败：{ex.Message}");
        }
    }

    // ── 随机延迟（--scheduled 用） ───────────────────────────────────

    /// <summary>
    /// 计算「随机延迟」。语义：计划任务在 WindowStart 拉起程序，程序在
    /// [WindowStart, WindowEnd] 时段内**均匀随机**选一个时刻开始跑，跑完即退出。
    /// <list type="bullet">
    /// <item>now 早于时段起点：等到起点，再在整段内随机；</item>
    /// <item>now 在时段内：在 [now, 终点] 内随机；</item>
    /// <item>now 已过时段终点：立即跑并标 WARN（通常是关机错过了当天时段）。</item>
    /// </list>
    /// </summary>
    public static StartDelayPlan ComputeDelay(ScheduleSettings settings, DateTime now, Random? rng = null)
    {
        rng ??= new Random();
        var (start, end) = AppSettingsService.TodayWindow(settings, now);

        if (settings.FixedTime)
            return new StartDelayPlan { Mode="fixed", Delay=now < start ? start-now : TimeSpan.Zero,
                Reason=$"每天 {settings.WindowStart} 定时执行，错过时补跑" };
        if (now >= end)
        {
            return new StartDelayPlan
            {
                Mode = "after-window",
                Delay = TimeSpan.Zero,
                Reason = $"当前 {now:HH:mm} 已过随机时段 {settings.WindowStart}–{settings.WindowEnd}，立即执行（可能错过了当天时段）",
            };
        }

        // 有效区间：[max(now, 起点), 终点]，在整段里均匀随机
        var waitToStart = now < start ? (start - now) : TimeSpan.Zero;   // 先等到时段起点
        var spanMinutes = (end - (now < start ? start : now)).TotalMinutes;
        if (spanMinutes <= 0)
        {
            return new StartDelayPlan
            {
                Mode = "in-window",
                Delay = waitToStart,
                Reason = $"当前 {now:HH:mm} 恰在时段 {settings.WindowStart}–{settings.WindowEnd} 边界，立即执行",
            };
        }

        var delayMinutes = rng.NextDouble() * spanMinutes;
        var delay = waitToStart + TimeSpan.FromMinutes(delayMinutes);
        var beginAt = now + delay;
        var mode = now < start ? "before-window" : "in-window";
        return new StartDelayPlan
        {
            Mode = mode,
            Delay = delay,
            Reason = $"随机时段 {settings.WindowStart}–{settings.WindowEnd}：将于 {beginAt:HH:mm:ss} 开始" +
                     (mode == "before-window" ? $"（当前 {now:HH:mm}，等到起点 {start:HH:mm} 后在整段内随机）" : $"（当前 {now:HH:mm}，在剩余时段内随机）"),
        };
    }

    // ── 启用前的 BGI 预检查 ─────────────────────────────────────────

    /// <summary>
    /// 启用定时前的前置检查：所有「启用 + 会跑 BetterGI」的账号，其一条龙中启用的任务
    /// 都不能是 BetterGI 自带的切号脚本（复用 <see cref="AccountService.ValidateOneDragon"/>）。
    /// 只读配置文件，不启动任何进程。
    /// </summary>
    public static (bool Ok, string? Reason) PreflightBetterGi(AppConfig cfg, AccountService svc)
    {
        var targets = cfg.Accounts
            .Where(a => a.Enabled && a.RunBetterGi)
            .ToList();

        if (targets.Count == 0)
            return (false, "没有任何「启用且会跑 BetterGI 日常」的账号，定时任务跑起来也不会干活");

        var failures = new List<string>();
        foreach (var acct in targets)
        {
            var (bgiRoot, oneDragon) = Orchestrator.ResolveBetterGi(acct, cfg);
            var (ok, reason) = svc.ValidateOneDragon(bgiRoot, oneDragon);
            if (!ok) failures.Add($"{acct.Id}: {reason}");
        }

        if (failures.Count > 0)
            return (false, "一条龙前置检查未通过：" + string.Join("；", failures));

        return (true, null);
    }
}

