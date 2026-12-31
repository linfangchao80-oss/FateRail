<#
.SYNOPSIS
    星穹铁道「启动 → 自动点掉登录页/公告/大门页 → InWorld 判定」模块
    （结构照搬 C:\Program Files\GenshinMulti\lib\GenshinClick.psm1，像素判据按星铁实测重定）。

.DESCRIPTION
    实测结论（2026-12-11，本机标定，1920x1080 全屏）：
      - 星铁以管理员权限运行（进程 token 实测 elevated），普通权限进程的
        SetCursorPos/mouse_event 会被 UIPI 拦截 → 点击必须提权（Assert-Elevated）。
      - 星铁 UI 与原神差异（实测截图标定，见 lib\StarRailClick.psm1 判据注释）：
          * UID 文字在**左下**（x40..155, y1047..1058），是**灰白色**（实测最高 RGB≈207），
            原神的「右下 + 纯白 >=230」判据在星铁上恒为 0，绝不能照抄；
          * 小地图在左上（圆盘 x≈45..235, y≈55..240）；
          * 登录页是「miHoYo 账号选择弹窗」：白卡片 + 账号下拉框 + 橙色「进入游戏」按钮
            （按钮实测矩形 x687..1237, y595..657，中心 (960,626)）+「登录其他账号」链接；
          * 大门/加载画面族（列车飞行）与加载页**像素上不可分**（实测 doorContrast≈0，
            原神的「中央暗门」结构在星铁不存在），归入 Loading 兜底 + 兜底点击；
          * 左下版本串「CNPRODWin4.7.0_...」与 UID 文字同带，必须用「右延伸带」排除。

    新写三样（范本 GenshinClick.psm1 没有，需求硬性要求）：
      ① 「连续 2 次采样确认」：InWorld 需同一充分条件判据连续 N 次（默认 2）采样命中；
      ② 「16:9 且 >=1920x1080」必要条件：Test-StarRailClientGeometry，不满足即不算 InWorld；
      ③ 超时默认 180 秒（可配 -TimeoutSeconds），范本是 300 秒。

.NOTES
    点击必须以管理员权限运行（模块入口检查，非管理员直接抛错；测试可用 -StageProbe 等钩子离线跑）。
    绝不输入任何账号密码（LoginForm 识别到立即失败）；绝不写注册表（只读 App_LastUserID_*）。
#>

Set-StrictMode -Version Latest

# LoginForm / 弹窗失败取证状态（模块私有，不导出）。
#   DiagSaved            —— 每轮 Start-StarRailAutoEnter 运行最多写一张诊断图（True 后不再写）
#   LastDiagPath         —— 最近一张诊断图路径，供 Start-StarRailAutoEnter 记入 Trace
#   DiagDirectory        —— 诊断图目录覆盖（仅测试用；为空时默认 <工程根>\logs\login-diagnostics）
#   LastStageMetrics     —— 最近一次 Get-StarRailLoginStage 的判据数值（供 Trace/取证回显）
$script:DiagSaved = $false
$script:LastDiagPath = $null
$script:DiagDirectory = $null
$script:LastStageMetrics = $null

#region ── 常量：实测坐标（1920x1080 基准，客户区原点 0,0）────────────────
# 标定依据：logs\calibration\cal-20261211-090525-003.png（账号选择弹窗）等真实截图。
$script:DefaultCoords = [ordered]@{
    # 登录页（账号选择弹窗）「进入游戏」按钮：实测矩形 x687..1237 / y595..657
    AccountPageEnterGame = @{ X = 960; Y = 626 }
    # 大门页「点击进入」提示文字：实测（calibration\state-after-t12.png）文字带
    # x900..1020 / y1005..1035，点击中心 (960,1018) 实测可进游戏（点后进入加载页）
    GatePageEnter        = @{ X = 960; Y = 1018 }
    # 大门页中央（第二个兜底点位，点空白无害）
    GatePageDoor         = @{ X = 960; Y = 480 }
}
# 弹窗右上角关闭 X 的 bbox 相对偏移（实测账号弹窗 bbox=(630,328)-(1290,752)，X 在 (1262,360)）
$script:PanelCloseOffset = @{ DX = -28; DY = 32 }
#endregion

#region ── Win32 ─────────────────────────────────────────────────────────
if (-not ('StarRailClick.Native' -as [type])) {
    Add-Type @"
using System;
using System.Runtime.InteropServices;

namespace StarRailClick {
    public class Native {
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetCursorPos(int x, int y);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool GetCursorPos(out POINT p);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern void mouse_event(uint dwFlags, int dx, int dy, uint dwData, UIntPtr dwExtraInfo);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        public static extern bool SwitchToThisWindow(IntPtr hWnd, bool fAltTab);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, ref IntPtr lpdwProcessId);

        [DllImport("user32.dll")]
        public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        public static extern IntPtr SetActiveWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool GetClientRect(IntPtr hWnd, out RECT r);

        [DllImport("user32.dll")]
        public static extern bool ClientToScreen(IntPtr hWnd, ref POINT p);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetConsoleWindow();

        public const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        public const uint MOUSEEVENTF_LEFTUP   = 0x0004;

        public struct POINT { public int X; public int Y; }
        public struct RECT  { public int Left, Top, Right, Bottom; }

        /// <summary>单击：移动光标 → 按下 → 抬起</summary>
        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT point);
        public static bool VisibleCenter(IntPtr expected,int x,int y) {
            return GetForegroundWindow()==expected && WindowFromPoint(new POINT{X=x,Y=y})==expected;
        }
        public static bool Click(int x, int y, IntPtr expected) {
            if (expected==IntPtr.Zero || GetForegroundWindow()!=expected || !SetCursorPos(x,y)) return false;
            System.Threading.Thread.Sleep(250);
            if (!GetCursorPos(out var point) || point.X!=x || point.Y!=y || WindowFromPoint(point)!=expected || GetForegroundWindow()!=expected) return false;
            mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
            System.Threading.Thread.Sleep(150);
            mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
            return true;
        }

        /// <summary>只移动不改键，用于验证权限是否足够</summary>
        public static bool CanMoveCursor() {
            POINT before; GetCursorPos(out before);
            bool ok = SetCursorPos(before.X + 1, before.Y);
            System.Threading.Thread.Sleep(30);
            SetCursorPos(before.X, before.Y);
            return ok;
        }
    }
}
"@ -ErrorAction SilentlyContinue
}
#endregion

#region ── 权限与状态检查 ─────────────────────────────────────────────────

function Test-IsElevated {
    <#
    .SYNOPSIS
        当前进程是否为管理员权限。
    #>
    [CmdletBinding()]
    [OutputType([bool])]
    param()
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    $pr = New-Object Security.Principal.WindowsPrincipal($id)
    return $pr.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Assert-Elevated {
    <#
    .SYNOPSIS
        非管理员则抛错（点击提权运行的星铁必须提权，否则被 UIPI 拦）。
    #>
    [CmdletBinding()]
    param()
    if (-not (Test-IsElevated)) {
        throw @"
需要管理员权限。崩坏：星穹铁道以管理员权限运行（实测进程 token elevated），
普通权限进程的模拟输入会被 UIPI 拦截（症状：SetCursorPos 返回 False、光标不动）。

提权方式见 Invoke-ElevatedSelf，或手动以管理员身份运行 pwsh。
"@
    }
}

function Get-StarRailWindow {
    <#
    .SYNOPSIS
        取星铁主窗口句柄与客户区信息（进程名 StarRail；全库无窗口类名常量，不查类名）。
    .OUTPUTS
        PSCustomObject{ Handle; ProcessId; ClientWidth; ClientHeight; OriginX; OriginY; IsForeground }
        或 $null（游戏未运行）。
    #>
    [CmdletBinding()]
    param()

    $proc = Get-Process -Name StarRail -ErrorAction SilentlyContinue |
        Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
    if (-not $proc) { return $null }

    $h = $proc.MainWindowHandle
    $rc = New-Object StarRailClick.Native+RECT
    [void][StarRailClick.Native]::GetClientRect($h, [ref]$rc)
    $pt = New-Object StarRailClick.Native+POINT
    [void][StarRailClick.Native]::ClientToScreen($h, [ref]$pt)

    return [pscustomobject]@{
        Handle        = $h
        ProcessId     = $proc.Id
        ClientWidth   = $rc.Right - $rc.Left
        ClientHeight  = $rc.Bottom - $rc.Top
        OriginX       = $pt.X
        OriginY       = $pt.Y
        IsForeground  = ([StarRailClick.Native]::GetForegroundWindow() -eq $h)
        IsWindowVisible = ([StarRailClick.Native]::IsWindowVisible($h))
    }
}

function Set-StarRailForeground {
    <#
    .SYNOPSIS
        把星铁窗口切到前台（带重试与 AttachThreadInput 强制切换）。返回是否成功成为前台窗口。

    .DESCRIPTION
        rumi 2026-11-29 原神实测教训（范本注释原样保留）：原先只调一次 SetForegroundWindow，
        游戏刚启动、窗口尚未完全初始化时会失败并立刻返回 false，导致调用方「跳过本轮点击」
        空转数分钟。实测 A 账号因此白等了 221 秒。

        改为：
          1. 多轮重试（默认 8 轮，每轮 400ms）
          2. 每轮用 AttachThreadInput 把当前线程输入队列附加到前台线程，
             这是绕过 Windows「前台窗口锁定」最可靠的手段
          3. 配合 ShowWindow / BringWindowToTop / SwitchToThisWindow
          4. 切换后校验，成功即返回

    .PARAMETER MaxAttempts
        最大尝试轮数（默认 8）。

    .PARAMETER DelayMs
        每轮间隔毫秒（默认 400）。

    .OUTPUTS
        [bool] 是否成功成为前台窗口。
    #>
    [CmdletBinding()]
    [OutputType([bool])]
    param(
        [int] $MaxAttempts = 8,
        [int] $DelayMs = 400
    )

    $w = Get-StarRailWindow
    if (-not $w) { throw '星铁未运行，无法切前台。' }
    $h = $w.Handle

    # 已经在前台就不用折腾
    if ([StarRailClick.Native]::GetForegroundWindow() -eq $h) { return $true }

    for ($attempt = 1; $attempt -le $MaxAttempts; $attempt++) {
        # 每一步独立容错（AttachThreadInput 失败不妨碍后续 SetForegroundWindow 生效）。
        try {
            $fg = [StarRailClick.Native]::GetForegroundWindow()
            $fgPid = [IntPtr]::Zero
            $fgThread = [StarRailClick.Native]::GetWindowThreadProcessId($fg, [ref]$fgPid)
            $myThread = [StarRailClick.Native]::GetCurrentThreadId()
            if ($fgThread -ne 0 -and $fgThread -ne $myThread) {
                # 附加失败也要继续，不 return
                [void][StarRailClick.Native]::AttachThreadInput($myThread, $fgThread, $true)
            }
        }
        catch { Write-Verbose "AttachThreadInput 失败（可忽略）：$($_.Exception.Message)" }

        # 用 SW_RESTORE(9)，明确不用 SW_MAXIMIZE(3)：游戏本就是 1920x1080 全屏，
        # 最大化反而可能打乱窗口状态（范本实测 SW_RESTORE 能成功切前台）。
        try { [void][StarRailClick.Native]::ShowWindow($h, 9) } catch { }   # SW_RESTORE
        try { [void][StarRailClick.Native]::BringWindowToTop($h) } catch { }
        try { [void][StarRailClick.Native]::SwitchToThisWindow($h, $true) } catch { }
        try { [void][StarRailClick.Native]::SetForegroundWindow($h) } catch { }
        try { [void][StarRailClick.Native]::SetActiveWindow($h) } catch { }

        Start-Sleep -Milliseconds $DelayMs

        try {
            $fg2 = [StarRailClick.Native]::GetForegroundWindow()
            $fgPid2 = [IntPtr]::Zero
            $fgThread2 = [StarRailClick.Native]::GetWindowThreadProcessId($fg2, [ref]$fgPid2)
            $myThread2 = [StarRailClick.Native]::GetCurrentThreadId()
            if ($fgThread2 -ne 0 -and $fgThread2 -ne $myThread2) {
                [void][StarRailClick.Native]::AttachThreadInput($myThread2, $fgThread2, $false)
            }
        }
        catch { }

        if ([StarRailClick.Native]::GetForegroundWindow() -eq $h) {
            Write-Verbose "第 $attempt 轮切换到前台成功"
            return $true
        }
    }

    Write-Verbose "$MaxAttempts 轮均未能把游戏切到前台"
    return $false
}
#endregion

#region ── 点击动作 ───────────────────────────────────────────────────────

function Invoke-StarRailClick {
    <#
    .SYNOPSIS
        在客户区指定坐标点击（自动换算成屏幕坐标）。

    .PARAMETER X
        客户区 X（1920x1080 基准）。

    .PARAMETER Y
        客户区 Y（1920x1080 基准）。

    .PARAMETER ScaleWithClient
        客户区不是 1920x1080 时，按比例缩放坐标（默认开）。

    .PARAMETER EnsureForeground
        点击前先把游戏切到前台（默认开）。游戏不在前台时点击无效。
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][int] $X,
        [Parameter(Mandatory)][int] $Y,
        [switch] $ScaleWithClient,
        [switch] $EnsureForeground
    )

    Assert-Elevated
    $w = Get-StarRailWindow
    if (-not $w) { throw '星铁未运行。' }

    if ($EnsureForeground -or -not $w.IsForeground) {
        # 切前台失败则跳过点击。
        $ok = $false
        try { $ok = Set-StarRailForeground -MaxAttempts 6 -DelayMs 400 }
        catch { Write-Verbose "切前台异常：$($_.Exception.Message)" }
        if (-not $ok) {
            Write-Warning '未能切到游戏前台，跳过点击'; return
        }
        $w = Get-StarRailWindow
        if (-not $w) { throw '星铁窗口在切换过程中消失。' }
    }

    $sx = $X; $sy = $Y
    if ($ScaleWithClient -and $w.ClientWidth -gt 0 -and $w.ClientHeight -gt 0 -and
        ($w.ClientWidth -ne 1920 -or $w.ClientHeight -ne 1080)) {
        $sx = [int]($X * $w.ClientWidth  / 1920.0)
        $sy = [int]($Y * $w.ClientHeight / 1080.0)
        Write-Verbose "按客户区缩放：($X,$Y) -> ($sx,$sy)  客户区=$($w.ClientWidth)x$($w.ClientHeight)"
    }

    $screenX = $w.OriginX + $sx
    $screenY = $w.OriginY + $sy
    Write-Verbose "点击：客户区($sx,$sy) -> 屏幕($screenX,$screenY)"

    $live = Get-StarRailWindow
    # In an automatic run these two parameters are inherited from Start-StarRailAutoEnter.
    $expected=Get-Variable -Name OwnerId -ValueOnly -ErrorAction SilentlyContinue
    if ($expected) {
        if (!$live -or $live.ProcessId -ne $expected) { throw "游戏窗口归属已变化" }
        $launch=[Diagnostics.Process]::GetProcessById($expected)
        try {
            if($launch.StartTime.ToUniversalTime().Ticks -ne $OwnerTicks){throw "游戏启动时间不匹配"}
        } finally {$launch.Dispose()}
    }
    if (!$live -or !$live.IsForeground -or $live.Handle -ne $w.Handle -or $live.ProcessId -ne $w.ProcessId -or
        [StarRailClick.Native]::GetForegroundWindow() -ne $w.Handle) { return }
    if (![StarRailClick.Native]::Click($screenX, $screenY, $w.Handle)) { return }
    $script:SentInput=$true
    return [pscustomobject]@{
        ClientX = $sx; ClientY = $sy
        ScreenX = $screenX; ScreenY = $screenY
    }
}

function Invoke-AccountPageEnterGame {
    <#
    .SYNOPSIS
        登录页（账号选择弹窗）点「进入游戏」按钮。实测按钮矩形 x687..1237/y595..657，中心 (960,626)。
        绝不点「登录其他账号」、绝不输入账号密码。
    #>
    [CmdletBinding()]
    param([switch] $EnsureForeground)
    Invoke-StarRailClick -X $script:DefaultCoords.AccountPageEnterGame.X `
                        -Y $script:DefaultCoords.AccountPageEnterGame.Y `
                        -ScaleWithClient -EnsureForeground:$EnsureForeground
}

function Invoke-GatePageDoor {
    <#
    .SYNOPSIS
        大门页中央。星铁大门/加载画面族像素不可分，点空白无害。
    #>
    [CmdletBinding()]
    param([switch] $EnsureForeground)
    Invoke-StarRailClick -X $script:DefaultCoords.GatePageDoor.X `
                        -Y $script:DefaultCoords.GatePageDoor.Y `
                        -ScaleWithClient -EnsureForeground:$EnsureForeground
}

function Invoke-GatePageBottom {
    <#
    .SYNOPSIS
        大门页「点击进入」提示文字处 (960,1018)（实测标定 state-after-t12.png：文字带
        x900..1020 / y1005..1035；实测点击该处后游戏进入加载页）。
    #>
    [CmdletBinding()]
    param([switch] $EnsureForeground)
    Invoke-StarRailClick -X $script:DefaultCoords.GatePageEnter.X `
                        -Y $script:DefaultCoords.GatePageEnter.Y `
                        -ScaleWithClient -EnsureForeground:$EnsureForeground
}

function Invoke-StarRailPanelClose {
    <#
    .SYNOPSIS
        点弹窗右上角关闭 X（bbox 相对定位：right+DX, top+DY；偏移来自实测账号弹窗 X=(1262,360)）。
        只点 X（关闭），绝不点弹窗内部任何输入区。

    .PARAMETER PanelBox
        PSCustomObject{ X1; Y1; X2; Y2 }（1920x1080 基准的白色面板 bbox，来自判据指标）。
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] $PanelBox,
        [switch] $EnsureForeground
    )
    $x = [int]($PanelBox.X2 + $script:PanelCloseOffset.DX)
    $y = [int]($PanelBox.Y1 + $script:PanelCloseOffset.DY)
    Invoke-StarRailClick -X $x -Y $y -ScaleWithClient -EnsureForeground:$EnsureForeground
}
#endregion

#region ── 提权重启 ───────────────────────────────────────────────────────

function Invoke-ElevatedSelf {
    <#
    .SYNOPSIS
        以管理员权限重新执行一段脚本，并把结果写到临时文件后读回。
        （本机 UAC ConsentPromptBehaviorAdmin=0，提权不弹确认框，实测可用。）

    .PARAMETER ScriptText
        要以管理员权限执行的 PowerShell 代码。

    .PARAMETER TimeoutSeconds
        等待超时（默认 120 秒）。

    .OUTPUTS
        PSCustomObject{ Success; Output; ExitCode }
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $ScriptText,
        [int] $TimeoutSeconds = 120
    )

    $stamp    = [Guid]::NewGuid().ToString('N')
    $tmpPs1   = Join-Path $env:TEMP "srsclick-$stamp.ps1"
    $tmpOut   = Join-Path $env:TEMP "srsclick-$stamp.out"

    $wrapper = @"
`$ErrorActionPreference = 'Continue'
`$out = '$tmpOut'
try {
    `$result = & {
$ScriptText
    }
    `$text = if (`$null -ne `$result) { (`$result | Out-String) } else { '' }
    `$text | Set-Content -LiteralPath `$out -Encoding utf8
} catch {
    ("ERROR: " + `$_.Exception.Message) | Set-Content -LiteralPath `$out -Encoding utf8
}
"@

    try {
        Set-Content -LiteralPath $tmpPs1 -Value $wrapper -Encoding utf8NoBOM
        $proc = Start-Process -FilePath 'pwsh' `
            -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $tmpPs1) `
            -Verb RunAs -PassThru -ErrorAction Stop
        [void]$proc.WaitForExit($TimeoutSeconds * 1000)

        Start-Sleep -Milliseconds 400
        $output = if (Test-Path -LiteralPath $tmpOut) { Get-Content -LiteralPath $tmpOut -Raw } else { '' }
        return [pscustomobject]@{
            Success  = ($output -notmatch '^ERROR:')
            Output   = $output
            ExitCode = $proc.ExitCode
        }
    }
    catch {
        return [pscustomobject]@{ Success = $false; Output = $_.Exception.Message; ExitCode = -1 }
    }
    finally {
        Remove-Item -LiteralPath $tmpPs1, $tmpOut -Force -ErrorAction SilentlyContinue
    }
}
#endregion

#region ── UID 与几何（必要条件）────────────────────────────────────────────

function Test-StarRailUidMatch {
    <#
    .SYNOPSIS
        自动登录 UID 判定（模块私有，不导出）：
        统一 Start-StarRailAutoEnter 循环 InWorld 分支与超时收尾的校验规则。

    .DESCRIPTION
        规则（两处必须一致，成功语义以此为准）：
          · TargetUid 为空        → 不校验 UID，视为通过；
          · TargetUid 非空        → 实际 UID 必须与目标完全一致；
          · 实际 UID 为空/读不到  且 TargetUid 非空 → 判不通过（UID 未知不自动放行）。
        纯字符串比较，无窗口/点击/注册表副作用；不在 Export-ModuleMember 列表（模块私有）。

    .OUTPUTS
        [bool]
    #>
    [CmdletBinding()]
    param(
        [string] $TargetUid,
        [string] $ActualUid
    )
    if ([string]::IsNullOrEmpty($TargetUid)) { return $true }
    return (-not [string]::IsNullOrEmpty($ActualUid)) -and ($ActualUid -eq $TargetUid)
}

function Test-StarRailClientGeometry {
    <#
    .SYNOPSIS
        【新写②】InWorld 必要条件 1 的几何部分：客户区必须 16:9 且 >=1920x1080。
        （范本 GenshinClick 任何分辨率都放行；需求硬性要求本条，不满足即不算 InWorld。）

    .PARAMETER Window
        Get-StarRailWindow 的返回对象（或同形状测试替身）。

    .PARAMETER AspectTolerance
        16:9 判定容差（默认 0.01，即 1.7778±0.01）。

    .OUTPUTS
        PSCustomObject{ Ok; Is16By9; IsAtLeast1080p; ClientWidth; ClientHeight; AspectRatio }
    #>
    [CmdletBinding()]
    param(
        $Window,
        [double] $AspectTolerance = 0.01
    )
    if ($null -eq $Window) {
        return [pscustomobject]@{ Ok = $false; Is16By9 = $false; IsAtLeast1080p = $false; ClientWidth = 0; ClientHeight = 0; AspectRatio = 0 }
    }
    $w = [int]$Window.ClientWidth
    $h = [int]$Window.ClientHeight
    $aspect = if ($h -gt 0) { $w / [double]$h } else { 0 }
    $is169 = [math]::Abs($aspect - (16.0 / 9.0)) -le $AspectTolerance
    $isLarge = ($w -ge 1920 -and $h -ge 1080)
    return [pscustomobject]@{
        Ok             = ($is169 -and $isLarge)
        Is16By9        = $is169
        IsAtLeast1080p = $isLarge
        ClientWidth    = $w
        ClientHeight   = $h
        AspectRatio    = [math]::Round($aspect, 4)
    }
}

function Get-StarRailLiveUidForClick {
    <#
    .SYNOPSIS
        读注册表当前 UID（内部用，避免依赖 StarRailCred 模块）。
    .DESCRIPTION
        硬约束（主脑逐行审）：星铁 UID 必须按 App_LastUserID_* 的 **REG_DWORD** 读取，
        GetValueKind() 必须是 DWord，否则抛错中止。绝不照抄原神 __LastUid___ 的二进制读法。
    #>
    [CmdletBinding()]
    param()
    try {
        $regRoot = 'HKCU:\Software\miHoYo\崩坏：星穹铁道'
        if (-not (Test-Path -LiteralPath $regRoot)) { return $null }
        $key = Get-Item -LiteralPath $regRoot
        $name = $key.GetValueNames() | Where-Object { $_ -match '^App_LastUserID_' } | Select-Object -First 1
        if ([string]::IsNullOrEmpty($name)) { return $null }
        if ($name -notmatch '^App_LastUserID_') {
            throw "UID 值名 '$name' 不匹配 ^App_LastUserID_，拒绝读取（硬约束）。"
        }
        $kindText = $key.GetValueKind($name).ToString()
        if ($kindText -ne 'DWord') {
            throw "UID 值 '$name' 的注册表类型是 $kindText，预期 DWord（REG_DWORD）。拒绝以非 DWORD 方式读取 UID（硬约束）。"
        }
        $raw = $key.GetValue($name, $null)
        if ($null -eq $raw) { return $null }
        return ([string][int64]$raw)
    }
    catch {
        Write-Verbose "读取 App_LastUserID 失败：$($_.Exception.Message)"
        return $null
    }
}
#endregion

#region ── 组合：自动进入游戏（登录页/公告/大门页 → InWorld）────────────────

function Test-StarRailFrameOwner($Before,$After,[int]$Expected,[long]$Ticks){
    if(!$Before -or !$After -or !$After.IsForeground -or !$After.IsWindowVisible -or
        $Before.Handle -ne $After.Handle -or $Before.ProcessId -ne $After.ProcessId -or
        $After.ProcessId -ne $Expected){return $false}
    try{
        $proc=[Diagnostics.Process]::GetProcessById($Expected)
        try { return $proc.StartTime.ToUniversalTime().Ticks -eq $Ticks } finally {$proc.Dispose()}
    }catch{return $false}
}
function Test-StarRailExpiryFrame([string]$Path) {
    if(!$Path -or !(Test-Path -LiteralPath $Path -PathType Leaf)){return $false}
    $p=$null
    try {
        $psi=[Diagnostics.ProcessStartInfo]::new()
        $psi.FileName=Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe'
        $psi.UseShellExecute=$false
        $psi.CreateNoWindow=$true
        foreach($arg in @('-NoProfile','-NonInteractive','-ExecutionPolicy','RemoteSigned','-File',(Join-Path $PSScriptRoot 'Read-ExpiryFrame.ps1'),'-Path',$Path)){
            $psi.ArgumentList.Add($arg)
        }
        $p=[Diagnostics.Process]::Start($psi)
        if(!$p.WaitForExit(5000)){if(!$p.HasExited){$p.Kill($false)};return $false}
        return $p.ExitCode -eq 7
    } catch {return $false} finally {if($p){$p.Dispose()}}
}

function Test-CruiseExpirySample($Window,$File,$Id,$Ticks,$Uid){
    $after=Get-StarRailWindow
    return (Test-StarRailFrameOwner $Window $after $Id $Ticks) -and
        (Test-StarRailExpiryFrame $File) -and
        (Test-StarRailFrameOwner $after (Get-StarRailWindow) $Id $Ticks) -and
        (Test-StarRailUidMatch -TargetUid $Uid -ActualUid (Get-StarRailLiveUidForClick))
}
function Start-StarRailAutoEnter {
    <#
    .SYNOPSIS
        自动完成「启动后点掉登录页/公告/大门页 → InWorld 判定」的全流程。

    .DESCRIPTION
        轮询判断当前处于哪个页面，并点击对应按钮，直到满足 InWorld（三个条件全部满足）
        或超时。注意：本函数依赖「凭据已经由 StarRailCred 恢复好」（B1），
        它只负责点掉界面与判定 InWorld，不做切号、不写注册表。

        InWorld 三个条件（缺一不可）：
          必要条件 1：StarRail 进程存在 + 窗口在前台 + 客户区 16:9 且 >=1920x1080
          必要条件 2：注册表 App_LastUserID_*（REG_DWORD）== 目标 UID
          充分条件  ：画面判据（uidText / minimap / uiFeature）任一命中，
                      且【新写①】连续 ConfirmSamples 次（默认 2）采样命中同一判据

    .PARAMETER TargetUid
        期望进入的 UID。空 = 不校验 UID（仅测试用）。

    .PARAMETER TimeoutSeconds
        【新写③】总超时（默认 180 秒，需求硬性要求；范本是 300 秒）。

    .PARAMETER IntervalSeconds
        每轮采样/点击间隔（默认 6 秒，沿用范本）。

    .PARAMETER MaxClicks
        最多点击次数（默认 20，防止无限点）。

    .PARAMETER ConfirmSamples
        【新写①】InWorld 充分条件需连续命中的采样次数（默认 2）。

    .PARAMETER WindowReadySeconds
        【新写② 补强】窗口就绪预热期（默认 20 秒）：游戏窗口出现后的前 N 秒不采信 InWorld
        确认（但登录页/大门页照常识别与点击）。依据实测（logs\calibration\boot-exp）：
        窗口创建后约 6~14 秒内「visible=true, fg=true」但屏幕上是**未绘制前的桌面残影**
        （mm=0.0439 会假命中小地图判据），t≈15s 游戏才画出第一帧。预热期把这段排除。

    .PARAMETER EvidenceDir
        可选：每轮取证截图保存目录（PNG 逐帧）。

    .PARAMETER StageProbe / ClickProbe / UidProbe / WindowProbe
        测试钩子（离线单元测试用）：分别替代 像素取景 / 点击 / 读注册表 UID / 取窗口。
        任一钩子启用时跳过提权检查（离线测试不需要点击真实游戏）。

    .OUTPUTS
        PSCustomObject{ Success; FinalUid; Stage; Clicks; ElapsedSeconds; Message; Trace;
                        InWorldConfirmed; ConfirmedJudge; InWorldSamples; GeoOk; UidOk;
                        ClientWidth; ClientHeight; IsForeground; JudgeMetrics }
    #>
    [CmdletBinding()]
    param(
        [string] $TargetUid,
        [int] $TimeoutSeconds = 180,
        [int] $IntervalSeconds = 6,
        [int] $MaxClicks = 20,
        [int] $ConfirmSamples = 2,
        [int] $WindowReadySeconds = 20,
        [string] $EvidenceDir,
        [scriptblock] $StageProbe,
        [scriptblock] $ClickProbe,
        [scriptblock] $UidProbe,
        [scriptblock] $WindowProbe,
        [int] $OwnerId=0, [long] $OwnerTicks=0
    )

    $offline = ($null -ne $StageProbe -or $null -ne $ClickProbe -or $null -ne $UidProbe -or $null -ne $WindowProbe)
    if (-not $offline) { Assert-Elevated }

    # 每轮运行重置诊断图守卫——最多写一张 LoginForm 诊断图
    $script:DiagSaved = $false
    $script:LastDiagPath = $null

    if (-not [string]::IsNullOrEmpty($EvidenceDir) -and -not (Test-Path -LiteralPath $EvidenceDir)) {
        New-Item -ItemType Directory -Path $EvidenceDir -Force | Out-Null
    }

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $clicks = 0
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    $stageLog = [System.Collections.Generic.List[string]]::new()
    $inWorldSamples = [System.Collections.Generic.List[object]]::new()

    # 「点击无效」检测：同一阶段停留过久且已点过 → 提前失败（范本教训）。
    $sameStageCount = 0
    $lastStage = ''
    $maxSameStage = [math]::Max(8, [int]($TimeoutSeconds / 30))
    # 防止任何未被识别的界面被 Loading 吞掉永远不点击（范本教训）。
    $loadingRounds = 0

    # 【新写①】连续 N 次采样命中同一充分条件判据才算 InWorld（范本是一帧即命中）
    $lastJudge = $null
    $judgeStreak = 0
    $inWorldConfirmed = $false
    $confirmedJudge = $null

    # 几何必要条件连续不达标计数（新写②）
    $badGeoRounds = 0
    # 窗口就绪预热期（新写②补强）：首见窗口的时间戳
    $windowFirstSeen = $null

    $frameIndex = 0
    while ((Get-Date) -lt $deadline) {
        $frameIndex++
        $script:SentInput=[bool]$ClickProbe

        # 取窗口（真实 or 测试替身）
        $w = if ($WindowProbe) { & $WindowProbe } else { Get-StarRailWindow }
        $geo = Test-StarRailClientGeometry -Window $w
        $wFg = if ($w) { [bool]$w.IsForeground } else { $false }
        $wVis = if ($w -and $w.PSObject.Properties['IsWindowVisible']) { [bool]$w.IsWindowVisible } else { [bool]$w }
        if ($w -and $null -eq $windowFirstSeen) { $windowFirstSeen = Get-Date }
        $windowAge = if ($windowFirstSeen) { ((Get-Date) - $windowFirstSeen).TotalSeconds } else { 0 }
        $windowReady = ($windowAge -ge $WindowReadySeconds)

        # 每轮读一次注册表 UID 并缓存（真实 or 测试替身）
        $liveUid = if ($UidProbe) { [string](& $UidProbe) } else { Get-StarRailLiveUidForClick }
        $uidOk = Test-StarRailUidMatch -TargetUid $TargetUid -ActualUid $liveUid

        # 画面取样（真实截图 + 离线判据；或测试替身）
        $savePath = $null
        if (-not [string]::IsNullOrEmpty($EvidenceDir)) {
            $savePath = Join-Path $EvidenceDir ('round-{0:d3}.png' -f $frameIndex)
            if([IO.File]::Exists($savePath)){$savePath=Join-Path $EvidenceDir "$([guid]::NewGuid()).png"}
        }
        if ($StageProbe) {
            $probeOut = & $StageProbe
            $stage = if ($probeOut -is [string]) { $probeOut } else { [string]$probeOut.Stage }
            $judgeHit = if ($probeOut -is [string]) { $null } else { [string]$probeOut.JudgeHit }
        }
        else {
            $newFrame=$savePath -and !(Test-Path -LiteralPath $savePath)
            $stage = Get-StarRailLoginStage -SaveFramePath $savePath
            if($newFrame -and $uidOk -and $stage -notin @('NoGame','ForegroundLost','InWorld') -and
                (Test-CruiseExpirySample $w $savePath $OwnerId $OwnerTicks $TargetUid)){throw 'account_login_expired'}
            if($stage -eq 'InWorld' -and !(Test-StarRailFrameOwner $w (Get-StarRailWindow) $OwnerId $OwnerTicks)){$stage='ForegroundLost'}
            $judgeHit = if ($script:LastStageMetrics) { [string]$script:LastStageMetrics.JudgeHit } else { $null }
        }

        if($stage -in @('ForegroundLost','NoGame') -or !$uidOk -or !$geo.Ok -or !$wFg -or !$wVis){
            $judgeStreak=0
            $lastJudge=$null
            if($stage -eq 'ForegroundLost'){Start-Sleep -Seconds $IntervalSeconds;continue}
        }
        $metrics = $script:LastStageMetrics
        $stageLog.Add(("{0} round={1} stage={2} judge={3} uid={4} uidOk={5} geo=({6}x{7} 16:9={8} >=1080p={9}) fg={10} vis={11} winAge={12}s ready={13} clicks={14}" -f
            (Get-Date).ToString('HH:mm:ss'), $frameIndex, $stage, $judgeHit, $liveUid, $uidOk,
            $geo.ClientWidth, $geo.ClientHeight, $geo.Is16By9, $geo.IsAtLeast1080p, $wFg, $wVis,
            [math]::Round($windowAge, 1), $windowReady, $clicks))

        # 几何必要条件（新写②）：连续 5 轮不达标且窗口已存在 → 判失败（不许静默放宽）
        if ($w -and -not $geo.Ok) {
            $badGeoRounds++
            if ($badGeoRounds -ge 5) {
                return [pscustomobject]@{
                    Success = $false; FinalUid = $liveUid; Stage = $stage; Clicks = $clicks
                    ElapsedSeconds = [math]::Round($sw.Elapsed.TotalSeconds, 1)
                    Message = "必要条件 1 不满足：客户区 $($geo.ClientWidth)x$($geo.ClientHeight) 不是 16:9 且 >=1920x1080（连续 $badGeoRounds 轮）。按失败处理。"
                    Trace = $stageLog; InWorldConfirmed = $false; ConfirmedJudge = $null
                    InWorldSamples = $inWorldSamples; GeoOk = $false; UidOk = $uidOk
                    ClientWidth = $geo.ClientWidth; ClientHeight = $geo.ClientHeight
                    IsForeground = $wFg; JudgeMetrics = $metrics
                }
            }
        }
        else { $badGeoRounds = 0 }

        # 账号密码登录页：自动流程永远不可能成功（绝不输入账号密码），立刻停止并返回原因。
        if ($stage -eq 'LoginForm') {
            $diag = $script:LastDiagPath
            $stageLog.Add("$([DateTime]::Now.ToString('HH:mm:ss')) LoginForm=像素判定(无明确过期证据) 需看图确认 诊断图=$diag")
            return [pscustomobject]@{
                Success = $false; FinalUid = $liveUid; Stage = $stage; Clicks = $clicks
                ElapsedSeconds = [math]::Round($sw.Elapsed.TotalSeconds, 1)
                Message = '识别为账号密码登录页（像素判定，无明确过期证据；需截图确认）。自动流程在此立即停止，绝不输入账号密码。' +
                          '请人工查看取证图：若确为登录页 → 在游戏里手动登录该账号并正常退出，再重新捕获凭证；' +
                          '若画面不是登录页 → 属识别误判，请保留调试图像以修正判据。'
                Trace = $stageLog; InWorldConfirmed = $false; ConfirmedJudge = $null
                InWorldSamples = $inWorldSamples; GeoOk = $geo.Ok; UidOk = $uidOk
                ClientWidth = $geo.ClientWidth; ClientHeight = $geo.ClientHeight
                IsForeground = $wFg; JudgeMetrics = $metrics
            }
        }

        if ($stage -eq 'InWorld') {
            # 【新写②补强】窗口预热期内不采信 InWorld（启动初段是桌面残影，实测会假命中小地图判据）
            if (-not $windowReady) {
                $stageLog.Add("$([DateTime]::Now.ToString('HH:mm:ss')) InWorld 命中但窗口预热期内（winAge=$([math]::Round($windowAge,1))s < ${WindowReadySeconds}s），不采信，继续观察")
                Start-Sleep -Seconds $IntervalSeconds
                continue
            }
            # 【新写①】同一充分条件判据连续 ConfirmSamples 次命中才确认
            if ($judgeHit -eq $lastJudge) { $judgeStreak++ }
            else { $lastJudge = $judgeHit; $judgeStreak = 1 }
            $inWorldSamples.Add([pscustomobject]@{
                Round = $frameIndex; Judge = $judgeHit; Streak = $judgeStreak
                UidOk = $uidOk; GeoOk = $geo.Ok; Foreground = $wFg; Visible = $wVis
                WindowAgeSeconds = [math]::Round($windowAge, 1)
                UidRatio = if ($metrics) { $metrics.UidRatio } else { $null }
                ExtRatio = if ($metrics) { $metrics.ExtRatio } else { $null }
                MmRatio = if ($metrics) { $metrics.MmRatio } else { $null }
                TeamRatio = if ($metrics) { $metrics.TeamRatio } else { $null }
                SkillRatio = if ($metrics) { $metrics.SkillRatio } else { $null }
                Frame = if ($savePath) { $savePath } else { $null }
            })

            if ($judgeStreak -ge $ConfirmSamples) {
                # 三个条件全部满足才算 InWorld（必要 1 = 进程+前台+可见+几何；必要 2 = UID）
                if ($geo.Ok -and $uidOk -and $wFg -and $wVis) {
                    $inWorldConfirmed = $true
                    $confirmedJudge = $judgeHit
                    return [pscustomobject]@{
                        Success = $true; FinalUid = $liveUid; Stage = 'InWorld'; Clicks = $clicks
                        ElapsedSeconds = [math]::Round($sw.Elapsed.TotalSeconds, 1)
                        Message = "已进入游戏世界（UID $liveUid）：判据 $judgeHit 连续 $judgeStreak 次命中；" +
                                  "客户区 $($geo.ClientWidth)x$($geo.ClientHeight) 16:9=$($geo.Is16By9) >=1080p=$($geo.IsAtLeast1080p)；前台=$wFg"
                        Trace = $stageLog; InWorldConfirmed = $true; ConfirmedJudge = $confirmedJudge
                        InWorldSamples = $inWorldSamples; GeoOk = $true; UidOk = $uidOk
                        ClientWidth = $geo.ClientWidth; ClientHeight = $geo.ClientHeight
                        IsForeground = $wFg; JudgeMetrics = $metrics
                    }
                }
                # 画面已进世界但必要条件不满足 → 不算 InWorld。UID 不符是硬失败（可能进错账号）。
                if (-not $uidOk) {
                    return [pscustomobject]@{
                        Success = $false; FinalUid = $liveUid; Stage = 'InWorld'; Clicks = $clicks
                        ElapsedSeconds = [math]::Round($sw.Elapsed.TotalSeconds, 1)
                        Message = "画面判据已命中但必要条件 2 不满足：UID=$liveUid 与目标 $TargetUid 不一致（或 UID 读取为空）。按失败处理，绝不交棒。"
                        Trace = $stageLog; InWorldConfirmed = $false; ConfirmedJudge = $null
                        InWorldSamples = $inWorldSamples; GeoOk = $geo.Ok; UidOk = $false
                        ClientWidth = $geo.ClientWidth; ClientHeight = $geo.ClientHeight
                        IsForeground = $wFg; JudgeMetrics = $metrics
                    }
                }
            }
            # 未满足确认条件：继续下一轮采样（不点击、不抢动作）
            Start-Sleep -Seconds $IntervalSeconds
            continue
        }
        else {
            # 离开 InWorld 画面 → 连续命中计数清零（新写①：相邻两次采样才计连续）
            $lastJudge = $null
            $judgeStreak = 0
        }

        if ($clicks -ge $MaxClicks) { break }

        # 窗口不存在 / 切不到前台：不可采样也不可点击，等下一轮（绝不盲点）
        if ($stage -in @('NoGame', 'ForegroundLost')) {
            Start-Sleep -Seconds $IntervalSeconds
            continue
        }

        if ($stage -eq 'Loading') {
            # 加载动画中，别乱点；连续多轮 Loading → 兜底点击底部/中央（范本教训：防止被 Loading
            # 吞掉永远不点击）。与范本差异：允许**多轮**兜底点击（受 MaxClicks 约束）——
            # 星铁大门页与加载页像素不可分、「点击进入」按钮位置未实测标定（见 README 风险），
            # 单次兜底点击万一没点中大门就会干等超时；点空白无害，故交替点两处多试几轮。
            $loadingRounds++
            if ($loadingRounds -ge 4 -and $clicks -lt $MaxClicks) {
                $loadingRounds = 0
                if ($clicks % 2 -eq 0) {
                    Write-Verbose "连续 Loading → 兜底点击「点击进入」位置"
                    if ($ClickProbe) { & $ClickProbe $script:DefaultCoords.GatePageEnter.X $script:DefaultCoords.GatePageEnter.Y }
                    else { [void](Invoke-GatePageBottom) }
                }
                else {
                    Write-Verbose '连续 Loading → 兜底点击大门中央'
                    if ($ClickProbe) { & $ClickProbe $script:DefaultCoords.GatePageDoor.X $script:DefaultCoords.GatePageDoor.Y }
                    else { [void](Invoke-GatePageDoor) }
                }
                if($script:SentInput){$clicks++}
                Start-Sleep -Seconds 3
                continue
            }
            Start-Sleep -Seconds $IntervalSeconds
            continue
        }

        # 非 Loading 阶段：重置 Loading 连续轮数
        $loadingRounds = 0

        # 同一阶段停留过久 → 判定「点击无效」，提前失败（仅对可点击的弹窗族生效；
        # Loading/大门画面族长时间停留是正常的加载，不在此列——星铁加载实测可达 30s+）
        if ($stage -eq $lastStage -and $stage -in @('AccountPage', 'UnknownDialog', 'GatePage')) {
            $sameStageCount++
            if ($sameStageCount -ge $maxSameStage -and $clicks -gt 0) {
                return [pscustomobject]@{
                    Success = $false; FinalUid = $liveUid; Stage = $stage; Clicks = $clicks
                    ElapsedSeconds = [math]::Round($sw.Elapsed.TotalSeconds, 1)
                    Message = "点击无效：连续 $sameStageCount 轮停在 $stage 且画面无变化，已点击 $clicks 次仍未进入。请检查画面（取证图见 EvidenceDir）。"
                    Trace = $stageLog; InWorldConfirmed = $false; ConfirmedJudge = $null
                    InWorldSamples = $inWorldSamples; GeoOk = $geo.Ok; UidOk = $uidOk
                    ClientWidth = $geo.ClientWidth; ClientHeight = $geo.ClientHeight
                    IsForeground = $wFg; JudgeMetrics = $metrics
                }
            }
        }
        else {
            $lastStage = $stage
            $sameStageCount = 0
        }

        # 失焦时跳过本轮，避免向其他窗口输入。
        $fgOk = $false
        if (-not $offline) {
            try { $fgOk = Set-StarRailForeground -MaxAttempts 4 -DelayMs 350 }
            catch { Write-Verbose "切前台异常：$($_.Exception.Message)" }
            if (-not $fgOk) { Start-Sleep -Seconds $IntervalSeconds; continue }
        }

        switch ($stage) {
            'AccountPage' {
                Write-Verbose '识别为账号选择弹窗 → 点「进入游戏」'
                if ($ClickProbe) { & $ClickProbe $script:DefaultCoords.AccountPageEnterGame.X $script:DefaultCoords.AccountPageEnterGame.Y }
                else { [void](Invoke-AccountPageEnterGame) }
            }
            'UnknownDialog' {
                # 未知弹窗（公告/活动弹窗族）：先 Esc 关（未进世界时安全），再点面板右上 X。
                # 只点 X / Esc，绝不点弹窗内部（可能有输入框）。
                Write-Verbose '识别为未知弹窗 → Esc 后点面板右上 X'
                if ($ClickProbe) { & $ClickProbe 0 0 } else { [void](Send-StarRailEsc) }
                Start-Sleep -Milliseconds 700
                if ($metrics -and $metrics.PanelBox) {
                    if ($ClickProbe) {
                        & $ClickProbe ([int]($metrics.PanelBox.X2 + $script:PanelCloseOffset.DX)) ([int]($metrics.PanelBox.Y1 + $script:PanelCloseOffset.DY))
                    }
                    else { [void](Invoke-StarRailPanelClose -PanelBox $metrics.PanelBox) }
                }
            }
            'GatePage' {
                # 大门页：点「点击进入」提示文字 (960,1018)（实测标定 + 实测点进）
                Write-Verbose '识别为大门页 → 点「点击进入」'
                if ($ClickProbe) { & $ClickProbe $script:DefaultCoords.GatePageEnter.X $script:DefaultCoords.GatePageEnter.Y }
                else { [void](Invoke-GatePageBottom) }
            }
            default {
                # 未识别画面族：两个位置都试（点空白无害）
                Write-Verbose "未识别页面（$stage）→ 两个位置都试"
                if ($ClickProbe) {
                    & $ClickProbe $script:DefaultCoords.GatePageEnter.X $script:DefaultCoords.GatePageEnter.Y
                    & $ClickProbe $script:DefaultCoords.GatePageDoor.X $script:DefaultCoords.GatePageDoor.Y
                }
                else {
                    [void](Invoke-GatePageBottom)
                    Start-Sleep -Milliseconds 900
                    [void](Invoke-GatePageDoor)
                }
            }
        }
        if($script:SentInput){$clicks++}

        Start-Sleep -Seconds $IntervalSeconds
    }

    # 超时收尾：再采一次 stage + uid（成功判定与循环 InWorld 分支一致——同样要求连续确认）
    $w = if ($WindowProbe) { & $WindowProbe } else { Get-StarRailWindow }
    $geo = Test-StarRailClientGeometry -Window $w
    $wFg = if ($w) { [bool]$w.IsForeground } else { $false }
    $finalUid = if ($UidProbe) { [string](& $UidProbe) } else { Get-StarRailLiveUidForClick }
    $uidOk = Test-StarRailUidMatch -TargetUid $TargetUid -ActualUid $finalUid
    if ($StageProbe) {
        $probeOut = & $StageProbe
        $finalStage = if ($probeOut -is [string]) { $probeOut } else { [string]$probeOut.Stage }
    }
    else {
        $finalPath=if($EvidenceDir){Join-Path $EvidenceDir "final-$([guid]::NewGuid()).png"}
        $finalStage = Get-StarRailLoginStage -SaveFramePath $finalPath
        if($finalPath -and $uidOk -and $finalStage -notin @('NoGame','ForegroundLost','InWorld') -and
            (Test-CruiseExpirySample $w $finalPath $OwnerId $OwnerTicks $TargetUid)){throw 'account_login_expired'}
    }
    # 注：超时收尾不接受「最后一帧命中」——新写①要求连续 ConfirmSamples 次，
    # 未凑满即视为未达 InWorld（范本没有这条，需求硬性要求）。
    $success = $false
    $message = "超时（${TimeoutSeconds}s）：最终阶段=$finalStage，UID=$finalUid（目标 $TargetUid）；" +
               "InWorld 确认需同一判据连续 $ConfirmSamples 次命中，本次累计 $($judgeStreak) 次（判据 $lastJudge）"
    if ($finalStage -eq 'InWorld' -and -not $uidOk) {
        if ([string]::IsNullOrEmpty($finalUid)) { $message += '；UID 读取为空且目标 UID 非空，按校验失败处理' }
        else { $message += "；账号不符：期望 $TargetUid 实际 $finalUid" }
    }
    return [pscustomobject]@{
        Success = $success; FinalUid = $finalUid; Stage = $finalStage; Clicks = $clicks
        ElapsedSeconds = [math]::Round($sw.Elapsed.TotalSeconds, 1)
        Message = $message; Trace = $stageLog; InWorldConfirmed = $false; ConfirmedJudge = $null
        InWorldSamples = $inWorldSamples; GeoOk = $geo.Ok; UidOk = $uidOk
        ClientWidth = $geo.ClientWidth; ClientHeight = $geo.ClientHeight
        IsForeground = $wFg; JudgeMetrics = $script:LastStageMetrics
    }
}

function Send-StarRailEsc {
    <#
    .SYNOPSIS
        发送 Esc 键（用于关掉未知弹窗/公告；绝不输入任何文本）。
        星铁以管理员权限运行，发送按键同样需要提权（UIPI）。
    #>
    [CmdletBinding()]
    param()
    Assert-Elevated
    $w = Get-StarRailWindow
    if (-not $w) { throw '星铁未运行。' }
    $ok = Set-StarRailForeground -MaxAttempts 4 -DelayMs 300
    if (-not $ok) { return }
    # keybd_event: ESC = 0x1B
    [StarRailClick.Native]::mouse_event(0, 0, 0, 0, [UIntPtr]::Zero)  # no-op 保持 Native 引用
    Add-Type -Namespace StarRailClick -Name Keybd -MemberDefinition @'
[DllImport("user32.dll")]
public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
'@ -ErrorAction SilentlyContinue
    $expected=Get-Variable -Name OwnerId -ValueOnly -ErrorAction SilentlyContinue
    if ($expected) {
        if($w.ProcessId -ne $expected){return}
        $launch=[Diagnostics.Process]::GetProcessById($expected)
        try {if ($launch.StartTime.ToUniversalTime().Ticks -ne $OwnerTicks){return}} finally {$launch.Dispose()}
    }
    if ([StarRailClick.Native]::GetForegroundWindow() -ne $w.Handle){return}
    [StarRailClick.Keybd]::keybd_event(0x1B, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 120
    [StarRailClick.Keybd]::keybd_event(0x1B, 0, 2, [UIntPtr]::Zero)  # KEYEVENTF_KEYUP
    $script:SentInput=$true
}
#endregion

#region ── 像素判据（星铁实测定标）──────────────────────────────────────────

function Test-StarRailOrangeButtonPixel {
    <#
    .SYNOPSIS
        「进入游戏」琥珀色按钮像素判据（单一事实来源：Get-StarRailLoginStage 与 tests\T8 共用）。
    .DESCRIPTION
        两种已知真机按钮色（2026-12-11 实测，1920x1080）：
          09:05 标定帧 acct-003/004   ：按钮色 R255 G212 B128
            （按钮像素实测包络 R233..255 / G194..212 / B118..128）
          13:14 真机帧 round-004      ：按钮色 R255 G221 B153
            （按钮像素实测包络 R233..255 / G202..221 / B140..153）
        判据 R>=220 且 150<=G<=235 且 B<=170：
          · 旧版 G 上界 220 比真机按钮 G=221 少一个灰阶 → orangeBtn 0.96→0.0267，
            账号选择页被误判成 LoginForm（D-4 真机实验实证 bug，两帧按钮区
            (960,626)/(750,605)/(1160,626) 三点像素逐点实测比对确认）。
          · 修正只放宽 G 上界 220→235（覆盖 221 并留 +14 灰阶余量）；R/G 下界与
            B 上界**不动**（对两种按钮包络分别有 R+13 / G下界44 / B+17 余量）。
          · 分离度回归（tests\T8b-orangebtn-separation.ps1，14 帧逐帧统计）：
            3 张账号页帧 orangeBtn=0.96；Loading/InWorld/GatePage/白闪等其余帧
            0.00~0.0133（与旧判据完全一致，修正不改变任何其它帧的命中）。
        LoginForm 侧无真机样本（红线禁止打开账号密码页），只能做数值范围论证：
          LoginForm 门槛 orangeBtn<0.3 与 AccountPage 门槛 >=0.5 互斥；本次新纳入的
          色块是 220<G<=235 的窄切片，密码页要脱出 LoginForm 门槛需要其采样带
          （x750..1170/y605..650，与第二输入槽重叠）出现 >=30% 该切片琥珀填充——
          该结构假设（密码页输入槽区域无大面积琥珀填充）对旧判据的 (255,212,128)
          按钮色同样成立/不成立，本次修正不改变该假设，只是把琥珀族扩到真机变体。
    #>
    [CmdletBinding()]
    [OutputType([bool])]
    param(
        [Parameter(Mandatory)] $Color
    )
    return ($Color.R -ge 220 -and $Color.G -ge 150 -and $Color.G -le 235 -and $Color.B -le 170)
}

function Get-StarRailLoginStage {
    <#
    .SYNOPSIS
        识别当前游戏处于哪个登录阶段（基于画面像素特征；星铁判据全部实测定标）。

    .DESCRIPTION
        实测特征（1920x1080 全屏；标定样本 logs\calibration\cal-*.png，实测值见各判据注释）：

          AccountPage   账号选择弹窗（登录页）：中央白卡片 + 橙色「进入游戏」按钮。
                        实测 cal-*-003/004：centerWhite=0.7451  orangeBtn=0.96；
                        真机 round-004（13:14）：centerWhite=0.7529  orangeBtn=0.96。
                        判据：centerWhite >= 0.45 且 orangeBtn >= 0.5。
                        按钮色两种已知变体（09:05 R255 G212 B128 / 13:14 R255 G221 B153），
                        像素判据见 Test-StarRailOrangeButtonPixel（G 上界 235 覆盖两种）。
          LoginForm     账号密码登录页（未截到真实样本——打开它会动登录态，红线禁止）：
                        白弹窗 + 输入框浅灰边框族。判据：centerWhite >= 0.45 且 orangeBtn < 0.3
                        且 borderHits8 >= 3（8 点几何来自实测账号弹窗输入框位置 + 第二输入槽推算）。
                        ⚠ 此判据**未经真实登录页样本标定**（README 存疑与风险有记）；
                        命中即**立即失败**，绝不输入账号密码。误判方向是保守失败，不是误放行。
          Loading       加载画面族（白底加载页 globalWhite >= 0.55；列车/大门/警告/白闪/黑屏
                        全部兜底归此）。实测：星铁大门与加载页像素不可分（doorContrast≈0，
                        原神的中央暗门结构不存在），范本 GatePage 判据在星铁无对应物。
          InWorld       已在游戏世界：三判据任一命中（JudgeHit 标明是哪条）：
                        ① uidText  —— 左下 UID 灰白文字 + 右延伸带空白（排除左下版本串）。
                          实测 world: uidBand=0.1178 extBand=0.0000；
                          其它所有帧: uidBand=0.13~0.157 但 extBand=0.0786~0.0909（版本串/星尘）。
                          判据：uidBand >= 0.08 且 extBand <= 0.02。
                          （星铁 UID 在**左下**且是灰白色 max≈207，原神「右下+纯白>=230」恒 0，不可照抄。）
                        ② minimap —— 左上小地图亮线。实测 world mmRatio=0.0556，其它帧 0.0000。
                          判据：mmRatio >= 0.02（avg>=200 亮像素占比）。
                        ③ uiFeature —— 右侧队伍头像 + 右下技能按钮。
                          实测 world team=0.24~0.29 skill=0.042~0.045；
                          白闪 team=0.82 skill=0.007（过亮爆闪）；其它帧 team<=0.0214 skill<=0.0305。
                          判据：0.08 <= teamRatio <= 0.55 且 skillRatio >= 0.035。
          UnknownDialog 白弹窗族但既非账号弹窗也非登录表单（公告/活动弹窗候选）：
                        centerWhite >= 0.45 且不满足 AccountPage/LoginForm。
          NoGame / ForegroundLost —— 窗口不存在 / 切不到前台（截图不可信）。

        坐标一律以 1920x1080 基准给出；图像尺寸不同时按 sx=Width/1920、sy=Height/1080 换算。
        截图必须在游戏前台做，否则返回 ForegroundLost（范本实测教训）。

        ⚠ whiteRatio 不能用来区分页面（范本实测表：大门页 whiteRatio=0.757 也很高）——
          本实现仅把它当弹窗族的入口条件，页面区分靠 orangeBtn / borderHits / 世界判据。

    .PARAMETER Bitmap
        可选：离线判定模式——直接判定给定图像（合成 Bitmap / 历史截图回归测试用），
        不查窗口、不抢前台、不需要游戏运行、不释放传入的 Bitmap。

    .PARAMETER SaveFramePath
        可选：把本次采样帧另存为 PNG（取证用；仅实时模式生效）。

    .OUTPUTS
        'AccountPage' | 'LoginForm' | 'Loading' | 'InWorld' | 'UnknownDialog'
        | 'NoGame' | 'ForegroundLost'
        同时写 $script:LastStageMetrics（判据数值 + JudgeHit + PanelBox）。
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [System.Drawing.Bitmap] $Bitmap,
        [string] $SaveFramePath
    )

    $w = $null
    $bmp = $null
    $gfx = $null
    $ownBmp = $false
    if ($null -ne $Bitmap) {
        $bmp = $Bitmap
    }
    else {
        $w = Get-StarRailWindow
        if (-not $w) { $script:LastStageMetrics = $null; return 'NoGame' }
    }

    # 截图必须在游戏处于前台时做（否则 CopyFromScreen 截到覆盖窗口，误判）。
    if ($null -eq $Bitmap -and -not $w.IsForeground) {
        $fgOk = $false
        try { $fgOk = Set-StarRailForeground -MaxAttempts 3 -DelayMs 300 } catch { }
        if (-not $fgOk) {
            Write-Verbose '无法把游戏切到前台，无法可靠识别画面 → 返回 ForegroundLost'
            $script:LastStageMetrics = $null
            return 'ForegroundLost'
        }
        $w = Get-StarRailWindow
        if (-not $w) { $script:LastStageMetrics = $null; return 'NoGame' }
    }

    try {
        if ($null -eq $bmp) {
            Add-Type -AssemblyName System.Drawing -ErrorAction Stop
            $bmp = New-Object System.Drawing.Bitmap($w.ClientWidth, $w.ClientHeight)
            $ownBmp = $true
            $gfx = [System.Drawing.Graphics]::FromImage($bmp)
            $cx=[int]($w.OriginX+$w.ClientWidth/2)
            $cy=[int]($w.OriginY+$w.ClientHeight/2)
            if(![StarRailClick.Native]::VisibleCenter($w.Handle,$cx,$cy)){return 'ForegroundLost'}
            $gfx.CopyFromScreen($w.OriginX, $w.OriginY, 0, 0,
                (New-Object System.Drawing.Size($w.ClientWidth, $w.ClientHeight)))
        }

        if($ownBmp -and ![StarRailClick.Native]::VisibleCenter($w.Handle,$cx,$cy)){return 'ForegroundLost'}
        # 采样帧取证另存（取证 PNG 不含任何账号凭证明文，只是游戏画面）
        if (-not [string]::IsNullOrEmpty($SaveFramePath)) {
            try {
                $clone = New-Object System.Drawing.Bitmap($bmp)
                $clone.Save($SaveFramePath, [System.Drawing.Imaging.ImageFormat]::Png)
                $clone.Dispose()
            }
            catch { Write-Verbose "保存采样帧失败（忽略）：$($_.Exception.Message)" }
        }

        # 坐标缩放系数：采样点按 1920x1080 基准给出
        $sx = if ($bmp.Width  -gt 0) { $bmp.Width  / 1920.0 } else { 1.0 }
        $sy = if ($bmp.Height -gt 0) { $bmp.Height / 1080.0 } else { 1.0 }

        # ── 世界判据①：左下 UID 灰白文字 + 右延伸带空白 ──────────────────
        # 星铁 UID「UID:165806047」实测 bbox=(40,1047)-(155,1058)，灰白色 max≈207；
        # 登录/加载页同位置是版本串「CNPRODWin4.7.0_...」一直延伸到 x≈470。
        # 因此「左带高 + 右带空」才是 UID 独有签名（实测表见函数说明）。
        $uidHit = 0; $uidN = 0
        for ($x = 35; $x -le 165; $x += 3) {
            for ($y = 1043; $y -le 1063; $y += 2) {
                $px = [int]($x * $sx); $py = [int]($y * $sy)
                if ($px -lt 0 -or $py -lt 0 -or $px -ge $bmp.Width -or $py -ge $bmp.Height) { continue }
                $c = $bmp.GetPixel($px, $py); $uidN++
                if (($c.R + $c.G + $c.B) / 3 -ge 180) { $uidHit++ }
            }
        }
        $extHit = 0; $extN = 0
        for ($x = 175; $x -le 470; $x += 3) {
            for ($y = 1043; $y -le 1070; $y += 2) {
                $px = [int]($x * $sx); $py = [int]($y * $sy)
                if ($px -lt 0 -or $py -lt 0 -or $px -ge $bmp.Width -or $py -ge $bmp.Height) { continue }
                $c = $bmp.GetPixel($px, $py); $extN++
                if (($c.R + $c.G + $c.B) / 3 -ge 180) { $extHit++ }
            }
        }
        $uidRatio = if ($uidN -gt 0) { $uidHit / $uidN } else { 0 }
        $extRatio = if ($extN -gt 0) { $extHit / $extN } else { 0 }

        # ── 世界判据②：左上小地图亮线 ────────────────────────────────────
        $mmHit = 0; $mmN = 0
        for ($x = 50; $x -le 230; $x += 10) {
            for ($y = 60; $y -le 235; $y += 10) {
                $px = [int]($x * $sx); $py = [int]($y * $sy)
                if ($px -lt 0 -or $py -lt 0 -or $px -ge $bmp.Width -or $py -ge $bmp.Height) { continue }
                $c = $bmp.GetPixel($px, $py); $mmN++
                if (($c.R + $c.G + $c.B) / 3 -ge 200) { $mmHit++ }
            }
        }
        $mmRatio = if ($mmN -gt 0) { $mmHit / $mmN } else { 0 }

        # ── 世界判据③：右侧队伍头像 + 右下技能按钮 ───────────────────────
        $teamHit = 0; $teamN = 0
        for ($x = 1660; $x -le 1910; $x += 10) {
            for ($y = 290; $y -le 640; $y += 10) {
                $px = [int]($x * $sx); $py = [int]($y * $sy)
                if ($px -lt 0 -or $py -lt 0 -or $px -ge $bmp.Width -or $py -ge $bmp.Height) { continue }
                $c = $bmp.GetPixel($px, $py); $teamN++
                if (($c.R + $c.G + $c.B) / 3 -ge 120) { $teamHit++ }
            }
        }
        $skillHit = 0; $skillN = 0
        for ($x = 1620; $x -le 1900; $x += 10) {
            for ($y = 820; $y -le 1070; $y += 10) {
                $px = [int]($x * $sx); $py = [int]($y * $sy)
                if ($px -lt 0 -or $py -lt 0 -or $px -ge $bmp.Width -or $py -ge $bmp.Height) { continue }
                $c = $bmp.GetPixel($px, $py); $skillN++
                if (($c.R + $c.G + $c.B) / 3 -ge 150) { $skillHit++ }
            }
        }
        $teamRatio = if ($teamN -gt 0) { $teamHit / $teamN } else { 0 }
        $skillRatio = if ($skillN -gt 0) { $skillHit / $skillN } else { 0 }

        # ── 全屏白占比（范本判据，保留：白底加载页）────────────────────────
        $globalWhite = 0; $globalTotal = 0
        for ($gx = 60; $gx -le 1860; $gx += 60) {
            for ($gy = 60; $gy -le 1020; $gy += 60) {
                $px = [int]($gx * $sx); $py = [int]($gy * $sy)
                if ($px -lt 0 -or $py -lt 0 -or $px -ge $bmp.Width -or $py -ge $bmp.Height) { continue }
                $c = $bmp.GetPixel($px, $py); $globalTotal++
                if ($c.R -ge 235 -and $c.G -ge 235 -and $c.B -ge 235) { $globalWhite++ }
            }
        }
        $globalWhiteRatio = if ($globalTotal -gt 0) { $globalWhite / $globalTotal } else { 0 }

        # ── 弹窗族入口：中央白占比 ───────────────────────────────────────
        $whiteCount = 0; $total = 0
        for ($x = 720; $x -le 1200; $x += 30) {
            for ($y = 410; $y -le 690; $y += 20) {
                $px = [int]($x * $sx); $py = [int]($y * $sy)
                if ($px -lt 0 -or $py -lt 0 -or $px -ge $bmp.Width -or $py -ge $bmp.Height) { continue }
                $c = $bmp.GetPixel($px, $py); $total++
                if ($c.R -ge 235 -and $c.G -ge 235 -and $c.B -ge 235) { $whiteCount++ }
            }
        }
        $whiteRatio = if ($total -gt 0) { $whiteCount / $total } else { 0 }

        # ── 「进入游戏」橙按钮占比（星铁账号弹窗独有；实测 0.96，其它帧≈0）──
        # 像素判据统一走 Test-StarRailOrangeButtonPixel（单一事实来源，tests\T8 共用）。
        $orangeHit = 0; $orangeN = 0
        for ($x = 750; $x -le 1170; $x += 30) {
            for ($y = 605; $y -le 650; $y += 10) {
                $px = [int]($x * $sx); $py = [int]($y * $sy)
                if ($px -lt 0 -or $py -lt 0 -or $px -ge $bmp.Width -or $py -ge $bmp.Height) { continue }
                $c = $bmp.GetPixel($px, $py); $orangeN++
                if (Test-StarRailOrangeButtonPixel -Color $c) { $orangeHit++ }
            }
        }
        $orangeBtn = if ($orangeN -gt 0) { $orangeHit / $orangeN } else { 0 }

        # ── 输入框边框命中（LoginForm 判据；8 点：实测账号弹窗输入框 4 点 + 第二输入槽 4 点）──
        # 边框是浅灰（实测 R131/193 两级灰），区别于纯白 255。
        $borderHits = 0
        $borderPixelInfo = [System.Collections.Generic.List[string]]::new()
        if ($whiteRatio -ge 0.45) {
            foreach ($bp2 in @(@(690,452),@(1230,452),@(690,538),@(1230,538),@(690,566),@(1230,566),@(690,652),@(1230,652))) {
                $px = [int]($bp2[0] * $sx); $py = [int]($bp2[1] * $sy)
                if ($px -lt 0 -or $py -lt 0 -or $px -ge $bmp.Width -or $py -ge $bmp.Height) { continue }
                $c = $bmp.GetPixel($px, $py)
                $borderPixelInfo.Add("($($bp2[0]),$($bp2[1]))=R$($c.R)G$($c.G)B$($c.B)")
                if ($c.R -ge 150 -and $c.R -le 248 -and
                    $c.G -ge 150 -and $c.G -le 248 -and
                    $c.B -ge 150 -and $c.B -le 250 -and
                    (($c.R + $c.G + $c.B) / 3 -lt 245)) {
                    $borderHits++
                }
            }
        }

        # ── 白色弹窗 bbox（供 UnknownDialog 点关闭 X 用）────────────────────
        $panelBox = $null
        if ($whiteRatio -ge 0.45) {
            $bx1 = 9999; $by1 = 9999; $bx2 = -1; $by2 = -1
            for ($x = 400; $x -le 1600; $x += 8) {
                for ($y = 200; $y -le 900; $y += 8) {
                    $px = [int]($x * $sx); $py = [int]($y * $sy)
                    if ($px -lt 0 -or $py -lt 0 -or $px -ge $bmp.Width -or $py -ge $bmp.Height) { continue }
                    $c = $bmp.GetPixel($px, $py)
                    if ($c.R -ge 235 -and $c.G -ge 235 -and $c.B -ge 235) {
                        if ($x -lt $bx1) { $bx1 = $x }; if ($y -lt $by1) { $by1 = $y }
                        if ($x -gt $bx2) { $bx2 = $x }; if ($y -gt $by2) { $by2 = $y }
                    }
                }
            }
            if ($bx2 -gt $bx1 -and $by2 -gt $by1) {
                $panelBox = [pscustomobject]@{ X1 = $bx1; Y1 = $by1; X2 = $bx2; Y2 = $by2 }
            }
        }

        # ── 大门页判据（实测 state-after-t12.png「点击进入」大门页）────────────
        # promptBand：底部中央「点击进入」白色提示文字带 x880..1040 / y1005..1035。
        #   实测：大门页 0.1262；世界内 0；列车/加载 0~0.0012；白闪 0.309（单独会误判 → 配合 iconBar）。
        # iconBar：右侧竖排图标柱（公告/更新/设置/登出/退出）x1810..1875 / y55..510。
        #   实测：大门页 0.1104；白闪 0；列车 ≤0.0227；世界内 0.10~0.13（被 InWorld 判据抢先，不受影响）。
        $promptHit = 0; $promptN = 0
        for ($x = 880; $x -le 1040; $x += 3) {
            for ($y = 1005; $y -le 1035; $y += 2) {
                $px = [int]($x * $sx); $py = [int]($y * $sy)
                if ($px -lt 0 -or $py -lt 0 -or $px -ge $bmp.Width -or $py -ge $bmp.Height) { continue }
                $c = $bmp.GetPixel($px, $py); $promptN++
                if (($c.R + $c.G + $c.B) / 3 -ge 180) { $promptHit++ }
            }
        }
        $promptRatio = if ($promptN -gt 0) { $promptHit / $promptN } else { 0 }
        $iconHit = 0; $iconN = 0
        for ($x = 1810; $x -le 1875; $x += 5) {
            for ($y = 55; $y -le 510; $y += 10) {
                $px = [int]($x * $sx); $py = [int]($y * $sy)
                if ($px -lt 0 -or $py -lt 0 -or $px -ge $bmp.Width -or $py -ge $bmp.Height) { continue }
                $c = $bmp.GetPixel($px, $py); $iconN++
                if (($c.R + $c.G + $c.B) / 3 -ge 180) { $iconHit++ }
            }
        }
        $iconBarRatio = if ($iconN -gt 0) { $iconHit / $iconN } else { 0 }

        $metrics = [pscustomobject]@{
            UidRatio         = [math]::Round($uidRatio, 4)
            ExtRatio         = [math]::Round($extRatio, 4)
            MmRatio          = [math]::Round($mmRatio, 4)
            TeamRatio        = [math]::Round($teamRatio, 4)
            SkillRatio       = [math]::Round($skillRatio, 4)
            GlobalWhiteRatio = [math]::Round($globalWhiteRatio, 4)
            WhiteRatio       = [math]::Round($whiteRatio, 4)
            OrangeBtn        = [math]::Round($orangeBtn, 4)
            PromptRatio      = [math]::Round($promptRatio, 4)
            IconBarRatio     = [math]::Round($iconBarRatio, 4)
            BorderHits       = $borderHits
            BorderPixels     = ($borderPixelInfo -join '; ')
            PanelBox         = $panelBox
            Width            = $bmp.Width
            Height           = $bmp.Height
            JudgeHit         = $null
        }

        # ── 判定（按优先级，先命中先 return）────────────────────────────────

        # 1) 登录页（账号选择弹窗）：白卡片 + 橙「进入游戏」按钮（实测 0.7451 / 0.96）
        if ($whiteRatio -ge 0.45 -and $orangeBtn -ge 0.5) {
            $metrics.JudgeHit = 'accountOrange'
            $script:LastStageMetrics = $metrics
            return 'AccountPage'
        }

        # 2) 账号密码登录页：白弹窗 + 输入框边框族（>=3/8）。立即失败，绝不输入账号密码。
        #    ⚠ 未经真实登录页样本标定（打开展示会动登录态，红线禁止）；误判方向是保守失败。
        if ($whiteRatio -ge 0.45 -and $orangeBtn -lt 0.3 -and $borderHits -ge 3) {
            [void](Save-StarRailLoginDiagnostic -Bitmap $bmp -Detail $metrics -Stage 'LoginForm')
            $metrics.JudgeHit = 'loginFormBorder'
            $script:LastStageMetrics = $metrics
            return 'LoginForm'
        }

        # 3) 白底加载页：全屏白占比很高（范本实测 > 0.8；游戏世界 < 0.1）
        if ($globalWhiteRatio -ge 0.55) {
            $metrics.JudgeHit = 'globalWhite'
            $script:LastStageMetrics = $metrics
            return 'Loading'
        }

        # 4) 世界内：三判据任一命中（JudgeHit 记录命中的是哪条——新写①要求同判据连续确认）
        if (($uidRatio -ge 0.08 -and $extRatio -le 0.02)) {
            $metrics.JudgeHit = 'uidText'
            $script:LastStageMetrics = $metrics
            return 'InWorld'
        }
        if ($mmRatio -ge 0.02) {
            $metrics.JudgeHit = 'minimap'
            $script:LastStageMetrics = $metrics
            return 'InWorld'
        }
        if ($teamRatio -ge 0.08 -and $teamRatio -le 0.55 -and $skillRatio -ge 0.035) {
            $metrics.JudgeHit = 'uiFeature'
            $script:LastStageMetrics = $metrics
            return 'InWorld'
        }

        # 5) 大门页：底部「点击进入」提示文字 + 右侧图标柱同时命中（实测 0.1262/0.1104）。
        #    在 InWorld 之后判（世界帧会被 4) 抢先）；白闪 promptBand 虽 0.309 但 iconBar=0，被排除。
        if ($promptRatio -ge 0.08 -and $iconBarRatio -ge 0.05) {
            $metrics.JudgeHit = 'gatePrompt'
            $script:LastStageMetrics = $metrics
            return 'GatePage'
        }

        # 6) 未知白弹窗（公告/活动弹窗族）：白卡片但不是账号弹窗/登录表单
        if ($whiteRatio -ge 0.45) {
            $metrics.JudgeHit = 'unknownPanel'
            $script:LastStageMetrics = $metrics
            return 'UnknownDialog'
        }

        # 7) 其余（列车/加载/警告/白闪/黑屏）都算未就绪
        $metrics.JudgeHit = 'fallbackLoading'
        $script:LastStageMetrics = $metrics
        return 'Loading'
    }
    catch {
        Write-Verbose "识别失败：$($_.Exception.Message)"
        $script:LastStageMetrics = $null
        return 'Loading'
    }
    finally {
        if ($gfx) { $gfx.Dispose() }
        # 只释放本函数自己截的图；外部传入的 Bitmap 生命周期归调用方
        if ($bmp -and $ownBmp) { $bmp.Dispose() }
    }
}

function Save-StarRailLoginDiagnostic {
    <#
    .SYNOPSIS
        LoginForm / 未知弹窗失败取证（模块私有，不导出）：把触发判定的那一帧截图 + 像素摘要
        保存到 logs\login-diagnostics\yyyyMMdd-HHmmss-<Stage>.png/.txt。

    .DESCRIPTION
        规则（沿用范本）：
          · 每轮 Start-StarRailAutoEnter 运行最多写一张（$script:DiagSaved 守卫）；
          · 目录内自动只保留最新 10 对（png+txt），防止无限堆积；
          · 任何文件 IO 失败只 Write-Verbose，绝不影响主流程；
          · ⚠ 截图可能含游戏画面，仅本地保存用于诊断，不自动外发；
            .txt 摘要只含像素指标与窗口尺寸，不含账号/凭证文本。

    .OUTPUTS
        [string] 保存成功返回 png 路径；跳过或失败返回 $null。
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)][System.Drawing.Bitmap] $Bitmap,
        [Parameter(Mandatory)] $Detail,
        [Parameter(Mandatory)][string] $Stage,
        [string] $Directory
    )

    if ($script:DiagSaved) { return $null }   # 每轮运行最多一张
    $script:DiagSaved = $true

    try {
        if ([string]::IsNullOrEmpty($Directory)) { $Directory = $script:DiagDirectory }
        if ([string]::IsNullOrEmpty($Directory)) {
            $Directory = Join-Path (Split-Path -Parent $PSScriptRoot) 'logs\login-diagnostics'
        }
        if (-not (Test-Path -LiteralPath $Directory)) {
            New-Item -ItemType Directory -Path $Directory -Force | Out-Null
        }

        $stamp = (Get-Date).ToString('yyyyMMdd-HHmmss')
        $base  = "$stamp-$Stage"
        $png   = Join-Path $Directory "$base.png"
        $txt   = Join-Path $Directory "$base.txt"

        $Bitmap.Save($png, [System.Drawing.Imaging.ImageFormat]::Png)

        $summary = @(
            "time=$stamp"
            "stage=$Stage（像素判定，未OCR；需人工看图确认）"
            "clientSize=$($Detail.Width)x$($Detail.Height)"
            "uidRatio=$($Detail.UidRatio) extRatio=$($Detail.ExtRatio) mmRatio=$($Detail.MmRatio)"
            "teamRatio=$($Detail.TeamRatio) skillRatio=$($Detail.SkillRatio) globalWhite=$($Detail.GlobalWhiteRatio)"
            "centerWhite=$($Detail.WhiteRatio) orangeBtn=$($Detail.OrangeBtn) borderHits=$($Detail.BorderHits)"
            "borderPixels=$($Detail.BorderPixels)"
            "note=仅本地诊断用；png 含游戏画面，不自动外发；本摘要不含账号/凭证文本"
        ) -join [Environment]::NewLine
        Set-Content -LiteralPath $txt -Value $summary -Encoding utf8

        # 清理策略：目录内只保留最新 10 对（20 个文件）
        Get-ChildItem -LiteralPath $Directory -File -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTime -Descending | Select-Object -Skip 20 |
            ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force -ErrorAction SilentlyContinue }

        $script:LastDiagPath = $png
        Write-Verbose "已保存 $Stage 调试图像：$png"
        return $png
    }
    catch {
        Write-Verbose "保存调试图像失败（忽略，不影响主流程）：$($_.Exception.Message)"
        return $null
    }
}
#endregion

Export-ModuleMember -Function @(
    'Test-IsElevated'
    'Assert-Elevated'
    'Get-StarRailWindow'
    'Set-StarRailForeground'
    'Invoke-StarRailClick'
    'Invoke-AccountPageEnterGame'
    'Invoke-GatePageDoor'
    'Invoke-GatePageBottom'
    'Invoke-StarRailPanelClose'
    'Send-StarRailEsc'
    'Invoke-ElevatedSelf'
    'Start-StarRailAutoEnter'
    'Get-StarRailLoginStage'
    'Get-StarRailLiveUidForClick'
    'Test-StarRailClientGeometry'
    'Test-StarRailOrangeButtonPixel'
)
