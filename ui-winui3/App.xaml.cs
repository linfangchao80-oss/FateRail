using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using GenshinMulti.App.Services;
using Microsoft.UI.Xaml;

namespace GenshinMulti.App;

/// <summary>
/// WinUI3 应用入口（自定义 Main，csproj 里定义了 DISABLE_XAML_GENERATED_MAIN）。
/// 在 XAML 初始化之前完成：全局异常兜底 → 命令行解析 → 工程根判定 → 日志服务；
/// 然后才进入 <see cref="Application.Start"/> 的 XAML 启动流程。
/// </summary>
public partial class App : Application
{
    /// <summary>命令行参数原样保留（--shot logs / --no-tray 等）。</summary>
    public static IReadOnlyList<string> RawArgs { get; private set; } = Array.Empty<string>();

    internal static bool StartInTray => StartupService.StartsInTray(RawArgs);

    /// <summary>对外展示的程序版本号（动态读取 AssemblyInformationalVersion，去掉 +commitHash）。</summary>
    public static string DisplayVersion
    {
        get
        {
            var asm = typeof(App).Assembly;
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            var raw = (info ?? asm.GetName().Version?.ToString() ?? "3.4.0").Split('+')[0].Trim();
            if (string.IsNullOrEmpty(raw)) return "V3.4.0";
            return raw[0] is 'V' or 'v' ? "V" + raw[1..] : "V" + raw;
        }
    }

    /// <summary>工程根（向上找 lib\GenshinCred.psm1 找到的目录，accounts.json / app-settings.json 所在）。</summary>
    public static string ProjectRoot { get; private set; } = "";

    /// <summary>--shot 的取值（accounts / logs / settings）：启动后自动导航到指定页，供截图脚本使用。</summary>
    public static string? ShotPage { get; private set; }

    /// <summary>
    /// 演示模式标记（--demo qq-error）：QqBotPage 识别它进离线演示。
    /// 设为可写是为了单实例转发场景——被转发的命令行不在本进程 RawArgs 里，
    /// MainWindow.HandleForwardedActivation 解析到 --demo qq-error 时也会置位。
    /// </summary>
    public static bool DemoQqError { get; set; }

    /// <summary>UI 日志服务（线程安全，双写文件 + IProgress&lt;LogEvent&gt; 转发 UI）。</summary>
    public static AppLogService Log { get; private set; } = null!;

    /// <summary>主窗口（OnLaunched 后可用）。</summary>
    public static MainWindow? ActiveWindow { get; private set; }

    /// <summary>命令行参数解析结果（Main 里解析；语义对齐旧 WPF ParseArgs）。</summary>
    public static CliOptions Cli { get; private set; } = new();

    /// <summary>窗口模式最终退出码（第6项）：MainWindow.ExitNowCore 收尾时经
    /// <see cref="SetWindowExitCode"/> 写入，Main 在 Application.Start 返回后转交进程退出码。
    /// --run / --scheduled = CliModes 计算结果（0 成功 / 1 失败·跳过 / 3 定时等待被取消）；
    /// 普通 GUI / --shot 等无运行结果 = 0（与旧行为一致）。headless 不走这里（Main 直接 return code）。</summary>
    internal static int WindowExitCode { get; private set; }

    /// <summary>记录窗口模式最终退出码（只在 ExitNowCore 真正收尾那一次调用，天然单写）。</summary>
    internal static void SetWindowExitCode(int code) => WindowExitCode = code;

    // ── 自定义 Main：异常兜底必须早于任何 XAML/窗口代码 ──────────────────
    [STAThread]
    public static int Main(string[] args)
    {
        RawArgs = args;
        ShotPage = GetArgValue("--shot");
        DemoQqError = string.Equals(GetArgValue("--demo"), "qq-error", StringComparison.OrdinalIgnoreCase);
        Cli = CliOptions.Parse(args);

        // 1) 全局异常兜底（等价旧 WPF App.CrashLog，写 <工程根>\logs\crash.log）。
        //    教训（2026-11-30 定时任务 0xE0434352 静默崩溃无日志）：任何异常都先落盘。
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            CrashLog("AppDomain.UnhandledException", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            CrashLog("UnobservedTaskException", e.Exception);
            e.SetObserved();
        };

        // 2) 工程根判定（复用 core.AppPaths，向上找 lib\GenshinCred.psm1）
        ProjectRoot = ResolveProjectRoot();

        // 3) 日志服务（写 <工程根>\logs\ui-winui3.log）
        Log = new AppLogService(ProjectRoot);
        ReportEvent(new LogEvent("STEP",
            $"WinUI3 启动：PID={Environment.ProcessId}，工程根={ProjectRoot}，args=[{string.Join(' ', args)}]"));

        // 4)-6) rumi 2026-12-10 第 7 项：整个退出面统一 try/finally——自然退出前按序释放
        //    进程内 PowerShell Runspace 与 AppLogService。headless 模式同样经 finally 完整收尾，
        //    收尾完成后再由下方 Environment.Exit(exitCode) 兜底退出，避免 WinRT/PS 残留前台线程拖挂进程。
        var exitCode = 0;
        try
        {
            // 4) 无窗口模式：--plan / --selftest / --account-selftest / --schedule-selftest /
            //    --validate-bgi / --backfill-login-history / --emergency-stop
            //    在 XAML 启动前直接跑完并退出——绝不创建窗口、绝不碰游戏。
            if (Cli.IsHeadlessMode)
            {
                try
                {
                    exitCode = Services.CliModes.RunHeadlessAsync(Cli).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    CrashLog("Headless 命令行模式", ex);
                    exitCode = 1;
                }
            }
            // 5) 单实例（阶段C/G）：**只有窗口模式参与互斥**——headless 模式是无窗口独立进程，
            //    必须能并行跑，绝不注册单实例。
            //    窗口模式下用 AppInstance.FindOrRegisterForKey 注册固定 key：
            //    · 本进程是主实例 → 订阅 Activated（接收后续实例转发的命令行）后正常进 XAML；
            //    · 已有主实例 → 把命令行参数 RedirectActivationToAsync 转发过去，立即退出（不建窗口）。
            //    AppInstance 不可用（unpackaged 边界情况）时回退命名 Mutex，语义等价。
            else if (!TryEnterSingleInstance())
            {
                exitCode = 0;
            }
            else
            {
                // 6) 窗口模式（--run / --scheduled / 普通 GUI / --shot）：进入 XAML 启动流程。
                //    第6项：Application.Start 正常返回后把窗口模式最终退出码转交进程
                //    （--run/--scheduled = CliModes 结果 0/1/3，普通 GUI / 无运行结果 = 0）；
                //    收尾悬挂时由 MainWindow 的兜底定时器从后台线程强退，同样携带该码。
                Application.Start(_ =>
                {
                    // 自定义 Main 需与 WinUI 生成的入口一样将异步回调送回 UI 线程。
                    SynchronizationContext.SetSynchronizationContext(
                        new Microsoft.UI.Dispatching.DispatcherQueueSynchronizationContext(
                            Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()));
                    new App();
                });
                exitCode = WindowExitCode;
            }
        }
        finally
        {
            // 自然退出收尾顺序（第 7 项）：先释放 PsEngine（可能记 WARN/CrashLog），
            // 再关日志服务（AppLogService 幂等 Dispose，AutoFlush=true 无证据损失）。
            // 两步各自独立兜底，任何异常都绝不打断退出、不改退出码。
            try { SafeReleasePsEngine(); } catch { /* 退出阶段忽略 */ }
            try { Log.Dispose(); } catch { /* 退出阶段忽略 */ }
        }
        if (Cli.IsHeadlessMode)
            Environment.Exit(exitCode);
        return exitCode;
    }

    /// <summary>
    /// 自然退出收尾（rumi 2026-12-10 第 7 项）：释放进程内 PowerShell Runspace。
    /// 只在已实际建过 Runspace 时才 Dispose——<see cref="GenshinMulti.PsEngine.Instance"/>
    /// 的 getter 只构造空对象、不 Open Runspace，HasRunspace 也不触发创建，
    /// 未用过 PS 的窗口会话绝不为「释放」反而创建引擎资源。
    /// Dispose 幂等（PsEngine._disposed 闸，保持其优雅关闭语义，不 Kill 任何东西）；
    /// 异常只落 crash.log，绝不打断退出流程。放在 AppLogService.Dispose 之前，
    /// 保证释放过程中的日志仍能落盘。
    /// </summary>
    private static void SafeReleasePsEngine()
    {
        try
        {
            var ps = GenshinMulti.PsEngine.Instance;
            if (!ps.HasRunspace) return;
            ps.Dispose();
            ReportEvent(new LogEvent("INFO", "退出收尾：进程内 PowerShell Runspace 已释放"));
        }
        catch (Exception ex)
        {
            CrashLog("退出收尾·释放 PsEngine", ex);
        }
    }

    // ── 单实例（阶段C） ─────────────────────────────────────────────────

    /// <summary>AppInstance 的固定 key（跨版本稳定，改它等于放行多实例）。</summary>
    private const string SingleInstanceKey = "GenshinMulti.App.SingleInstance.v1";

    /// <summary>AppInstance 不可用时的回退互斥体（持有到进程结束，防 GC 释放）。</summary>
    private static System.Threading.Mutex? _singleInstanceMutex;

    /// <summary>
    /// 窗口模式的单实例判定。返回 true=本进程是主实例（继续启动）；
    /// false=已有主实例，参数已转发、本进程应立即退出。
    /// </summary>
    private static bool TryEnterSingleInstance()
    {
        try
        {
            var appInstance = Microsoft.Windows.AppLifecycle.AppInstance.FindOrRegisterForKey(SingleInstanceKey);
            if (appInstance.IsCurrent)
            {
                appInstance.Activated += OnAppActivated;
                return true;
            }

            // 登录任务与手动启动重叠时，不激活也不隐藏已有窗口。
            if (StartInTray) return false;

            // 已有主实例：把本次命令行转发过去（异步 API，转完即退）。
            // 2026-12-10 实测：WASDK 2.7.2 的 AppActivationArguments.Data 运行时投影为
            // WinRT.IInspectable，反射/强转都取不到 Arguments 属性（类型不在任何投影程序集里）。
            // 因此命令行走「信箱文件」补带：RedirectActivationToAsync 仍负责唤醒主实例（时序保证），
            // 命令行原文写 <工程根>\out\activation-forward.txt，主实例收到激活后读取并删除。
            ReportEvent(new LogEvent("STEP", "检测到已有实例，转发命令行后退出（单实例）"));
            try
            {
                WriteActivationMailbox();
                var activated = Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs();
                appInstance.RedirectActivationToAsync(activated).AsTask().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                CrashLog("单实例·转发激活", ex);
            }
            return false;
        }
        catch (Exception ex)
        {
            // AppInstance 在个别 unpackaged 环境不可用：回退命名 Mutex（语义等价互斥，
            // 转发参数降级为「激活已有窗口」——找不到窗口就直接退出，绝不新开第二个窗口）。
            CrashLog("AppInstance 不可用，回退命名 Mutex 单实例", ex);
        }

        try
        {
            _singleInstanceMutex = new System.Threading.Mutex(
                initiallyOwned: true, "GenshinMulti.App.SingleInstance.Mutex", out var createdNew);
            if (createdNew) return true;
            if (StartInTray) return false;

            ReportEvent(new LogEvent("STEP", "检测到已有实例（Mutex 回退路径），激活已有窗口后退出（单实例）"));
            TryActivateExistingWindow();
            return false;
        }
        catch (Exception ex)
        {
            CrashLog("Mutex 单实例也不可用（放行本次启动，不阻断用户）", ex);
            return true;
        }
    }

    /// <summary>Mutex 回退路径：按进程名找同 exe 的已有窗口并前置（找不到就直接退出）。</summary>
    private static void TryActivateExistingWindow()
    {
        try
        {
            foreach (var p in System.Diagnostics.Process.GetProcessesByName("GenshinMulti.App"))
            {
                try
                {
                    if (p.Id == Environment.ProcessId || p.MainWindowHandle == IntPtr.Zero) continue;
                    NativeMethods.SetForegroundWindow(p.MainWindowHandle);
                    NativeMethods.ShowWindow(p.MainWindowHandle, 9); // SW_RESTORE
                    return;
                }
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch { /* 尽力而为，失败就让调用方直接退出 */ }
    }

    /// <summary>
    /// 主实例收到后续实例转发的激活：优先用信箱文件里的命令行原文（含 --shot / --run 等），
    /// 其次尝试从激活参数里提取；交给主窗口处理（--run/--scheduled 等按现有窗口模式逻辑跑；
    /// 普通重复启动则置前窗口）。事件可能来自任意线程，进 UI 线程前只做字符串解析。
    /// </summary>
    private static void OnAppActivated(object? sender, Microsoft.Windows.AppLifecycle.AppActivationArguments e)
    {
        try
        {
            var args = ReadActivationMailbox() ?? ExtractActivationArgs(e);
            ReportEvent(new LogEvent("STEP",
                $"收到其它实例转发的激活：args=[{string.Join(' ', args)}]"));

            var win = ActiveWindow;
            if (win is null) return; // 窗口还没建好：只留日志（极早期重复启动，等价丢弃）
            win.DispatcherQueue.TryEnqueue(() => win.HandleForwardedActivation(args));
        }
        catch (Exception ex)
        {
            CrashLog("单实例·处理转发激活", ex);
        }
    }

    /// <summary>信箱文件路径（命令行转发用；同机同用户目录，内容仅命令行开关，不含敏感数据）。</summary>
    private static string ActivationMailboxPath()
        => Path.Combine(ProjectRoot, "out", "activation-forward.txt");

    private sealed record ActivationMailboxPayload(DateTime WrittenAt, string[] Args);

    /// <summary>第二实例：把命令行参数以 JSON 数组原子写进信箱（避免含空格参数被拆碎）。</summary>
    private static void WriteActivationMailbox()
    {
        string? tmp = null;
        try
        {
            var path = ActivationMailboxPath();
            var dir = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);
            var json = System.Text.Json.JsonSerializer.Serialize(new ActivationMailboxPayload(DateTime.Now, RawArgs.ToArray()));
            tmp = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmp, json, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, path, overwrite: true);
            tmp = null;
        }
        catch (Exception ex)
        {
            CrashLog("单实例·写激活信箱", ex);
        }
        finally
        {
            if (tmp is not null)
            {
                try { File.Delete(tmp); } catch { /* 忽略清理临时文件失败 */ }
            }
        }
    }

    /// <summary>主实例：读信箱并删除（优先 JSON 数组，兼容旧两行格式；2 分钟内的才算本次转发）。</summary>
    private static string[]? ReadActivationMailbox()
    {
        try
        {
            var path = ActivationMailboxPath();
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path);
            try { File.Delete(path); } catch { /* 删除失败不影响本次 */ }

            if (text.TrimStart().StartsWith('{'))
            {
                var payload = System.Text.Json.JsonSerializer.Deserialize<ActivationMailboxPayload>(text);
                if (payload is null || (DateTime.Now - payload.WrittenAt).TotalMinutes > 2)
                    return null;
                return payload.Args ?? Array.Empty<string>();
            }

            var lines = text.Split('\n', 2);
            if (lines.Length < 2) return null;
            if (!DateTime.TryParse(lines[0].Trim(), out var written) ||
                (DateTime.Now - written).TotalMinutes > 2)
                return null; // 陈旧信箱（上个会话残留），忽略

            var line = lines[1].Trim();
            return line.Length == 0 ? Array.Empty<string>() : SplitArgs(line);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 从激活参数里取命令行。unpackaged 命令行启动的 Data 是 Launch 形态的激活对象，
    /// 具体投影类型随 SDK 版本可能不同——先试已知类型，再退反射取 Arguments 属性，绝不抛。
    /// </summary>
    private static string[] ExtractActivationArgs(Microsoft.Windows.AppLifecycle.AppActivationArguments e)
    {
        try
        {
            // 诊断行：Kind / Data 实际投影类型（转发参数取不到时用来定位，进日志不进 Debug）
            var dataType = e.Data?.GetType().FullName ?? "(null)";
            ReportEvent(new LogEvent("STEP", $"[single-instance] 激活 Kind={e.Kind}，Data 类型={dataType}"));

            if (e.Kind != Microsoft.Windows.AppLifecycle.ExtendedActivationKind.Launch)
                return Array.Empty<string>();

            // 2026-12-10 实测：WASDK 2.7.2 的 Data 投影为 WinRT.IInspectable，任何强转/反射都
            // 取不到 Arguments（首选路径是信箱文件，这里是尽力而为的兜底）。
            var data = e.Data;
            if (data is Windows.ApplicationModel.Activation.LaunchActivatedEventArgs la &&
                !string.IsNullOrWhiteSpace(la.Arguments))
                return SplitArgs(la.Arguments);

            var prop = data?.GetType().GetProperty("Arguments");
            if (prop?.GetValue(data) is string s && !string.IsNullOrWhiteSpace(s))
                return SplitArgs(s);
        }
        catch { /* 取不到就按「无参数的重复启动」处理 */ }
        return Array.Empty<string>();
    }

    private static string[] SplitArgs(string line)
    {
        var result = new List<string>();
        var current = new System.Text.StringBuilder();
        var inQuotes = false;
        var hasToken = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                hasToken = true;
            }
            else if (ch == '\\' && i + 1 < line.Length && line[i + 1] == '"')
            {
                current.Append('"');
                i++;
                hasToken = true;
            }
            else if (!inQuotes && char.IsWhiteSpace(ch))
            {
                if (hasToken)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
            }
            else
            {
                current.Append(ch);
                hasToken = true;
            }
        }
        if (hasToken) result.Add(current.ToString());
        return result.ToArray();
    }

    private static class NativeMethods
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    }

    internal static bool Light;

    internal static bool ResolveIsLight(int themeMode)
        => themeMode == 1 || (themeMode == 2 &&
            new Windows.UI.ViewManagement.UISettings()
                .GetColorValue(Windows.UI.ViewManagement.UIColorType.Background).R > 128);

    internal static bool SetPalette(int? themeOverride = null)
    {
        try
        {
            int mode;
            if (themeOverride.HasValue)
            {
                mode = themeOverride.Value;
            }
            else
            {
                var a = Automation.Load(ProjectRoot);
                QqNotifyService.Direct = a.Direct;
                mode = a.Theme;
            }

            bool light = ResolveIsLight(mode);
            Light = light;
            Dictionary<string, uint> palette = light
                ? new Dictionary<string, uint>
                {
                    ["TextPrimary"] = 0xff16283d, ["TextSecondary"] = 0xff354e6a, ["TextTertiary"] = 0xff51657b,
                    ["Accent"] = 0xff245ec3, ["Success"] = 0xff10683b, ["Warn"] = 0xff8e5100, ["Danger"] = 0xffa7192c,
                    ["Info"] = 0xff185cb0, ["Step"] = 0xff6147a9, ["Bgi"] = 0xff08795c, ["CardBackground"] = 0xeaffffff,
                    ["CardBorder"] = 0x24093565, ["PillBackground"] = 0x10205ab0, ["Hairline"] = 0x22093565, ["ButtonSubtle"] = 0x19114680,
                }
                : new Dictionary<string, uint>
                {
                    ["TextPrimary"] = 0xfff3f5fa, ["TextSecondary"] = 0xffb8c0d2, ["TextTertiary"] = 0xff8a94aa,
                    ["Accent"] = 0xff8aa4e8, ["Success"] = 0xff6ccb5f, ["Warn"] = 0xfff5c242, ["Danger"] = 0xffff99a4,
                    ["Info"] = 0xff7cc4fa, ["Step"] = 0xffb5a8f6, ["Bgi"] = 0xff4cd3a9, ["CardBackground"] = 0x0effffff,
                    ["CardBorder"] = 0x19ffffff, ["PillBackground"] = 0x14ffffff, ["Hairline"] = 0x19ffffff, ["ButtonSubtle"] = 0x14ffffff,
                };

            if (Application.Current?.Resources is { } res)
            {
                foreach (var pair in palette)
                {
                    uint color = pair.Value;
                    if (res.TryGetValue(pair.Key + "Brush", out var obj) &&
                        obj is Microsoft.UI.Xaml.Media.SolidColorBrush b)
                    {
                        b.Color = Windows.UI.Color.FromArgb((byte)(color >> 24), (byte)(color >> 16), (byte)(color >> 8), (byte)color);
                    }
                }
            }
            return light;
        }
        catch (Exception e)
        {
            CrashLog("外观设置", e);
            return Light;
        }
    }

    internal static void ApplyDialogTheme(Microsoft.UI.Xaml.Controls.ContentDialog dialog)
    {
        dialog.RequestedTheme = ActiveWindow is MainWindow mw
            ? mw.CurrentElementTheme
            : (Light ? ElementTheme.Light : ElementTheme.Dark);
    }

    public App()
    {
        this.InitializeComponent();
        // UI 线程未处理异常（async void 事件处理器的异常会冒到这里）
        this.UnhandledException += (_, e) =>
        {
            CrashLog("Application.UnhandledException", e.Exception);
            e.Handled = true; // 记录后不让单个异常带走整个进程
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        ActiveWindow = new MainWindow();

        if (App.Cli.IsScheduledMode)
        {
            // --scheduled / --scheduled-dry-run：窗口已在构造期隐藏，这里**不调用 Activate()**，
            // 避免计划任务拉起时闪屏；定时逻辑在 DispatcherQueue 上跑完自行退出。
            ActiveWindow.StartScheduledMode();
            return;
        }

        if (StartInTray)
        {
            ActiveWindow.StartTrayOnly();
            return;
        }

        ActiveWindow.Activate();

        // --run <id|all>：窗口模式跑完自行退出（不拦关窗）
        if (App.Cli.RunId is not null)
            ActiveWindow.StartCliRunMode();
    }

    /// <summary>
    /// 所有日志的统一入口：<see cref="Log"/>（写 logs\ui-winui3.log + 订阅者）
    /// ＋ --scheduled 时追加一份 logs\scheduled-&lt;yyyyMMdd&gt;.log。
    /// 独立开关（Cli.ScheduledLogToFile）永不复位——旧 WPF 2906-2937 行的教训：
    /// 不能用会被消费掉的内部标志，否则崩溃时毫无证据。
    /// </summary>
    public static void ReportEvent(LogEvent e)
    {
        if (e is null) return;
        Log.Report(e);

        if (!Cli.ScheduledLogToFile) return;
        try
        {
            var dir = Path.Combine(ProjectRoot, "logs");
            Directory.CreateDirectory(dir);
            var prefix = string.IsNullOrEmpty(e.AccountId) ? "" : $"[{e.AccountId}] ";
            File.AppendAllText(Path.Combine(dir, $"scheduled-{DateTime.Now:yyyyMMdd}.log"),
                $"[{e.Time:HH:mm:ss}] [{e.Level}] {prefix}{e.Message}{Environment.NewLine}",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch { /* 落盘失败也不能影响主流程 */ }
    }

    // ── 工具 ─────────────────────────────────────────────────────────────

    /// <summary>未处理异常落盘（&lt;工程根&gt;\logs\crash.log，追加写）。落盘失败绝不二次抛出。</summary>
    public static void CrashLog(string where, Exception? ex)
    {
        try
        {
            var root = string.IsNullOrWhiteSpace(ProjectRoot)
                ? AppPaths.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)
                : ProjectRoot;
            var dir = Path.Combine(root, "logs");
            Directory.CreateDirectory(dir);
            var sb = new StringBuilder();
            sb.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {where}");
            sb.AppendLine($"  args: {string.Join(' ', RawArgs)}");
            sb.AppendLine(ex?.ToString() ?? "(null exception)");
            sb.AppendLine(new string('-', 70));
            File.AppendAllText(Path.Combine(dir, "crash.log"), sb.ToString(),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch { /* 落盘失败也不能再抛 */ }
    }

    /// <summary>参数里是否有某个开关（大小写不敏感）。</summary>
    public static bool HasArg(string name)
        => RawArgs.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>取 `--key value` 形式参数的值，没有返回 null。</summary>
    public static string? GetArgValue(string key) => GetArgValue(RawArgs, key);

    /// <summary>取指定参数表里 `--key value` 形式参数的值（单实例转发来的命令行用）。</summary>
    public static string? GetArgValue(IReadOnlyList<string> args, string key)
    {
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (string.Equals(args[i], key, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    /// <summary>
    /// 判定「工程根」：从 exe 目录（core.AppPaths.BaseDirectory）逐级向上，
    /// 找包含 lib\GenshinCred.psm1 的目录（与旧 WPF App.ResolveProjectRootForSettings 同判据）。
    /// 找不到时回退 exe 目录，保证日志仍有落点。
    /// </summary>
    private static string ResolveProjectRoot()
    {
        var dir = new DirectoryInfo(AppPaths.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "lib", "GenshinCred.psm1")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return AppPaths.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
    }
}


