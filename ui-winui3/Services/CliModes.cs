using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;

namespace GenshinMulti.App.Services;

/// <summary>
/// 命令行参数解析（对齐旧 WPF ParseArgs：大小写不敏感、同名同义）。
/// --scheduled / --scheduled-dry-run 同时置「日志写文件」独立开关（照旧教训：该开关不能被内部复位影响）。
/// </summary>
public sealed class CliOptions
{
    public bool Selftest { get; private set; }
    public bool Plan { get; private set; }
    public string? RunId { get; private set; }
    public bool SkipBgi { get; private set; }
    public bool NoGap { get; private set; }
    public bool ForceToday { get; private set; }
    public int Seed { get; private set; }
    public bool EmergencyStop { get; private set; }
    public string? ValidateBgiRoot { get; private set; }
    public string? ValidateBgiName { get; private set; }
    public bool AccountSelftest { get; private set; }
    public bool ScheduleSelftest { get; private set; }
    public bool Scheduled { get; private set; }
    public bool ScheduledDryRun { get; private set; }
    public bool ForceLoginInterval { get; private set; }
    public bool BackfillLoginHistory { get; private set; }

    /// <summary>--scheduled 拉起时日志同时写 logs\scheduled-&lt;日期&gt;.log；独立开关，永不复位。</summary>
    public bool ScheduledLogToFile { get; private set; }

    /// <summary>
    /// 单实例转发场景（阶段C）：被转发的 --scheduled 参数补开「日志双写」开关，
    /// 保持与本进程直接被计划任务拉起完全一致的日志语义（App.ReportEvent 读同一个开关）。
    /// </summary>
    public void EnableScheduledLog() => ScheduledLogToFile = true;

    /// <summary>无窗口模式：Main 里 Application.Start 之前跑完即退出，绝不创建窗口。</summary>
    public bool IsHeadlessMode =>
        Plan || Selftest || AccountSelftest || ScheduleSelftest ||
        ValidateBgiRoot is not null || BackfillLoginHistory || EmergencyStop;

    /// <summary>定时窗口模式：--scheduled / --scheduled-dry-run（窗口隐藏启动）。</summary>
    public bool IsScheduledMode => Scheduled;

    public static CliOptions Parse(IReadOnlyList<string> args)
    {
        var o = new CliOptions();
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--selftest":
                    o.Selftest = true;
                    break;
                case "--plan":
                    o.Plan = true;
                    break;
                case "--run":
                    if (i + 1 < args.Count) o.RunId = args[++i];
                    break;
                case "--skip-bgi":
                    o.SkipBgi = true;
                    break;
                case "--no-gap":
                    o.NoGap = true;
                    break;
                case "--force-today":
                    o.ForceToday = true;
                    break;
                case "--seed":
                    if (i + 1 < args.Count && int.TryParse(args[++i], out var seed)) o.Seed = seed;
                    break;
                case "--emergency-stop":
                    o.EmergencyStop = true;
                    break;
                case "--validate-bgi":
                    if (i + 1 < args.Count) o.ValidateBgiRoot = args[++i];
                    if (i + 1 < args.Count) o.ValidateBgiName = args[++i];
                    break;
                case "--account-selftest":
                    o.AccountSelftest = true;
                    break;
                case "--schedule-selftest":
                    o.ScheduleSelftest = true;
                    break;
                case "--scheduled":
                    o.Scheduled = true;
                    o.ScheduledLogToFile = true;
                    break;
                case "--scheduled-dry-run":
                    o.Scheduled = true;
                    o.ScheduledLogToFile = true;
                    o.ScheduledDryRun = true;
                    break;
                case "--force-login-interval":
                    o.ForceLoginInterval = true;
                    break;
                case "--backfill-login-history":
                    o.BackfillLoginHistory = true;
                    break;
            }
        }
        return o;
    }
}

/// <summary>
/// 命令行各模式的实现（行为逐条对照旧 WPF MainWindow.xaml.cs 的同名方法）。
/// 无窗口模式（--plan/--selftest/--account-selftest/--schedule-selftest/--validate-bgi/
/// --backfill-login-history/--emergency-stop）由 App.Main 在 XAML 启动前直接跑完；
/// 窗口模式（--run、--scheduled）由 MainWindow 在启动后调用，跑完自行退出。
/// 所有模式结束都写 {exe目录}\last-status.txt（Time/Mode/Result/Note/ExitCode）。
/// **绝不**在验收中运行 --run / --scheduled / --emergency-stop（只写代码不跑）。
/// </summary>
public static class CliModes
{
    private static void Out(string level, string message)
        => App.ReportEvent(new LogEvent(level, message));

    // ── 无窗口模式入口 ───────────────────────────────────────────────

    public static async Task<int> RunHeadlessAsync(CliOptions o)
    {
        // 顺序照抄旧 RunLoadedCoreAsync 的分发
        int code;
        if (o.EmergencyStop) code = await RunEmergencyStopAsync();
        else if (o.ValidateBgiRoot is not null) code = RunValidateBgi(o.ValidateBgiRoot, o.ValidateBgiName ?? "");
        else if (o.AccountSelftest) code = RunAccountSelfTest();
        else if (o.BackfillLoginHistory) code = RunBackfillLoginHistory();
        else if (o.ScheduleSelftest) code = await RunScheduleSelfTestAsync();
        else if (o.Selftest) code = await RunSelfTestAsync(o);
        else if (o.Plan) code = await RunPlanAsync(o);
        else code = 0;

        // 返回退出码交由 App.Main 的 try/finally 顺序完成 SafeReleasePsEngine() 与 Log.Dispose()，
        // 随后在 App.Main 收尾完毕后执行无窗口防挂起退出。
        return code;
    }

    // ── 结果落盘（等价旧 WriteLastRun / WriteLastRunBatch / WriteScheduledResult） ──

    private static readonly JsonSerializerOptions SingleOptions = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions BatchOptions = new()
    {
        WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static void WriteLastRun(RunReport report, string exeDir)
    {
        try { JsonFile.Write(Path.Combine(exeDir, "lastrun.json"), report, SingleOptions); }
        catch (Exception ex) { Out("WARN", $"写 lastrun.json 失败：{ex.Message}"); }
    }
    internal static void WriteLastRunBatch(BatchReport batch, string exeDir)
    {
        try
        {
            JsonFile.Write(Path.Combine(exeDir, "lastrun.json"), batch, BatchOptions);
        }
        catch (Exception ex)
        {
            Out("WARN", $"写 lastrun.json 失败：{ex.Message}");
        }
    }

    private static void WriteScheduledResult(string exeDir, string result, string note)
    {
        try
        {
            var lines = new[]
            {
                $"Time={DateTime.Now:yyyy-MM-dd HH:mm:ss}",
                $"Result={result}",
                $"Note={note}",
            };
            File.WriteAllText(Path.Combine(exeDir, "schedule-lastrun.txt"),
                string.Join(Environment.NewLine, lines) + Environment.NewLine,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch { /* 忽略 */ }
    }

    /// <summary>所有模式收尾都写一行人读摘要（Time/Mode/Result/Note/ExitCode）。</summary>
    private static void WriteLastStatus(string mode, string result, string note, int exitCode)
    {
        try
        {
            var lines = new[]
            {
                $"Time={DateTime.Now:yyyy-MM-dd HH:mm:ss}",
                $"Mode={mode}",
                $"Result={result}",
                $"Note={note}",
                $"ExitCode={exitCode}",
            };
            File.WriteAllText(Path.Combine(AppPaths.BaseDirectory, "last-status.txt"),
                string.Join(Environment.NewLine, lines) + Environment.NewLine,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception ex)
        {
            Out("WARN", $"写 last-status.txt 失败：{ex.Message}");
        }
    }

    // ── --plan（只出计划，不执行任何动作） ──────────────────────────

    private static async Task<int> RunPlanAsync(CliOptions o)
    {
        var exeDir = AppPaths.BaseDirectory;
        Out("STEP", "--plan：生成执行计划（不执行任何动作）");

        var lines = new List<string>();
        void OutBoth(string level, string msg)
        {
            lines.Add($"[{level}] {msg}");
            Out(level, msg);
        }

        try
        {
            var root = App.ProjectRoot;
            RunHost.EnsureModules();
            var svc = new AccountService();
            var cfg = svc.LoadConfig(root);

            var snapshots = await Task.Run(() => svc.LoadSnapshots(root));
            var accounts = svc.BuildStatusList(cfg, snapshots);

            var options = new BatchOptions(
                RandomizeOrder: cfg.Policy.RandomizeOrder,
                GapMinutesMin: o.NoGap ? 0 : cfg.Policy.EffectiveGapMin,
                GapMinutesMax: o.NoGap ? 0 : cfg.Policy.EffectiveGapMax,
                Seed: o.Seed,
                // --no-gap 是调试总开关：同时绕过「今天已跑过」与 同账号登录间隔
                IgnoreTodayState: o.ForceToday || o.NoGap,
                MaxGapOverride: o.NoGap ? TimeSpan.Zero : null,
                ForceLoginInterval: o.ForceLoginInterval || o.NoGap,
                LoginSource: "cli",
                AccountOrder: cfg.Policy.AccountOrder,
                UseAccountOrder: cfg.Policy.UseAccountOrder);

            var plan = DailyRunner.BuildPlan(root, accounts, cfg, options);

            OutBoth("INFO", $"日期键 = {plan.DayKey}（state = {DailyRunner.StateFilePath(root, plan.DayKey)}）");
            OutBoth("INFO", plan.SeedFromDate
                ? $"随机种子 = {plan.Seed}（由当天日期推导）"
                : $"随机种子 = {plan.Seed}（手动 --seed 指定）");
            OutBoth("INFO", $"randomizeOrder = {plan.RandomizeOrder}，自定义顺序 = {plan.UseCustomOrder}，" +
                            $"IgnoreTodayState = {plan.IgnoreTodayState}，ForceLoginInterval = {o.ForceLoginInterval || o.NoGap}" +
                            (o.NoGap ? "（由 --no-gap 同时开启）" : ""));

            if (plan.SkippedDisabled.Count > 0)
                OutBoth("INFO", $"账号已禁用、批跑将跳过：{string.Join(",", plan.SkippedDisabled)}（enabled=false；--run <id> 显式单账号不受此限制）");

            if (plan.SkippedToday.Count > 0)
                OutBoth("INFO", $"今天已跑过、将跳过：{string.Join(",", plan.SkippedToday)}");

            OutBoth("STEP", "── 同账号登录间隔检查 ──");
            foreach (var a in accounts)
            {
                var ic = plan.IntervalCheck.TryGetValue(a.Id, out var v) ? v : null;
                if (ic is null)
                    OutBoth("INFO", $"  {a.Id}：无登录记录（可登录）");
                else if (ic.Ok)
                    OutBoth("INFO", $"  {a.Id}：OK（距上次 {(ic.HoursSince < 0 ? "从未登录" : $"{ic.HoursSince:F1}h")}）");
                else
                    OutBoth("INFO", $"  {a.Id}：登录间隔不足，跳过 —— {ic.Message}");
            }
            if (plan.SkippedInterval.Count > 0)
                OutBoth("INFO", $"因登录间隔不足跳过：{string.Join(",", plan.SkippedInterval)}");

            OutBoth("STEP", $"── 计划顺序（{plan.Accounts.Count} 个）──");
            for (var i = 0; i < plan.Accounts.Count; i++)
            {
                var a = plan.Accounts[i];
                OutBoth("INFO", $"  {i + 1}) {a.Id} (UID {a.Uid}) 快照={a.Snapshot} → {a.CredStatus} {a.AgeHoursText}");
            }
            if (plan.Accounts.Count > 0)
                OutBoth("INFO", $"顺序 = {plan.Order}");

            if (plan.Gaps.Count > 0)
            {
                OutBoth("STEP", "── 间隔计划 ──");
                for (var i = 0; i < plan.Gaps.Count; i++)
                    OutBoth("INFO", $"  账号 {plan.Accounts[i].Id} → 间隔 {plan.Gaps[i]} 分钟后 → 账号 {plan.Accounts[i + 1].Id}");
            }

            var planPath = Path.Combine(exeDir, "plan.json");
            DailyRunner.WritePlanFile(planPath, plan);
            OutBoth("OK", $"--plan：已写入 {planPath}");

            var orderPath = Path.Combine(exeDir, "plan-order.txt");
            File.WriteAllText(orderPath, plan.Order + Environment.NewLine,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            WriteLastStatus("plan", "ok", $"{plan.Accounts.Count} 个账号入计划", 0);
            WritePlanSummary(exeDir, lines);
            return 0;
        }
        catch (Exception ex)
        {
            OutBoth("FAIL", $"--plan 失败：{ex.Message}");
            WriteLastStatus("plan", "failed", ex.Message, 1);
            WritePlanSummary(exeDir, lines);
            return 1;
        }
    }

    /// <summary>--plan 全程人读文本（plan.txt）。</summary>
    private static void WritePlanSummary(string exeDir, List<string> lines)
    {
        try
        {
            File.WriteAllText(Path.Combine(exeDir, "plan.txt"),
                string.Join(Environment.NewLine, lines) + Environment.NewLine,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch { /* 忽略 */ }
    }

    // ── --selftest（只读体检） ──────────────────────────────────────

    private static async Task<int> RunSelfTestAsync(CliOptions o)
    {
        var exeDir = AppPaths.BaseDirectory;
        Out("STEP", "--selftest：开始自检");

        try
        {
            var root = App.ProjectRoot;
            RunHost.EnsureModules();
            var svc = new AccountService();

            var result = await Task.Run(() =>
            {
                var config = svc.LoadConfig(root);
                var facts = EnvProbe.CollectSafe(svc, root, m => Out("WARN", m));
                var snapshots = svc.LoadSnapshots(root);
                var accounts = svc.BuildStatusList(config, snapshots);
                return (config, facts, snapshots, accounts);
            });
            var (config, facts, snapshots, accounts) = result;

            // app-settings.json
            var settings = AppSettingsService.Load(root, out var settingsError);
            var settingsPath = AppSettingsService.SettingsPath(root);

            // 计划任务
            ScheduleTaskStatus scheduleStatus;
            try { scheduleStatus = await Task.Run(() => ScheduleService.GetStatus()); }
            catch (Exception ex) { scheduleStatus = new ScheduleTaskStatus { Registered = false, Error = ex.Message }; }

            // 登录历史（16h 间隔）
            var loginHistory = LoginHistoryService.Load(root, out var loginHistoryError);
            var loginHistoryPath = LoginHistoryService.Path(root);
            var loginHistoryJson = File.Exists(loginHistoryPath) ? File.ReadAllText(loginHistoryPath) : "";
            var nowOffset = DateTimeOffset.Now;
            var intervalCheck = accounts.Select(a =>
            {
                var c = LoginHistoryService.Check(loginHistory, a.Id, nowOffset);
                return new
                {
                    id = a.Id,
                    ok = c.Ok,
                    hoursSince = c.HoursSince,
                    lastAt = c.LastAt?.ToString("yyyy-MM-dd HH:mm:ss zzz"),
                    earliestNext = c.EarliestNext?.ToString("yyyy-MM-dd HH:mm:ss zzz"),
                    message = c.Message,
                };
            }).ToList();

            var selftest = new
            {
                elevated = facts.Elevated,
                gameRunning = facts.GameRunning,
                screen = new
                {
                    width = facts.ScreenWidth,
                    height = facts.ScreenHeight,
                    count = facts.ScreenCount,
                    regFullscreen = facts.RegFullscreen,
                },
                snapshots = snapshots.Select(s => new
                {
                    name = s.Value.Name,
                    uid = s.Value.Uid,
                    ageHours = s.Value.AgeHours,
                    isExpired = s.Value.IsExpired,
                }).ToList(),
                accounts = accounts.Select(a => new
                {
                    id = a.Id,
                    uid = a.Uid,
                    snapshot = a.Snapshot,
                    ageHoursText = a.AgeHoursText,
                    status = a.ExpiredText,
                }).ToList(),
                loginHistory = new
                {
                    path = loginHistoryPath,
                    exists = File.Exists(loginHistoryPath),
                    error = loginHistoryError,
                    version = loginHistory.Version,
                    intervalEnabled = loginHistory.IntervalEnabled, minIntervalHours = loginHistory.MinIntervalHours,
                    content = loginHistoryJson,
                },
                intervalCheck = intervalCheck,
                bettergi = config.Accounts.Select(acct =>
                {
                    var (bgiRoot, oneDragon) = Orchestrator.ResolveBetterGi(acct, config);
                    var (ok, reason) = svc.ValidateOneDragon(bgiRoot, oneDragon);
                    return new
                    {
                        id = acct.Id,
                        resolvedRoot = bgiRoot,
                        resolvedOneDragon = oneDragon,
                        runBetterGi = acct.RunBetterGi,
                        validateOneDragonOk = ok,
                        validateOneDragonReason = reason,
                    };
                }).ToList(),

                // ── 托盘：无窗口模式如实写 available=false / headless ──
                tray = new
                {
                    enabled = !App.HasArg("--no-tray"),
                    available = false,
                    visible = (bool?)null,
                    text = (string?)null,
                    iconTextMaxLengthOk = true,
                    probeFile = "",
                    probeExists = false,
                    headless = true,
                },

                // ── app-settings.json ──
                settings = new
                {
                    path = settingsPath,
                    exists = File.Exists(settingsPath),
                    error = settingsError,
                    trayHintShown = settings.TrayHintShown,
                    schedule = new
                    {
                        enabled = settings.Schedule.Enabled,
                        windowStart = settings.Schedule.WindowStart,
                        windowEnd = settings.Schedule.WindowEnd,
                        runBgi = settings.Schedule.RunBgi,
                        valid = AppSettingsService.Validate(settings.Schedule).Ok,
                    },
                },

                // ── 计划任务 GenshinMulti-Daily ──
                scheduledTask = new
                {
                    taskName = ScheduleService.TaskName,
                    registered = scheduleStatus.Registered,
                    state = scheduleStatus.State,
                    nextRunTime = scheduleStatus.NextRunTime?.ToString("yyyy-MM-dd HH:mm:ss"),
                    runLevel = scheduleStatus.RunLevel,
                    actionExecute = scheduleStatus.ActionExecute,
                    actionArguments = scheduleStatus.ActionArguments,
                    error = scheduleStatus.Error,
                },
            };

            var json = JsonSerializer.Serialize(selftest, new JsonSerializerOptions { WriteIndented = true });
            var outPath = Path.Combine(exeDir, "selftest.json");
            File.WriteAllText(outPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            Out("INFO", $"--selftest：已写入 {outPath}");

            var summary = new List<string>
            {
                "[INFO] 托盘：headless（无窗口模式），enabled=" + (!App.HasArg("--no-tray")) + ", available=false",
                $"[INFO] settings：{settingsPath}（exists={File.Exists(settingsPath)}）",
                $"[INFO] settings.TrayHintShown={settings.TrayHintShown}, " +
                $"Schedule.Enabled={settings.Schedule.Enabled}, " +
                $"Window={settings.Schedule.WindowStart}–{settings.Schedule.WindowEnd}, " +
                $"RunBgi={settings.Schedule.RunBgi}, Valid={AppSettingsService.Validate(settings.Schedule).Ok}",
                $"[INFO] 计划任务 {ScheduleService.TaskName}：Registered={scheduleStatus.Registered}, " +
                $"State='{scheduleStatus.State}', RunLevel='{scheduleStatus.RunLevel}', " +
                $"NextRun={(scheduleStatus.NextRunTime?.ToString("yyyy-MM-dd HH:mm:ss") ?? "-")}",
                $"[INFO] 计划任务 Action：'{scheduleStatus.ActionExecute}' {scheduleStatus.ActionArguments}",
                $"[INFO] loginHistory：{loginHistoryPath}（exists={File.Exists(loginHistoryPath)}，" +
                $"MinIntervalHours={loginHistory.MinIntervalHours}）",
            };
            foreach (var ic in intervalCheck)
                summary.Add($"[INFO] intervalCheck[{ic.id}]：ok={ic.ok}, hoursSince={ic.hoursSince:F1}, " +
                            $"lastAt={ic.lastAt ?? "-"}, earliestNext={ic.earliestNext ?? "-"}");

            File.WriteAllText(Path.Combine(exeDir, "selftest.txt"),
                string.Join(Environment.NewLine, summary) + Environment.NewLine,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            foreach (var line in summary) Out("INFO", line);

            WriteLastStatus("selftest", "ok", "自检完成", 0);
            return 0;
        }
        catch (Exception ex)
        {
            Out("FAIL", $"--selftest 失败：{ex.Message}");
            WriteLastStatus("selftest", "failed", ex.Message, 1);
            return 1;
        }
    }

    // ── --validate-bgi <root> <name> ───────────────────────────────

    private static int RunValidateBgi(string root, string name)
    {
        var exeDir = AppPaths.BaseDirectory;
        Out("STEP", "--validate-bgi：检查一条龙中已启用的任务（只读，不启动任何进程）");
        Out("INFO", $"root = {root}");
        Out("INFO", $"name = {name}");

        var (ok, reason) = new AccountService().ValidateOneDragon(root, name);
        Out(ok ? "OK" : "FAIL", ok ? "Ok=true（未发现启用的切号任务）" : $"Ok=false，Reason：{reason}");

        try
        {
            File.WriteAllText(Path.Combine(exeDir, "validate-bgi.txt"),
                $"root={root}{Environment.NewLine}name={name}{Environment.NewLine}ok={ok}{Environment.NewLine}reason={reason}{Environment.NewLine}",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch { /* 忽略 */ }

        WriteLastStatus("validate-bgi", ok ? "ok" : "failed", reason ?? "", ok ? 0 : 1);
        return ok ? 0 : 1;
    }

    // ── --account-selftest（accounts.json 往返语义比对，无副作用） ──

    private static int RunAccountSelfTest()
    {
        var exeDir = AppPaths.BaseDirectory;
        Out("STEP", "--account-selftest：开始账号配置无副作用单元验证");

        var lines = new List<string>();
        void OutBoth(string level, string msg)
        {
            lines.Add($"[{level}] {msg}");
            Out(level, msg);
        }

        var passed = false;
        try
        {
            var root = App.ProjectRoot;
            var svc = new AccountService();
            var srcPath = Path.Combine(root, "accounts.json");
            var originalJson = File.ReadAllText(srcPath);

            // 读 → 反序列化 → 序列化到临时文件
            var cfg = svc.LoadConfig(root);

            var tmpDir = Path.Combine(Path.GetTempPath(), $"account-selftest-{DateTime.Now:yyyyMMddHHmmss}");
            Directory.CreateDirectory(tmpDir);
            svc.SaveConfig(tmpDir, cfg);
            var tmpFile = Path.Combine(tmpDir, "accounts.json");
            var roundTripJson = File.ReadAllText(tmpFile);

            var same = JsonSemanticEqual(originalJson, roundTripJson);
            passed = same;
            OutBoth(same ? "OK" : "FAIL",
                same
                    ? "往返序列化语义一致（忽略 version / picker* / runBetterGi 字段）"
                    : "往返序列化语义不一致，见下方差异");

            OutBoth("INFO", $"原文件：{srcPath}");
            OutBoth("INFO", $"往返文件：{tmpFile}");
            OutBoth("INFO", $"账号数 = {cfg.Accounts.Count}，version(写入) = 2");

            try { Directory.Delete(tmpDir, recursive: true); } catch { /* 忽略 */ }
        }
        catch (Exception ex)
        {
            OutBoth("FAIL", $"--account-selftest 失败：{ex.Message}");
        }
        finally
        {
            try
            {
                File.WriteAllText(Path.Combine(exeDir, "account-selftest.txt"),
                    string.Join(Environment.NewLine, lines) + Environment.NewLine,
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }
            catch { /* 忽略 */ }
        }

        WriteLastStatus("account-selftest", passed ? "ok" : "failed",
            passed ? "往返序列化语义一致" : "往返序列化语义不一致", passed ? 0 : 1);
        return passed ? 0 : 1;
    }

    /// <summary>JSON 语义比对：递归比较两段 JSON，忽略 version 与 picker* / 新增可选字段。</summary>
    private static bool JsonSemanticEqual(string a, string b)
    {
        try
        {
            using var da = JsonDocument.Parse(a);
            using var db = JsonDocument.Parse(b);
            return JsonElementEqual(da.RootElement, db.RootElement);
        }
        catch
        {
            return false;
        }
    }

    private static bool JsonElementEqual(JsonElement x, JsonElement y)
    {
        if (x.ValueKind != y.ValueKind) return false;

        switch (x.ValueKind)
        {
            case JsonValueKind.Object:
                var xProps = x.EnumerateObject().Where(p => !IsIgnoredField(p.Name)).ToList();
                var yProps = y.EnumerateObject().Where(p => !IsIgnoredField(p.Name)).ToList();
                if (xProps.Count != yProps.Count) return false;
                foreach (var xp in xProps)
                {
                    var match = yProps.Where(p => p.Name == xp.Name).ToList();
                    if (match.Count == 0) return false;
                    if (!JsonElementEqual(xp.Value, match[0].Value)) return false;
                }
                return true;

            case JsonValueKind.Array:
                var xa = x.EnumerateArray().ToList();
                var ya = y.EnumerateArray().ToList();
                if (xa.Count != ya.Count) return false;
                for (var i = 0; i < xa.Count; i++)
                    if (!JsonElementEqual(xa[i], ya[i])) return false;
                return true;

            case JsonValueKind.String:
                return x.GetString() == y.GetString();
            case JsonValueKind.Number:
                return x.GetRawText() == y.GetRawText();
            case JsonValueKind.True:
            case JsonValueKind.False:
                return x.GetBoolean() == y.GetBoolean();
            case JsonValueKind.Null:
                return true;
            default:
                return x.GetRawText() == y.GetRawText();
        }
    }

    private static bool IsIgnoredField(string name)
        => name == "version" ||
           name == "pickerSlotIndex" ||
           name == "pickerClickX" ||
           name == "pickerClickY" ||
           name == "runBetterGi" ||
           // v0.1.x 新增字段：老配置文件里不存在，重新序列化会多出默认值，语义等价
           name == "useAccountOrder" ||
           name == "accountOrder";

    // ── --backfill-login-history（扫描 logs\gui-*.log 回填） ────────

    private static int RunBackfillLoginHistory()
    {
        var exeDir = AppPaths.BaseDirectory;
        Out("STEP", "--backfill-login-history：回填今天的登录历史");

        var lines = new List<string>();
        void OutBoth(string level, string msg)
        {
            lines.Add($"[{level}] {msg}");
            Out(level, msg);
        }

        var ok = false;
        try
        {
            var root = App.ProjectRoot;
            var logDir = Path.Combine(root, "logs");
            var logFiles = Directory.Exists(logDir)
                ? Directory.GetFiles(logDir, "gui-*.log").OrderBy(f => f, StringComparer.Ordinal).ToList()
                : new List<string>();
            OutBoth("INFO", $"扫描 {logFiles.Count} 个 gui-*.log");

            // accountId -> (LoginAt, source line)
            var latest = new Dictionary<string, (DateTimeOffset At, string LogFile, string Line)>(StringComparer.Ordinal);

            foreach (var file in logFiles)
            {
                string[]? rawLines = null;
                try { rawLines = File.ReadAllLines(file); }
                catch { continue; }

                string? currentAccount = null;
                foreach (var line in rawLines)
                {
                    // 「══════ 账号 X 」确定当前账号
                    var accMatch = Regex.Match(line, @"═══+\s*账号\s+(\S+)\s*\(");
                    if (accMatch.Success)
                    {
                        currentAccount = accMatch.Groups[1].Value;
                        continue;
                    }

                    // 「自动进入成功」
                    if (!line.Contains("自动进入成功", StringComparison.Ordinal)) continue;
                    if (currentAccount is null) continue;

                    var timeMatch = Regex.Match(line, @"^\[(\d{2}:\d{2}:\d{2})\]");
                    if (!timeMatch.Success) continue;

                    // 只有日期，用日志文件名的日期
                    var dateMatch = Regex.Match(Path.GetFileName(file), @"(\d{8})");
                    var datePart = dateMatch.Success ? dateMatch.Groups[1].Value : DateTime.Now.ToString("yyyyMMdd");
                    var local = DateTime.ParseExact($"{datePart} {timeMatch.Groups[1].Value}",
                        "yyyyMMdd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeLocal);
                    var when = new DateTimeOffset(local);

                    if (!latest.TryGetValue(currentAccount, out var cur) || when > cur.At)
                        latest[currentAccount] = (when, Path.GetFileName(file), line.Trim());
                }
            }

            foreach (var kv in latest.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                LoginHistoryService.RecordLogin(root, kv.Key, kv.Value.At, "backfill");
                OutBoth("INFO", $"  {kv.Key} → {kv.Value.At:yyyy-MM-dd HH:mm:ss}（{kv.Value.LogFile}）");
            }


            var path = LoginHistoryService.Path(root);
            OutBoth("OK", $"已写入 {path}，共 {latest.Count} 个账号");
            ok = true;
        }
        catch (Exception ex)
        {
            OutBoth("FAIL", $"--backfill-login-history 失败：{ex.Message}");
        }
        finally
        {
            try
            {
                File.WriteAllText(Path.Combine(exeDir, "backfill-login-history.txt"),
                    string.Join(Environment.NewLine, lines) + Environment.NewLine,
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }
            catch { /* 忽略 */ }
        }

        WriteLastStatus("backfill-login-history", ok ? "ok" : "failed", ok ? "登录历史已回填" : "回填失败", ok ? 0 : 1);
        return ok ? 0 : 1;
    }

    // ── --schedule-selftest（注册→查询→注销→查询；不 Start-ScheduledTask） ──

    private static async Task<int> RunScheduleSelfTestAsync()
    {
        var exeDir = AppPaths.BaseDirectory;
        var lines = new List<string>();
        void OutBoth(string level, string msg)
        {
            lines.Add($"[{level}] {msg}");
            Out(level, msg);
        }

        OutBoth("STEP", "═══ --schedule-selftest：计划任务注册 / 查询 / 注销（不触发执行）═══");
        OutBoth("INFO", "--selftest 项：托盘 = headless（无窗口模式）");

        var root = App.ProjectRoot;
        var settings = AppSettingsService.Load(root, out var settingsError);
        if (settingsError is not null) OutBoth("WARN", settingsError);
        OutBoth("INFO", $"settings 文件 = {AppSettingsService.SettingsPath(root)}");
        OutBoth("INFO", $"settings 内容：TrayHintShown={settings.TrayHintShown}, " +
                        $"Schedule.Enabled={settings.Schedule.Enabled}, " +
                        $"Window={settings.Schedule.WindowStart}–{settings.Schedule.WindowEnd}, " +
                        $"RunBgi={settings.Schedule.RunBgi}");

        var ok = true;
        try
        {
            // 1) 注册前状态
            var before = await Task.Run(() => ScheduleService.GetStatus());
            OutBoth("INFO", $"注册前：Registered={before.Registered}, State='{before.State}'" +
                            (before.Error is null ? "" : $", Error={before.Error}"));
            OutBoth("INFO", $"本进程是否管理员：{IsElevated()}（注册用 -RunLevel Highest；" +
                            $"当前进程完整性={ReadIntegrityOfSelf()}）");

            // 2) 注册（用 settings 里的时段起点，与设置页「应用」一致）
            var exePath = Environment.ProcessPath ?? Path.Combine(exeDir, "GenshinMulti.App.exe");
            var workDir = Path.GetDirectoryName(exePath) ?? exeDir;
            OutBoth("STEP", $"注册：TaskName={ScheduleService.TaskName}, Execute='{exePath}', " +
                            $"Argument='{ScheduleService.ScheduledArguments}', WorkingDirectory='{workDir}', " +
                            $"Trigger=-Daily -At '{settings.Schedule.WindowStart}', RunLevel=Highest");

            var (regOk, regMsg) = await Task.Run(() =>
                ScheduleService.Register(exePath, workDir, settings.Schedule.WindowStart));
            OutBoth(regOk ? "OK" : "FAIL", regMsg);
            if (!regOk)
            {
                OutBoth("FAIL", "注册失败，后续查询/注销步骤跳过（避免留下脏任务）");
                ok = false;
                WriteLastStatus("schedule-selftest", "failed", regMsg, 1);
                WriteScheduleSelfTest(exeDir, lines);
                return 1;
            }

            // 3) 查询
            var after = await Task.Run(() => ScheduleService.GetStatus());
            OutBoth("STEP", "查询（注册后）：");
            OutBoth("INFO", $"  Registered  = {after.Registered}");
            OutBoth("INFO", $"  State       = '{after.State}'");
            OutBoth("INFO", $"  NextRunTime = {(after.NextRunTime is { } n ? n.ToString("yyyy-MM-dd HH:mm:ss") : "(null)")}");
            OutBoth("INFO", $"  RunLevel    = '{after.RunLevel}'");
            OutBoth("INFO", $"  Action      = '{after.ActionExecute}' {after.ActionArguments}");
            if (after.Error is not null) OutBoth("WARN", $"  查询附带信息：{after.Error}");

            var assertOk = true;
            if (!after.Registered) { OutBoth("FAIL", "断言失败：注册后应能查到任务"); assertOk = false; }
            if (!string.Equals(after.State, "Ready", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(after.State, "Running", StringComparison.OrdinalIgnoreCase))
            {
                OutBoth("WARN", $"State 异常（期望 Ready）：{after.State}");
            }
            if (!after.ActionArguments.Contains("--run all --scheduled", StringComparison.Ordinal))
            { OutBoth("FAIL", "断言失败：Action 参数不含 '--run all --scheduled'"); assertOk = false; }
            if (!string.Equals(after.RunLevel, "Highest", StringComparison.OrdinalIgnoreCase))
            { OutBoth("FAIL", $"断言失败：RunLevel 应为 Highest，实际 '{after.RunLevel}'"); assertOk = false; }
            if (!string.Equals(after.ActionExecute, exePath, StringComparison.OrdinalIgnoreCase))
            { OutBoth("FAIL", $"断言失败：Execute 应为 '{exePath}'，实际 '{after.ActionExecute}'"); assertOk = false; }
            if (after.NextRunTime is null)
            { OutBoth("WARN", "NextRunTime 为空（触发器可能未生效）"); }

            OutBoth(assertOk ? "OK" : "FAIL", assertOk ? "注册结果断言全部通过" : "注册结果断言有失败项");
            ok = assertOk;

            // 4) 注销
            var (unregOk, unregMsg) = await Task.Run(() => ScheduleService.Unregister());
            OutBoth(unregOk ? "OK" : "FAIL", unregMsg);

            // 5) 再查询
            var gone = await Task.Run(() => ScheduleService.GetStatus());
            OutBoth("STEP", "查询（注销后）：");
            OutBoth("INFO", $"  Registered  = {gone.Registered}" +
                            (gone.Registered ? $"（State='{gone.State}'）" : "（应为 False）"));
            OutBoth(gone.Registered ? "FAIL" : "OK",
                gone.Registered ? "断言失败：注销后任务仍然存在" : "断言通过：任务已不存在（未注册状态）");
            if (gone.Registered) ok = false;

            // 5b) 恢复：selftest 之前任务就已注册（用户启用了定时）→ 按原设置重新注册回去
            if (before.Registered)
            {
                if (settings.Schedule.Enabled)
                {
                    var (reOk, reMsg) = await Task.Run(() =>
                        ScheduleService.Register(exePath, workDir, settings.Schedule.WindowStart));
                    OutBoth(reOk ? "OK" : "WARN", $"selftest 前任务已存在且设置里启用 → 已恢复：{reMsg}");
                }
                else
                {
                    OutBoth("WARN", "selftest 前任务已存在，但设置里「启用定时」未勾选 → 保持注销状态（如需启用请在设置页点「应用」）");
                }
            }

            OutBoth("INFO", "全程未调用 Start-ScheduledTask，未启动游戏 / BetterGI / 任何账号");

            // 6) 随机延迟样例（--scheduled 实际调用点）
            OutBoth("STEP", "随机延迟样例（ScheduleService.ComputeDelay，--scheduled 实际调用点）：");
            var cfgSched = settings.Schedule;
            var s0 = AppSettingsService.ParseTime(cfgSched.WindowStart);
            var s1 = AppSettingsService.ParseTime(cfgSched.WindowEnd);
            var samples = new (string Label, DateTime Now)[]
            {
                ("早于时段 (-3h)", DateTime.Today + s0 - TimeSpan.FromHours(3)),
                ("时段起点 (start)", DateTime.Today + s0),
                ("时段中段", DateTime.Today + s0 + TimeSpan.FromTicks((s1 - s0).Ticks / 2)),
                ("时段末尾 (-5min)", DateTime.Today + s1 - TimeSpan.FromMinutes(5)),
                ("已过时段 (+30min)", DateTime.Today + s1 + TimeSpan.FromMinutes(30)),
            };
            foreach (var (label, now) in samples)
            {
                var plan = ScheduleService.ComputeDelay(cfgSched, now, new Random(12345));
                OutBoth("INFO", $"  {label}: mode={plan.Mode}, delay={(int)plan.Delay.TotalMinutes} 分钟, {plan.Reason}");
            }
        }
        catch (Exception ex)
        {
            OutBoth("FAIL", $"--schedule-selftest 异常：{ex.Message}");
            OutBoth("INFO", ex.ToString());
            ok = false;
            // 兜底：异常时也尝试清掉，避免留下任务
            try
            {
                var (ok2, msg2) = ScheduleService.Unregister();
                OutBoth(ok2 ? "OK" : "WARN", "清理：" + msg2);
            }
            catch { /* 忽略 */ }
        }
        finally
        {
            WriteScheduleSelfTest(exeDir, lines);
        }

        WriteLastStatus("schedule-selftest", ok ? "ok" : "failed",
            ok ? "注册/查询/注销断言通过" : "断言有失败项", ok ? 0 : 1);
        return ok ? 0 : 1;
    }

    private static void WriteScheduleSelfTest(string exeDir, List<string> lines)
    {
        try
        {
            var outPath = Path.Combine(exeDir, "schedule-selftest.txt");
            File.WriteAllText(outPath, string.Join(Environment.NewLine, lines) + Environment.NewLine,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            Out("INFO", $"--schedule-selftest：已写入 {outPath}");
        }
        catch { /* 忽略 */ }
    }

    // ── --emergency-stop（实现即用；本轮验收绝不运行） ──────────────

    private static async Task<int> RunEmergencyStopAsync()
    {
        var exeDir = AppPaths.BaseDirectory;
        Out("STEP", "--emergency-stop：开始紧急停止");

        Orchestrator? orchestrator = null;
        var ok = true;
        try
        {
            RunHost.EnsureModules();
            orchestrator = new Orchestrator(App.ProjectRoot);
            var progress = new AppLogProgress();
            await orchestrator.EmergencyStopAsync(progress);
        }
        catch (Exception ex)
        {
            Out("FAIL", $"--emergency-stop 失败：{ex.Message}");
            ok = false;
        }
        finally
        {
            // await 异常也要释放日志文件；构造失败时 orchestrator 为 null，无需释放
            orchestrator?.DisposeLog();
        }

        // 紧急停止的结果写入 last-status.txt，保留上一次真实的账号运行报告。

        WriteLastStatus("emergency-stop", ok ? "success" : "failed", "emergency-stop", ok ? 0 : 1);
        return ok ? 0 : 1;
    }

    /// <summary>把 LogEvent 直送 App.ReportEvent 的最小 progress（命令行模式用）。</summary>
    private sealed class AppLogProgress : IProgress<LogEvent>
    {
        public void Report(LogEvent value) => App.ReportEvent(value);
    }

    // ── 窗口模式：--run &lt;id|all&gt; ───────────────────────────────────

    /// <summary>--run &lt;id|all&gt;（跑完由 MainWindow 自行退出）。行为照抄旧 RunCliAsync / RunCliAllAsync。</summary>
    public static async Task<int> RunCliWindowAsync(CliOptions o)
    {
        return string.Equals(o.RunId, "all", StringComparison.OrdinalIgnoreCase)
            ? await RunCliAllAsync(o)
            : await RunCliOneAsync(o.RunId!, o);
    }

    private static async Task<int> RunCliOneAsync(string accountId, CliOptions o)
    {
        var exeDir = AppPaths.BaseDirectory;

        try
        {
            var root = App.ProjectRoot;
            RunHost.EnsureModules();
            var svc = new AccountService();
            var cfg = svc.LoadConfig(root);
            var acct = cfg.Accounts.FirstOrDefault(a => a.Id == accountId)
                ?? throw new InvalidOperationException($"账号 '{accountId}' 不存在");

            // 显式 --run <id> 单账号不受批跑禁用过滤影响；仅提示，不阻断。
            if (!acct.Enabled)
                Out("INFO", $"账号 {accountId} 已禁用（accounts.json enabled=false）：显式 --run 单账号，仅本次手动执行，不受批跑禁用过滤影响");

            // 不带 --skip-bgi 即含 BetterGI 日常；先做一条龙前置检查
            if (!o.SkipBgi)
            {
                Out("INFO", "未指定 --skip-bgi，本账号将含 BetterGI 日常");

                var (bgiRoot, oneDragon) = Orchestrator.ResolveBetterGi(acct, cfg);
                var (ok, reason) = await Task.Run(() => svc.ValidateOneDragon(bgiRoot, oneDragon));
                Out("INFO", $"BGI 配置解析：root={bgiRoot}，oneDragon={oneDragon}");
                if (!ok)
                {
                    Out("FAIL", $"BGI 前置检查失败：{reason}");
                    WriteLastRun(new RunReport { AccountId = accountId, Result = "failed", FailureReason = reason }, exeDir);
                    WriteLastStatus("run", "failed", reason ?? "", 1);
                    return 1;
                }
                Out("OK", "BGI 前置检查通过（未发现启用的切号任务）");
            }

            // 先确认游戏未运行（判据必须来自 Test-GenshinGameRunning）
            var running = await Task.Run(RunHost.IsGameRunning);
            if (running)
            {
                Out("FAIL", "游戏/BGI 正在运行，--run 前置检查失败，中止");
                WriteLastRun(new RunReport { AccountId = accountId, Result = "failed", FailureReason = "游戏正在运行" }, exeDir);
                WriteLastStatus("run", "failed", "游戏正在运行", 1);
                return 1;
            }
            Out("INFO", "Test-GenshinGameRunning.Running = False，继续");

            var report = await RunHost.Instance.RunSingleAsync(acct, cfg, null,
                skipBetterGi: o.SkipBgi,
                // --no-gap 与界面「跳过账号间隔」语义一致：同时跳过 同账号登录间隔
                forceLoginInterval: o.ForceLoginInterval || o.NoGap,
                loginSource: "cli", switchOnly: false);
            WriteLastRun(report, exeDir);

            // 跑完 → QQ 群推送（与旧 ExecuteAccountAsync 一致：CLI 也推，走统一分类网关）
            await RunHost.Instance.NotifyQqAsync(
                QqNotifyCategoryInfo.ForGenshinSingle(report),
                QqNotifyBuilder.BuildAccountText(report,AccountNotes.ForGroup(App.ProjectRoot,false)));

            var okResult = report.Result is "success" or "partial";
            WriteLastStatus("run", report.Result, report.FailureReason ?? "", okResult ? 0 : 1);
            return okResult ? 0 : 1;
        }
        catch (Exception ex)
        {
            Out("FAIL", $"--run 失败：{ex.Message}");
            WriteLastRun(new RunReport { AccountId = accountId, Result = "failed", FailureReason = ex.Message }, exeDir);
            WriteLastStatus("run", "failed", ex.Message, 1);
            return 1;
        }
    }

    private static async Task<int> RunCliAllAsync(CliOptions o)
    {
        var exeDir = AppPaths.BaseDirectory;

        try
        {
            var root = App.ProjectRoot;
            RunHost.EnsureModules();
            var svc = new AccountService();
            var cfg = svc.LoadConfig(root);

            if (!o.SkipBgi)
                Out("INFO", "未指定 --skip-bgi，本批将含 BetterGI 日常");

            // 前置：确认游戏未运行
            var running = await Task.Run(RunHost.IsGameRunning);
            if (running)
            {
                Out("FAIL", "游戏/BGI 正在运行，--run all 前置检查失败，中止");
                WriteLastRunBatch(new BatchReport
                {
                    RunId = DateTime.Now.ToString("yyyyMMdd-HHmmss"),
                    Note = "游戏正在运行，未执行",
                }, exeDir);
                WriteLastStatus("run-all", "failed", "游戏正在运行", 1);
                return 1;
            }
            Out("INFO", "Test-GenshinGameRunning.Running = False，继续");

            var snapshots = await Task.Run(() => svc.LoadSnapshots(root));
            var accounts = svc.BuildStatusList(cfg, snapshots);

            var options = new BatchOptions(
                RandomizeOrder: cfg.Policy.RandomizeOrder,
                GapMinutesMin: o.NoGap ? 0 : cfg.Policy.EffectiveGapMin,
                GapMinutesMax: o.NoGap ? 0 : cfg.Policy.EffectiveGapMax,
                Seed: o.Seed,
                // --no-gap 是调试总开关，与界面「跳过账号间隔」语义一致
                IgnoreTodayState: o.ForceToday || o.NoGap,
                MaxGapOverride: o.NoGap ? TimeSpan.Zero : null,
                SkipBetterGi: o.SkipBgi,
                ForceLoginInterval: o.ForceLoginInterval || o.NoGap,
                LoginSource: "cli",
                AccountOrder: cfg.Policy.AccountOrder,
                UseAccountOrder: cfg.Policy.UseAccountOrder);

            Out("INFO", o.NoGap
                ? "已指定 --no-gap：账号间隔为 0，且跳过 同账号登录间隔与「今天已跑过」（调试总开关）"
                : "账号间隔按配置随机");
            if (o.ForceToday) Out("INFO", "已指定 --force-today：忽略今日已完成状态，全部重跑");
            if (o.ForceLoginInterval) Out("INFO", "已指定 --force-login-interval：跳过 同账号登录间隔检查");

            var batch = await RunHost.Instance.RunBatchAsync(accounts, cfg, root, options);
            if (batch is null)
            {
                Out("FAIL", "--run all 未产出批次报告");
                WriteLastStatus("run-all", "failed", "未产出批次报告", 1);
                return 1;
            }

            WriteLastRunBatch(batch, exeDir);
            Out("OK", $"--run all 结束：成功 {batch.Success} / 部分 {batch.Partial} / " +
                      $"失败 {batch.Failed} / 跳过 {batch.Skipped}，总耗时 {batch.TotalMinutes} 分钟");

            // 跑完整批（含中止）→ QQ 群推送汇总（与旧 RunAllAsync 一致，走统一分类网关）
            await RunHost.Instance.NotifyQqAsync(
                QqNotifyCategory.PerGameReport,
                QqNotifyBuilder.BuildBatchText(batch,AccountNotes.ForGroup(App.ProjectRoot,false)));

            var okResult = batch.Failed == 0;
            WriteLastStatus("run-all", batch.Cancelled ? "cancelled" : okResult ? "success" : "partial",
                $"成功 {batch.Success} / 部分 {batch.Partial} / 失败 {batch.Failed} / 跳过 {batch.Skipped}", okResult ? 0 : 1);
            return okResult ? 0 : 1;
        }
        catch (Exception ex)
        {
            Out("FAIL", $"--run all 失败：{ex.Message}");
            Out("INFO", ex.ToString());
            WriteLastRunBatch(new BatchReport
            {
                RunId = DateTime.Now.ToString("yyyyMMdd-HHmmss"),
                Note = ex.Message,
            }, exeDir);
            WriteLastStatus("run-all", "failed", ex.Message, 1);
            return 1;
        }
    }

    // ── 窗口模式：--scheduled（被计划任务拉起；本轮绝不运行） ────────

    /// <summary>
    /// 计划任务模式（照抄旧 RunScheduledAsync + FinishScheduled + WriteScheduledResult）：
    /// 窗口隐藏 → 读 settings 算随机延迟 → 等到点（可取消）→ 游戏未在跑前置 →
    /// RunAllAsync（LoginSource=scheduled）→ lastrun.json + schedule-lastrun.txt +
    /// last-status.txt → 延迟收尾退出。--scheduled-dry-run 只算延迟不执行。
    /// </summary>
    public static async Task<int> RunScheduledWindowAsync(CliOptions o)
    {
        var exeDir = AppPaths.BaseDirectory;
        var root = App.ProjectRoot;

        try
        {
            var settings = AppSettingsService.Load(root, out var settingsError);
            if (settingsError is not null) Out("WARN", settingsError);
            var sched = settings.Schedule;

            Out("STEP", $"══════ --scheduled 启动（计划任务 {ScheduleService.TaskName}）══════");
            Out("INFO", $"settings: Enabled={sched.Enabled}, 随机时段={sched.WindowStart}–{sched.WindowEnd}, RunBgi={sched.RunBgi}");
            Out("INFO", $"工程根={root}，exe={Environment.ProcessPath}");
            if (!o.ScheduledDryRun && (settingsError != null || !sched.Enabled))
            {
                WriteScheduledResult(exeDir, "skipped", "定时任务未启用或配置读取失败");
                await FinishScheduledAsync(5);
                return 1;
            }

            var automation=Automation.Load(root);
            if(!o.ScheduledDryRun)
            {
                var journal=DayRun.Load(root,DateTime.Today);
                if(journal.Active){WriteScheduledResult(exeDir,"skipped","有中断任务，请先从总览恢复或结束");return 1;}
                var due=automation.Due(sched,journal,DateTime.Now,false);
                if(due==null){Out("INFO","无到期计划或今日已执行");return 0;}
                sched=due;
            }
            // 1) 随机延迟：在 [WindowStart, WindowEnd] 时段内随机选一时刻
            var delayPlan = ScheduleService.ComputeDelay(sched, DateTime.Now);
            Out("INFO", $"{delayPlan.Reason}（需等待 {(int)Math.Round(delayPlan.Delay.TotalMinutes)} 分钟）");

            if (delayPlan.Delay > TimeSpan.Zero)
            {
                Out("INFO", $"开始时间 ≈ {DateTime.Now + delayPlan.Delay:HH:mm:ss}，等待中…（紧急停止可打断）");

                if (o.ScheduledDryRun)
                {
                    Out("INFO", "已指定 --scheduled-dry-run：跳过等待与执行（本次不启动游戏、不跑账号）");
                    WriteScheduledResult(exeDir, "dry-run",
                        $"mode={delayPlan.Mode}, delay={(int)delayPlan.Delay.TotalMinutes}min, {delayPlan.Reason}");
                    WriteLastStatus("scheduled-dry-run", "dry-run", "未执行任何账号", 0);
                    await FinishScheduledAsync(5);
                    return 0;
                }

                // 等待期间可被「紧急停止」打断
                var cts = new CancellationTokenSource();
                RunHost.Instance.WaitCts = cts;
                try
                {
                    await Task.Delay(delayPlan.Delay, cts.Token);
                }
                catch (OperationCanceledException)
                {
                    Out("WARN", "定时等待被取消（紧急停止或用户退出），本次不执行");
                    WriteScheduledResult(exeDir, "cancelled", "等待期被取消");
                    WriteLastStatus("scheduled", "cancelled", "等待期被用户中止", 3);
                    await FinishScheduledAsync(3);
                    return 3;
                }
                finally
                {
                    RunHost.Instance.WaitCts = null;
                }
            }
            else if (o.ScheduledDryRun)
            {
                Out("INFO", "已指定 --scheduled-dry-run：延迟为 0，仍跳过执行（不启动游戏、不跑账号）");
                WriteScheduledResult(exeDir, "dry-run", $"mode={delayPlan.Mode}, delay=0min, {delayPlan.Reason}");
                WriteLastStatus("scheduled-dry-run", "dry-run", "未执行任何账号", 0);
                await FinishScheduledAsync(5);
                return 0;
            }

            var window=App.ActiveWindow ?? throw new InvalidOperationException("定时窗口未就绪");
            var resultPair=await UiDispatch.RunFuncAsync(window.DispatcherQueue,()=>window.RunDualAsync(sched));
            var status=resultPair.Code switch { 0 => "success", 2 => "partial", 3 => "cancelled", _ => "failed" };
            WriteScheduledResult(exeDir,status,sched.OrderLabel()+" · "+resultPair.Message);
            WriteLastStatus("scheduled",status,resultPair.Message,resultPair.Code);
            return resultPair.Code;
        }
        catch (Exception ex)
        {
            Out("FAIL", $"--scheduled 失败：{ex.Message}");
            Out("INFO", ex.ToString());
            WriteScheduledResult(exeDir, "failed", ex.Message);
            WriteLastStatus("scheduled", "failed", ex.Message, 1);
            await FinishScheduledAsync(10);
            return 1;
        }
    }

    /// <summary>--scheduled 收尾：记日志 → 延迟 N 秒 → 关闭窗口/退出。</summary>
    private static async Task FinishScheduledAsync(int delaySeconds)
    {
        if(!App.Cli.IsScheduledMode) return;
        Out("INFO", $"{delaySeconds} 秒后自动退出");
        await Task.Delay(TimeSpan.FromSeconds(delaySeconds));

        var window = App.ActiveWindow;
        if (window is not null)
            window.DispatcherQueue.TryEnqueue(window.ExitNow);
        else
            // 阶段H（2026-12-10）：与 ExitNow 修复同因——Application.Current.Exit() 会与
            // 进程收尾争用 CoreMessaging 拆卸触发 FailFast（0xC0000602），这里也改走
            // Environment.Exit(0) 一步收尾（headless 同策略，实测退出码 0）。
            Environment.Exit(0);
    }

    // ── 公共小工具 ──────────────────────────────────────────────────

    /// <summary>当前进程是否管理员（等价旧 IsElevated）。</summary>
    public static bool IsElevated()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>当前进程完整性级别（管理员 = High）。</summary>
    public static string ReadIntegrityOfSelf()
        => IsElevated() ? "High（管理员）" : "Medium（普通用户）";
}




