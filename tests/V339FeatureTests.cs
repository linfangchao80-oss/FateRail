using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace GenshinMulti.Tests;

public sealed class V339FeatureTests
{
    private sealed class TempDir : IDisposable
    {
        public string Path { get; }

        public TempDir(string prefix)
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"v339-{prefix}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public void Dispose()
        {
            try { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); } catch { }
        }
    }

    private static (int ExitCode, string StdOut, string StdErr) RunPwsh(string scriptPath, params string[] args)
    {
        var psi = new ProcessStartInfo("pwsh")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(scriptPath);
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi)!;
        var outText = proc.StandardOutput.ReadToEnd();
        var errText = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        return (proc.ExitCode, outText, errText);
    }

    private static string ResolveSourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "StarRail", "lib", "AccountRegistry.psm1")) &&
                File.Exists(Path.Combine(dir.FullName, "StarRail", "core", "Manage-Accounts.ps1")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return TestSandbox.SourceRoot;
    }

    [Fact]
    public void StarRailPath_ValidationNormalizeAndOptimisticLock()
    {
        using var tmp = new TempDir("srpath");
        var gameDir = Directory.CreateDirectory(Path.Combine(tmp.Path, "Star Rail Game")).FullName;
        var exe = Path.Combine(gameDir, "StarRail.exe");

        Assert.Null(StarRailPath.Error("", allowEmpty: true));
        Assert.NotNull(StarRailPath.Error("", allowEmpty: false));
        Assert.NotNull(StarRailPath.Error("StarRail.exe", allowEmpty: false));
        Assert.NotNull(StarRailPath.Error(Path.Combine(gameDir, "YuanShen.exe"), allowEmpty: false));
        Assert.NotNull(StarRailPath.Error(exe, allowEmpty: false));
        Assert.Throws<InvalidOperationException>(() => StarRailPath.Require(null, allowEmpty: false));
        Assert.Equal("", StarRailPath.Require("   ", allowEmpty: true));

        Assert.Equal(Path.GetFullPath(exe), StarRailPath.NormalizeInput($" \"{gameDir}\" "));
        File.WriteAllText(exe, "fixture");
        Assert.Null(StarRailPath.Error(exe, allowEmpty: false));
        Assert.Equal(Path.GetFullPath(exe), StarRailPath.Detect(exe));

        var saved = StarRailPath.Save(tmp.Path, $"\"{gameDir}\"");
        Assert.Equal(Path.GetFullPath(exe), saved.StarRailExe);

        var rev1 = ConfigRevision.ComputeSettings(AppSettingsService.LoadStrict(tmp.Path));
        var cleared = StarRailPath.Save(tmp.Path, "", rev1);
        Assert.Equal("", cleared.StarRailExe);

        Assert.Throws<ConfigConflictException>(() => StarRailPath.Save(tmp.Path, exe, rev1));
        Assert.Equal("", AppSettingsService.LoadStrict(tmp.Path).StarRailExe);

        var fictional = new AppSettings { StarRailExe = @"Z:\NonExistent\StarRail.exe" };
        AppSettingsService.Save(tmp.Path, fictional);
        Assert.Equal(@"Z:\NonExistent\StarRail.exe", AppSettingsService.LoadStrict(tmp.Path).StarRailExe);
    }

    [Fact]
    public void ScheduleSettings_ResolveRailAccounts_ClassifiesAndDedupes()
    {
        var schedule = new ScheduleSettings
        {
            RailUids = new[] { " 1001 ", "1002", "1001", "1003", "", "  ", "1004" }
        };
        var state = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["1001"] = true,
            ["1002"] = false,
            ["1004"] = true,
        };

        var result = schedule.ResolveRailAccounts(state);
        Assert.Equal(new[] { "1001", "1004" }, result.SelectedUids);
        Assert.Equal(new[] { "1002" }, result.DisabledUids);
        Assert.Equal(new[] { "1003" }, result.MissingUids);
    }

    [Fact]
    public void GenshinPickStore_DefaultsPersistencePruningAndMigration()
    {
        using var tmp = new TempDir("picks");
        var accounts = new List<AccountConfig>
        {
            new() { Id = "main", Enabled = true },
            new() { Id = "disabled", Enabled = false },
            new() { Id = "alt", Enabled = true },
        };

        Assert.Null(GenshinPickStore.TryLoad(tmp.Path));
        Assert.True(GenshinPickStore.ResolveEffectivePicks(null, accounts).SetEquals(new[] { "main", "alt" }));

        GenshinPickStore.SaveAtomic(tmp.Path, new[] { "main", "disabled", "missing", "main" });
        var file = GenshinPickStore.GetPath(tmp.Path);
        Assert.True(File.Exists(file));
        Assert.False(TestSandbox.HasUtf8Bom(file));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, "*.tmp"));

        var loaded = GenshinPickStore.TryLoad(tmp.Path)!;
        Assert.True(loaded.SetEquals(new[] { "main", "disabled", "missing" }));
        Assert.True(GenshinPickStore.ResolveEffectivePicks(loaded, accounts).SetEquals(new[] { "main" }));

        GenshinPickStore.MigrateRenamedId(tmp.Path, "main", "main_v2");
        Assert.True(GenshinPickStore.TryLoad(tmp.Path)!.SetEquals(new[] { "main_v2", "disabled", "missing" }));

        File.WriteAllText(file, "{not-valid-json", new UTF8Encoding(false));
        var warnings = new List<string>();
        var recovered = GenshinPickStore.TryLoad(tmp.Path, warnings.Add);
        Assert.NotNull(recovered);
        Assert.Empty(recovered!);
        Assert.Single(warnings);
    }

    [Fact]
    public async Task AccountRegistry_And_ManageAccounts_EnabledDeleteBackupAndPhaseLock()
    {
        using var tmp = new TempDir("sr-cli");
        var srcRoot = ResolveSourceRoot();
        var srRoot = Path.Combine(tmp.Path, "StarRail");
        var libDir = Directory.CreateDirectory(Path.Combine(srRoot, "lib")).FullName;
        var coreDir = Directory.CreateDirectory(Path.Combine(srRoot, "core")).FullName;
        var credsDir = Directory.CreateDirectory(Path.Combine(srRoot, "out", "srcreds")).FullName;

        foreach (var f in Directory.GetFiles(Path.Combine(srcRoot, "StarRail", "lib"), "*.psm1"))
            File.Copy(f, Path.Combine(libDir, Path.GetFileName(f)), overwrite: true);
        var manageScript = Path.Combine(coreDir, "Manage-Accounts.ps1");
        File.Copy(Path.Combine(srcRoot, "StarRail", "core", "Manage-Accounts.ps1"), manageScript, overwrite: true);

        var registryPath = Path.Combine(srRoot, "accounts.json");
        var snap1 = "A_1001.lkcred";
        var snap2 = "A_1002.lkcred";
        var snapShared = "shared.lkcred";
        var snapPre = "_pre-restore-1005.lkcred";
        var evilOutside = Path.Combine(srRoot, "out", "evil.lkcred");
        File.WriteAllText(Path.Combine(credsDir, snap1), "dummy1");
        File.WriteAllText(Path.Combine(credsDir, snap2), "dummy2");
        File.WriteAllText(Path.Combine(credsDir, snapShared), "dummy-shared");
        File.WriteAllText(Path.Combine(credsDir, snapPre), "dummy-pre");
        File.WriteAllText(evilOutside, "keep-me");

        var initial = """
{
  "schema": 2,
  "accounts": [
    { "uid": "1001", "name": "One", "server": "cn", "snapshot": "A_1001.lkcred", "capturedAtUtc": "2026-12-28T00:00:00.000Z", "note": "" },
    { "uid": "1002", "name": "Two", "server": "cn", "snapshot": "A_1002.lkcred", "capturedAtUtc": "2026-12-28T00:00:00.000Z", "note": "" },
    { "uid": "1003", "name": "SharedA", "server": "cn", "snapshot": "shared.lkcred", "capturedAtUtc": "2026-12-28T00:00:00.000Z", "note": "" },
    { "uid": "1004", "name": "SharedB", "server": "cn", "snapshot": "shared.lkcred", "capturedAtUtc": "2026-12-28T00:00:00.000Z", "note": "" },
    { "uid": "1005", "name": "PreRestore", "server": "cn", "snapshot": "_pre-restore-1005.lkcred", "capturedAtUtc": "2026-12-28T00:00:00.000Z", "note": "" },
    { "uid": "1006", "name": "Traversal", "server": "cn", "snapshot": "..\\evil.lkcred", "capturedAtUtc": "2026-12-28T00:00:00.000Z", "note": "" }
  ]
}
""";
        File.WriteAllText(registryPath, initial, new UTF8Encoding(false));

        var list1 = RunPwsh(manageScript, "-Action", "List", "-RegistryPath", registryPath, "-Json");
        Assert.True(list1.ExitCode == 0, list1.StdOut + list1.StdErr);
        using (var doc = JsonDocument.Parse(list1.StdOut))
        {
            Assert.All(doc.RootElement.EnumerateArray(), el => Assert.True(el.GetProperty("Enabled").GetBoolean()));
        }

        var setOff = RunPwsh(manageScript, "-Action", "SetEnabled", "-TargetUid", "1001", "-Enabled", "false", "-RegistryPath", registryPath, "-Json");
        Assert.True(setOff.ExitCode == 0, setOff.StdOut + setOff.StdErr);
        using (var doc = JsonDocument.Parse(setOff.StdOut))
        {
            Assert.False(doc.RootElement.GetProperty("enabled").GetBoolean());
            Assert.True(File.Exists(doc.RootElement.GetProperty("backupPath").GetString()!));
        }

        var list2 = RunPwsh(manageScript, "-Action", "List", "-RegistryPath", registryPath, "-Json");
        Assert.Equal(0, list2.ExitCode);
        using (var doc = JsonDocument.Parse(list2.StdOut))
        {
            var row1001 = doc.RootElement.EnumerateArray().Single(e => e.GetProperty("Uid").GetString() == "1001");
            Assert.False(row1001.GetProperty("Enabled").GetBoolean());
        }

        var fakeExe = Path.Combine(tmp.Path, "m7a-inst", "m7a.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(fakeExe)!);
        File.WriteAllText(fakeExe, "stub");
        var bindRes = RunPwsh(manageScript, "-Action", "BindInstance", "-TargetUid", "1001", "-M7aExe", fakeExe, "-RegistryPath", registryPath, "-Json");
        Assert.True(bindRes.ExitCode == 0, bindRes.StdOut + bindRes.StdErr);
        var unbindRes = RunPwsh(manageScript, "-Action", "UnbindInstance", "-TargetUid", "1001", "-RegistryPath", registryPath, "-Json");
        Assert.True(unbindRes.ExitCode == 0, unbindRes.StdOut + unbindRes.StdErr);
        var regAfterBind = JsonNode.Parse(File.ReadAllText(registryPath, Encoding.UTF8))!["accounts"]!.AsArray()
            .Single(x => x!["uid"]!.ToString() == "1001")!;
        Assert.False(regAfterBind["enabled"]!.GetValue<bool>());

        var delKeep = RunPwsh(manageScript, "-Action", "Delete", "-TargetUid", "1001", "-RegistryPath", registryPath, "-Json");
        Assert.True(delKeep.ExitCode == 0, delKeep.StdOut + delKeep.StdErr);
        Assert.True(File.Exists(Path.Combine(credsDir, snap1)));
        using (var doc = JsonDocument.Parse(delKeep.StdOut))
        {
            Assert.False(doc.RootElement.GetProperty("snapshotDeleted").GetBoolean());
            Assert.True(File.Exists(doc.RootElement.GetProperty("backupPath").GetString()!));
        }

        var delSnap = RunPwsh(manageScript, "-Action", "Delete", "-TargetUid", "1002", "-DeleteSnapshot", "-RegistryPath", registryPath, "-Json");
        Assert.True(delSnap.ExitCode == 0, delSnap.StdOut + delSnap.StdErr);
        Assert.False(File.Exists(Path.Combine(credsDir, snap2)));
        using (var doc = JsonDocument.Parse(delSnap.StdOut))
        {
            Assert.True(doc.RootElement.GetProperty("snapshotDeleted").GetBoolean());
            Assert.Equal("", doc.RootElement.GetProperty("snapshotWarning").GetString());
        }

        var delShared = RunPwsh(manageScript, "-Action", "Delete", "-TargetUid", "1003", "-DeleteSnapshot", "-RegistryPath", registryPath, "-Json");
        Assert.True(delShared.ExitCode == 0, delShared.StdOut + delShared.StdErr);
        Assert.True(File.Exists(Path.Combine(credsDir, snapShared)));
        using (var doc = JsonDocument.Parse(delShared.StdOut))
        {
            Assert.False(doc.RootElement.GetProperty("snapshotDeleted").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("snapshotWarning").GetString()));
        }

        var delPre = RunPwsh(manageScript, "-Action", "Delete", "-TargetUid", "1005", "-DeleteSnapshot", "-RegistryPath", registryPath, "-Json");
        Assert.True(delPre.ExitCode == 0, delPre.StdOut + delPre.StdErr);
        Assert.True(File.Exists(Path.Combine(credsDir, snapPre)));
        using (var doc = JsonDocument.Parse(delPre.StdOut))
        {
            Assert.False(doc.RootElement.GetProperty("snapshotDeleted").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("snapshotWarning").GetString()));
        }

        var delTrav = RunPwsh(manageScript, "-Action", "Delete", "-TargetUid", "1006", "-DeleteSnapshot", "-RegistryPath", registryPath, "-Json");
        Assert.True(delTrav.ExitCode == 0, delTrav.StdOut + delTrav.StdErr);
        Assert.True(File.Exists(evilOutside));
        using (var doc = JsonDocument.Parse(delTrav.StdOut))
        {
            Assert.False(doc.RootElement.GetProperty("snapshotDeleted").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("snapshotWarning").GetString()));
        }

        Assert.False(TestSandbox.HasUtf8Bom(registryPath));

        var holderReady = Path.Combine(tmp.Path, "lock.ready");
        var holderRelease = Path.Combine(tmp.Path, "lock.release");
        var holderScript = Path.Combine(tmp.Path, "hold-lock.ps1");
        File.WriteAllText(holderScript, $$"""
$ErrorActionPreference = 'Stop'
Import-Module '{{Path.Combine(libDir, "PhaseLock.psm1")}}' -Force
$token = Enter-StarRailPhaseLock -Phase 'HandoffRunning' -Owner 'V339Test'
try {
    [IO.File]::WriteAllText('{{holderReady}}', '1')
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    while (-not [IO.File]::Exists('{{holderRelease}}') -and [DateTime]::UtcNow -lt $deadline) {
        Start-Sleep -Milliseconds 50
    }
} finally {
    Exit-StarRailPhaseLock -Token $token
}
""", new UTF8Encoding(false));

        using var holder = Process.Start(new ProcessStartInfo("pwsh")
        {
            ArgumentList = { "-NoProfile", "-NonInteractive", "-File", holderScript },
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        })!;
        try
        {
            var sw = Stopwatch.StartNew();
            while (!File.Exists(holderReady) && !holder.HasExited && sw.ElapsedMilliseconds < 10000)
                await Task.Delay(50);
            Assert.True(File.Exists(holderReady), "PhaseLock holder did not acquire lock in time.");

            var blockedCalls = new[]
            {
                new[] { "-Action", "Delete", "-TargetUid", "1004", "-RegistryPath", registryPath },
                new[] { "-Action", "SetEnabled", "-TargetUid", "1004", "-Enabled", "false", "-RegistryPath", registryPath },
                new[] { "-Action", "UseLatestSnapshot", "-TargetUid", "1004", "-RegistryPath", registryPath },
                new[] { "-Action", "BindInstance", "-TargetUid", "1004", "-M7aExe", fakeExe, "-RegistryPath", registryPath },
                new[] { "-Action", "UnbindInstance", "-TargetUid", "1004", "-RegistryPath", registryPath },
                new[] { "-Action", "SetDefaultInstance", "-M7aExe", fakeExe, "-RegistryPath", registryPath },
                new[] { "-Action", "ClearDefaultInstance", "-RegistryPath", registryPath },
            };
            foreach (var call in blockedCalls)
            {
                var r = RunPwsh(manageScript, call);
                Assert.NotEqual(0, r.ExitCode);
            }
        }
        finally
        {
            File.WriteAllText(holderRelease, "1");
            if (!holder.WaitForExit(5000)) holder.Kill(entireProcessTree: true);
        }
    }
}