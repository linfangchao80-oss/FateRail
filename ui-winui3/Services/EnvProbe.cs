using System;
using System.Diagnostics;
using System.Linq;
using Microsoft.Win32;

namespace GenshinMulti.App.Services;

/// <summary>
/// 环境事实采集的兜底包装（修 bug 用，不动 core）。
///
/// 背景（2026-12-09 实测）：core.AccountService.CollectEnvironment 的第三步用
/// 进程内 PowerShell 跑 `Add-Type -AssemblyName System.Windows.Forms; [Screen]::AllScreens`，
/// 在旧 WPF 宿主（带 WinForms 引用）里没问题，但在 WinUI3 宿主里没有 System.Windows.Forms.dll，
/// Add-Type 必失败 → 整个 CollectEnvironment 抛异常 → 账号页刷新 / --selftest 全部中断。
///
/// 本类策略：先走 core 的正常路径；一旦抛异常，就用纯 .NET（不依赖 PS/WinForms）
/// 采同样的事实，让 UI 与自检继续工作，并把 core 的缺陷记进日志。
/// 根治要改 core（建议见交接文档）：把 Screen 检测换成 P/Invoke GetSystemMetrics
/// 或拆成独立可失败的子检查，不让单点失败带走整包事实。
/// </summary>
public static class EnvProbe
{
    /// <summary>Test-GenshinGameRunning 的进程名清单（与 lib\GenshinCred.psm1 保持一致）。</summary>
    private static readonly string[] GameProcessNames = { "YuanShen", "GenshinImpact", "BetterGI" };

    /// <summary>core.CollectEnvironment 的安全包装：正常路径失败时自动兜底。</summary>
    public static EnvironmentFacts CollectSafe(AccountService svc, string projectRoot, Action<string>? warn = null)
    {
        try
        {
            return svc.CollectEnvironment(projectRoot);
        }
        catch (Exception ex)
        {
            var firstLine = ex.Message.Split('\n')[0].Trim();
            warn?.Invoke($"core.CollectEnvironment 失败（WinUI3 宿主缺 System.Windows.Forms），已走兜底采集：{firstLine}");
            return CollectFallback();
        }
    }

    /// <summary>
    /// 纯 .NET 采集（语义对齐 core 的 PS 采集）：
    /// Elevated=管理员令牌；GameRunning=原神/BetterGI 进程存在；
    /// Screen=主屏分辨率（GetSystemMetrics）+ 显示器数；RegFullscreen=原神全屏注册表值。
    /// </summary>
    public static EnvironmentFacts CollectFallback()
    {
        var elevated = CliModes.IsElevated();

        var gameRunning = GameProcessNames.Any(n => Process.GetProcessesByName(n).Length > 0);

        var w = GetSystemMetrics(0);   // SM_CXSCREEN：主屏宽（对应 Screen.AllScreens[0].Bounds.Width）
        var h = GetSystemMetrics(1);   // SM_CYSCREEN：主屏高
        var count = GetSystemMetrics(80); // SM_CMONITORS：显示器数

        var regFs = "";
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\miHoYo\原神");
            var v = key?.GetValue("Screenmanager Is Fullscreen mode_h3981298716");
            regFs = v?.ToString() ?? "";
        }
        catch { /* 注册表读不到按空处理，与 core 容错一致 */ }

        return new EnvironmentFacts
        {
            Elevated = elevated,
            GameRunning = gameRunning,
            ScreenWidth = w,
            ScreenHeight = h,
            ScreenCount = count,
            RegFullscreen = regFs,
        };
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);
}
