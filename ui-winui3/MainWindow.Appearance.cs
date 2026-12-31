using System;
using System.IO;
using System.Runtime.InteropServices;
using GenshinMulti.App.Services;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WinRT.Interop;

namespace GenshinMulti.App;

public sealed partial class MainWindow
{
    // 窗口几何常量（DIP 单位；换物理像素：px = dip × dpi / 96）。
    // 2026-12-09 可移植性修复：此前这些值被当成物理像素硬用，在「1024x768 可用区 + 150% 缩放」
    // 的远程/虚拟会话里窗口直接超出屏幕，且最小尺寸比工作区还大（用户永远调不小）。
    // 现在只作为「期望值」参与动态计算，实际最小/默认尺寸随工作区与 DPI 自适应。
    private const int MinWidth = 1080;
    private const int MinHeight = 720;
    private const int DefaultWidth = 1280;
    private const int DefaultHeight = 820;

    // 窗口几何自证日志（logs\window-geometry.log）：启动一行，之后尺寸变化按需补一行
    private string _geoBase = "";
    private IntPtr _geoHwnd;
    private SizeInt32 _geoLastLogged;
    private DateTime _geoLastLogTime = DateTime.MinValue;
    private Windows.UI.ViewManagement.UISettings? _uiSettings;
    private int _activeThemeMode;

    // ── 背景三级回退（SETUP-NOTES §5，本机 Win10 19045 落在 Acrylic 一级） ──
    // 2026-12-09 实测教训：DesktopAcrylicController.IsSupported()==True 不等于「真有质感」——
    // GameViewer/Virtual Display/MuMu 等虚拟显示适配器接管显示时 DWM 不做模糊合成，
    // Acrylic 只画不透明纯色兜底（实测 #2C2C2C 平灰，纯色死板，用户观感「变难看」）。
    // 所以「生效」判定 = IsSupported() 且模糊合成大概率可用，否则退化为 XAML 渐变（绝不纯色）。
    private void ApplyBackdrop()
    {
        var blurLikely = BackdropRendersTexture();
        if (blurLikely && MicaController.IsSupported())
        {
            SystemBackdrop = new MicaBackdrop();
            ClearFallbackBackground();
            return;
        }
        if (blurLikely && DesktopAcrylicController.IsSupported())
        {
            SystemBackdrop = new DesktopAcrylicBackdrop();
            ClearFallbackBackground();
            return;
        }
        // 兜底/退化：关闭 SystemBackdrop 并显示活绑定的 ThemeResource 背景回退层
        SystemBackdrop = null;
        WindowFallbackLayer.Visibility = Visibility.Visible;
    }

    private void InitThemeWatcher()
    {
        try { _activeThemeMode = Automation.Load(App.ProjectRoot).Theme; }
        catch { _activeThemeMode = 0; }
        try
        {
            _uiSettings = new Windows.UI.ViewManagement.UISettings();
            _uiSettings.ColorValuesChanged += OnSystemColorValuesChanged;
            this.Closed += (_, _) =>
            {
                if (_uiSettings is { } s)
                {
                    s.ColorValuesChanged -= OnSystemColorValuesChanged;
                    _uiSettings = null;
                }
            };
        }
        catch (Exception ex)
        {
            App.CrashLog("主题监听初始化", ex);
        }
    }

    private void OnSystemColorValuesChanged(Windows.UI.ViewManagement.UISettings sender, object args)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_activeThemeMode == 2)
                ApplyThemeNow(2);
        });
    }

    internal void ApplyThemeNow(int themeMode)
    {
        _activeThemeMode = themeMode;
        App.SetPalette(themeMode);
        RootGrid.RequestedTheme = App.Light ? ElementTheme.Light : ElementTheme.Dark;
        ApplyBackdrop();
        ApplyTitleBarButtonColors();
        rail?.RefreshThemeVisuals();
        if (RailHost.Visibility == Visibility.Visible && rail != null)
            RefreshRailStatus(rail);
    }

    /// <summary>
    /// Acrylic/Mica 是否真会渲染出模糊质感，而不是不透明纯色兜底。
    /// 任一「已知会退化」条件命中就返回 false（宁可保底渐变，也不出现纯色平灰）：
    /// 1) 系统「透明效果」关闭（HKCU ... Themes\Personalize\EnableTransparency=0）；
    /// 2) 远程桌面会话（DWM 不合成模糊）；
    /// 3) 装有虚拟显示适配器（GameViewer / Virtual Display / MuMu / Spacedesk / Parsec），
    ///    2026-12-09 本机实测此环境下 Acrylic 渲染为 #2C2C2C 不透明平灰。
    /// </summary>
    private static bool BackdropRendersTexture()
    {
        try
        {
            using (var personalize = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                       @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
            {
                if (personalize?.GetValue("EnableTransparency") is int transparency && transparency == 0)
                    return false;
            }

            if (GetSystemMetrics(SmRemoteSession) != 0) return false;

            using (var videoClass = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                       @"System\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
            {
                if (videoClass is not null)
                {
                    foreach (var sub in videoClass.GetSubKeyNames())
                    {
                        var desc = videoClass.OpenSubKey(sub)?.GetValue("DriverDesc") as string;
                        if (desc is null) continue;
                        if (desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                            desc.Contains("GameViewer", StringComparison.OrdinalIgnoreCase) ||
                            desc.Contains("MuMu", StringComparison.OrdinalIgnoreCase) ||
                            desc.Contains("Spacedesk", StringComparison.OrdinalIgnoreCase) ||
                            desc.Contains("Parsec", StringComparison.OrdinalIgnoreCase))
                            return false;
                    }
                }
            }
        }
        catch
        {
            // 探测失败按「不生效」处理：保底渐变，绝不把纯色平灰交给用户
            return false;
        }
        return true;
    }

    private const int SmRemoteSession = 0x1000;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    /// <summary>SystemBackdrop 生效时清掉 XAML 渐变，让 Mica/Acrylic 透出来。</summary>
    private void ClearFallbackBackground() => WindowFallbackLayer.Visibility = Visibility.Collapsed;

    // ── 自定义标题栏 ────────────────────────────────────────────────────
    private void ApplyCustomTitleBar()
    {
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        try
        {
            // AppWindow 级也置位（与 Window.ExtendsContentIntoTitleBar 等价，双保险）
            AppWindow.TitleBar.ExtendsContentIntoTitleBar = true;
            // Win10 只支持 Standard（Tall 在 Win10 会抛异常，绝不能设）
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
        }
        catch
        {
            // 纯外观增强，Win10 个别属性可能不支持：静默兜底，不影响功能、不写 crash.log
        }

        ApplyTitleBarMetrics();       // RightInset 窗口创建初期可能还是 0，下面会再算
        ApplyTitleBarButtonColors();  // 系统按钮与 Acrylic 深色背景协调

        // 系统按钮占位（LeftInset/RightInset）在首次布局/激活后才稳定：尺寸变化与激活时重算
        AppWindow.Changed += (sender, args) =>
        {
            if (args.DidSizeChange || args.DidVisibilityChange) ApplyTitleBarMetrics();
        };
        Activated += (_, _) => DispatcherQueue.TryEnqueue(ApplyTitleBarMetrics);
    }

    /// <summary>
    /// 按系统按钮占位（LeftInset/RightInset，含系统按钮宽度）让开标题栏内容：
    /// 胶囊靠 Padding 停在「最小化/最大化/关闭」左侧，不再被压住。
    /// 标题栏高度与 tb.Height 对齐（不足 48 用 48），RowDefinition 同步，避免内容与按钮错层。
    /// </summary>
    private void ApplyTitleBarMetrics()
    {
        try
        {
            var tb = AppWindow.TitleBar;
            // 16 是内容边距；Left/RightInset 已含系统按钮宽度 + 边框（Win10 左侧通常为 0）
            AppTitleBar.Padding = new Thickness(tb.LeftInset + 16, 0, tb.RightInset + 16, 0);

            var h = Math.Max(48d, tb.Height);
            if (!double.IsNaN(h) && h > 0)
            {
                AppTitleBar.Height = h;
                TitleRow.Height = new GridLength(h);
            }
        }
        catch
        {
            // 静默兜底（纯布局增强，失败不影响功能、不写 crash.log）
        }
    }

    /// <summary>
    /// 系统按钮配色：透明底 + 浅色前景，与深色 Acrylic/Mica 背景协调。
    /// 逐项 try/catch：Win10 个别属性可能抛 NotSupportedException/ArgumentException，失败不崩。
    /// </summary>
    private void ApplyTitleBarButtonColors()
    {
        var bg = Microsoft.UI.Colors.Transparent;
        var fg = App.Light
            ? Windows.UI.Color.FromArgb(255, 24, 34, 48)
            : Windows.UI.Color.FromArgb(255, 230, 235, 245);
        var inactiveFg = App.Light
            ? Windows.UI.Color.FromArgb(160, 24, 34, 48)
            : Windows.UI.Color.FromArgb(160, 230, 235, 245);
        var hoverBg = App.Light
            ? Windows.UI.Color.FromArgb(20, 0, 0, 0)
            : Windows.UI.Color.FromArgb(28, 255, 255, 255);
        var pressedBg = App.Light
            ? Windows.UI.Color.FromArgb(36, 0, 0, 0)
            : Windows.UI.Color.FromArgb(42, 255, 255, 255);
        TryTitleBar(() => AppWindow.TitleBar.ButtonBackgroundColor = bg);
        TryTitleBar(() => AppWindow.TitleBar.ButtonInactiveBackgroundColor = bg);
        TryTitleBar(() => AppWindow.TitleBar.ButtonHoverBackgroundColor = hoverBg);
        TryTitleBar(() => AppWindow.TitleBar.ButtonPressedBackgroundColor = pressedBg);
        TryTitleBar(() => AppWindow.TitleBar.ButtonForegroundColor = fg);
        TryTitleBar(() => AppWindow.TitleBar.ButtonInactiveForegroundColor = inactiveFg);
        TryTitleBar(() => AppWindow.TitleBar.ButtonHoverForegroundColor = fg);
        TryTitleBar(() => AppWindow.TitleBar.ButtonPressedForegroundColor = fg);
    }

    /// <summary>单个标题栏外观属性的兜底（静默：纯外观、Win10 兼容性差异，不写 crash.log）。</summary>
    private static void TryTitleBar(Action set)
    {
        try { set(); } catch { /* 旧系统个别属性不支持，忽略 */ }
    }

    // ── 窗口几何：按可用工作区自适应 + DPI 感知、居中、动态最小尺寸 ─────────
    // 算式（全部先按 DIP 计算，再乘 scale=dpi/96 换回物理像素给 AppWindow）：
    //   minDipW  = min(1080, max(720, waDipW-16))，再钳到 ≤ waDipW   （绝不越过工作区）
    //   minDipH  = min(720,  max(560, waDipH-16))，再钳到 ≤ waDipH
    //   targetW  = min(1280, max(minDipW, waDipW-24))，再钳到 ≤ waDipW （留 24 DIP 余量）
    //   targetH  = min(820,  max(minDipH, waDipH-24))，再钳到 ≤ waDipH
    //   居中后 X ∈ [wa.X+8, wa.X+wa.W-8-W]（放不下 8 边距时贴边），同理 Y。
    // 工作区极端小时（连 720x560 DIP 都放不下）min 已被钳到工作区大小，目标即工作区本身。
    private void ApplyWindowGeometry()
    {
        _geoHwnd = WindowNative.GetWindowHandle(this);
        uint dpi = GetDpiForWindowSafe(_geoHwnd);
        double scale = dpi / 96.0;

        int waX = 0, waY = 0, waPxW = 1920, waPxH = 1080;
        try
        {
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            var wa = area.WorkArea;
            waX = wa.X; waY = wa.Y; waPxW = wa.Width; waPxH = wa.Height;
        }
        catch (Exception ex)
        {
            App.CrashLog("取显示器工作区失败（用 1920x1080 兜底，不致命）", ex);
        }

        double waDipW = waPxW * 96.0 / dpi;
        double waDipH = waPxH * 96.0 / dpi;

        // 动态最小尺寸（DIP）：工作区够大仍是 1080x720；工作区小就跟着退，
        // 且绝不允许最小尺寸超过可用工作区（否则钳制会把窗口拉出屏幕）。
        double minDipW = Math.Min(MinWidth, Math.Max(720, waDipW - 16));
        double minDipH = Math.Min(MinHeight, Math.Max(560, waDipH - 16));
        minDipW = Math.Min(minDipW, waDipW);
        minDipH = Math.Min(minDipH, waDipH);

        // 目标尺寸（DIP）：默认 1280x820，但留 24 DIP 余量且不小于动态最小尺寸
        double targetDipW = Math.Min(DefaultWidth, Math.Max(minDipW, waDipW - 24));
        double targetDipH = Math.Min(DefaultHeight, Math.Max(minDipH, waDipH - 24));
        targetDipW = Math.Min(targetDipW, waDipW);
        targetDipH = Math.Min(targetDipH, waDipH);

        int targetPxW = (int)Math.Round(targetDipW * scale);
        int targetPxH = (int)Math.Round(targetDipH * scale);
        int minPxW = (int)Math.Round(minDipW * scale);
        int minPxH = (int)Math.Round(minDipH * scale);

        AppWindow.Resize(new SizeInt32(targetPxW, targetPxH));

        try
        {
            // 居中（物理像素对齐）：X >= wa.X+8 且 X+W <= wa.X+wa.W-8，Y 同理；放不下就贴边
            int x = CenterInWorkArea(waX, waPxW, targetPxW);
            int y = CenterInWorkArea(waY, waPxH, targetPxH);
            AppWindow.Move(new PointInt32(x, y));
        }
        catch (Exception ex)
        {
            App.CrashLog("窗口居中失败（不致命）", ex);
        }

        _geoBase = FormattableString.Invariant($"pid={Environment.ProcessId} dpi={dpi} scale={scale:0.###} waPx=({waX},{waY}) {waPxW}x{waPxH} waDip={waDipW:0.#}x{waDipH:0.#} minDip={minDipW:0.#}x{minDipH:0.#} targetDip={targetDipW:0.#}x{targetDipH:0.#} minPx={minPxW}x{minPxH} targetPx={targetPxW}x{targetPxH}");
        _geoLastLogged = AppWindow.Size;
        AppendGeometryLog("[startup]", _geoLastLogged);

        AppWindow.Changed += (sender, args) =>
        {
            if (!args.DidSizeChange) return;

            // 最大化时不干预（否则与最大化互相打架）
            if (sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized })
            {
                LogGeometrySizeChange(sender.Size);
                return;
            }

            // 只在「用户正在拖拽/键盘缩放」时按动态最小尺寸回弹；
            // 程序化 / 外部 SetWindowPos 不拦：验证脚本与自动化才能把窗口设到任意可用小尺寸，
            // 也不会再出现「钳制把窗口强行拉出屏幕」的可移植性缺陷。
            if (!IsUserSizingWindow())
            {
                LogGeometrySizeChange(sender.Size);
                return;
            }

            var s = sender.Size;
            if (s.Width < minPxW || s.Height < minPxH)
                sender.Resize(new SizeInt32(Math.Max(s.Width, minPxW), Math.Max(s.Height, minPxH)));
        };
    }

    /// <summary>居中并夹在工作区内：返回 ≥ waPos+8 且 ≤ waPos+waSize-8-size 的坐标（放不下就贴边）。</summary>
    private static int CenterInWorkArea(int waPos, int waSize, int size)
    {
        int min = waPos + 8;
        int max = waPos + waSize - 8 - size;
        if (max < min) return waPos;
        return Math.Clamp(waPos + (waSize - size) / 2, min, max);
    }

    /// <summary>GetDpiForWindow（Win10 1607+）；失败按 96（100%）处理，绝不抛。</summary>
    private static uint GetDpiForWindowSafe(IntPtr hwnd)
    {
        try
        {
            uint dpi = GetDpiForWindow(hwnd);
            return dpi == 0 ? 96u : dpi;
        }
        catch
        {
            return 96u;
        }
    }

    /// <summary>
    /// 当前是否处于「用户调整窗口大小」循环（拖边框 / Alt+Space→大小）。
    /// GUI_INMENUMODE 组的 GUI_INMOVESIZE=0x2：线程在移动/缩放循环中；再以左键按住兜底。
    /// </summary>
    private static bool IsUserSizingWindow()
    {
        var info = new GuiThreadInfo { cbSize = Marshal.SizeOf<GuiThreadInfo>() };
        if (GetGUIThreadInfo(0, ref info) && (info.flags & 0x2) != 0) return true;
        return (GetAsyncKeyState(0x01) & 0x8000) != 0;
    }

    /// <summary>尺寸变化补记几何日志（同尺寸去重 + 250ms 节流，拖拽过程不会刷屏）。</summary>
    private void LogGeometrySizeChange(SizeInt32 s)
    {
        if (s.Width == _geoLastLogged.Width && s.Height == _geoLastLogged.Height) return;
        if ((DateTime.Now - _geoLastLogTime).TotalMilliseconds < 250) return;
        _geoLastLogged = s;
        AppendGeometryLog("[size-change]", s);
    }

    /// <summary>追加一行几何自证日志（logs\window-geometry.log）；写失败静默，绝不影响窗口。</summary>
    private void AppendGeometryLog(string tag, SizeInt32 size)
    {
        try
        {
            string rectText = "?";
            if (_geoHwnd != IntPtr.Zero && GetWindowRect(_geoHwnd, out var rect))
                rectText = $"{rect.Right - rect.Left}x{rect.Bottom - rect.Top}";
            var line = FormattableString.Invariant($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {tag} {_geoBase} finalPx={size.Width}x{size.Height} rectPx={rectText}");
            var dir = Path.Combine(App.ProjectRoot, "logs");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "window-geometry.log"), line + Environment.NewLine);
        }
        catch
        {
            // 日志失败不影响功能（自证日志，非业务日志）
        }
    }

    // ── Win32（DPI / 缩放循环探测 / 窗口矩形，全部 user32） ─────────────────
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int cbSize;
        public int flags;
        public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
        public NativeRect rcCaret;
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GuiThreadInfo pgui);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);
}
