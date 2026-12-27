using System;
using System.Runtime.InteropServices;

namespace GenshinMulti;

/// <summary>
/// 显示器信息采集（user32!GetSystemMetrics P/Invoke）。
/// </summary>
/// <remarks>
/// 2026-12-09 core 去 WinForms 化后补：AccountService.CollectEnvironment 原先在
/// PowerShell 里跑 <c>Add-Type -AssemblyName System.Windows.Forms; [Screen]::AllScreens</c>，
/// core 不再引用 WinForms，WinUI3 宿主进程里根本没有 System.Windows.Forms.dll 可加载，
/// 必失败并把整个 CollectEnvironment 拖垮。改用 GetSystemMetrics 直读，不依赖任何 UI 框架。
///
/// DPI 口径（与旧 WinForms <c>Screen.Bounds</c> 的物理像素口径对齐）：
/// 进程 manifest 为 PerMonitorV2（每监视器 DPI 感知 v2），GetSystemMetrics 不做
/// 96-DPI 虚拟化：SM_CXSCREEN/SM_CYSCREEN 以主屏 DPI 给出主屏边界，即物理像素；
/// DPI-unaware 进程拿到的才是缩放到 96 DPI 的"逻辑"值。
/// 本机 2026-12-09 实测：CX=1920 CY=1080 CMONITORS=1 GetDpiForSystem()=96（100% 缩放，
/// 物理=逻辑，两种口径同值；但代码路径本身是物理口径）。
/// 如确需逻辑像素，可改用 <c>GetSystemMetricsForDpi(SM_CXSCREEN, 96)</c>；
/// 如需任意 DPI 上下文都拿到物理像素，可用 <c>EnumDisplayMonitors</c> + <c>GetMonitorInfo</c>
/// （同样依赖 DPI 感知上下文），或 <c>CreateDC("DISPLAY")</c> + <c>GetDeviceCaps(DESKTOPHORZRES)</c>。
/// 多显示器逐台物理边界同样走 EnumDisplayMonitors；本类只要主屏（对齐旧
/// <c>Screen.AllScreens[0].Bounds</c> 语义）与显示器总数。
/// </remarks>
public static class NativeDisplay
{
    private const int SM_CXSCREEN = 0;    // 主屏宽（像素）
    private const int SM_CYSCREEN = 1;    // 主屏高（像素）
    private const int SM_CMONITORS = 80;  // 逻辑显示器数量

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    /// <summary>
    /// 主屏分辨率（物理像素，见类注释）。任何失败返回 (0, 0)，绝不抛出。
    /// </summary>
    public static (int Width, int Height) GetPrimaryScreenSize()
    {
        try
        {
            return (GetSystemMetrics(SM_CXSCREEN), GetSystemMetrics(SM_CYSCREEN));
        }
        catch
        {
            return (0, 0);
        }
    }

    /// <summary>显示器数量（&gt;=1）。任何失败返回 0，绝不抛出。</summary>
    public static int GetMonitorCount()
    {
        try
        {
            return GetSystemMetrics(SM_CMONITORS);
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// 系统 DPI（96 = 100% 缩放），仅用于诊断/证据输出。
    /// Win10 1607+ 可用；失败（旧系统/P/Invoke 异常）返回 0，绝不抛出。
    /// </summary>
    public static int GetSystemDpi()
    {
        try
        {
            return (int)GetDpiForSystem();
        }
        catch
        {
            return 0;
        }
    }
}
