using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using StarRailHandoff.App;
using Xunit;

namespace GenshinMulti.Tests;

public sealed class P6RegressionTests
{
    private sealed class P6StubHost : IQueueRuntimeHost
    {
        private readonly Action<string> _log;
        public P6StubHost(Action<string> log) => _log = log;
        public Task EnsureVaultReadyAsync(string projectRoot, CancellationToken ct) => Task.CompletedTask;
        public IDisposable? TryAcquireGameLock(string projectRoot, out string error) { error = ""; return new Noop(); }
        public bool CanStartNewQueue(bool isScheduled) => true;
        public Task PrepareUiForQueueAsync(CancellationToken ct) => Task.CompletedTask;
        public void ReportLog(LogEvent evt) => _log($"[HOST][{evt.Level}] {evt.Message}");
        public void ReportWebTrace(string itemKey, string stageText, bool persist = true) => _log($"[TRACE] {itemKey}: {stageText}");
        public Task NotifyQqAsync(QqNotifyCategory category, string message, CancellationToken ct)
        {
            _log($"[NOTIFY] cat={category} len={message.Length}");
            return Task.CompletedTask;
        }
        public Task RunPostActionCountdownAsync(int afterActionCode, Action<string> reportHint, CancellationToken ct) => Task.CompletedTask;
        public string SanitizeDetail(string value) => value;
        private sealed class Noop : IDisposable { public void Dispose() { } }
    }

    private sealed class P6StubRunner : IGameTaskRunner
    {
        private readonly Func<WorkItem, CancellationToken, Task<GameRunOutcome>> _run;
        private readonly Action<string>? _onStop;
        private readonly TaskCompletionSource<bool>? _entered;
        public GameDescriptor Descriptor { get; } = new("genshin", "G:", "原神(桩)", "原神日常(桩)", "原神异常(桩)");
        public bool IsGameOrHostBusy() => false;
        public Task ForceKillResidualProcessesAsync(CancellationToken ct = default) => Task.CompletedTask;

        public P6StubRunner(
            Func<WorkItem, CancellationToken, Task<GameRunOutcome>> run,
            TaskCompletionSource<bool>? entered = null,
            Action<string>? onStop = null)
        {
            _run = run;
            _entered = entered;
            _onStop = onStop;
        }

        public Task<GamePrepareResult> PrepareAsync(GamePrepareRequest request, CancellationToken ct)
        {
            var items = new List<WorkItem>(request.ExplicitItems ?? Array.Empty<WorkItem>());
            return Task.FromResult(items.Count == 0
                ? GamePrepareResult.NotParticipating
                : new GamePrepareResult(true, items, "p6-stub-task", new P6StubSession(Descriptor, _run, _entered, _onStop)));
        }

        public string FormatWebAlias(WorkItem item) => item.Label;
        public string FormatBriefLine(string projectRoot, WorkItem item, Outcome row) => $"{item.Label} · {row.State}";
    }

    private sealed class P6StubSession : IGameRunSession
    {
        private readonly Func<WorkItem, CancellationToken, Task<GameRunOutcome>> _run;
        private readonly TaskCompletionSource<bool>? _entered;
        private readonly Action<string>? _onStop;
        public GameDescriptor Descriptor { get; }

        public P6StubSession(
            GameDescriptor desc,
            Func<WorkItem, CancellationToken, Task<GameRunOutcome>> run,
            TaskCompletionSource<bool>? entered,
            Action<string>? onStop)
        {
            Descriptor = desc;
            _run = run;
            _entered = entered;
            _onStop = onStop;
        }

        public Task<GameRunOutcome> RunAccountAsync(GameRunRequest request, IProgress<GameRunProgress> progress, CancellationToken ct)
        {
            _entered?.TrySetResult(true);
            return _run(request.Item, ct);
        }

        public Task RequestGracefulStopAsync(GameStopReason reason, CancellationToken ct = default)
        {
            _onStop?.Invoke(reason.ToString());
            return Task.CompletedTask;
        }

        public string FormatBriefLine(WorkItem item, Outcome row) => $"{item.Label} · {row.State}";
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task P6_01_ExitCodesAndSchedulingContract()
    {
        using var sb = new TestSandbox("P6", "P6-01");
        Automation.Save(Path.Combine(sb.Root, "automation.json"), new Automation { Retries = 0, Timeout = 10 });

        // 1) Exit code 0: all succeeded
        {
            var coord = new MultiGameQueueCoordinator(
                new[] { new P6StubRunner((_, _) => Task.FromResult(new GameRunOutcome(GameOutcomeKind.Succeeded, "成功", "ok", true))) },
                new P6StubHost(sb.Log),
                TimeSpan.FromSeconds(5));
            var r = await coord.RunAsync(new QueueStartRequest(
                sb.Root, QueueRunMode.Normal, null,
                new[] { new WorkItem("G:fake_1", "虚构1"), new WorkItem("G:fake_2", "虚构2") },
                new[] { "G:" }, null, false, true));
            var day = DayRun.Load(sb.Root, DateTime.Today);
            sb.Log($"CASE_0_SUCCESS code={r.Code} active={day.Active} msg={r.Message}");
            Assert.Equal(0, r.Code);
            Assert.False(day.Active);
            Assert.Equal(QueueLifecycleState.Idle, coord.Snapshot.State);
        }

        // 2) Exit code 0: all skipped
        {
            var coord = new MultiGameQueueCoordinator(
                new[] { new P6StubRunner((_, _) => Task.FromResult(new GameRunOutcome(GameOutcomeKind.Skipped, "跳过", "今日已完成", true))) },
                new P6StubHost(sb.Log),
                TimeSpan.FromSeconds(5));
            var r = await coord.RunAsync(new QueueStartRequest(
                sb.Root, QueueRunMode.Normal, null,
                new[] { new WorkItem("G:fake_skip", "虚构跳过") },
                new[] { "G:" }, null, false, true));
            var day = DayRun.Load(sb.Root, DateTime.Today);
            sb.Log($"CASE_0_SKIPPED code={r.Code} active={day.Active} msg={r.Message}");
            Assert.Equal(0, r.Code);
            Assert.False(day.Active);
        }

        // 3) Exit code 1: empty explicit selection
        {
            var coord = new MultiGameQueueCoordinator(
                new[] { new P6StubRunner((_, _) => Task.FromResult(new GameRunOutcome(GameOutcomeKind.Succeeded, "成功", "ok", true))) },
                new P6StubHost(sb.Log),
                TimeSpan.FromSeconds(5));
            var r = await coord.RunAsync(new QueueStartRequest(
                sb.Root, QueueRunMode.Normal, null,
                Array.Empty<WorkItem>(),
                new[] { "G:" }, null, false, true));
            sb.Log($"CASE_1_EMPTY code={r.Code} msg={r.Message}");
            Assert.Equal(1, r.Code);
            Assert.Contains("请先选择本次账号", r.Message);
        }

        // 4) Exit code 2: partial completion (1 succeeded + 1 failed)
        {
            var coord = new MultiGameQueueCoordinator(
                new[]
                {
                    new P6StubRunner((item, _) =>
                    {
                        if (item.Key == "G:fake_ok")
                            return Task.FromResult(new GameRunOutcome(GameOutcomeKind.Succeeded, "成功", "ok", true));
                        return Task.FromResult(new GameRunOutcome(GameOutcomeKind.Failed, "失败", "模拟失败", true));
                    })
                },
                new P6StubHost(sb.Log),
                TimeSpan.FromSeconds(5));
            var r = await coord.RunAsync(new QueueStartRequest(
                sb.Root, QueueRunMode.Normal, null,
                new[] { new WorkItem("G:fake_ok", "虚构成功"), new WorkItem("G:fake_fail", "虚构失败") },
                new[] { "G:" }, null, false, true));
            var day = DayRun.Load(sb.Root, DateTime.Today);
            sb.Log($"CASE_2_PARTIAL code={r.Code} active={day.Active} msg={r.Message}");
            Assert.Equal(2, r.Code);
            Assert.False(day.Active);
        }

        // 5) Exit code 1 (re-entry rejected) + Exit code 3 (user RequestStop)
        {
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<GameRunOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stopReasons = new List<string>();
            var coord = new MultiGameQueueCoordinator(
                new[]
                {
                    new P6StubRunner(async (_, ct) =>
                    {
                        try
                        {
                            using var reg = ct.Register(() => release.TrySetResult(
                                new GameRunOutcome(GameOutcomeKind.Cancelled, "中止", "模拟取消", false)));
                            return await release.Task;
                        }
                        catch (OperationCanceledException)
                        {
                            return new GameRunOutcome(GameOutcomeKind.Cancelled, "中止", "模拟取消", false);
                        }
                    }, entered, reason => stopReasons.Add(reason))
                },
                new P6StubHost(sb.Log),
                TimeSpan.FromSeconds(5));

            var runTask = coord.RunAsync(new QueueStartRequest(
                sb.Root, QueueRunMode.Normal, null,
                new[] { new WorkItem("G:fake_stop", "虚构中止") },
                new[] { "G:" }, null, false, true));

            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var reentry = await coord.RunAsync(new QueueStartRequest(
                sb.Root, QueueRunMode.Normal, null,
                new[] { new WorkItem("G:fake_dup", "虚构重入") },
                new[] { "G:" }, null, false, true));
            sb.Log($"CASE_1_REENTRY code={reentry.Code} msg={reentry.Message}");
            Assert.Equal(1, reentry.Code);
            Assert.Contains("已有任务", reentry.Message);

            var stopRes = coord.RequestStop();
            sb.Log($"REQUEST_STOP accepted={stopRes.Accepted} msg={stopRes.Message}");
            Assert.True(stopRes.Accepted);

            var stopped = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
            var day = DayRun.Load(sb.Root, DateTime.Today);
            var stopDetail = day.Rows.TryGetValue("G:fake_stop", out var row) ? row.Detail : "";
            sb.Log($"CASE_3_CANCELLED code={stopped.Code} active={day.Active} detail='{stopDetail}' stopReasons=[{string.Join(",", stopReasons)}]");
            Assert.Equal(3, stopped.Code);
            Assert.False(day.Active);
            Assert.Equal("用户停止", stopDetail);
            Assert.Equal(QueueLifecycleState.Idle, coord.Snapshot.State);
        }

        // 6) ScheduleService.ComputeDelay
        {
            var fixedSched = new ScheduleSettings { Enabled = true, FixedTime = true, WindowStart = "11:30", WindowEnd = "11:30" };
            var beforeFixed = ScheduleService.ComputeDelay(fixedSched, new DateTime(2026, 12, 29, 11, 20, 0), new Random(1));
            var afterFixed = ScheduleService.ComputeDelay(fixedSched, new DateTime(2026, 12, 29, 11, 40, 0), new Random(1));
            Assert.Equal("fixed", beforeFixed.Mode);
            Assert.Equal(TimeSpan.FromMinutes(10), beforeFixed.Delay);
            Assert.Equal(TimeSpan.Zero, afterFixed.Delay);

            var winSched = new ScheduleSettings { Enabled = true, FixedTime = false, WindowStart = "11:30", WindowEnd = "12:30" };
            var beforeWin = ScheduleService.ComputeDelay(winSched, new DateTime(2026, 12, 29, 11, 0, 0), new Random(42));
            var inWin = ScheduleService.ComputeDelay(winSched, new DateTime(2026, 12, 29, 12, 0, 0), new Random(42));
            var afterWin = ScheduleService.ComputeDelay(winSched, new DateTime(2026, 12, 29, 13, 0, 0), new Random(42));
            Assert.Equal("before-window", beforeWin.Mode);
            Assert.InRange(beforeWin.Delay.TotalMinutes, 30, 90);
            Assert.Equal("in-window", inWin.Mode);
            Assert.InRange(inWin.Delay.TotalMinutes, 0, 30);
            Assert.Equal("after-window", afterWin.Mode);
            Assert.Equal(TimeSpan.Zero, afterWin.Delay);
            sb.Log($"COMPUTE_DELAY fixedBefore={beforeFixed.Delay.TotalMinutes}m beforeWin={beforeWin.Delay.TotalMinutes:F1}m inWin={inWin.Delay.TotalMinutes:F1}m afterWin={afterWin.Delay.TotalMinutes}m");
        }

        // 7) Automation.Due
        {
            var disabled = new ScheduleSettings { Enabled = false, WindowStart = "11:30", WindowEnd = "12:30" };
            var enabled = new ScheduleSettings { Enabled = true, WindowStart = "11:30", WindowEnd = "12:30" };
            var emptyDay = new DayRun();
            var firedDay = new DayRun();
            firedDay.Fired.Add("11:30");

            var autoNoCatch = new Automation { CatchUp = false };
            var autoCatch = new Automation { CatchUp = true, Slots = new() { new ExtraSlot("15:00", 3) } };
            var t1 = new DateTime(2026, 12, 29, 11, 45, 0);
            var t2 = new DateTime(2026, 12, 29, 15, 1, 0);

            Assert.Null(autoCatch.Due(disabled, emptyDay, t1, false));
            Assert.Null(autoNoCatch.Due(enabled, emptyDay, t1, true));
            Assert.NotNull(autoCatch.Due(enabled, emptyDay, t1, true));
            Assert.Null(autoNoCatch.Due(enabled, firedDay, t1, false));
            var slotDue = autoCatch.Due(enabled, firedDay, t2, false);
            Assert.NotNull(slotDue);
            Assert.Equal("15:00", slotDue!.WindowStart);
            Assert.True(slotDue.RailOnly);
            sb.Log("AUTOMATION_DUE disabled/catchUp/fired/slot checks PASS");
        }

        // 8) DailyRunner.BuildPlan
        {
            var cfg = new AppConfig
            {
                Accounts = new()
                {
                    new AccountConfig { Id = "acc_a", Uid = "100000001", Enabled = true, Snapshot = "snap_a" },
                    new AccountConfig { Id = "acc_b", Uid = "100000002", Enabled = true, Snapshot = "snap_b" },
                    new AccountConfig { Id = "acc_off", Uid = "100000003", Enabled = false, Snapshot = "snap_off" },
                }
            };
            var statuses = new[]
            {
                new AccountStatus { Id = "acc_a", Uid = "100000001", Snapshot = "snap_a" },
                new AccountStatus { Id = "acc_b", Uid = "100000002", Snapshot = "snap_b" },
                new AccountStatus { Id = "acc_off", Uid = "100000003", Snapshot = "snap_off" },
            };
            var dayKey = DateTime.Now.ToString("yyyyMMdd");
            DailyRunner.AddDoneState(sb.Root, dayKey, "acc_a");

            var pNormal = DailyRunner.BuildPlan(sb.Root, statuses, cfg, new BatchOptions(true, 5, 10, 42, false, null));
            Assert.Contains("acc_off", pNormal.SkippedDisabled);
            Assert.Contains("acc_a", pNormal.SkippedToday);
            Assert.Single(pNormal.Accounts);
            Assert.Equal("acc_b", pNormal.Accounts[0].Id);

            var pForce1 = DailyRunner.BuildPlan(sb.Root, statuses, cfg, new BatchOptions(true, 0, 0, 42, true, TimeSpan.Zero, ForceLoginInterval: true));
            var pForce2 = DailyRunner.BuildPlan(sb.Root, statuses, cfg, new BatchOptions(true, 0, 0, 42, true, TimeSpan.Zero, ForceLoginInterval: true));
            Assert.Equal(2, pForce1.Accounts.Count);
            Assert.Equal(pForce1.Order, pForce2.Order);
            sb.Log($"BUILD_PLAN disabled=[{string.Join(",", pNormal.SkippedDisabled)}] skippedToday=[{string.Join(",", pNormal.SkippedToday)}] deterministicOrder='{pForce1.Order}'");
        }
    }

    [Fact]
    public void P6_02_LegacyConfigCompatibility()
    {
        using var sb = new TestSandbox("P6", "P6-02");

        // 1) Legacy app-settings.json (missing QqNotify, StarRailExe, GenshinLaunchArgs, AccountIds=null)
        var settingsPath = AppSettingsService.SettingsPath(sb.Root);
        File.WriteAllText(settingsPath, """{"TrayHintShown":false,"Schedule":{"Enabled":true,"WindowStart":"09:00","WindowEnd":"10:00"}}""", new UTF8Encoding(false));
        var readRes = AppSettingsService.LoadForRead(sb.Root);
        var strictSettings = AppSettingsService.LoadStrict(sb.Root);
        Assert.Equal(ConfigLoadStatus.Ok, readRes.Status);
        Assert.Null(strictSettings.Schedule.AccountIds);
        Assert.True(strictSettings.QqNotify.Categories.QueueStart);
        Assert.True(strictSettings.QqNotify.Categories.SingleAccountSuccess);
        Assert.True(strictSettings.QqNotify.Categories.FailureAlert);
        Assert.True(strictSettings.QqNotify.Categories.PerGameReport);
        Assert.True(strictSettings.QqNotify.Categories.DualQueueSummary);
        Assert.True(strictSettings.QqNotify.Categories.ManualStopAndSkip);

        var cfgForSelect = new AppConfig
        {
            Accounts = new()
            {
                new AccountConfig { Id = "A", Enabled = true },
                new AccountConfig { Id = "B", Enabled = false },
                new AccountConfig { Id = "C", Enabled = true },
            }
        };
        Assert.Equal(2, strictSettings.Schedule.SelectAccounts(cfgForSelect).Length);
        AppSettingsService.UpdateStrict(sb.Root, s =>
        {
            s.Schedule.AccountIds = Array.Empty<string>();
            s.GenshinLaunchArgs = "-popupwindow -screen-width 1280";
        });
        var reloaded = AppSettingsService.LoadStrict(sb.Root);
        Assert.Empty(reloaded.Schedule.SelectAccounts(cfgForSelect));
        Assert.Equal("-popupwindow -screen-width 1280", reloaded.GenshinLaunchArgs);
        sb.Log("LEGACY_APP_SETTINGS ok=True nullSelectsAll=2 emptySelectsNone=0 launchArgsRoundTrip=True");

        // 2) Legacy automation.json ("{}")
        var autoPath = Path.Combine(sb.Root, "automation.json");
        File.WriteAllText(autoPath, "{}", new UTF8Encoding(false));
        var autoRead = Automation.LoadForRead(sb.Root);
        Assert.Equal(ConfigLoadStatus.Ok, autoRead.Status);
        var auto1 = Automation.Load(sb.Root);
        var rev1 = ConfigRevision.ComputeAutomation(auto1);
        var rev2 = ConfigRevision.ComputeAutomation(Automation.Load(sb.Root));
        Assert.Equal(rev1, rev2);
        Automation.UpdateStrict(sb.Root, a => a.Timeout = 120);
        var autoUpdated = Automation.Load(sb.Root);
        Assert.Equal(120, autoUpdated.Timeout);
        Assert.Equal(1, autoUpdated.Retries);
        Assert.NotEqual(rev1, ConfigRevision.ComputeAutomation(autoUpdated));
        sb.Log("LEGACY_AUTOMATION ok=True revStable=True updatePreservedDefaults=True");

        // 3) Legacy accounts.json (historical maxAccountsPerDay, missing policy.gapEnabled)
        var accPath = Path.Combine(sb.Root, "accounts.json");
        File.WriteAllText(accPath, """
        {
          "policy": { "maxAccountsPerDay": 4, "gapMinutesMin": 5, "gapMinutesMax": 20 },
          "accounts": [ { "id": "legacy_1", "uid": "100000001", "enabled": true, "snapshot": "s1" } ]
        }
        """, new UTF8Encoding(false));
        var accCfg = new AccountService().LoadConfig(sb.Root);
        Assert.Single(accCfg.Accounts);
        Assert.True(accCfg.Policy.GapEnabled);
        Assert.Equal(5, accCfg.Policy.EffectiveGapMin);
        Assert.Equal(20, accCfg.Policy.EffectiveGapMax);
        sb.Log($"LEGACY_ACCOUNTS count={accCfg.Accounts.Count} gapEnabled={accCfg.Policy.GapEnabled} range={accCfg.Policy.EffectiveGapMin}-{accCfg.Policy.EffectiveGapMax}");

        // 4) Legacy login-history.json + corrupt backup recovery
        var lhPath = LoginHistoryService.Path(sb.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(lhPath)!);
        File.WriteAllText(lhPath, """{"MinIntervalHours":12,"LastLogin":{}}""", new UTF8Encoding(false));
        var lh = LoginHistoryService.Load(sb.Root);
        Assert.True(lh.IntervalEnabled);
        Assert.Equal(12, lh.MinIntervalHours);

        File.WriteAllText(lhPath, "{broken-json", new UTF8Encoding(false));
        LoginHistoryService.RecordLogin(sb.Root, "legacy_1", DateTimeOffset.Now, "p6-test");
        var lhBaks = Directory.GetFiles(Path.GetDirectoryName(lhPath)!, "login-history.json.bak-*");
        Assert.Single(lhBaks);
        Assert.Equal("{broken-json", File.ReadAllText(lhBaks[0]));
        Assert.True(LoginHistoryService.Load(sb.Root).LastLogin.ContainsKey("legacy_1"));
        sb.Log($"LEGACY_LOGIN_HISTORY intervalEnabled=True corruptBakCount={lhBaks.Length} recovered=True");

        // 5) Legacy StarRail state.json without stopFile
        var legacyStateJson = """{"pid":12345,"startedAtUtc":"2026-12-29T01:00:00Z","task":"main","timeout":60,"finished":false}""";
        var parsedState = RunAllStateFile.TryParse(legacyStateJson);
        Assert.NotNull(parsedState);
        Assert.Equal(12345, parsedState!.Pid);
        Assert.Null(parsedState.StopFile);
        Assert.False(parsedState.Finished);
        sb.Log($"LEGACY_STARRAIL_STATE pid={parsedState.Pid} stopFileNull={parsedState.StopFile is null} finished={parsedState.Finished}");
    }

    [Fact]
    public void P6_03_BackupAndRestoreDrill()
    {
        using var sb = new TestSandbox("P6", "P6-03");
        Directory.CreateDirectory(Path.Combine(sb.Root, "StarRail"));

        var settingsPath = Path.Combine(sb.Root, "app-settings.json");
        var autoPath = Path.Combine(sb.Root, "automation.json");
        var accPath = Path.Combine(sb.Root, "accounts.json");
        var srAccPath = Path.Combine(sb.Root, "StarRail", "accounts.json");

        AppSettingsService.Save(sb.Root, new AppSettings { GenshinLaunchArgs = "-popupwindow", StarRailExe = @"C:\Fake\StarRail.exe" });
        Automation.Save(autoPath, new Automation { Retries = 2, Timeout = 77 });
        File.WriteAllText(accPath, """{"accounts":[{"id":"g_fake","uid":"100000001","enabled":true,"note":"g-note"}]}""", new UTF8Encoding(false));
        File.WriteAllText(srAccPath, """{"accounts":[{"uid":"200000001","name":"sr1","note":"init"}]}""", new UTF8Encoding(false));

        var files = new[] { settingsPath, autoPath, accPath, srAccPath };
        var origShas = files.ToDictionary(p => p, TestSandbox.FileSha256);

        // 1) SettingsArchive create -> corrupt -> apply -> exact SHA match
        var bakPath = SettingsArchive.Create(sb.Root);
        Assert.True(File.Exists(bakPath));
        foreach (var f in files) File.WriteAllText(f, "{corrupted", new UTF8Encoding(false));
        SettingsArchive.Apply(sb.Root, bakPath);
        foreach (var f in files)
            Assert.Equal(origShas[f], TestSandbox.FileSha256(f));
        Assert.Equal("-popupwindow", AppSettingsService.LoadStrict(sb.Root).GenshinLaunchArgs);
        Assert.Equal(77, Automation.Load(sb.Root).Timeout);
        sb.Log($"SETTINGS_ARCHIVE_RESTORE bakExists=True restoredAll4=True");

        // 2) Negative checks: tampered bak, illegal path key, broken inner JSON
        var tamperedBak = bakPath + ".tampered";
        var bakBytes = File.ReadAllBytes(bakPath);
        bakBytes[^1] ^= 0xFF;
        File.WriteAllBytes(tamperedBak, bakBytes);
        Assert.ThrowsAny<CryptographicException>(() => SettingsArchive.Apply(sb.Root, tamperedBak));

        var badKeyBak = Path.Combine(SettingsArchive.DirectoryPath(sb.Root), "bad-key.bak");
        var badKeyPayload = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, byte[]> { ["../evil.json"] = Encoding.UTF8.GetBytes("{}") });
        File.WriteAllBytes(badKeyBak, ProtectedData.Protect(badKeyPayload, null, DataProtectionScope.CurrentUser));
        Assert.Throws<InvalidDataException>(() => SettingsArchive.Apply(sb.Root, badKeyBak));

        var badJsonBak = Path.Combine(SettingsArchive.DirectoryPath(sb.Root), "bad-json.bak");
        var badJsonPayload = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, byte[]> { ["app-settings.json"] = Encoding.UTF8.GetBytes("{broken") });
        File.WriteAllBytes(badJsonBak, ProtectedData.Protect(badJsonPayload, null, DataProtectionScope.CurrentUser));
        Assert.ThrowsAny<JsonException>(() => SettingsArchive.Apply(sb.Root, badJsonBak));
        foreach (var f in files)
            Assert.Equal(origShas[f], TestSandbox.FileSha256(f));
        sb.Log("SETTINGS_ARCHIVE_NEGATIVE tampered/badKey/badJson rejected=True existingFilesUnchanged=True");

        // 3) AccountNotes rolling backup (5 edits -> keep latest 3) & restore
        var srRoot = Path.Combine(sb.Root, "StarRail");
        var prev = "init";
        for (var i = 1; i <= 5; i++)
        {
            var next = $"note-{i}";
            AccountNotes.Save(srRoot, rail: true, key: "200000001", uid: "200000001", original: prev, value: next);
            prev = next;
            Thread.Sleep(5);
        }
        var noteBaks = new DirectoryInfo(srRoot).GetFiles("accounts.json.bak-note-*")
            .OrderByDescending(f => f.Name, StringComparer.Ordinal).ToList();
        Assert.Equal(3, noteBaks.Count);
        File.WriteAllText(srAccPath, "{broken", new UTF8Encoding(false));
        File.Copy(noteBaks[0].FullName, srAccPath, overwrite: true);
        var restoredNote = AccountNotes.Read(srRoot, rail: true)["200000001"];
        Assert.Equal("note-4", restoredNote);
        sb.Log($"ACCOUNT_NOTES_BACKUP count={noteBaks.Count} restoredNote='{restoredNote}'");

        // 4) DayRun recovery when history file is missing, and non-overwrite when corrupted
        var today = DateTime.Today;
        var stamp = today.ToString("yyyyMMdd");
        var recRoot = Path.Combine(sb.Root, "recover-drill");
        var runDir = Path.Combine(recRoot, "out", "runs", stamp + "-090000");
        Directory.CreateDirectory(runDir);
        File.WriteAllText(Path.Combine(recRoot, "accounts.json"),
            """{"accounts":[{"id":"rec_1","uid":"300000001","enabled":true},{"id":"rec_2","uid":"300000002","enabled":true}]}""",
            new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(runDir, "rec_1.json"),
            """{"accountId":"rec_1","result":"success","failureReason":"","elapsedSec":42}""",
            new UTF8Encoding(false));
        DailyRunner.AddDoneState(recRoot, stamp, "rec_2");

        var histPath = DayRun.FileName(recRoot, today);
        Assert.False(File.Exists(histPath));
        var recovered = DayRun.Load(recRoot, today);
        Assert.True(File.Exists(histPath));
        Assert.Equal("成功", recovered.Rows["G:300000001"].State);
        Assert.Equal("跳过", recovered.Rows["G:300000002"].State);

        File.WriteAllText(histPath, "{corrupted-history", new UTF8Encoding(false));
        var corruptSha = TestSandbox.FileSha256(histPath);
        Assert.ThrowsAny<JsonException>(() => DayRun.Load(recRoot, today));
        Assert.Equal(corruptSha, TestSandbox.FileSha256(histPath));
        sb.Log($"DAYRUN_RECOVERY missingRecovered=2 corruptPreserved=True");
    }

    [Fact]
    public void P6_04_Win10DpiAndRemoteSessionChecks()
    {
        using var sb = new TestSandbox("P6", "P6-04");
        var src = TestSandbox.SourceRoot;

        var manifest = File.ReadAllText(Path.Combine(src, "ui-winui3", "app.manifest"), Encoding.UTF8);
        var csproj = File.ReadAllText(Path.Combine(src, "ui-winui3", "GenshinMulti.App.csproj"), Encoding.UTF8);
        var appearance = File.ReadAllText(Path.Combine(src, "ui-winui3", "MainWindow.Appearance.cs"), Encoding.UTF8);

        Assert.Contains("PerMonitorV2", manifest, StringComparison.Ordinal);
        Assert.Contains("true/pm", manifest, StringComparison.Ordinal);
        Assert.Contains("{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}", manifest, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("net10.0-windows10.0.19041.0", csproj, StringComparison.Ordinal);
        Assert.Contains("10.0.17763.0", csproj, StringComparison.Ordinal);
        Assert.Contains("<WindowsAppSDKSelfContained>true</WindowsAppSDKSelfContained>", csproj, StringComparison.Ordinal);

        Assert.Contains("SmRemoteSession = 0x1000", appearance, StringComparison.Ordinal);
        Assert.Contains("GetDpiForWindow", appearance, StringComparison.Ordinal);
        Assert.Contains("return dpi == 0 ? 96u : dpi;", appearance, StringComparison.Ordinal);
        Assert.Contains("GameViewer", appearance, StringComparison.Ordinal);
        Assert.Contains("Virtual", appearance, StringComparison.Ordinal);
        Assert.DoesNotContain("TitleBarHeightOption.Tall", appearance, StringComparison.Ordinal);

        // Verify exact geometry formula from MainWindow.Appearance.cs lines 215-242, 281-287
        const int MinWidth = 1080, MinHeight = 720, DefaultWidth = 1280, DefaultHeight = 820;
        static int CenterInWorkArea(int waPos, int waSize, int size)
        {
            int min = waPos + 8;
            int max = waPos + waSize - 8 - size;
            if (max < min) return waPos;
            return Math.Clamp(waPos + (waSize - size) / 2, min, max);
        }

        int[] dpis = { 96, 120, 144, 192 };
        (int W, int H)[] workAreas = { (1024, 768), (1920, 1080), (3840, 2160) };
        var checkedCases = 0;
        foreach (var dpi in dpis)
        {
            var scale = dpi / 96.0;
            foreach (var (waPxW, waPxH) in workAreas)
            {
                double waDipW = waPxW * 96.0 / dpi;
                double waDipH = waPxH * 96.0 / dpi;
                double minDipW = Math.Min(Math.Min(MinWidth, Math.Max(720, waDipW - 16)), waDipW);
                double minDipH = Math.Min(Math.Min(MinHeight, Math.Max(560, waDipH - 16)), waDipH);
                double targetDipW = Math.Min(Math.Min(DefaultWidth, Math.Max(minDipW, waDipW - 24)), waDipW);
                double targetDipH = Math.Min(Math.Min(DefaultHeight, Math.Max(minDipH, waDipH - 24)), waDipH);
                int targetPxW = (int)Math.Round(targetDipW * scale);
                int targetPxH = (int)Math.Round(targetDipH * scale);
                int minPxW = (int)Math.Round(minDipW * scale);
                int minPxH = (int)Math.Round(minDipH * scale);
                int x = CenterInWorkArea(0, waPxW, targetPxW);
                int y = CenterInWorkArea(0, waPxH, targetPxH);

                Assert.InRange(minPxW, 1, targetPxW);
                Assert.InRange(minPxH, 1, targetPxH);
                Assert.InRange(targetPxW, 1, waPxW);
                Assert.InRange(targetPxH, 1, waPxH);
                Assert.InRange(x, 0, Math.Max(0, waPxW - targetPxW));
                Assert.InRange(y, 0, Math.Max(0, waPxH - targetPxH));
                sb.Log($"GEOM dpi={dpi} wa={waPxW}x{waPxH} minPx={minPxW}x{minPxH} targetPx={targetPxW}x{targetPxH} pos=({x},{y})");
                checkedCases++;
            }
        }

        sb.Log($"HOST os={Environment.OSVersion.VersionString} session={System.Diagnostics.Process.GetCurrentProcess().SessionId} interactive={Environment.UserInteractive} cases={checkedCases}");
        Assert.Equal(12, checkedCases);
    }
}
