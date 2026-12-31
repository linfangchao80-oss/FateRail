using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Dual.Web;
using Xunit;

namespace GenshinMulti.Tests;

public sealed class C2ConcurrencyTests
{
    [Fact]
    public async Task C2_01_CSharpAccountNotesAndPwshAccountRegistry_ConcurrentOnStarRailAccountsJson()
    {
        using var sb = new TestSandbox("C2", "C2-01");
        var srDir = Path.Combine(sb.Root, "StarRail");
        var srLibDir = Path.Combine(srDir, "lib");
        Directory.CreateDirectory(srLibDir);

        // copy full module dependency chain to sandbox
        var sandboxModule = Path.Combine(srLibDir, "AccountRegistry.psm1");
        foreach (var modFile in Directory.GetFiles(Path.Combine(TestSandbox.SourceRoot, "StarRail", "lib"), "*.psm1")) { File.Copy(modFile, Path.Combine(srLibDir, Path.GetFileName(modFile)), overwrite: true); }

        var accountsPath = Path.Combine(srDir, "accounts.json");
        var initialJson = """
{
  "schema": 2,
  "accounts": [
    { "uid": "100000001", "name": "虚构星铁1", "server": "prod_gf_cn", "note": "init-0", "snapshot": "fake1.lkcred", "capturedAtUtc": "2026-12-28T00:00:00Z" },
    { "uid": "100000002", "name": "虚构星铁2", "server": "prod_gf_cn", "note": "init-b", "snapshot": "fake2.lkcred", "capturedAtUtc": "2026-12-28T00:00:00Z" }
  ],
  "m7a": null
}
""";
        File.WriteAllText(accountsPath, initialJson, new UTF8Encoding(false));

        var psScriptPath = Path.Combine(sb.Root, "pwsh-worker.ps1");
        var psScript = $$"""
$ErrorActionPreference = 'Stop'
Import-Module '{{sandboxModule}}' -Force
$path = '{{accountsPath}}'
$ok = 0; $ioErr = 0; $otherErr = 0
$ready = Join-Path (Split-Path -Parent $path) "pwsh.ready"; [IO.File]::WriteAllText($ready, "1")
for ($i = 1; $i -le 200; $i++) {
    try {
        $null = Update-StarRailAccountRegistry -RegistryPath $path -Mutate {
            param($reg)
            foreach ($a in $reg.accounts) { if ($a.uid -eq '100000002') { $a.note = "ps-$i" } }
            return $reg
        }
        $ok++
    } catch {
        if ($_.Exception -is [IO.IOException] -or $_.Exception.Message -match 'process cannot access|being used by another') { $ioErr++ } else { $otherErr++; if ($otherErr -le 5) { [Console]::Error.WriteLine($_.Exception.ToString()) } }
    }
    # zero-delay contention
}
Write-Output "PWSH_RESULT ok=$ok ioErr=$ioErr otherErr=$otherErr"
""";
        File.WriteAllText(psScriptPath, psScript, new UTF8Encoding(false));

        var psOut = new StringBuilder();
        var psErr = new StringBuilder();
        using var psProc = Process.Start(new ProcessStartInfo("pwsh")
        {
            Arguments = $"-NoProfile -NonInteractive -File \"{psScriptPath}\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        })!;
        var outTask = Task.Run(async () => psOut.Append(await psProc.StandardOutput.ReadToEndAsync()));
        var errTask = Task.Run(async () => psErr.Append(await psProc.StandardError.ReadToEndAsync()));

        var readyPath = Path.Combine(srDir, "pwsh.ready"); var swWait = Stopwatch.StartNew(); while (!File.Exists(readyPath) && swWait.ElapsedMilliseconds < 10000) await Task.Delay(10); sb.Log($"BARRIER pwshReady={File.Exists(readyPath)} waitedMs={swWait.ElapsedMilliseconds}"); var csOk = 0; var csIoErr = 0; var csStaleErr = 0; var csOtherErr = 0;
        var sampleExceptions = new ConcurrentQueue<string>();
        for (var i = 1; i <= 200; i++)
        {
            try
            {
                var currentMap = AccountNotes.Read(srDir, rail: true);
                AccountNotes.Save(srDir, rail: true, "100000001", "100000001", currentMap["100000001"], $"cs-{i}");
                csOk++;
            }
            catch (UnauthorizedAccessException ex) { csIoErr++; if (sampleExceptions.Count < 5) sampleExceptions.Enqueue($"UnauthorizedAccessException: {ex.Message}"); } catch (IOException ex) { csIoErr++; if (sampleExceptions.Count < 5) sampleExceptions.Enqueue($"IOException: {ex.Message}"); }
            catch (InvalidOperationException ex) { csStaleErr++; if (sampleExceptions.Count < 5) sampleExceptions.Enqueue($"StaleException: {ex.Message}"); }
            catch (Exception ex) { csOtherErr++; if (sampleExceptions.Count < 5) sampleExceptions.Enqueue($"{ex.GetType().Name}: {ex.Message}"); }
            // zero-delay contention
        }

        await psProc.WaitForExitAsync();
        await Task.WhenAll(outTask, errTask);

        var finalRaw = File.ReadAllText(accountsPath, Encoding.UTF8);
        var validJson = true;
        string? finalNote1 = null, finalNote2 = null;
        try
        {
            var doc = JsonNode.Parse(finalRaw);
            var arr = doc?["accounts"] as JsonArray;
            finalNote1 = arr?.FirstOrDefault(x => x?["uid"]?.ToString() == "100000001")?["note"]?.ToString();
            finalNote2 = arr?.FirstOrDefault(x => x?["uid"]?.ToString() == "100000002")?["note"]?.ToString();
        }
        catch { validJson = false; }

        var hasBom = TestSandbox.HasUtf8Bom(accountsPath);
        var bakCount = Directory.GetFiles(srDir, "accounts.json.bak-note-*").Length;
        var tmpCount = Directory.GetFiles(srDir, "accounts.json*.tmp*").Length;
        sb.Log($"CS_RESULT ok={csOk} ioErr={csIoErr} staleErr={csStaleErr} otherErr={csOtherErr}");
        sb.Log($"PWSH_EXIT={psProc.ExitCode} PWSH_STDOUT: {psOut.ToString().Trim()}");
        if (psErr.Length > 0) sb.Log($"PWSH_STDERR: {psErr.ToString().Trim()}");
        foreach (var ex in sampleExceptions) sb.Log($"SAMPLE_EX: {ex}");
        sb.Log($"FINAL validJson={validJson} hasBom={hasBom} note1='{finalNote1}' note2='{finalNote2}' bakNoteFiles={bakCount} tmpCount={tmpCount}");

        Assert.True(validJson);
        Assert.False(hasBom);
        Assert.Equal(0, csIoErr);
        Assert.Equal(0, csOtherErr);
        Assert.Equal(0, csStaleErr);
        Assert.Equal(0, psProc.ExitCode);
        Assert.Contains("ioErr=0 otherErr=0", psOut.ToString());
        Assert.Equal("cs-200", finalNote1);
        Assert.Equal("ps-200", finalNote2);
        Assert.InRange(bakCount, 1, 3);
        Assert.Equal(0, tmpCount);
    }

    [Fact]
    public async Task C2_02_DesktopOldSnapshot_WebMutates_DesktopSave_MustNotLoseUpdates()
    {
        using var sb = new TestSandbox("C2", "C2-02");
        var autoPath = Path.Combine(sb.Root, "automation.json");
        Automation.Save(autoPath, new Automation { Retries = 1, Timeout = 90, Makeup = true, CatchUp = true, Order = new List<string> { "G:fake_a", "G:fake_b" } });
        AppSettingsService.Save(sb.Root, new AppSettings { QqNotify = new QqNotifySettings { Enabled = true, AppId = "FAKE_APP_ID" } });

        var aOld = Automation.Load(sb.Root);
        var sOld = AppSettingsService.LoadStrict(sb.Root);
        var autoOldRev = ConfigRevision.ComputeAutomation(aOld);
        var settingsOldRev = ConfigRevision.ComputeSettings(sOld);
        var combinedOldRev = ConfigRevision.ComputeCombined(aOld, sOld);

        var port = TestSandbox.GetFreeLoopbackPort();
        var pwd = "TestPassword-C202-Safe";
        await using var server = new PanelServer(WebConfig.Create(true, port, pwd), (cmd, ct) =>
        {
            var a = Automation.Load(sb.Root);
            var s = AppSettingsService.LoadStrict(sb.Root);
            var ver = ConfigRevision.ComputeCombined(a, s);
            if (cmd.action is "status" or "options")
                return Task.FromResult(new Reply(200, new { version = ver }));
            if (cmd.action is "policy" or "order" or "notices")
            {
                if (string.IsNullOrEmpty(cmd.version) || !string.Equals(cmd.version, ver, StringComparison.Ordinal))
                    return Task.FromResult(Reply.Error("设置已变化，请刷新后重新加载"));
                try
                {
                    if (cmd.action == "policy")
                    {
                        if (cmd.policy == null) return Task.FromResult(Reply.Error("unsupported"));
                        ConfigStore.UpdateAutomationChecked(sb.Root, ConfigRevision.ComputeAutomation(a), x => { x.Retries = cmd.policy.retries; x.Timeout = cmd.policy.timeout; x.Makeup = cmd.policy.makeup; x.CatchUp = cmd.policy.catchUp; });
                        return Task.FromResult(Reply.Ok("policy saved"));
                    }
                    if (cmd.action == "order")
                    {
                        if (cmd.ids == null) return Task.FromResult(Reply.Error("unsupported"));
                        ConfigStore.UpdateAutomationChecked(sb.Root, ConfigRevision.ComputeAutomation(a), x => { x.Order = cmd.ids.ToList(); });
                        return Task.FromResult(Reply.Ok("order saved"));
                    }
                    if (cmd.action == "notices")
                    {
                        if (cmd.notices == null) return Task.FromResult(Reply.Error("unsupported"));
                        ConfigStore.UpdateBothChecked(sb.Root, ver, (auto, st) => { st.QqNotify.Enabled = cmd.notices.enabled; auto.Details = cmd.notices.details; });
                        return Task.FromResult(Reply.Ok("notices saved"));
                    }
                }
                catch (ConfigConflictException ex) { return Task.FromResult(Reply.Error(ex.Message)); }
            }
            return Task.FromResult(Reply.Error("unsupported"));
        }, loopback: true);
        await server.StartAsync();

        var status1 = await TestSandbox.SendWebCommandAsync(port, pwd, new WebCommand("status"));
        Assert.Equal(HttpStatusCode.OK, status1.Status);
        string policyVersion;
        using (var doc1 = JsonDocument.Parse(status1.Body)) policyVersion = doc1.RootElement.GetProperty("version").GetString()!;
        var r1 = await TestSandbox.SendWebCommandAsync(port, pwd, new WebCommand("policy", policy: new PolicyEdit(3, 90, false, false), version: policyVersion));
        Assert.Equal(HttpStatusCode.OK, r1.Status);

        var status2 = await TestSandbox.SendWebCommandAsync(port, pwd, new WebCommand("status"));
        Assert.Equal(HttpStatusCode.OK, status2.Status);
        string orderVersion;
        using (var doc2 = JsonDocument.Parse(status2.Body)) orderVersion = doc2.RootElement.GetProperty("version").GetString()!;
        var r2 = await TestSandbox.SendWebCommandAsync(port, pwd, new WebCommand("order", ids: new[] { "G:fake_b", "G:fake_a" }, version: orderVersion));
        Assert.Equal(HttpStatusCode.OK, r2.Status);

        var status3 = await TestSandbox.SendWebCommandAsync(port, pwd, new WebCommand("status"));
        Assert.Equal(HttpStatusCode.OK, status3.Status);
        string noticesVersion;
        using (var doc3 = JsonDocument.Parse(status3.Body)) noticesVersion = doc3.RootElement.GetProperty("version").GetString()!;
        var r3 = await TestSandbox.SendWebCommandAsync(port, pwd, new WebCommand("notices", notices: new NoticeEdit(false, true, true, true, true, true, true, true), version: noticesVersion));
        Assert.Equal(HttpStatusCode.OK, r3.Status);
        sb.Log($"WEB_UPDATES policy={(int)r1.Status} order={(int)r2.Status} notices={(int)r3.Status}");

        Assert.Throws<ConfigConflictException>(() => ConfigStore.UpdateAutomationChecked(sb.Root, autoOldRev, x => { x.Retries = aOld.Retries; x.Timeout = aOld.Timeout; x.Makeup = aOld.Makeup; x.CatchUp = aOld.CatchUp; }));
        Assert.Throws<ConfigConflictException>(() => ConfigStore.UpdateAutomationChecked(sb.Root, autoOldRev, x => { x.Order = aOld.Order.ToList(); }));
        Assert.Throws<ConfigConflictException>(() => ConfigStore.UpdateSettingsChecked(sb.Root, settingsOldRev, x => { x.QqNotify.Enabled = sOld.QqNotify.Enabled; }));
        sb.Log("DESKTOP_STALE_WRITES conflict=ConfigConflictException count=3");

        var staleWeb = await TestSandbox.SendWebCommandAsync(port, pwd, new WebCommand("policy", policy: new PolicyEdit(3, 90, false, false), version: combinedOldRev));
        Assert.Equal(HttpStatusCode.Conflict, staleWeb.Status);
        sb.Log($"WEB_STALE_VERSION status={(int)staleWeb.Status} body={staleWeb.Body}");

        var finalA = Automation.Load(sb.Root);
        var finalS = AppSettingsService.Load(sb.Root);
        sb.Log($"FINAL retries={finalA.Retries}(expect 3) makeup={finalA.Makeup}(expect False) catchUp={finalA.CatchUp}(expect False) details={finalA.Details}(expect True) order=[{string.Join(',', finalA.Order)}](expect G:fake_b,G:fake_a) qqEnabled={finalS.QqNotify.Enabled}(expect False)");

        Assert.Equal(3, finalA.Retries);
        Assert.False(finalA.Makeup);
        Assert.False(finalA.CatchUp);
        Assert.Equal(new[] { "G:fake_b", "G:fake_a" }, finalA.Order);
        Assert.False(finalS.QqNotify.Enabled);
        Assert.True(finalA.Details);
    }

    [Fact]
    public async Task C2_04_CrossProcess500Iterations_StressMetricsAndConflict409()
    {
        using var sb = new TestSandbox("C2", "C2-04");
        var readRetriesBefore = Volatile.Read(ref JsonFile.TotalReadRetries);
        var writeRetriesBefore = Volatile.Read(ref JsonFile.TotalWriteRetries);
        long pwshRetries = 0;
        int conflicts = 0;
        int failures = 0;
        int totalSuccess = 0;
        int accountsOk = 0;
        int autoOk = 0;
        int csAutoOk = 0;
        int csAccountErr = 0;
        int csAutoErr = 0;
        int psAccountsOk = 0;
        int psAutoOk = 0;
        int psAccountsIoErr = 0;
        int psAccountsOtherErr = 0;
        int psAutoIoErr = 0;
        int psAutoOtherErr = 0;
        int bakCount = 0;
        int tmpTotal = 0;
        var finalAuto = new Automation();

        try
        {
            // 1) accounts.json：C# 250 次与独立 pwsh 进程 250 次零延时对撞。
            var srDir = Path.Combine(sb.Root, "StarRail");
            var srLibDir = Path.Combine(srDir, "lib");
            Directory.CreateDirectory(srLibDir);
            var sandboxModule = Path.Combine(srLibDir, "AccountRegistry.psm1");
            foreach (var modFile in Directory.GetFiles(Path.Combine(TestSandbox.SourceRoot, "StarRail", "lib"), "*.psm1"))
                File.Copy(modFile, Path.Combine(srLibDir, Path.GetFileName(modFile)), overwrite: true);

            var accountsPath = Path.Combine(srDir, "accounts.json");
            var initialJson = """
{
  "schema": 2,
  "accounts": [
    { "uid": "100000001", "name": "虚构星铁1", "server": "prod_gf_cn", "note": "init-0", "snapshot": "fake1.lkcred", "capturedAtUtc": "2026-12-28T00:00:00Z" },
    { "uid": "100000002", "name": "虚构星铁2", "server": "prod_gf_cn", "note": "init-b", "snapshot": "fake2.lkcred", "capturedAtUtc": "2026-12-28T00:00:00Z" }
  ],
  "m7a": null
}
""";
            File.WriteAllText(accountsPath, initialJson, new UTF8Encoding(false));

            var psAccountsScriptPath = Path.Combine(sb.Root, "pwsh-accounts-500.ps1");
            var psAccountsScript = $$"""
$ErrorActionPreference = 'Stop'
Import-Module '{{sandboxModule}}' -Force
$path = '{{accountsPath}}'
$ok = 0; $ioErr = 0; $otherErr = 0
$ready = Join-Path (Split-Path -Parent $path) 'pwsh.ready'
[IO.File]::WriteAllText($ready, '1', [Text.UTF8Encoding]::new($false))
for ($i = 1; $i -le 250; $i++) {
    try {
        $null = Update-StarRailAccountRegistry -RegistryPath $path -Mutate {
            param($reg)
            foreach ($a in $reg.accounts) { if ($a.uid -eq '100000002') { $a.note = "ps-$i" } }
            return $reg
        }
        $ok++
    } catch {
        if ($_.Exception -is [IO.IOException] -or $_.Exception -is [UnauthorizedAccessException] -or $_.Exception.Message -match 'process cannot access|being used by another') { $ioErr++ }
        else { $otherErr++; if ($otherErr -le 5) { [Console]::Error.WriteLine($_.Exception.ToString()) } }
    }
}
Write-Output "PWSH_ACCOUNTS ok=$ok ioErr=$ioErr otherErr=$otherErr"
""";
            File.WriteAllText(psAccountsScriptPath, psAccountsScript, new UTF8Encoding(false));
            using var psProc = Process.Start(new ProcessStartInfo("pwsh")
            {
                ArgumentList = { "-NoProfile", "-NonInteractive", "-File", psAccountsScriptPath },
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            })!;
            var psAccountsOutTask = psProc.StandardOutput.ReadToEndAsync();
            var psAccountsErrTask = psProc.StandardError.ReadToEndAsync();
            bool accountsReady;
            var accountExceptions = new ConcurrentQueue<string>();
            try
            {
                var readyPath = Path.Combine(srDir, "pwsh.ready");
                var swWait = Stopwatch.StartNew();
                while (!File.Exists(readyPath) && swWait.ElapsedMilliseconds < 10000 && !psProc.HasExited) await Task.Delay(10);
                accountsReady = File.Exists(readyPath);
                sb.Log($"BARRIER accountsPwshReady={accountsReady} waitedMs={swWait.ElapsedMilliseconds}");
                if (accountsReady)
                {
                    var csOk = 0;
                    for (var i = 1; i <= 250; i++)
                    {
                        try
                        {
                            var currentMap = AccountNotes.Read(srDir, rail: true);
                            AccountNotes.Save(srDir, rail: true, "100000001", "100000001", currentMap["100000001"], $"cs-{i}");
                            csOk++;
                        }
                        catch (Exception ex)
                        {
                            csAccountErr++;
                            if (accountExceptions.Count < 5) accountExceptions.Enqueue($"{ex.GetType().Name}: {ex.Message}");
                        }
                    }
                    accountsOk += csOk;
                }
                else failures++;
                await psProc.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2));
            }
            finally
            {
                if (!psProc.HasExited)
                {
                    psProc.Kill(entireProcessTree: true);
                    await psProc.WaitForExitAsync();
                }
            }
            var psAccountsOut = await psAccountsOutTask;
            var psAccountsErr = await psAccountsErrTask;
            var psAccountsMatch = Regex.Match(psAccountsOut, @"PWSH_ACCOUNTS ok=(\d+) ioErr=(\d+) otherErr=(\d+)");
            if (psAccountsMatch.Success)
            {
                psAccountsOk = int.Parse(psAccountsMatch.Groups[1].Value);
                psAccountsIoErr = int.Parse(psAccountsMatch.Groups[2].Value);
                psAccountsOtherErr = int.Parse(psAccountsMatch.Groups[3].Value);
            }
            else failures++;
            failures += csAccountErr + psAccountsIoErr + psAccountsOtherErr;
            if (psProc.ExitCode != 0) failures++;
            accountsOk += psAccountsOk;
            sb.Log($"ACCOUNTS_CS ok={accountsOk - psAccountsOk} err={csAccountErr} PWSH_EXIT={psProc.ExitCode}");
            sb.Log($"PWSH_ACCOUNTS_STDOUT: {psAccountsOut.Trim()}");
            if (psAccountsErr.Length > 0) sb.Log($"PWSH_ACCOUNTS_STDERR: {psAccountsErr.Trim()}");
            foreach (var ex in accountExceptions) sb.Log($"ACCOUNTS_EX: {ex}");

            var accountsJsonValid = true;
            string? finalNote1 = null;
            string? finalNote2 = null;
            try
            {
                using var accountsDoc = JsonDocument.Parse(File.ReadAllText(accountsPath, Encoding.UTF8));
                var accountsArray = accountsDoc.RootElement.GetProperty("accounts");
                if (accountsArray.ValueKind != JsonValueKind.Array || accountsArray.GetArrayLength() != 2) accountsJsonValid = false;
                else
                {
                    finalNote1 = accountsArray.EnumerateArray().Single(x => x.GetProperty("uid").GetString() == "100000001").GetProperty("note").GetString();
                    finalNote2 = accountsArray.EnumerateArray().Single(x => x.GetProperty("uid").GetString() == "100000002").GetProperty("note").GetString();
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
            {
                accountsJsonValid = false;
                sb.Log($"ACCOUNTS_JSON_ERROR: {ex.GetType().Name}: {ex.Message}");
            }
            if (!accountsJsonValid) failures++;
            bakCount = Directory.GetFiles(srDir, "accounts.json.bak-note-*").Length;
            var accountsTmpCount = Directory.GetFiles(srDir, "accounts.json*.tmp*").Length;
            sb.Log($"ACCOUNTS_FINAL validJson={accountsJsonValid} hasBom={TestSandbox.HasUtf8Bom(accountsPath)} note1='{finalNote1}' note2='{finalNote2}' bakNoteFiles={bakCount} tmpCount={accountsTmpCount}");
            Assert.True(accountsReady);
            Assert.Equal(250, accountsOk - psAccountsOk);
            Assert.Equal(0, csAccountErr);
            Assert.Empty(accountExceptions);
            Assert.Equal(0, psProc.ExitCode);
            Assert.True(psAccountsMatch.Success);
            Assert.Contains("PWSH_ACCOUNTS ok=250 ioErr=0 otherErr=0", psAccountsOut);
            Assert.Equal(250, psAccountsOk);
            Assert.Equal(0, psAccountsIoErr);
            Assert.Equal(0, psAccountsOtherErr);
            Assert.Equal(500, accountsOk);
            Assert.True(accountsJsonValid);
            Assert.Equal("cs-250", finalNote1);
            Assert.Equal("ps-250", finalNote2);
            Assert.False(TestSandbox.HasUtf8Bom(accountsPath));
            Assert.InRange(bakCount, 1, 3);
            Assert.Equal(0, accountsTmpCount);

            // 2) automation.json：C# 250 次与独立 pwsh 进程 250 次，app-settings.json 保持不变。
            var autoPath = Path.Combine(sb.Root, "automation.json");
            var settingsPath = AppSettingsService.SettingsPath(sb.Root);
            Automation.Save(autoPath, new Automation());
            AppSettingsService.Save(sb.Root, new AppSettings { QqNotify = new QqNotifySettings { Enabled = true, AppId = "FAKE_APP_ID" } });
            var psAutoScriptPath = Path.Combine(sb.Root, "pwsh-auto-500.ps1");
            var psAutoScript = $$"""
$ErrorActionPreference = 'Stop'
$path = '{{autoPath}}'
$ok = 0; $retries = 0; $ioErr = 0; $otherErr = 0
$utf8NoBom = [Text.UTF8Encoding]::new($false)
$mutexName = 'GenshinMulti-' + [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes([IO.Path]::GetFullPath($path).ToUpperInvariant())))
[IO.File]::WriteAllText((Join-Path (Split-Path -Parent $path) 'auto.ready'), '1', $utf8NoBom)
for ($i = 1; $i -le 250; $i++) {
    $mutex = $null
    $acquired = $false
    $tmp = $null
    try {
        try { $mutex = [Threading.Mutex]::new($false, ('Global\' + $mutexName)) }
        catch [UnauthorizedAccessException] { $mutex = [Threading.Mutex]::new($false, ('Local\' + $mutexName)) }
        try { $acquired = $mutex.WaitOne([TimeSpan]::FromSeconds(10)) }
        catch [Threading.AbandonedMutexException] { $acquired = $true }
        if (-not $acquired) { throw "等待写入超时：$path" }

        $raw = $null
        for ($readAttempt = 0; ; $readAttempt++) {
            $stream = $null
            $reader = $null
            try {
                $stream = [IO.File]::Open($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, ([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
                $reader = [IO.StreamReader]::new($stream)
                $raw = $reader.ReadToEnd()
                break
            } catch {
                $transient = (($_.Exception -is [IO.IOException] -and -not ($_.Exception -is [IO.FileNotFoundException] -or $_.Exception -is [IO.DirectoryNotFoundException])) -or $_.Exception -is [UnauthorizedAccessException])
                if ($transient -and $readAttempt -lt 5) {
                    $retries++
                    [Threading.Thread]::Sleep(@(25, 45, 70, 100, 120)[$readAttempt])
                } else { throw }
            } finally {
                if ($null -ne $reader) { $reader.Dispose() }
                elseif ($null -ne $stream) { $stream.Dispose() }
            }
        }

        $doc = $raw | ConvertFrom-Json -AsHashtable -ErrorAction Stop
        if (-not $doc.ContainsKey('AccountTimeouts') -or $doc['AccountTimeouts'] -isnot [Collections.IDictionary]) { $doc['AccountTimeouts'] = @{} }
        $doc['AccountTimeouts']["G:ps_$i"] = ($i % 60) + 10
        $json = $doc | ConvertTo-Json -Depth 20 -Compress
        $tmp = $path + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
        [IO.File]::WriteAllText($tmp, $json, $utf8NoBom)
        for ($writeAttempt = 0; ; $writeAttempt++) {
            try {
                [IO.File]::Move($tmp, $path, $true)
                break
            } catch {
                $transient = (($_.Exception -is [IO.IOException] -and -not ($_.Exception -is [IO.FileNotFoundException] -or $_.Exception -is [IO.DirectoryNotFoundException])) -or $_.Exception -is [UnauthorizedAccessException])
                if ($transient -and $writeAttempt -lt 5) {
                    $retries++
                    [Threading.Thread]::Sleep(@(20, 40, 60, 80, 100)[$writeAttempt])
                } else { throw }
            }
        }
        $ok++
    } catch {
        if ($_.Exception -is [IO.IOException] -or $_.Exception -is [UnauthorizedAccessException] -or $_.Exception.Message -match 'process cannot access|being used by another') { $ioErr++ }
        else { $otherErr++; if ($otherErr -le 5) { [Console]::Error.WriteLine($_.Exception.ToString()) } }
    } finally {
        if ($tmp -and [IO.File]::Exists($tmp)) { try { [IO.File]::Delete($tmp) } catch { } }
        if ($null -ne $mutex) {
            try { if ($acquired) { $mutex.ReleaseMutex() } }
            finally { $mutex.Dispose() }
        }
    }
}
Write-Output "PWSH_AUTO ok=$ok retries=$retries ioErr=$ioErr otherErr=$otherErr"
""";
            File.WriteAllText(psAutoScriptPath, psAutoScript, new UTF8Encoding(false));
            using var psAutoProc = Process.Start(new ProcessStartInfo("pwsh")
            {
                ArgumentList = { "-NoProfile", "-NonInteractive", "-File", psAutoScriptPath },
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            })!;
            var psAutoOutTask = psAutoProc.StandardOutput.ReadToEndAsync();
            var psAutoErrTask = psAutoProc.StandardError.ReadToEndAsync();
            bool autoReady;
            var autoExceptions = new ConcurrentQueue<string>();
            try
            {
                var readyPath = Path.Combine(sb.Root, "auto.ready");
                var swWait = Stopwatch.StartNew();
                while (!File.Exists(readyPath) && swWait.ElapsedMilliseconds < 10000 && !psAutoProc.HasExited) await Task.Delay(10);
                autoReady = File.Exists(readyPath);
                sb.Log($"BARRIER autoPwshReady={autoReady} waitedMs={swWait.ElapsedMilliseconds}");
                if (autoReady)
                {
                    for (var i = 1; i <= 250; i++)
                    {
                        try { Automation.Update(sb.Root, a => a.AccountTimeouts[$"G:cs_{i}"] = (i % 60) + 10); csAutoOk++; }
                        catch (Exception ex)
                        {
                            csAutoErr++;
                            if (autoExceptions.Count < 5) autoExceptions.Enqueue($"{ex.GetType().Name}: {ex.Message}");
                        }
                    }
                }
                else failures++;
                await psAutoProc.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2));
            }
            finally
            {
                if (!psAutoProc.HasExited)
                {
                    psAutoProc.Kill(entireProcessTree: true);
                    await psAutoProc.WaitForExitAsync();
                }
            }
            var psAutoOut = await psAutoOutTask;
            var psAutoErr = await psAutoErrTask;
            var psAutoMatch = Regex.Match(psAutoOut, @"PWSH_AUTO ok=(\d+) retries=(\d+) ioErr=(\d+) otherErr=(\d+)");
            if (psAutoMatch.Success)
            {
                psAutoOk = int.Parse(psAutoMatch.Groups[1].Value);
                pwshRetries += long.Parse(psAutoMatch.Groups[2].Value);
                psAutoIoErr = int.Parse(psAutoMatch.Groups[3].Value);
                psAutoOtherErr = int.Parse(psAutoMatch.Groups[4].Value);
            }
            else failures++;
            failures += csAutoErr + psAutoIoErr + psAutoOtherErr;
            if (psAutoProc.ExitCode != 0) failures++;
            autoOk = csAutoOk + psAutoOk;
            sb.Log($"AUTO_CS ok={csAutoOk} err={csAutoErr} PWSH_EXIT={psAutoProc.ExitCode}");
            sb.Log($"PWSH_AUTO_STDOUT: {psAutoOut.Trim()}");
            if (psAutoErr.Length > 0) sb.Log($"PWSH_AUTO_STDERR: {psAutoErr.Trim()}");
            foreach (var ex in autoExceptions) sb.Log($"AUTO_EX: {ex}");

            finalAuto = Automation.Load(sb.Root);
            var finalSettings = AppSettingsService.LoadStrict(sb.Root);
            var configJsonValid = true;
            try
            {
                using var autoDoc = JsonDocument.Parse(File.ReadAllText(autoPath, Encoding.UTF8));
                using var settingsDoc = JsonDocument.Parse(File.ReadAllText(settingsPath, Encoding.UTF8));
                if (autoDoc.RootElement.ValueKind != JsonValueKind.Object || settingsDoc.RootElement.ValueKind != JsonValueKind.Object) configJsonValid = false;
            }
            catch (JsonException ex)
            {
                configJsonValid = false;
                sb.Log($"CONFIG_JSON_ERROR: {ex.Message}");
            }
            if (!configJsonValid) failures++;
            var autoTmpCount = Directory.GetFiles(sb.Root, "automation.json*.tmp*").Length;
            var settingsTmpCount = Directory.GetFiles(sb.Root, "app-settings.json*.tmp*").Length;
            tmpTotal = Directory.GetFiles(sb.Root, "*.tmp*", SearchOption.AllDirectories).Length;
            sb.Log($"AUTO_FINAL validJson={configJsonValid} keys={finalAuto.AccountTimeouts.Count} autoBom={TestSandbox.HasUtf8Bom(autoPath)} settingsBom={TestSandbox.HasUtf8Bom(settingsPath)} autoTmp={autoTmpCount} settingsTmp={settingsTmpCount}");
            Assert.True(autoReady);
            Assert.Equal(250, csAutoOk);
            Assert.Equal(0, csAutoErr);
            Assert.Empty(autoExceptions);
            Assert.Equal(0, psAutoProc.ExitCode);
            Assert.True(psAutoMatch.Success);
            Assert.Contains("ioErr=0 otherErr=0", psAutoOut);
            Assert.Equal(250, psAutoOk);
            Assert.Equal(0, psAutoIoErr);
            Assert.Equal(0, psAutoOtherErr);
            Assert.Equal(500, finalAuto.AccountTimeouts.Count);
            for (var i = 1; i <= 250; i++)
            {
                Assert.Equal((i % 60) + 10, finalAuto.AccountTimeouts[$"G:cs_{i}"]);
                Assert.Equal((i % 60) + 10, finalAuto.AccountTimeouts[$"G:ps_{i}"]);
            }
            Assert.True(configJsonValid);
            Assert.False(TestSandbox.HasUtf8Bom(autoPath));
            Assert.False(TestSandbox.HasUtf8Bom(settingsPath));
            Assert.True(finalSettings.QqNotify.Enabled);
            Assert.Equal("FAKE_APP_ID", finalSettings.QqNotify.AppId);
            Assert.Equal(0, autoTmpCount);
            Assert.Equal(0, settingsTmpCount);
            Assert.Equal(0, tmpTotal);

            // 3) 合法推进 revision 后，刻意用旧 revision 触发桌面和 Web 的 409 冲突。
            var staleAutoRev = ConfigRevision.ComputeAutomation(Automation.Load(sb.Root));
            var staleSettingsRev = ConfigRevision.ComputeSettings(AppSettingsService.LoadStrict(sb.Root));
            var staleCombinedRev = ConfigRevision.ComputeCombined(Automation.Load(sb.Root), AppSettingsService.LoadStrict(sb.Root));
            ConfigStore.UpdateAutomationChecked(sb.Root, ConfigRevision.ComputeAutomation(Automation.Load(sb.Root)), x => { x.Retries = 2; });
            Assert.Throws<ConfigConflictException>(() => ConfigStore.UpdateAutomationChecked(sb.Root, staleAutoRev, x => { x.Retries = 3; }));
            conflicts++;
            ConfigStore.UpdateSettingsChecked(sb.Root, ConfigRevision.ComputeSettings(AppSettingsService.LoadStrict(sb.Root)), x => { x.QqNotify.Enabled = false; });
            Assert.Throws<ConfigConflictException>(() => ConfigStore.UpdateSettingsChecked(sb.Root, staleSettingsRev, x => { x.QqNotify.Enabled = true; }));
            conflicts++;
            Assert.Equal(2, Automation.Load(sb.Root).Retries);
            Assert.False(AppSettingsService.LoadStrict(sb.Root).QqNotify.Enabled);

            var port = TestSandbox.GetFreeLoopbackPort();
            var pwd = "TestPassword-C204-Safe";
            await using var server = new PanelServer(WebConfig.Create(true, port, pwd), (cmd, ct) =>
            {
                var a = Automation.Load(sb.Root);
                var s = AppSettingsService.LoadStrict(sb.Root);
                var ver = ConfigRevision.ComputeCombined(a, s);
                if (cmd.action is "status" or "options") return Task.FromResult(new Reply(200, new { version = ver }));
                if (cmd.action != "policy") return Task.FromResult(Reply.Error("unsupported"));
                if (string.IsNullOrEmpty(cmd.version) || !string.Equals(cmd.version, ver, StringComparison.Ordinal))
                    return Task.FromResult(Reply.Error("设置已变化，请刷新后重新加载"));
                if (cmd.policy == null) return Task.FromResult(Reply.Error("unsupported"));
                try
                {
                    ConfigStore.UpdateAutomationChecked(sb.Root, ConfigRevision.ComputeAutomation(a), x => { x.Retries = cmd.policy.retries; x.Timeout = cmd.policy.timeout; x.Makeup = cmd.policy.makeup; x.CatchUp = cmd.policy.catchUp; });
                    return Task.FromResult(Reply.Ok("policy saved"));
                }
                catch (ConfigConflictException ex) { return Task.FromResult(Reply.Error(ex.Message)); }
            }, loopback: true);
            await server.StartAsync();
            var staleWeb = await TestSandbox.SendWebCommandAsync(port, pwd, new WebCommand("policy", policy: new PolicyEdit(3, 90, false, false), version: staleCombinedRev));
            Assert.Equal(HttpStatusCode.Conflict, staleWeb.Status);
            conflicts++;
            sb.Log($"STALE_REVISION_WEB status={(int)staleWeb.Status} body={staleWeb.Body} conflicts={conflicts}");
        }
        catch (Exception ex)
        {
            failures++;
            sb.Log($"TEST_FAILURE type={ex.GetType().Name} message={ex.Message}");
            throw;
        }
        finally
        {
            var retriesRead = Volatile.Read(ref JsonFile.TotalReadRetries) - readRetriesBefore;
            var retriesWrite = Volatile.Read(ref JsonFile.TotalWriteRetries) - writeRetriesBefore;
            totalSuccess = accountsOk + autoOk;
            sb.Log($"STRESS_500 success={totalSuccess} accountsSuccess={accountsOk} autoSuccess={autoOk} retriesRead={retriesRead} retriesWrite={retriesWrite} pwshRetries={pwshRetries} conflicts={conflicts} failures={failures} persistedAutoKeys={finalAuto.AccountTimeouts.Count} bakNoteFiles={bakCount} tmpLeftovers={tmpTotal}");
        }
        Assert.Equal(1000, totalSuccess);
        Assert.Equal(3, conflicts);
        Assert.Equal(0, failures);
    }

    [Fact]
    public void C2_03_MultiThreadAutomationSave_NoMutex_LosesUpdates()
    {
        using var sb = new TestSandbox("C2", "C2-03");
        var autoPath = Path.Combine(sb.Root, "automation.json");
        Automation.Save(autoPath, new Automation());

        const int totalOps = 120;
        var ioErr = 0; var unauthErr = 0; var jsonErr = 0; var ok = 0;
        Parallel.For(0, totalOps, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
        {
            try { Automation.Update(sb.Root, a => a.AccountTimeouts[$"G:fake_{i}"] = (i % 60) + 10); Interlocked.Increment(ref ok); }
            catch (IOException) { Interlocked.Increment(ref ioErr); } catch (UnauthorizedAccessException) { Interlocked.Increment(ref unauthErr); }
            catch (JsonException) { Interlocked.Increment(ref jsonErr); }
        });

        var finalA = Automation.Load(sb.Root);
        var tmpLeftovers = Directory.GetFiles(sb.Root, "automation.json.*.tmp").Length;
        var lostCount = totalOps - finalA.AccountTimeouts.Count;
        sb.Log($"CONCURRENT_AUTO total={totalOps} ok={ok} ioErr={ioErr} unauthErr={unauthErr} jsonErr={jsonErr} persistedKeys={finalA.AccountTimeouts.Count} lostUpdates={lostCount} tmpLeftovers={tmpLeftovers}");

        Assert.Equal(0, ioErr);
        Assert.Equal(0, unauthErr);
        Assert.Equal(0, jsonErr);
        Assert.Equal(totalOps, finalA.AccountTimeouts.Count);
        Assert.Equal(0, lostCount);
        Assert.Equal(0, tmpLeftovers);
    }

    [Fact]
    public async Task C2_05_ExternalHandle_FileMoveRetry_ShortSucceedsLongPreservesOriginal()
    {
        using var sb = new TestSandbox("C2", "C2-05");
        var accountsPath = Path.Combine(sb.Root, "accounts.json");
        File.WriteAllText(
            accountsPath,
            """{"accounts":[{"id":"fake1","uid":"100000001","note":"init"}]}""",
            new UTF8Encoding(false));

        // 1) 外部 FileShare.Read 只读句柄短暂占用 40ms -> 经 MoveWithRetry 成功后写入完整且 TotalWriteRetries 递增
        using var openedShort = new ManualResetEventSlim(false);
        var shortHolder = Task.Run(() =>
        {
            using var fs = File.Open(accountsPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            openedShort.Set();
            Thread.Sleep(40);
        });
        Assert.True(openedShort.Wait(TimeSpan.FromSeconds(5)));
        var retriesBefore = Volatile.Read(ref JsonFile.TotalWriteRetries);
        AccountNotes.Save(sb.Root, rail: false, "fake1", "100000001", "init", "after-short-lock");
        await shortHolder;
        var retriesAfter = Volatile.Read(ref JsonFile.TotalWriteRetries);
        var shortNote = AccountNotes.Read(sb.Root, rail: false)["fake1"];
        var shortTmp = Directory.GetFiles(sb.Root, "accounts.json*.tmp*").Length;
        sb.Log($"SHORT_LOCK retriesBefore={retriesBefore} retriesAfter={retriesAfter} note='{shortNote}' tmp={shortTmp}");

        Assert.Equal("after-short-lock", shortNote);
        Assert.True(retriesAfter > retriesBefore, $"期望 TotalWriteRetries 递增，实际 before={retriesBefore} after={retriesAfter}");
        Assert.Equal(0, shortTmp);

        // 2) 外部 FileShare.Read 只读句柄长期占用 1200ms -> 超限安全失败，原文件 SHA-256 不变且无 .tmp 残留
        var beforeSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(accountsPath)));
        using var openedLong = new ManualResetEventSlim(false);
        var longHolder = Task.Run(() =>
        {
            using var fs = File.Open(accountsPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            openedLong.Set();
            Thread.Sleep(1200);
        });
        Assert.True(openedLong.Wait(TimeSpan.FromSeconds(5)));
        var ex = Assert.ThrowsAny<Exception>(() =>
            AccountNotes.Save(sb.Root, rail: false, "fake1", "100000001", "after-short-lock", "should-fail"));
        await longHolder;
        var afterSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(accountsPath)));
        var longTmp = Directory.GetFiles(sb.Root, "accounts.json*.tmp*").Length;
        sb.Log($"LONG_LOCK exType={ex.GetType().Name} shaUnchanged={beforeSha == afterSha} tmp={longTmp}");

        Assert.True(ex is IOException or UnauthorizedAccessException, $"期望 IOException 或 UnauthorizedAccessException，实际 {ex.GetType().Name}: {ex.Message}");
        Assert.Equal(beforeSha, afterSha);
        Assert.Equal("after-short-lock", AccountNotes.Read(sb.Root, rail: false)["fake1"]);
        Assert.Equal(0, longTmp);
    }

    [Fact]
    public async Task C2_01_PreservesDisabledFlag()
    {
        using var sb = new TestSandbox("C2", "C2-01-Disabled");
        var srDir = Path.Combine(sb.Root, "StarRail");
        var srLibDir = Path.Combine(srDir, "lib");
        Directory.CreateDirectory(srLibDir);

        var sandboxModule = Path.Combine(srLibDir, "AccountRegistry.psm1");
        foreach (var modFile in Directory.GetFiles(Path.Combine(TestSandbox.SourceRoot, "StarRail", "lib"), "*.psm1"))
            File.Copy(modFile, Path.Combine(srLibDir, Path.GetFileName(modFile)), overwrite: true);

        var accountsPath = Path.Combine(srDir, "accounts.json");
        var initialJson = """
{
  "schema": 2,
  "accounts": [
    { "uid": "100000001", "name": "虚构禁用1", "server": "prod_gf_cn", "note": "init-a", "enabled": false, "snapshot": "fake1.lkcred", "capturedAtUtc": "2026-12-28T00:00:00.000Z" },
    { "uid": "100000002", "name": "虚构启用2", "server": "prod_gf_cn", "note": "init-b", "enabled": true, "snapshot": "fake2.lkcred", "capturedAtUtc": "2026-12-28T00:00:00.000Z" }
  ],
  "m7a": null
}
""";
        File.WriteAllText(accountsPath, initialJson, new UTF8Encoding(false));

        var psScriptPath = Path.Combine(sb.Root, "pwsh-disabled-worker.ps1");
        var psScript = $$"""
$ErrorActionPreference = 'Stop'
Import-Module '{{sandboxModule}}' -Force
$path = '{{accountsPath}}'
$ok = 0; $ioErr = 0; $otherErr = 0
$ready = Join-Path (Split-Path -Parent $path) 'pwsh.ready'
[IO.File]::WriteAllText($ready, '1', [Text.UTF8Encoding]::new($false))
for ($i = 1; $i -le 100; $i++) {
    try {
        $null = Update-StarRailAccountRegistry -RegistryPath $path -Mutate {
            param($reg)
            foreach ($a in $reg.accounts) { if ($a.uid -eq '100000002') { $a.note = "ps-$i" } }
            return $reg
        }
        $ok++
    } catch {
        if ($_.Exception -is [IO.IOException] -or $_.Exception.Message -match 'process cannot access|being used by another') { $ioErr++ }
        else { $otherErr++; if ($otherErr -le 5) { [Console]::Error.WriteLine($_.Exception.ToString()) } }
    }
}
Write-Output "PWSH_RESULT ok=$ok ioErr=$ioErr otherErr=$otherErr"
""";
        File.WriteAllText(psScriptPath, psScript, new UTF8Encoding(false));

        using var psProc = Process.Start(new ProcessStartInfo("pwsh")
        {
            ArgumentList = { "-NoProfile", "-NonInteractive", "-File", psScriptPath },
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        })!;
        var outTask = psProc.StandardOutput.ReadToEndAsync();
        var errTask = psProc.StandardError.ReadToEndAsync();

        var readyPath = Path.Combine(srDir, "pwsh.ready");
        var swWait = Stopwatch.StartNew();
        while (!File.Exists(readyPath) && swWait.ElapsedMilliseconds < 10000 && !psProc.HasExited) await Task.Delay(10);
        Assert.True(File.Exists(readyPath));

        var curName = "虚构禁用1";
        var curNote = "init-a";
        for (var i = 1; i <= 100; i++)
        {
            var nextNote = $"cs-{i}";
            if (i % 2 == 0)
                AccountEditor.EditRail(srDir, "100000001", curName, curNote, curName, nextNote);
            else
                AccountNotes.Save(srDir, rail: true, "100000001", "100000001", curNote, nextNote);
            curNote = nextNote;
        }

        await psProc.WaitForExitAsync();
        var psOut = await outTask;
        var psErr = await errTask;

        var doc = JsonNode.Parse(File.ReadAllText(accountsPath, Encoding.UTF8))!;
        var arr = doc["accounts"]!.AsArray();
        var a1 = arr.Single(x => x!["uid"]!.ToString() == "100000001")!;
        var a2 = arr.Single(x => x!["uid"]!.ToString() == "100000002")!;
        var tmpCount = Directory.GetFiles(srDir, "accounts.json*.tmp*").Length;

        Assert.Equal(0, psProc.ExitCode);
        Assert.Contains("ok=100 ioErr=0 otherErr=0", psOut);
        Assert.True(string.IsNullOrEmpty(psErr), psErr);
        Assert.False(TestSandbox.HasUtf8Bom(accountsPath));
        Assert.Equal(0, tmpCount);
        Assert.False(a1["enabled"]!.GetValue<bool>());
        Assert.True(a2["enabled"]!.GetValue<bool>());
        Assert.Equal("cs-100", a1["note"]!.ToString());
        Assert.Equal("ps-100", a2["note"]!.ToString());
    }
}
