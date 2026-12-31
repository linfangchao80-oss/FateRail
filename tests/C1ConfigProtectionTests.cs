using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dual.Web;
using Xunit;

namespace GenshinMulti.Tests;

public sealed class C1ConfigProtectionTests
{
    private static AppSettings MakeRealisticFakeSettings() => new()
    {
        TrayHintShown = true,
        StarRailExe = @"C:\Fake\StarRail\StarRail.exe",
        GenshinLaunchArgs = "-popupwindow -screen-width 1280",
        Schedule = new ScheduleSettings { Enabled = true, WindowStart = "10:15", WindowEnd = "11:00", BothGames = true, AccountIds = new[] { "fake_acc_1" }, RailUids = new[] { "100000001" } },
        QqNotify = new QqNotifySettings { Enabled = true, AppId = "FAKE_APP_ID_123", GroupOpenId = "FAKE_GROUP_OPENID_456" }
    };

    private static Automation MakeRealisticFakeAutomation() => new()
    { Retries = 2, Timeout = 75, Makeup = true, CatchUp = false, Details = true };

    [Fact]
    public void C1_01_MissingConfigs_ReturnDefaultsAndSaveCleanly()
    {
        using var sb = new TestSandbox("C1", "C1-01");
        var settingsPath = AppSettingsService.SettingsPath(sb.Root);
        var autoPath = Path.Combine(sb.Root, "automation.json");

        var s = AppSettingsService.Load(sb.Root, out var sErr);
        var a = Automation.Load(sb.Root);
        sb.Log($"MISSING_LOAD sErr={sErr ?? "null"} sDefaultStart={s.Schedule.WindowStart} aDefaultTimeout={a.Timeout} aDefaultRetries={a.Retries}");
        Assert.Null(sErr);
        Assert.Equal("11:30", s.Schedule.WindowStart);
        Assert.Equal(90, a.Timeout);

        AppSettingsService.Save(sb.Root, s);
        Automation.Save(autoPath, a);
        sb.Log($"AFTER_FIRST_SAVE settingsBytes={TestSandbox.FileLength(settingsPath)} settingsBom={TestSandbox.HasUtf8Bom(settingsPath)} autoBytes={TestSandbox.FileLength(autoPath)} autoBom={TestSandbox.HasUtf8Bom(autoPath)}");
        Assert.True(File.Exists(settingsPath));
        Assert.True(File.Exists(autoPath));
        Assert.False(TestSandbox.HasUtf8Bom(settingsPath));
        Assert.False(TestSandbox.HasUtf8Bom(autoPath));
    }

    [Fact]
    public async Task C1_02_CorruptedConfigs_DesktopAndWebSave_MustNotOverwriteOriginal()
    {
        using var sb = new TestSandbox("C1", "C1-02");
        var settingsPath = AppSettingsService.SettingsPath(sb.Root);
        var autoPath = Path.Combine(sb.Root, "automation.json");

        const string brokenSettings = "{\r\n  \"QqNotify\": { \"AppId\": \"FAKE_APP_ID_123\", \"Enabled\": true },\r\n  \"StarRailExe\": \"C:\\\\Fake\\\\SR.exe\"";
        const string brokenAuto = "{\"Retries\":2,\"Timeout\":75";
        File.WriteAllText(settingsPath, brokenSettings, new UTF8Encoding(false));
        File.WriteAllText(autoPath, brokenAuto, new UTF8Encoding(false));

        var sHashBefore = TestSandbox.FileSha256(settingsPath);
        var sLenBefore = TestSandbox.FileLength(settingsPath);
        var aHashBefore = TestSandbox.FileSha256(autoPath);

        var loadedDesktop = AppSettingsService.Load(sb.Root);
        loadedDesktop.GenshinLaunchArgs = "-popupwindow";
        Exception? desktopSaveEx = null;
        try { AppSettingsService.Save(sb.Root, loadedDesktop); } catch (Exception ex) { desktopSaveEx = ex; }

        var sHashAfterDesktop = TestSandbox.FileSha256(settingsPath);
        var sLenAfterDesktop = TestSandbox.FileLength(settingsPath);
        var sContentAfterDesktop = File.ReadAllText(settingsPath);
        sb.Log($"DESKTOP_SETTINGS beforeLen={sLenBefore} beforeSha={sHashBefore} afterLen={sLenAfterDesktop} afterSha={sHashAfterDesktop} overwritten={sHashBefore != sHashAfterDesktop} keptAppId={sContentAfterDesktop.Contains("FAKE_APP_ID_123", StringComparison.Ordinal)} desktopSaveEx={desktopSaveEx?.GetType().Name ?? "none"} msg={desktopSaveEx?.Message}");
        Assert.NotNull(desktopSaveEx);
        Assert.Equal(sHashBefore, sHashAfterDesktop);

        Exception? autoEx = null;
        try { _ = Automation.Load(sb.Root); } catch (Exception ex) { autoEx = ex; }
        var aHashAfterWeb = TestSandbox.FileSha256(autoPath);
        sb.Log($"AUTO_LOAD_CORRUPT threw={autoEx?.GetType().Name ?? "none"} msg={autoEx?.Message} unchanged={aHashBefore == aHashAfterWeb}");
        Assert.IsType<JsonException>(autoEx);
        Assert.Equal(aHashBefore, aHashAfterWeb);

        File.WriteAllText(settingsPath, brokenSettings, new UTF8Encoding(false));
        var sHashBeforeWeb = TestSandbox.FileSha256(settingsPath);
        var port = TestSandbox.GetFreeLoopbackPort();
        var pwd = "TestPassword-C102-Safe";
        await using var server = new PanelServer(WebConfig.Create(true, port, pwd), (cmd, ct) =>
        {
            if (cmd.action == "notices")
            {
                try
                {
                    AppSettingsService.UpdateStrict(sb.Root, st => st.QqNotify.Enabled = false);
                    return Task.FromResult(Reply.Ok("saved"));
                }
                catch (InvalidDataException ex) { return Task.FromResult(Reply.Error(ex.Message)); }
                catch (IOException ex) { return Task.FromResult(Reply.Error(ex.Message)); }
                catch (InvalidOperationException ex) { return Task.FromResult(Reply.Error(ex.Message)); }
            }
            return Task.FromResult(Reply.Error("unsupported"));
        }, loopback: true);
        await server.StartAsync();
        var (status, body) = await TestSandbox.SendWebCommandAsync(port, pwd,
            new WebCommand("notices", notices: new NoticeEdit(false, true, true, true, true, true, true, true)));
        var sHashAfterWeb = TestSandbox.FileSha256(settingsPath);
        sb.Log($"WEB_SETTINGS status={(int)status} body={body} beforeSha={sHashBeforeWeb} afterSha={sHashAfterWeb} overwritten={sHashBeforeWeb != sHashAfterWeb}");

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal(sHashBeforeWeb, sHashAfterWeb);
    }

    [Fact]
    public async Task C1_03_ExclusiveLock50ms_AppSettingsAndAutomation_ShouldNotWipeConfig()
    {
        using var sb = new TestSandbox("C1", "C1-03");
        var settingsPath = AppSettingsService.SettingsPath(sb.Root);
        var autoPath = Path.Combine(sb.Root, "automation.json");
        AppSettingsService.Save(sb.Root, MakeRealisticFakeSettings());
        Automation.Save(autoPath, MakeRealisticFakeAutomation());
        var sHashBefore = TestSandbox.FileSha256(settingsPath);
        var aHashBefore = TestSandbox.FileSha256(autoPath);

        var lockedReady = new ManualResetEventSlim(false);
        var locker = Task.Run(() =>
        {
            using var fs = new FileStream(settingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            lockedReady.Set();
            Thread.Sleep(50);
        });
        Assert.True(lockedReady.Wait(2000));
        var loadedDuringLock = AppSettingsService.Load(sb.Root, out var loadErr);
        await locker;
        loadedDuringLock.GenshinLaunchArgs = "-newarg";
        AppSettingsService.Save(sb.Root, loadedDuringLock);

        var reloaded = AppSettingsService.Load(sb.Root, out var reloadErr);
        var sHashAfter = TestSandbox.FileSha256(settingsPath);
        var wipedAppId = string.IsNullOrEmpty(reloaded.QqNotify.AppId);
        sb.Log($"SETTINGS_LOCK_50MS loadErr={loadErr ?? "null"} reloadErr={reloadErr ?? "null"} beforeSha={sHashBefore} afterSha={sHashAfter} preservedAppId='{reloaded.QqNotify.AppId}' preservedStarRailExe='{reloaded.StarRailExe}' wiped={wipedAppId}");

        var aLockedReady = new ManualResetEventSlim(false);
        var aLocker = Task.Run(() =>
        {
            using var fs = new FileStream(autoPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            aLockedReady.Set();
            Thread.Sleep(50);
        });
        Assert.True(aLockedReady.Wait(2000));
        Exception? autoLockEx = null;
        try { _ = Automation.Load(sb.Root); } catch (Exception ex) { autoLockEx = ex; }
        await aLocker;
        var aHashAfter = TestSandbox.FileSha256(autoPath);
        sb.Log($"AUTO_LOCK_50MS threw={autoLockEx?.GetType().Name ?? "none"} msg={autoLockEx?.Message} unchanged={aHashBefore == aHashAfter}");

        Assert.False(wipedAppId, $"瞬时 50ms 文件占用导致 AppSettingsService.Load 回落空对象并在保存后抹除 QqNotify.AppId 与 StarRailExe！（loadErr={loadErr}）");
        Assert.Null(autoLockEx);
    }

    [Fact]
    public async Task C1_04_ExclusiveLockOver1s_ShouldAbortWriteAndKeepOriginalBytes()
    {
        using var sb = new TestSandbox("C1", "C1-04");
        var settingsPath = AppSettingsService.SettingsPath(sb.Root);
        var autoPath = Path.Combine(sb.Root, "automation.json");
        AppSettingsService.Save(sb.Root, MakeRealisticFakeSettings());
        Automation.Save(autoPath, MakeRealisticFakeAutomation());
        var sHashBefore = TestSandbox.FileSha256(settingsPath);
        var aHashBefore = TestSandbox.FileSha256(autoPath);

        var lockedReady = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        var locker = Task.Run(() =>
        {
            using var fs1 = new FileStream(settingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using var fs2 = new FileStream(autoPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            lockedReady.Set();
            release.Wait(TimeSpan.FromSeconds(5));
        });
        try
        {
            Assert.True(lockedReady.Wait(2000));
            await Task.Delay(50);
            var sLoaded = AppSettingsService.Load(sb.Root, out var sErr);
            Exception? sSaveEx = null;
            try { sLoaded.GenshinLaunchArgs = "-overwrite-attempt"; AppSettingsService.Save(sb.Root, sLoaded); }
            catch (Exception ex) { sSaveEx = ex; }

            Exception? aLoadEx = null;
            try { _ = Automation.Load(sb.Root); } catch (Exception ex) { aLoadEx = ex; }

            Thread.Sleep(1500);
            release.Set();
            await locker;

            var sHashAfter = TestSandbox.FileSha256(settingsPath);
            var aHashAfter = TestSandbox.FileSha256(autoPath);
            sb.Log($"LOCK_1500MS settingsLoadErr={sErr ?? "null"} settingsSaveEx={sSaveEx?.GetType().Name ?? "none"}({sSaveEx?.Message}) settingsUnchanged={sHashBefore == sHashAfter}");
            sb.Log($"LOCK_1500MS autoLoadEx={aLoadEx?.GetType().Name ?? "none"} autoUnchanged={aHashBefore == aHashAfter}");

            Assert.True(sSaveEx != null, "长时间独占锁下 AppSettingsService.Save 应明确失败保护原文件。");
            Assert.Equal(sHashBefore, sHashAfter);
            Assert.Equal(aHashBefore, aHashAfter);
        }
        finally
        {
            release.Set();
            await locker;
        }
    }

    [Fact]
    public async Task C1_05_ClassificationAndImplicitPaths_NeverOverwriteCorruptedConfigs()
    {
        using var sb = new TestSandbox("C1", "C1-05");
        var settingsPath = AppSettingsService.SettingsPath(sb.Root);
        var autoPath = Path.Combine(sb.Root, "automation.json");

        var missingSettings = AppSettingsService.LoadForRead(sb.Root);
        var missingAuto = Automation.LoadForRead(sb.Root);
        sb.Log($"CLASSIFICATION_MISSING settings={missingSettings.Status} settingsErr={missingSettings.Error ?? "null"} auto={missingAuto.Status} autoErr={missingAuto.Error ?? "null"}");
        Assert.Equal(ConfigLoadStatus.Missing, missingSettings.Status);
        Assert.Null(missingSettings.Error);
        Assert.Equal(ConfigLoadStatus.Missing, missingAuto.Status);
        Assert.Null(missingAuto.Error);

        AppSettingsService.Save(sb.Root, MakeRealisticFakeSettings());
        Automation.Save(autoPath, MakeRealisticFakeAutomation());
        var okSettings = AppSettingsService.LoadForRead(sb.Root);
        var okAuto = Automation.LoadForRead(sb.Root);
        sb.Log($"CLASSIFICATION_OK settings={okSettings.Status} settingsErr={okSettings.Error ?? "null"} settingsFallback={okSettings.Value.LoadedFromFallback} auto={okAuto.Status} autoErr={okAuto.Error ?? "null"}");
        Assert.Equal(ConfigLoadStatus.Ok, okSettings.Status);
        Assert.Null(okSettings.Error);
        Assert.False(okSettings.Value.LoadedFromFallback);
        Assert.Equal(ConfigLoadStatus.Ok, okAuto.Status);
        Assert.Null(okAuto.Error);

        const string brokenSettings = "{\r\n  \"QqNotify\": { \"AppId\": \"FAKE_APP_ID_123\", \"Enabled\": true },\r\n  \"StarRailExe\": \"C:\\\\Fake\\\\SR.exe\"";
        const string brokenAuto = "{\"Retries\":2,\"Timeout\":75";
        File.WriteAllText(settingsPath, brokenSettings, new UTF8Encoding(false));
        File.WriteAllText(autoPath, brokenAuto, new UTF8Encoding(false));
        var corruptedSettingsHash = TestSandbox.FileSha256(settingsPath);
        var corruptedAutoHash = TestSandbox.FileSha256(autoPath);
        var corruptedSettings = AppSettingsService.LoadForRead(sb.Root);
        var corruptedAuto = Automation.LoadForRead(sb.Root);
        var settingsUpdateEx = Assert.Throws<InvalidDataException>(() =>
            AppSettingsService.UpdateStrict(sb.Root, st => st.QqNotify.Enabled = false));
        var autoUpdateEx = Assert.Throws<JsonException>(() =>
            Automation.UpdateStrict(sb.Root, a => a.Retries = 1));
        var settingsAfterCorrupted = TestSandbox.FileSha256(settingsPath);
        var autoAfterCorrupted = TestSandbox.FileSha256(autoPath);
        sb.Log($"CLASSIFICATION_CORRUPTED_TRUNCATED settings={corruptedSettings.Status} settingsErr={corruptedSettings.Error ?? "null"} settingsUpdateEx={settingsUpdateEx.GetType().Name} settingsUnchanged={corruptedSettingsHash == settingsAfterCorrupted}");
        sb.Log($"CLASSIFICATION_CORRUPTED_TRUNCATED auto={corruptedAuto.Status} autoErr={corruptedAuto.Error ?? "null"} autoUpdateEx={autoUpdateEx.GetType().Name} autoUnchanged={corruptedAutoHash == autoAfterCorrupted}");
        Assert.Equal(ConfigLoadStatus.Corrupted, corruptedSettings.Status);
        Assert.False(string.IsNullOrWhiteSpace(corruptedSettings.Error));
        Assert.Equal(corruptedSettingsHash, settingsAfterCorrupted);
        Assert.Equal(ConfigLoadStatus.Corrupted, corruptedAuto.Status);
        Assert.False(string.IsNullOrWhiteSpace(corruptedAuto.Error));
        Assert.Equal(corruptedAutoHash, autoAfterCorrupted);

        File.WriteAllText(settingsPath, " \r\n\t", new UTF8Encoding(false));
        var blankSettingsHash = TestSandbox.FileSha256(settingsPath);
        var blankSettings = AppSettingsService.LoadForRead(sb.Root);
        var blankUpdateEx = Assert.Throws<InvalidDataException>(() =>
            AppSettingsService.UpdateStrict(sb.Root, st => st.QqNotify.Enabled = false));
        var blankSettingsAfter = TestSandbox.FileSha256(settingsPath);
        sb.Log($"CLASSIFICATION_CORRUPTED_BLANK settings={blankSettings.Status} error={blankSettings.Error ?? "null"} updateEx={blankUpdateEx.GetType().Name} unchanged={blankSettingsHash == blankSettingsAfter}");
        Assert.Equal(ConfigLoadStatus.Corrupted, blankSettings.Status);
        Assert.False(string.IsNullOrWhiteSpace(blankSettings.Error));
        Assert.Equal(blankSettingsHash, blankSettingsAfter);

        File.WriteAllText(autoPath, "{\"Retries\":99}", new UTF8Encoding(false));
        var invalidRangeHash = TestSandbox.FileSha256(autoPath);
        var invalidRangeAuto = Automation.LoadForRead(sb.Root);
        var invalidRangeUpdateEx = Assert.Throws<InvalidDataException>(() =>
            Automation.UpdateStrict(sb.Root, a => a.Retries = 2));
        var invalidRangeAfter = TestSandbox.FileSha256(autoPath);
        sb.Log($"CLASSIFICATION_CORRUPTED_RANGE auto={invalidRangeAuto.Status} error={invalidRangeAuto.Error ?? "null"} updateEx={invalidRangeUpdateEx.GetType().Name} unchanged={invalidRangeHash == invalidRangeAfter}");
        Assert.Equal(ConfigLoadStatus.Corrupted, invalidRangeAuto.Status);
        Assert.False(string.IsNullOrWhiteSpace(invalidRangeAuto.Error));
        Assert.Equal(invalidRangeHash, invalidRangeAfter);

        File.Delete(settingsPath);
        File.Delete(autoPath);
        AppSettingsService.Save(sb.Root, MakeRealisticFakeSettings());
        Automation.Save(autoPath, MakeRealisticFakeAutomation());

        async Task AssertLockedAsync(
            string path,
            Func<(ConfigLoadStatus Status, string? Error)> loadForRead,
            Action updateStrict,
            string label)
        {
            var hashBefore = TestSandbox.FileSha256(path);
            using var lockedReady = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            var locker = Task.Run(() =>
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                lockedReady.Set();
                release.Wait();
            });
            try
            {
                Assert.True(lockedReady.Wait(2000));
                var minimumHold = Task.Delay(1500);
                var readRetriesBefore = Volatile.Read(ref JsonFile.TotalReadRetries);
                var locked = loadForRead();
                var readRetriesAfter = Volatile.Read(ref JsonFile.TotalReadRetries);
                var updateEx = Assert.Throws<IOException>(updateStrict);
                sb.Log($"CLASSIFICATION_LOCKED {label} status={locked.Status} error={locked.Error ?? "null"} readRetriesBefore={readRetriesBefore} readRetriesAfter={readRetriesAfter} updateEx={updateEx.GetType().Name} msg={updateEx.Message}");
                Assert.Equal(ConfigLoadStatus.Locked, locked.Status);
                Assert.False(string.IsNullOrWhiteSpace(locked.Error));
                Assert.True(readRetriesAfter > readRetriesBefore, $"{label} should increase JSON read retries while locked.");
                await minimumHold;
            }
            finally
            {
                release.Set();
                await locker;
            }
            var hashAfter = TestSandbox.FileSha256(path);
            sb.Log($"CLASSIFICATION_LOCKED {label} beforeSha={hashBefore} afterSha={hashAfter} unchanged={hashBefore == hashAfter}");
            Assert.Equal(hashBefore, hashAfter);
        }

        await AssertLockedAsync(settingsPath,
            () =>
            {
                var result = AppSettingsService.LoadForRead(sb.Root);
                return (result.Status, result.Error);
            },
            () => AppSettingsService.UpdateStrict(sb.Root, st => st.QqNotify.Enabled = false),
            "SETTINGS");
        await AssertLockedAsync(autoPath,
            () =>
            {
                var result = Automation.LoadForRead(sb.Root);
                return (result.Status, result.Error);
            },
            () => Automation.UpdateStrict(sb.Root, a => a.Retries = 2),
            "AUTOMATION");

        File.WriteAllText(settingsPath, brokenSettings, new UTF8Encoding(false));
        var fallbackHash = TestSandbox.FileSha256(settingsPath);
        var fb = AppSettingsService.Load(sb.Root);
        var cloned = fb.Clone();
        Assert.True(cloned.LoadedFromFallback);
        var cloneSaveEx = Assert.Throws<InvalidOperationException>(() => AppSettingsService.Save(sb.Root, cloned));
        var hashAfterCloneSave = TestSandbox.FileSha256(settingsPath);
        sb.Log($"CLONE_FALLBACK fbFallback={fb.LoadedFromFallback} fbStatus={fb.LoadStatus} fbError={fb.LoadError ?? "null"} clonedFallback={cloned.LoadedFromFallback} saveEx={cloneSaveEx.GetType().Name} unchanged={fallbackHash == hashAfterCloneSave}");
        Assert.Equal(fallbackHash, hashAfterCloneSave);

        var fresh = new AppSettings();
        var freshSaveEx = Assert.Throws<InvalidDataException>(() => AppSettingsService.Save(sb.Root, fresh));
        var hashAfterFreshSave = TestSandbox.FileSha256(settingsPath);
        sb.Log($"FRESH_SETTINGS_CORRUPTED saveEx={freshSaveEx.GetType().Name} msg={freshSaveEx.Message} unchanged={fallbackHash == hashAfterFreshSave}");
        Assert.Equal(fallbackHash, hashAfterFreshSave);

        var dayRunPath = DayRun.FileName(sb.Root, DateTime.Today);
        File.WriteAllText(dayRunPath, brokenAuto, new UTF8Encoding(false));
        var dayRunHash = TestSandbox.FileSha256(dayRunPath);
        var dayRunEx = Assert.Throws<JsonException>(() => DayRun.Load(sb.Root, DateTime.Today));
        var dayRunHashAfter = TestSandbox.FileSha256(dayRunPath);
        sb.Log($"DAY_RUN_CORRUPTED threw={dayRunEx.GetType().Name} msg={dayRunEx.Message} unchanged={dayRunHash == dayRunHashAfter}");
        Assert.Equal(dayRunHash, dayRunHashAfter);

        var tmpFiles = Directory.EnumerateFiles(sb.Root, "*.tmp", SearchOption.AllDirectories).ToArray();
        sb.Log($"NO_TMP_RESIDUE count={tmpFiles.Length} files={string.Join(", ", tmpFiles)}");
        Assert.Empty(tmpFiles);
    }
}
