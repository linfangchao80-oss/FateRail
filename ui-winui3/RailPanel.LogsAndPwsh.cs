using GenshinMulti.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace StarRailHandoff.App;

public sealed partial class RailPanel
{
    private void AppendLog(string line)
    {
        if(_logUid is {} uid && !line.StartsWith("[批跑]"))
            GenshinMulti.App.PanelLogs.SingleRail(GenshinMulti.App.App.ProjectRoot,uid,line);
        bool dispatchRejected = false;
        lock(_pendingLines){
            _pendingLines.Append($"[{DateTime.Now:HH:mm:ss}] ").AppendLine(line);
            if(_logScheduled)return;
            var queue = DispatcherQueue;
            _logScheduled = queue is not null && queue.TryEnqueue(FlushLines);
            if(!_logScheduled){
                _pendingLines.Clear();
                if(!_logDispatchClosedLogged){
                    _logDispatchClosedLogged = true;
                    dispatchRejected = true;
                }
            }
        }
        if(dispatchRejected)
            GenshinMulti.App.App.ReportEvent(new GenshinMulti.LogEvent("WARN", "[UI 调度跳过] 星铁日志面板：DispatcherQueue 拒绝调度，已丢弃后续界面日志追加"));
    }
    private readonly System.Text.StringBuilder _pendingLines=new();
    private bool _logScheduled;
    private bool _logDispatchClosedLogged;
    private void FlushLines()
    {
        string chunk;
        lock(_pendingLines){
            chunk=_pendingLines.ToString();_pendingLines.Clear();_logScheduled=false;
        }
        if(chunk.Length==0)return;
        var text=LogText.Text+chunk;
        if(text.Length>48000){
            int cut=text.IndexOf('\n',text.Length-40000);
            text="（早期日志请查看运行记录）\n"+text[(cut>=0 && cut<text.Length-1?cut+1:text.Length-40000)..];
        }
        LogText.Text=text;
        if(LogAutoScrollToggle.IsOn)
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,()=>{
                if(LogAutoScrollToggle.IsOn)LogScroll.ChangeView(null,LogScroll.ScrollableHeight,null,true);
            });
    }

    /// <summary>清空日志面板（只清界面显示，不删任何日志文件）。</summary>
    private void LogClearButton_Click(object sender, RoutedEventArgs e)
    {
        lock(_pendingLines)_pendingLines.Clear();
        LogText.Text = "";
    }

    /// <summary>运行状态文字（标题栏右侧）：空闲 / 运行中。只影响显示。</summary>
    private void SetRunStateText(string text)
    {
        bool starting = RunStateText.Text == "空闲" && text != "空闲";
        RunStateText.Text = text;
        GenshinMulti.App.App.ActiveWindow?.RefreshRailStatus(this);
        IdleDot.Visibility = text == "空闲" ? Visibility.Visible : Visibility.Collapsed;
        if (starting && !_managing && !ReferenceEquals(Sections.SelectedItem,DetailsTab))
            Sections.SelectedItem = DetailsTab;
    }

    // ── 通用小工具 ──────────────────────────────────────────────────────

    /// <summary>取 stdout 中最后一行以 [ 或 { 开头的行（后端契约的单行 JSON）。</summary>
    private static string? ExtractJsonLine(string stdout)
        => stdout.Split('\n').Select(l => l.Trim())
             .LastOrDefault(l => l.StartsWith("[") || l.StartsWith("{"));

    private static string Truncate(string s, int max)
        => s.Length <= max ? s : s[..max] + "…";

    private static string NonEmpty(string value, string fallback)
        => string.IsNullOrWhiteSpace(value) ? fallback : value;

    /// <summary>按候选字段名取非空字符串（兼容大小写风格不同的后端字段名）。</summary>
    private static string GetStr(JsonElement e, params string[] names)
    {
        foreach (var n in names)
        {
            if (e.TryGetProperty(n, out var v) && v.ValueKind != JsonValueKind.Null)
            {
                var s = v.ToString();
                if (!string.IsNullOrEmpty(s)) return s;
            }
        }
        return "—";
    }

    /// <summary>按候选字段名取原始值文本（布尔/数字原样输出，取不到为 —）。</summary>
    private static string GetRaw(JsonElement e, params string[] names)
    {
        foreach (var n in names)
            if (e.TryGetProperty(n, out var v)) return v.ToString();
        return "—";
    }

    /// <summary>stderr/stdout 里第一行非空文本（后端失败时的中文原因）。</summary>
    private static string FirstNonEmptyLine(params string[] blobs)
    {
        foreach (var blob in blobs)
        {
            var line = blob.Split('\n').Select(l => l.Trim())
                .FirstOrDefault(l => !string.IsNullOrEmpty(l));
            if (line is not null) return line;
        }
        return "（无输出）";
    }

    /// <summary>
    /// 解析 pwsh.exe 完整路径（所有调用 pwsh 的地方统一走这里）。
    /// 优先用随安装包部署的 PowerShell 7 便携版（安装后在 {app}\pwsh\pwsh.exe，不在 PATH 上）：
    /// ① {exe 目录}\pwsh\pwsh.exe；② {exe 目录}\..\pwsh\pwsh.exe；
    /// ③ 从 exe 目录向上逐级找 pwsh\pwsh.exe（安装后 {app} 在 exe 上方多级，
    ///    与 FindProjectRoot 向上找工程根的层级一致，最多向上 10 级）。
    /// 都找不到再按原逻辑扫 PATH 取完整路径，最后退回裸名 pwsh（开发环境行为不变）。
    /// </summary>
    private static string ResolvePwshPath()
    {
        // ①②③ 随包便携版：exe 目录及其上方目录的 pwsh\pwsh.exe
        var dir = new DirectoryInfo(FindProjectRoot());
        for (var depth = 0; dir is not null && depth <= 10; dir = dir.Parent, depth++)
        {
            try
            {
                var bundled = Path.Combine(dir.FullName, "pwsh", "pwsh.exe");
                if (File.Exists(bundled)) return bundled;
            }
            catch { /* 路径异常时跳过 */ }
        }
        // 原逻辑：PATH 里找 pwsh.exe
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir2 in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var p = Path.Combine(dir2.Trim(), "pwsh.exe");
                if (File.Exists(p)) return p;
            }
            catch { /* PATH 里有非法片段时跳过 */ }
        }
        return "pwsh";
    }

    // ── pwsh 调用 ────────────────────────────────────────────────────────

    /// <summary>跑一个 pwsh -File 入口，逐行回显到日志面板（合并 stdout/stderr）。</summary>
    private Task<int> RunPwshAsync(string[] args, string tag)
    {
        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var psi = NewPwshStartInfo(args);
        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) => { if (e.Data is not null) AppendLog($"[{tag}] {e.Data}"); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) AppendLog($"[{tag}][err] {e.Data}"); };
        proc.Exited += (_, _) =>
        {
            try { tcs.TrySetResult(proc.ExitCode); } catch { tcs.TrySetResult(-1); }
            proc.Dispose();
        };
        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        return tcs.Task;
    }

    /// <summary>跑一个 pwsh -File 入口并捕获全部 stdout（供 -ListTasks / -AssistantIdleCheck 解析）。</summary>
    private async Task<(int exit, string stdout)> RunPwshCaptureAsync(string[] args)
    {
        var psi = NewPwshStartInfo(args);
        using var proc = (await Task.Run(()=>Process.Start(psi)))!;
        var errors=proc.StandardError.ReadToEndAsync();
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        await proc.WaitForExitAsync();await errors;
        return (proc.ExitCode, stdout);
    }

    /// <summary>跑一个 pwsh -File 入口并同时捕获 stdout + stderr（新实例入口要读后端的中文失败原因）。</summary>
    private async Task<(int exit, string stdout, string stderr)> RunPwshCaptureExAsync(string[] args)
    {
        var psi = NewPwshStartInfo(args);
        using var proc = (await Task.Run(()=>Process.Start(psi)))!;
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return (proc.ExitCode, await stdoutTask, await stderrTask);
    }

    /// <summary>
    /// 构造 pwsh 启动信息。调用方传入的参数固定为「-NoProfile -ExecutionPolicy Bypass -File &lt;脚本&gt; &lt;脚本参数…&gt;」。
    /// 这里不改任何参数值，只是改成「先把子进程输出编码设为 UTF-8，再按原样调用同一个脚本」：
    /// 各后端脚本的输出编码不一致（Manage-Accounts 输出系统代码页 GBK，Handoff 输出 UTF-8），
    /// 统一成 UTF-8 后界面才能正确显示中文，否则日志里会出现乱码。
    /// </summary>
    private static ProcessStartInfo NewPwshStartInfo(string[] args)
    {
        var utf8 = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var psi = new ProcessStartInfo
        {
            FileName = ResolvePwshPath(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = utf8,
            StandardErrorEncoding = utf8,
        };

        if(args.Contains("-NonInteractive"))
        {
            foreach(var field in args) psi.ArgumentList.Add(field);
            return psi;
        }
        var fileIndex = Array.IndexOf(args, "-File");
        if (fileIndex < 0 || fileIndex + 1 >= args.Length)
        {
            // 不符合预期格式时保持原样传递
            foreach (var a in args) psi.ArgumentList.Add(a);
            return psi;
        }

        var scriptPath = args[fileIndex + 1];
        var scriptArgs = new string[args.Length - fileIndex - 2];
        Array.Copy(args, fileIndex + 2, scriptArgs, 0, scriptArgs.Length);

        var command = new System.Text.StringBuilder();
        command.Append("[Console]::OutputEncoding=[System.Text.UTF8Encoding]::new($false); ");
        command.Append("$OutputEncoding=[System.Text.UTF8Encoding]::new($false); ");
        command.Append("& ").Append(QuotePsSingle(scriptPath));
        var expectValue = false;
        foreach (var a in scriptArgs)
        {
            if (expectValue)
            {
                command.Append(' ').Append(QuotePsSingle(a));
                expectValue = false;
            }
            else if (PwshSwitchParams.Contains(a))
            {
                command.Append(' ').Append(a);
            }
            else if (PwshValueParams.Contains(a))
            {
                command.Append(' ').Append(a);
                expectValue = true;
            }
            else
            {
                command.Append(' ').Append(QuotePsSingle(a));
            }
        }
        if (expectValue)
            throw new ArgumentException("PowerShell 参数缺少对应值。", nameof(args));

        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(command.ToString());
        return psi;
    }

    private static readonly HashSet<string> PwshSwitchParams = new(StringComparer.OrdinalIgnoreCase)
    {
        "-Json", "-AllowRealM7ATask", "-DegradeFromInWorld", "-RenewAfterTask",
        "-Stop", "-ListTasks", "-AssistantIdleCheck", "-NoSelfElevate",
        "-Force", "-KeepGameRunning", "-NoFinalRenewal", "-NoCredRenewal", "-DryRun"
    };

    private static readonly HashSet<string> PwshValueParams = new(StringComparer.OrdinalIgnoreCase)
    {
        "-Action", "-TargetUid", "-M7aExe", "-M7aDisplayName",
        "-Snapshot", "-TaskId", "-TimeoutMinutes", "-GameExe",
        "-Name", "-Note", "-OutDir", "-Scope", "-ExpectedUid"
    };

    /// <summary>PowerShell 单引号安全转义（包含 PowerShell 解析器同样视为单引号定界符的 Unicode 弯引号）。</summary>
    private static string QuotePsSingle(string value)
    {
        var sb = new System.Text.StringBuilder(value.Length + 2);
        sb.Append('\'');
        foreach (var ch in value)
        {
            if (ch is '\'' or '\u2018' or '\u2019' or '\u201A' or '\u201B')
                sb.Append(ch);
            sb.Append(ch);
        }
        sb.Append('\'');
        return sb.ToString();
    }

    /// <summary>解析已配置的星铁路径（优先 app-settings.json 的 StarRailExe，其次环境变量 STARRAIL_GAME_EXE）。</summary>
    private static string? ResolveStarRailGameExe()
    {
        try
        {
            var configured = GenshinMulti.AppSettingsService.Load(GenshinMulti.App.App.ProjectRoot).StarRailExe;
            if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();
        }
        catch { /* 读配置异常时交由脚本侧兜底 */ }
        var env = Environment.GetEnvironmentVariable("STARRAIL_GAME_EXE");
        return string.IsNullOrWhiteSpace(env) ? null : env.Trim();
    }
}
