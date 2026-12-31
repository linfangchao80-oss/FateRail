using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Dual.Web;

namespace GenshinMulti.Tests;

internal sealed class TestSandbox : IDisposable
{
    public static readonly string BatchId =
        Environment.GetEnvironmentVariable("XINGYUAN_BATCH_ID") is { Length: > 0 } b ? b : "20261229-02";
    public static readonly string EvidenceRoot = Path.Combine(Environment.GetEnvironmentVariable("XINGYUAN_TEST_ROOT") ?? Path.GetTempPath(), "FateRail-tests", BatchId);
    public static readonly string SourceRoot = ResolveSourceRoot();

    private static string ResolveSourceRoot()
    {
        var envRoot = Environment.GetEnvironmentVariable("XINGYUAN_SOURCE_ROOT");
        if (!string.IsNullOrWhiteSpace(envRoot) &&
            File.Exists(Path.Combine(envRoot, "tests", "GenshinMulti.Tests.csproj")) &&
            File.Exists(Path.Combine(envRoot, "ui-winui3", "GenshinMulti.App.csproj")))
            return envRoot;

        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "tests", "GenshinMulti.Tests.csproj")) &&
                    File.Exists(Path.Combine(dir.FullName, "ui-winui3", "GenshinMulti.App.csproj")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        return @"E:\星缘巡航项目\星缘巡航-V3.3.9-dev\星缘巡航-V3.3.9项目文件\完整工程\work\source";
    }

    public string Group { get; }
    public string CaseId { get; }
    public string Root { get; }
    public string LogPath { get; }
    private readonly List<string> _lines = new();
    private readonly object _logLock = new();

    public TestSandbox(string group, string caseId)
    {
        Group = group;
        CaseId = caseId;
        Root = Path.Combine(Path.GetTempPath(), "星缘巡航", BatchId, caseId);
        if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Path.Combine(Root, "out", "history"));
        Directory.CreateDirectory(Path.Combine(Root, "out", "state"));
        Directory.CreateDirectory(Path.Combine(Root, "StarRail", "out", "full-run-ui"));

        var logDir = Path.Combine(EvidenceRoot, "logs", group);
        Directory.CreateDirectory(logDir);
        LogPath = Path.Combine(logDir, $"{caseId}.log");
        Log($"START case={caseId} group={group} sandbox=<TEMP>/星缘巡航/{BatchId}/{caseId}");
    }

    public void Log(string message)
    {
        var line = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}] {message}";
        lock (_logLock) _lines.Add(line);
    }

    public void FlushLog()
    {
        string content;
        lock (_logLock) content = string.Join(Environment.NewLine, _lines) + Environment.NewLine;
        File.WriteAllText(LogPath, content, new UTF8Encoding(false));
    }

    public static string FileSha256(string path)
        => !File.Exists(path) ? "<MISSING>" : Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    public static long FileLength(string path)
        => File.Exists(path) ? new FileInfo(path).Length : -1;

    public static bool HasUtf8Bom(string path)
    {
        if (!File.Exists(path)) return false;
        var b = File.ReadAllBytes(path);
        return b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF;
    }

    public static int GetFreeLoopbackPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    public static async Task<(HttpStatusCode Status, string Body)> SendWebCommandAsync(int port, string password, WebCommand cmd)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var baseUrl = $"http://127.0.0.1:{port}";
        var nonceRes = await http.GetAsync($"{baseUrl}/nonce");
        nonceRes.EnsureSuccessStatusCode();
        var token = await nonceRes.Content.ReadAsStringAsync();

        var body = JsonSerializer.Serialize(cmd);
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(password), Encoding.UTF8.GetBytes(token + "\n" + body));
        var proof = Convert.ToHexString(mac).ToLowerInvariant();

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        req.Headers.Add("X-Challenge", token);
        req.Headers.Add("X-Proof", proof);

        using var res = await http.SendAsync(req);
        return (res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    public void Dispose()
    {
        try { FlushLog(); } catch { }
        try { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); } catch { }
    }
}