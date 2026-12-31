<#
.SYNOPSIS
    原神登录页自动点击模块（需管理员权限运行）

.DESCRIPTION
    实测结论（2026-11-29）：
      - 原神以管理员权限运行，普通权限进程的 SetCursorPos/mouse_event 会被 UIPI 拦截
        （症状：SetCursorPos 返回 False 且 LastError=0，光标不动）
      - 用管理员权限运行本模块，SetCursorPos + mouse_event 完全可用
      - SendMessage/PostMessage 对 Unity 无效（返回 0，消息不被处理）

    实测的登录流程（共 2 次点击）：
      页面一「账号选择弹窗」：miHoYo 弹窗，含账号下拉框 + 「进入游戏」按钮
          → 点击「进入游戏」按钮 (960, 622)
      页面二「大门页」：中央一扇门 + 底部「点击进入」
          → 点击中央大门 (960, 480)，或底部 (960, 1010)

.NOTES
    必须以管理员权限运行。模块入口会检查，非管理员直接抛错。
#>

Set-StrictMode -Version Latest

# rumi 2026-12-10：LoginForm 失败取证状态（模块私有，不导出）。
#   LoginDiagSaved     —— 每轮 Start-GenshinAutoEnter 运行最多写一张诊断图（True 后不再写）
#   LastLoginDiagPath  —— 最近一张诊断图路径，供 Start-GenshinAutoEnter 记入 Trace
#   LoginDiagDirectory —— 诊断图目录覆盖（仅测试用；为空时默认 <工程根>\logs\login-diagnostics）
$script:LoginDiagSaved = $false
$script:LastLoginDiagPath = $null
$script:LoginDiagDirectory = $null

#region ── 常量：实测坐标（1920x1080 全屏，客户区原点 0,0）───────────────
$script:DefaultCoords = [ordered]@{
    # 页面一：账号选择弹窗的「进入游戏」按钮
    AccountPageEnterGame = @{ X = 960; Y = 622 }
    # 页面二：大门页中央的门
    GatePageDoor         = @{ X = 960; Y = 480 }
    # 页面二兜底：大门页底部「点击进入」
    GatePageBottom       = @{ X = 960; Y = 1010 }
}
#endregion

#region ── Win32 ─────────────────────────────────────────────────────────
if (-not ('GenshinClick.Native' -as [type])) {
    Add-Type @"
using System;
using System.Runtime.InteropServices;

namespace GenshinClick {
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

        public const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        public const uint MOUSEEVENTF_LEFTUP   = 0x0004;

        public struct POINT { public int X; public int Y; }
        public struct RECT  { public int Left, Top, Right, Bottom; }

        /// <summary>单击：移动光标 → 按下 → 抬起</summary>
        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT point);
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
        非管理员则抛错（点击游戏必须提权）。
    #>
    [CmdletBinding()]
    param()
    if (-not (Test-IsElevated)) {
        throw @"
需要管理员权限。原神以管理员权限运行，普通权限进程的模拟输入会被 UIPI 拦截
（症状：SetCursorPos 返回 False、光标不动）。

提权方式见 Invoke-ElevatedSelf，或手动以管理员身份运行 pwsh。
"@
    }
}

function Get-GenshinWindow {
    <#
    .SYNOPSIS
        取原神主窗口句柄与客户区信息。
    .OUTPUTS
        PSCustomObject{ Handle; ProcessId; ClientWidth; ClientHeight; OriginX; OriginY; IsForeground }
        或 $null（游戏未运行）。
    #>
    [CmdletBinding()]
    param()

    $proc = Get-Process -Name YuanShen, GenshinImpact -ErrorAction SilentlyContinue |
        Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
    if (-not $proc) { return $null }

    $h = $proc.MainWindowHandle
    $rc = New-Object GenshinClick.Native+RECT
    [void][GenshinClick.Native]::GetClientRect($h, [ref]$rc)
    $pt = New-Object GenshinClick.Native+POINT
    [void][GenshinClick.Native]::ClientToScreen($h, [ref]$pt)

    return [pscustomobject]@{
        Handle       = $h
        ProcessId    = $proc.Id
        ClientWidth  = $rc.Right - $rc.Left
        ClientHeight = $rc.Bottom - $rc.Top
        OriginX      = $pt.X
        OriginY      = $pt.Y
        IsForeground = ([GenshinClick.Native]::GetForegroundWindow() -eq $h)
    }
}

function Set-GenshinForeground {
    <#
    .SYNOPSIS
        把原神窗口切到前台（带重试与 AttachThreadInput 强制切换）。返回是否成功成为前台窗口。

    .DESCRIPTION
        rumi 2026-11-29 修复：原先只调一次 SetForegroundWindow，游戏刚启动、窗口尚未
        完全初始化时会失败并立刻返回 false，导致调用方「跳过本轮点击」空转数分钟。
        实测 A 账号因此白等了 221 秒。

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

    $w = Get-GenshinWindow
    if (-not $w) { throw '原神未运行，无法切前台。' }
    $h = $w.Handle

    # 已经在前台就不用折腾
    if ([GenshinClick.Native]::GetForegroundWindow() -eq $h) { return $true }

    for ($attempt = 1; $attempt -le $MaxAttempts; $attempt++) {
        # rumi 2026-11-29：每一步独立容错。
        # 实测发现 AttachThreadInput 在某些情况下会返回 False（前台进程完整性不同），
        # 但它失败并不妨碍后面的 SetForegroundWindow 生效——所以不能因为某一步失败就跳过后续。
        try {
            $fg = [GenshinClick.Native]::GetForegroundWindow()
            $fgPid = [IntPtr]::Zero
            $fgThread = [GenshinClick.Native]::GetWindowThreadProcessId($fg, [ref]$fgPid)
            $myThread = [GenshinClick.Native]::GetCurrentThreadId()
            if ($fgThread -ne 0 -and $fgThread -ne $myThread) {
                # 附加失败也要继续，不 return
                [void][GenshinClick.Native]::AttachThreadInput($myThread, $fgThread, $true)
            }
        }
        catch { Write-Verbose "AttachThreadInput 失败（可忽略）：$($_.Exception.Message)" }

        # rumi 2026-11-29：用 SW_SHOWNORMAL(1) + SW_RESTORE(9)，不要用 SW_MAXIMIZE(3)。
        # 游戏本就是 1920x1080 全屏，最大化反而可能打乱窗口状态；
        # 实测手动用 SW_RESTORE 能成功切前台。
        try { [void][GenshinClick.Native]::ShowWindow($h, 9) } catch { }   # SW_RESTORE
        try { [void][GenshinClick.Native]::BringWindowToTop($h) } catch { }
        try { [void][GenshinClick.Native]::SwitchToThisWindow($h, $true) } catch { }
        try { [void][GenshinClick.Native]::SetForegroundWindow($h) } catch { }
        try { [void][GenshinClick.Native]::SetActiveWindow($h) } catch { }

        Start-Sleep -Milliseconds $DelayMs

        try {
            $fg2 = [GenshinClick.Native]::GetForegroundWindow()
            $fgPid2 = [IntPtr]::Zero
            $fgThread2 = [GenshinClick.Native]::GetWindowThreadProcessId($fg2, [ref]$fgPid2)
            $myThread2 = [GenshinClick.Native]::GetCurrentThreadId()
            if ($fgThread2 -ne 0 -and $fgThread2 -ne $myThread2) {
                [void][GenshinClick.Native]::AttachThreadInput($myThread2, $fgThread2, $false)
            }
        }
        catch { }

        if ([GenshinClick.Native]::GetForegroundWindow() -eq $h) {
            Write-Verbose "第 $attempt 轮切换到前台成功"
            return $true
        }
    }

    Write-Verbose "$MaxAttempts 轮均未能把游戏切到前台"
    return $false
}
#endregion

#region ── 点击动作 ───────────────────────────────────────────────────────

function Invoke-GenshinClick {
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
    $w = Get-GenshinWindow
    if (-not $w) { throw '原神未运行。' }

    if ($EnsureForeground -or -not $w.IsForeground) {
        # 切前台失败则跳过点击。
        $ok = $false
        try { $ok = Set-GenshinForeground -MaxAttempts 6 -DelayMs 400 }
        catch { Write-Verbose "切前台异常：$($_.Exception.Message)" }
        if (-not $ok) {
            Write-Warning '未能切到游戏前台，跳过点击'; return
        }
        $w = Get-GenshinWindow
        if (-not $w) { throw '原神窗口在切换过程中消失。' }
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

    $live = Get-GenshinWindow
    # In an automatic run these two parameters are inherited from Start-GenshinAutoEnter.
    $expected=Get-Variable -Name OwnerId -ValueOnly -ErrorAction SilentlyContinue
    if ($expected) {
        if (!$live -or $live.ProcessId -ne $expected) { throw "游戏窗口归属已变化" }
        $launch=[Diagnostics.Process]::GetProcessById($expected)
        try {
            if($launch.StartTime.ToUniversalTime().Ticks -ne $OwnerTicks){throw "游戏启动时间不匹配"}
        } finally {$launch.Dispose()}
    }
    if (!$live -or !$live.IsForeground -or $live.Handle -ne $w.Handle -or $live.ProcessId -ne $w.ProcessId -or
        [GenshinClick.Native]::GetForegroundWindow() -ne $w.Handle) { return }
    if (![GenshinClick.Native]::Click($screenX, $screenY, $w.Handle)) { return }
    $script:SentInput=$true
    return [pscustomobject]@{
        ClientX = $sx; ClientY = $sy
        ScreenX = $screenX; ScreenY = $screenY
    }
}

function Invoke-AccountPageEnterGame {
    <#
    .SYNOPSIS
        页面一（账号选择弹窗）点「进入游戏」按钮。实测坐标 (960, 622)。
    #>
    [CmdletBinding()]
    param([switch] $EnsureForeground)
    Invoke-GenshinClick -X $script:DefaultCoords.AccountPageEnterGame.X `
                       -Y $script:DefaultCoords.AccountPageEnterGame.Y `
                       -ScaleWithClient -EnsureForeground:$EnsureForeground
}

function Invoke-GatePageDoor {
    <#
    .SYNOPSIS
        页面二（大门页）点中央大门。实测坐标 (960, 480)。
    #>
    [CmdletBinding()]
    param([switch] $EnsureForeground)
    Invoke-GenshinClick -X $script:DefaultCoords.GatePageDoor.X `
                       -Y $script:DefaultCoords.GatePageDoor.Y `
                       -ScaleWithClient -EnsureForeground:$EnsureForeground
}

function Invoke-GatePageBottom {
    <#
    .SYNOPSIS
        页面二兜底：点底部「点击进入」。实测坐标 (960, 1010)。
    #>
    [CmdletBinding()]
    param([switch] $EnsureForeground)
    Invoke-GenshinClick -X $script:DefaultCoords.GatePageBottom.X `
                       -Y $script:DefaultCoords.GatePageBottom.Y `
                       -ScaleWithClient -EnsureForeground:$EnsureForeground
}
#endregion

#region ── 提权重启 ───────────────────────────────────────────────────────

function Invoke-ElevatedSelf {
    <#
    .SYNOPSIS
        以管理员权限重新执行一段脚本，并把结果写到临时文件后读回。

    .DESCRIPTION
        本机 UAC 配置为 ConsentPromptBehaviorAdmin=0，提权不会弹确认框（实测可用）。
        若目标机 UAC 配置不同，可能弹窗或失败。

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
    $tmpPs1   = Join-Path $env:TEMP "gsclick-$stamp.ps1"
    $tmpOut   = Join-Path $env:TEMP "gsclick-$stamp.out"

    $wrapper = @"
`$ErrorActionPreference = 'Continue'
`$out = '$tmpOut'
try {
    `$sb = New-Object System.Text.StringBuilder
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

#region ── 组合：完成登录（两页点击）──────────────────────────────────────

function Test-GenshinUidMatch {
    <#
    .SYNOPSIS
        自动登录 UID 判定（模块私有，rumi 2026-12-10 第 3 项）：
        统一 Start-GenshinAutoEnter 循环 InWorld 分支与超时收尾的校验规则。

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

function Start-GenshinAutoEnter {
    <#
    .SYNOPSIS
        自动完成「账号选择页 → 大门页 → 进入游戏」的全流程。

    .DESCRIPTION
        轮询判断当前处于哪个页面，并点击对应按钮，直到注册表 UID 变化（登录成功）
        或超时。

        注意：本函数依赖「凭据已经由 GenshinCred 恢复好」。
        它只负责点掉那两个界面，不做切号。

    .PARAMETER TargetUid
        期望进入的 UID。达到则立即返回成功。

    .PARAMETER TimeoutSeconds
        总超时（默认 300 秒）。

    .PARAMETER IntervalSeconds
        每轮点击间隔（默认 6 秒）。

    .PARAMETER MaxClicks
        最多点击次数（默认 20，防止无限点）。

    .PARAMETER LoadingHandoffSeconds
        连续停在 Loading 的时长达到此值后提前返回，交由调用方切换登录方式。
        0 表示关闭提前返回，保持原有超时行为。

    .OUTPUTS
        PSCustomObject{ Success; FinalUid; Clicks; ElapsedSeconds; Message }
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $TargetUid,
        [int] $TimeoutSeconds = 300,
        [int] $IntervalSeconds = 6,
        [int] $MaxClicks = 20,
        [int] $LoadingHandoffSeconds = 0,
        [int] $OwnerId=0, [long] $OwnerTicks=0
    )

    Assert-Elevated

    # rumi 2026-12-10：重置诊断图守卫——每次运行最多写一张 LoginForm 诊断图
    $script:LoginDiagSaved = $false
    $script:LastLoginDiagPath = $null

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $clicks = 0
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    $stageLog = [System.Collections.Generic.List[string]]::new()

    # rumi 2026-11-30 新增：用于「点击无效」检测。
    # 实测凭证失效时会停在密码登录页，画面像素 80 秒一字不差，
    # 而旧代码只会点 20 次然后报「超时」，浪费 5 分钟且误报成识别问题。
    $sameStageCount = 0
    $lastStage = ''
    $maxSameStage = [math]::Max(6, [int]($TimeoutSeconds / 30))   # 默认 300s → 10 次
    # rumi 2026-11-30 新增：防止任何未被识别的界面被 Loading 吞掉永远不点击。
    $loadingRounds = 0
    # 只在连续 Loading 时计时；识别到其他阶段就清零，避免把正常切页算作卡住。
    $loadingSince = $null

    while ((Get-Date) -lt $deadline) {
        $script:SentInput=$false
        # 判据必须用「画面是否已进入世界」，不能用注册表 UID：
        # 实测发现恢复凭据时注册表 __LastUid__ 就已经是目标 UID 了，
        # 但游戏界面还停在登录页。所以 UID 只能当辅助信息。
        $stage = Get-GenshinLoginStage
        # rumi 2026-11-30 优化：每轮只读一次注册表 UID 并缓存，供日志与 InWorld 分支复用。
        $liveUid = Get-GenshinLiveUidForClick
        $stageLog.Add("$([DateTime]::Now.ToString('HH:mm:ss')) stage=$stage uid=$liveUid")

        # 账号密码登录页：自动流程永远不可能成功（绝不输入账号密码），立刻停止并返回原因。
        # rumi 2026-12-10：LoginForm 是像素判定（未 OCR），不能断言「凭证已失效」——
        # 可能是识别误判（如账号选择弹窗版式差异），也可能是登录态失效，
        # 需人工查看调试图像（logs\login-diagnostics）确认。
        if ($stage -eq 'LoginForm') {
            $diag = $script:LastLoginDiagPath
            $tsNow = [DateTime]::Now.ToString('HH:mm:ss')
            $stageLog.Add("$tsNow LoginForm=像素判定(未OCR) 需看图确认 诊断图=$diag")
            $stageLog.Add("$tsNow 注：旧文案「登录状态失效」为硬编码提示语，非 OCR 读屏结果")
            return [pscustomobject]@{
                Success        = $false
                FinalUid       = (Get-GenshinLiveUidForClick)
                Stage          = $stage
                Clicks         = $clicks
                ElapsedSeconds = [math]::Round($sw.Elapsed.TotalSeconds, 1)
                Message        = '识别为账号密码登录页（像素判定，未OCR；需截图确认；可能为识别误判或登录态失效）。' +
                                 '调试图像已存 logs\login-diagnostics（写入失败则无）。' +
                                 '请人工查看该图：若确为登录页 → 在游戏里手动登录该账号并正常退出，再重新捕获凭证；' +
                                 '若画面不是登录页 → 属识别误判，请保留调试图像以修正判据。未自动输入密码。'
                Trace          = $stageLog
            }
        }

        if ($stage -eq 'InWorld') {
            $finalUid = $liveUid
            # rumi 2026-12-10 第 3 项：UID 判定统一走 Test-GenshinUidMatch（与超时收尾一致）
            $uidOk = Test-GenshinUidMatch -TargetUid $TargetUid -ActualUid $finalUid
            if (-not $uidOk) {
                Write-Warning "已进入世界，但 UID=$finalUid 与目标 $TargetUid 不一致（可能默认账号不同）"
            }
            return [pscustomobject]@{
                Success        = $uidOk
                FinalUid       = $finalUid
                Stage          = $stage
                Clicks         = $clicks
                ElapsedSeconds = [math]::Round($sw.Elapsed.TotalSeconds, 1)
                Message        = if ($uidOk) { "已进入游戏世界（UID $finalUid）" }
                                 else { "已进入世界但账号不符：期望 $TargetUid 实际 $finalUid" }
                Trace          = $stageLog
            }
        }

        if ($clicks -ge $MaxClicks) { break }
        if ($stage -eq 'Loading') {
            # 加载动画中，别乱点
            if ($null -eq $loadingSince) { $loadingSince = Get-Date }
            # rumi 2026-11-30 新增：防止任何未被识别的界面被 Loading 吞掉永远不点击。
            $loadingRounds++
            if ($loadingRounds -ge 4 -and $clicks -eq 0) {
                Write-Verbose "连续 $loadingRounds 轮 Loading 且从未点击 → 兜底点击底部「点击进入」"
                [void](Invoke-GatePageBottom)   # 点底部 (960,1010)，点空白无害
                if($script:SentInput){$clicks++}
                $loadingRounds = 0   # 重置，避免反复点
                Start-Sleep -Seconds 3
                continue
            }
            $loadingElapsed = ((Get-Date) - $loadingSince).TotalSeconds
            if ($LoadingHandoffSeconds -gt 0 -and $loadingElapsed -ge $LoadingHandoffSeconds) {
                $tsNow = [DateTime]::Now.ToString('HH:mm:ss')
                $stageLog.Add("$tsNow 连续 Loading 达 $([math]::Round($loadingElapsed, 1)) 秒，提前交由 BGI 接管")
                return [pscustomobject]@{
                    Success        = $false
                    FinalUid       = (Get-GenshinLiveUidForClick)
                    Stage          = 'Loading'
                    Clicks         = $clicks
                    ElapsedSeconds = [math]::Round($sw.Elapsed.TotalSeconds, 1)
                    Message        = "原生登录连续 Loading $([math]::Round($loadingElapsed, 1)) 秒无进展，提前交给 BetterGI 接管"
                    EarlyHandoff   = $true
                    Trace          = $stageLog
                }
            }
            Start-Sleep -Seconds $IntervalSeconds
            continue
        }

        # 非 Loading 阶段：重置 Loading 连续轮数（rumi 2026-11-30 新增）
        $loadingRounds = 0
        $loadingSince = $null

        # rumi 2026-11-30 新增：同一阶段停留过久 → 判定「点击无效」，提前失败。
        # 典型场景：画面被判成 AccountPage 但点击位置其实不是按钮（或界面不同），
        # 像素长时间完全不变。实测旧逻辑会白等满超时。
        if ($stage -eq $lastStage) {
            $sameStageCount++
            if ($sameStageCount -ge $maxSameStage -and $clicks -gt 0) {
                return [pscustomobject]@{
                    Success        = $false
                    FinalUid       = (Get-GenshinLiveUidForClick)
                    Stage          = $stage
                    Clicks         = $clicks
                    ElapsedSeconds = [math]::Round($sw.Elapsed.TotalSeconds, 1)
                    Message        = "点击无效：连续 $sameStageCount 轮停在 $stage 且画面无变化，已点击 $clicks 次仍未进入。" +
                                     "可能该页面不是可点击的登录页（例如需要人工输入的界面），请检查画面。"
                    Trace          = $stageLog
                }
            }
        }
        else {
            $lastStage = $stage
            $sameStageCount = 0
        }

        # rumi 2026-11-29 修复：切前台失败不再「跳过本轮」。
        # 失焦时跳过本轮，避免点击其他窗口。
        $fgOk = $false
        try { $fgOk = Set-GenshinForeground -MaxAttempts 4 -DelayMs 350 }
        catch { Write-Verbose "切前台异常：$($_.Exception.Message)" }
        if (-not $fgOk) {
            Write-Verbose '未能切到前台，跳过本轮点击'
            Start-Sleep -Seconds $IntervalSeconds
            continue
        }

        # 按识别到的页面精确点击；Unrecognized 时两个位置都试（点空白无害）
        switch ($stage) {
            'AccountPage' {
                Write-Verbose '识别为账号选择弹窗 → 点「进入游戏」'
                [void](Invoke-AccountPageEnterGame)
            }
            'GatePage' {
                Write-Verbose '识别为大门页 → 点中央大门'
                if ($fgOk -and $sameStageCount -ge 2 -and ($sameStageCount % 2) -eq 0) {
                    # Only the native gate is eligible for this alternate click.
                    [void](Invoke-GatePageBottom)
                } else { [void](Invoke-GatePageDoor) }
            }
            default {
                Write-Verbose "未识别页面（$stage）→ 两个位置都试"
                [void](Invoke-AccountPageEnterGame)
                Start-Sleep -Milliseconds 900
                [void](Invoke-GatePageDoor)
            }
        }
        if($script:SentInput){$clicks++}

        Start-Sleep -Seconds $IntervalSeconds
    }

    $finalStage = Get-GenshinLoginStage
    $finalUid = Get-GenshinLiveUidForClick
    # rumi 2026-12-10 第 3 项：超时收尾的成功判定与循环 InWorld 分支统一（Test-GenshinUidMatch）：
    # TargetUid 为空 → 只要在世界内即成功；TargetUid 非空 → finalUid 必须与目标相等
    # （finalUid 读取为空＝UID 未知，判失败，不自动放行）。
    $uidOk = Test-GenshinUidMatch -TargetUid $TargetUid -ActualUid $finalUid
    $success = ($finalStage -eq 'InWorld') -and $uidOk
    $message = "超时：最终阶段=$finalStage，UID=$finalUid（目标 $TargetUid）"
    if (($finalStage -eq 'InWorld') -and (-not $uidOk)) {
        if ([string]::IsNullOrEmpty($finalUid)) {
            $message += "；UID 读取为空且目标 UID 非空，按校验失败处理"
        }
        else {
            $message += "；账号不符：期望 $TargetUid 实际 $finalUid"
        }
    }
    return [pscustomobject]@{
        Success        = $success
        FinalUid       = $finalUid
        Stage          = $finalStage
        Clicks         = $clicks
        ElapsedSeconds = [math]::Round($sw.Elapsed.TotalSeconds, 1)
        Message        = $message
        Trace          = $stageLog
    }
}

function Get-GenshinLoginStage {
    <#
    .SYNOPSIS
        识别当前游戏处于哪个登录阶段（基于画面像素特征）。

    .DESCRIPTION
        实测特征（1920x1080 全屏）：
          AccountPage  账号选择弹窗：miHoYo 白底弹窗，中心区域很白很亮
                       (960,455) 附近是白色卡片；弹窗区域平均亮度 > 200
          LoginForm    账号密码登录页：同样是白底弹窗，但含两个输入框
                       （手机号/邮箱、密码）。中央白占比与 AccountPage 相同，
                       靠「输入框浅灰边框」区分（实测命中 6~8 点，AccountPage 为 0）。
                       ⚠ 此判定是**像素判定（未 OCR）**：可能是登录态失效，也可能
                       是识别误判（如账号选择弹窗版式差异）——命中时会存一张调试图像
                       到 logs\login-diagnostics 供人工确认。自动流程在此立即停止，
                       绝不输入账号密码（引擎无法也不允许输入）。
          GatePage     大门页：中央深蓝紫色大门，底部有「点击进入」横条
                       弹窗区域不会有大片纯白
          InWorld      已在游戏世界：右上角有 UID 文字，左上角有小地图圆盘
                       小地图区域（约 90,105 半径 80）有明显的圆形 UI
          Loading      加载中：屏幕中央有百分比数字，整体偏暗

    .OUTPUTS
        'AccountPage' | 'LoginForm' | 'GatePage' | 'InWorld' | 'Loading'
        | 'NoGame' | 'ForegroundLost'
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        # 可选：离线判定模式——直接判定给定图像（合成 Bitmap / 历史截图回归测试用），
        # 不查窗口、不抢前台、不需要游戏运行、不释放传入的 Bitmap；
        # 缺省则截取游戏客户区实时画面（原有行为）。
        [System.Drawing.Bitmap] $Bitmap
    )

    $w = $null
    $bmp = $null
    $gfx = $null
    if ($null -ne $Bitmap) {
        $bmp = $Bitmap
    }
    else {
        $w = Get-GenshinWindow
        if (-not $w) { return 'NoGame' }
    }

    # rumi 2026-11-29 关键修复：截图必须在游戏处于前台时做。
    # 否则 CopyFromScreen 截到的是覆盖在上面的别的窗口（DSH 等），
    # 会拿到完全错误的像素，导致误判。
    if ($null -eq $Bitmap -and -not $w.IsForeground) {
        $fgOk = $false
        try { $fgOk = Set-GenshinForeground -MaxAttempts 3 -DelayMs 300 } catch { }
        if (-not $fgOk) {
            Write-Verbose '无法把游戏切到前台，无法可靠识别画面 → 返回 ForegroundLost'
            return 'ForegroundLost'
        }
        $w = Get-GenshinWindow
        if (-not $w) { return 'NoGame' }
    }

    try {
        if ($null -eq $bmp) {
            Add-Type -AssemblyName System.Drawing -ErrorAction Stop
            $bmp = New-Object System.Drawing.Bitmap($w.ClientWidth, $w.ClientHeight)
            $gfx = [System.Drawing.Graphics]::FromImage($bmp)
            $gfx.CopyFromScreen($w.OriginX, $w.OriginY, 0, 0,
                (New-Object System.Drawing.Size($w.ClientWidth, $w.ClientHeight)))
        }

        # 坐标缩放系数：采样点按 1920x1080 基准给出，图像尺寸不同则按比例换算
        # （实时截图时图像尺寸 == 客户区尺寸，与旧算法完全一致）
        $sx = if ($bmp.Width  -gt 0) { $bmp.Width  / 1920.0 } else { 1.0 }
        $sy = if ($bmp.Height -gt 0) { $bmp.Height / 1080.0 } else { 1.0 }

        # ── 最强判据：右下角 UID 文字 ──────────────────────────────────
        # 实测：游戏世界内右下 (1700..1900, 1030..1070) 是白色 UID 文字；
        #       大门页 / 加载页 / 账号页 那里没有任何文字或 UID。
        # 用「该区域内近白像素数量」判断，比单点更稳。
        $whitePixels = 0
        $samples = 0
        for ($x = 1690; $x -le 1900; $x += 10) {
            for ($y = 1030; $y -le 1070; $y += 8) {
                $px = [int]($x * $sx); $py = [int]($y * $sy)
                if ($px -lt 0 -or $py -lt 0 -or $px -ge $bmp.Width -or $py -ge $bmp.Height) { continue }
                $c = $bmp.GetPixel($px, $py)
                $samples++
                # UID 文字是白色/近白，且要求较高亮度
                if ($c.R -ge 230 -and $c.G -ge 230 -and $c.B -ge 230) { $whitePixels++ }
            }
        }

        # ── 次强判据：左上角小地图 ──────────────────────────────────────
        # 世界内左上 (30..170, 40..190) 是圆形小地图，有明显的亮边/彩色地形；
        # 大门页该区域是天空/云/建筑，没有圆形 UI。
        $mmBrightPixels = 0
        $mmSamples = 0
        for ($x = 40; $x -le 160; $x += 8) {
            for ($y = 50; $y -le 180; $y += 8) {
                $px = [int]($x * $sx); $py = [int]($y * $sy)
                if ($px -lt 0 -or $py -lt 0 -or $px -ge $bmp.Width -or $py -ge $bmp.Height) { continue }
                $c = $bmp.GetPixel($px, $py)
                $mmSamples++
                if (($c.R + $c.G + $c.B) / 3 -ge 200) { $mmBrightPixels++ }
            }
        }

        $uidRatio = if ($samples -gt 0) { $whitePixels / $samples } else { 0 }
        $mmRatio  = if ($mmSamples -gt 0) { $mmBrightPixels / $mmSamples } else { 0 }

        # rumi 2026-11-29 关键修复：排除「白底加载页」。
        # 实测该加载页（点击大门后出现）是纯白背景 + 一排元素图标，且右下角
        # 真的显示 UID 文字 —— 会同时命中 UID 与小地图判据，被误判成 InWorld。
        # 因此先统计整屏「纯白占比」：白底加载页几乎全屏白，游戏世界不会。
        $globalWhite = 0; $globalTotal = 0
        for ($gx = 60; $gx -le 1860; $gx += 60) {
            for ($gy = 60; $gy -le 1020; $gy += 60) {
                $px = [int]($gx * $sx); $py = [int]($gy * $sy)
                if ($px -lt 0 -or $py -lt 0 -or $px -ge $bmp.Width -or $py -ge $bmp.Height) { continue }
                $c = $bmp.GetPixel($px, $py)
                $globalTotal++
                if ($c.R -ge 235 -and $c.G -ge 235 -and $c.B -ge 235) { $globalWhite++ }
            }
        }
        $globalWhiteRatio = if ($globalTotal -gt 0) { $globalWhite / $globalTotal } else { 0 }

        # 大门页：中央有一扇「门」——表现为「中央比两侧暗」的矩形结构。
        # rumi 2026-11-29 修复：不能用底部横条绝对亮度（白天/黑夜差极大），
        # 也不能只用横条相对差（太弱，diff 仅 14）。
        # 实测（夜间版）：中央门区 x900..1050 亮度≈50，两侧 x750/1150 亮度≈76，
        #                 中央明显偏暗；该结构在白天版同样成立（门是深色实体）。
        $centerSum = 0.0; $centerN = 0
        $sideSum   = 0.0; $sideN   = 0
        foreach ($ry in @(460, 500, 540, 580, 620)) {
            $py = [int]($ry * $sy)
            if ($py -lt 0 -or $py -ge $bmp.Height) { continue }
            # 中央门体（x 900..1050）
            for ($x = 900; $x -le 1050; $x += 30) {
                $px = [int]($x * $sx)
                if ($px -lt 0 -or $px -ge $bmp.Width) { continue }
                $c = $bmp.GetPixel($px, $py)
                $centerSum += ($c.R + $c.G + $c.B) / 3.0; $centerN++
            }
            # 左右两侧（x 720..800 与 x 1140..1220）
            foreach ($xr in @(720, 760, 800, 1140, 1180, 1220)) {
                $px = [int]($xr * $sx)
                if ($px -lt 0 -or $px -ge $bmp.Width) { continue }
                $c = $bmp.GetPixel($px, $py)
                $sideSum += ($c.R + $c.G + $c.B) / 3.0; $sideN++
            }
        }
        $centerAvg = if ($centerN -gt 0) { $centerSum / $centerN } else { 0 }
        $sideAvg   = if ($sideN   -gt 0) { $sideSum   / $sideN   } else { 0 }
        # 中央明显比两侧暗（门体是深色的）
        $doorContrast = if ($sideAvg -gt 0) { ($sideAvg - $centerAvg) / $sideAvg } else { 0 }

        # 实测夜间：center≈50 side≈76 → contrast≈0.34
        # 判据：中央比两侧暗 15% 以上，且整体不算太亮（排除账号页白底）
        # rumi 2026-11-30 修复：大门页白占比很高，原先被全屏白判据抢先判成 Loading，
        # 导致卡门 300s 超时。门体是深色实体，门对比度是比白占比更可靠的判据，因此提前。
        # rumi 2026-11-30 加固：门对比度已提前到 InWorld 判据之前，必须额外排除「已在游戏世界」
        # 的情况（世界内中央若为暗色地面/阴影也可能满足门对比度）。
        # 大门页右下角无 UID 白字（uidRatio≈0）、左上无小地图亮边（mmRatio 低），
        # 游戏世界两者至少一个明显偏高。因此 GatePage 要求两者都不像世界内。
        if ($doorContrast -ge 0.15 -and $sideAvg -lt 220 -and
            $uidRatio -lt 0.012 -and $mmRatio -lt 0.22) {
            return 'GatePage'
        }

        # 白底加载页：全屏白占比很高（实测 > 0.8）；游戏世界通常 < 0.1
        if ($globalWhiteRatio -ge 0.55) {
            return 'Loading'
        }

        # 世界内：右下有明显白字（UID）或左上小地图明显偏亮
        if ($uidRatio -ge 0.012 -or $mmRatio -ge 0.22) {
            return 'InWorld'
        }

        # 账号选择弹窗：中心大片纯白
        $whiteCount = 0; $total = 0
        for ($x = 720; $x -le 1200; $x += 30) {
            for ($y = 410; $y -le 690; $y += 20) {
                $px = [int]($x * $sx); $py = [int]($y * $sy)
                if ($px -lt 0 -or $py -lt 0 -or $px -ge $bmp.Width -or $py -ge $bmp.Height) { continue }
                $c = $bmp.GetPixel($px, $py)
                $total++
                if ($c.R -ge 235 -and $c.G -ge 235 -and $c.B -ge 235) { $whiteCount++ }
            }
        }
        $whiteRatio = if ($total -gt 0) { $whiteCount / $total } else { 0 }

        # rumi 2026-11-30 新增：区分「账号密码登录页」与「账号选择页」。
        # 两者都是 miHoYo 白色弹窗、中央白占比都 > 0.45，旧代码一律判成 AccountPage，
        # 导致凭证失效时对着密码输入框乱点 (960,622)，白等 5 分钟超时才报错。
        #
        # 实测数据（2026-11-30，1920x1080，对 6 张真实截图逐一测量）：
        #   密码登录页(v1)  whiteRatio=0.620  borderHits=4/8
        #   密码登录页(v2)  whiteRatio=0.741  borderHits=4/8
        #   大门页          whiteRatio=0.757  borderHits=0/8   ← 白占比也很高！
        #   白底加载页      whiteRatio=0.973  borderHits=0/8
        #   游戏世界        whiteRatio=0.012  borderHits=1/8
        #   page1b          whiteRatio=0.757  borderHits=0/8
        #
        # 结论：**不能用 whiteRatio 区分**（大门页 0.757 与密码页重叠）；
        #       「输入框浅灰边框命中数」区分度极大（密码页恒为 4，其它 0~1）。
        # 因此：只有 borderHits >= 3 才认定是登录弹窗族；否则继续走后面的
        #       大门页 / 世界内判据，不能被白占比抢先 return。
        $borderHits = 0
        # rumi 2026-12-10：记录四个采样点的 RGB（写入诊断摘要，供人工核对误判）
        $borderPixelInfo = [System.Collections.Generic.List[string]]::new()
        if ($whiteRatio -ge 0.45) {
            foreach ($by in @(450, 514)) {
                $py = [int]($by * $sy)
                if ($py -lt 0 -or $py -ge $bmp.Height) { continue }
                foreach ($bx in @(700, 1180)) {
                    $px = [int]($bx * $sx)
                    if ($px -lt 0 -or $px -ge $bmp.Width) { continue }
                    $c = $bmp.GetPixel($px, $py)
                    $borderPixelInfo.Add("($bx,$by)=R$($c.R)G$($c.G)B$($c.B)")
                    # 输入框边框是浅灰（实测 226~241），明显区别于纯白 255
                    if ($c.R -ge 190 -and $c.R -le 248 -and
                        $c.G -ge 190 -and $c.G -le 248 -and
                        $c.B -ge 195 -and $c.B -le 250) {
                        $borderHits++
                    }
                }
            }
        }

        if ($borderHits -ge 3) {
            # 弹窗族：再分「密码登录页」和「账号选择页」。
            # 账号选择页同样有大白底，但**没有输入框**（borderHits≈0），
            # 所以走到这里（borderHits>=3）就是密码登录页。
            # rumi 2026-12-10：命中即存一张失败取证图（每轮运行最多一张；
            # IO 失败只记 Verbose，不影响主流程）。
            [void](Save-GenshinLoginDiagnostic -Bitmap $bmp -Detail ([pscustomobject]@{
                Stage            = 'LoginForm'
                Width            = $bmp.Width
                Height           = $bmp.Height
                UidRatio         = $uidRatio
                MmRatio          = $mmRatio
                GlobalWhiteRatio = $globalWhiteRatio
                DoorContrast     = $doorContrast
                SideAvg          = $sideAvg
                CenterAvg        = $centerAvg
                WhiteRatio       = $whiteRatio
                BorderHits       = $borderHits
                BorderPixels     = ($borderPixelInfo -join '; ')
            }))
            return 'LoginForm'
        }

        if ($whiteRatio -ge 0.45 -and $borderHits -eq 0) {
            # 有大片白但没有输入框：可能是账号选择页（旧判据），也可能是大门页/加载页。
            # 交给后面的「门对比度」「全屏白」判据处理，这里只在白占比很高、
            # 且不像加载页（加载页 globalWhite 会 >= 0.55，前面已 return）时判 AccountPage。
            # 实测账号选择页 centerWhite≈0.55+，大门页 0.757 但**门对比度 >= 0.15**。
            return 'AccountPage'
        }

        # 其余（加载中 / 开门动画 / 黑屏）都算未就绪
        return 'Loading'
    }
    catch {
        Write-Verbose "识别失败：$($_.Exception.Message)"
        return 'Loading'
    }
    finally {
        if ($gfx) { $gfx.Dispose() }
        # 只释放本函数自己截的图；外部传入的 Bitmap 生命周期归调用方（离线测试不锁文件）
        if ($bmp -and $null -eq $Bitmap) { $bmp.Dispose() }
    }
}

function Save-GenshinLoginDiagnostic {
    <#
    .SYNOPSIS
        LoginForm 失败取证（模块私有，不导出）：把触发判定的那一帧截图 + 像素摘要
        保存到 logs\login-diagnostics\yyyyMMdd-HHmmss-<Stage>.png/.txt。

    .DESCRIPTION
        规则（rumi 2026-12-10）：
          · 每轮 Start-GenshinAutoEnter 运行最多写一张（$script:LoginDiagSaved 守卫）；
          · 目录内自动只保留最新 10 对（png+txt），防止无限堆积；
          · 任何文件 IO 失败只 Write-Verbose，绝不影响主流程；
          · PNG 由 Bitmap.Save 直接写出（不经 MemoryStream/FileStream，无额外流
            需要释放），保存后文件不被占用，可随时删除；
          · ⚠ 截图可能含游戏画面，仅本地保存用于诊断，不自动外发/上传/展示；
            .txt 摘要只含像素指标与窗口尺寸，不含账号/凭证文本。

    .PARAMETER Bitmap
        触发判定的原始截图（不释放，生命周期归调用方）。

    .PARAMETER Detail
        判定现场的像素摘要对象（Stage/尺寸/各判据比值/四点 RGB）。

    .PARAMETER Directory
        保存目录（默认 <工程根>\logs\login-diagnostics；测试可指到临时目录）。

    .OUTPUTS
        [string] 保存成功返回 png 路径；跳过或失败返回 $null。
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)][System.Drawing.Bitmap] $Bitmap,
        [Parameter(Mandatory)] $Detail,
        [string] $Directory
    )

    if ($script:LoginDiagSaved) { return $null }   # 每轮运行最多一张
    $script:LoginDiagSaved = $true

    try {
        if ([string]::IsNullOrEmpty($Directory)) { $Directory = $script:LoginDiagDirectory }
        if ([string]::IsNullOrEmpty($Directory)) {
            $Directory = Join-Path (Split-Path -Parent $PSScriptRoot) 'logs\login-diagnostics'
        }
        if (-not (Test-Path -LiteralPath $Directory)) {
            New-Item -ItemType Directory -Path $Directory -Force | Out-Null
        }

        $stamp = (Get-Date).ToString('yyyyMMdd-HHmmss')
        $base  = "$stamp-$($Detail.Stage)"
        $png   = Join-Path $Directory "$base.png"
        $txt   = Join-Path $Directory "$base.txt"

        # Bitmap.Save 直接写文件；写完不持有句柄（无锁），调用方负责释放 Bitmap
        $Bitmap.Save($png, [System.Drawing.Imaging.ImageFormat]::Png)

        $summary = @(
            "time=$stamp"
            "stage=$($Detail.Stage)（像素判定，未OCR；可能为识别误判或登录态失效，需人工看图确认）"
            "clientSize=$($Detail.Width)x$($Detail.Height)"
            "uidRatio=$($Detail.UidRatio) mmRatio=$($Detail.MmRatio) globalWhite=$($Detail.GlobalWhiteRatio)"
            "doorContrast=$($Detail.DoorContrast) sideAvg=$($Detail.SideAvg) centerAvg=$($Detail.CenterAvg)"
            "centerWhite=$($Detail.WhiteRatio) borderHits=$($Detail.BorderHits)"
            "borderPixels=$($Detail.BorderPixels)"
            "note=仅本地诊断用；png 含游戏画面，不自动外发；本摘要不含账号/凭证文本"
        ) -join [Environment]::NewLine
        Set-Content -LiteralPath $txt -Value $summary -Encoding utf8

        # 清理策略：目录内只保留最新 10 对（20 个文件），防止每轮运行无限堆积
        Get-ChildItem -LiteralPath $Directory -File -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTime -Descending | Select-Object -Skip 20 |
            ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force -ErrorAction SilentlyContinue }

        $script:LastLoginDiagPath = $png
        Write-Verbose "已保存 LoginForm 调试图像：$png"
        return $png
    }
    catch {
        Write-Verbose "保存 LoginForm 调试图像失败（忽略，不影响主流程）：$($_.Exception.Message)"
        return $null
    }
}

function Get-GenshinLiveUidForClick {
    <#
    .SYNOPSIS
        读注册表当前 UID（内部用，避免依赖 GenshinCred 模块）。
    #>
    [CmdletBinding()]
    param()
    try {
        $p = Get-ItemProperty 'HKCU:\Software\miHoYo\原神' -ErrorAction Stop
        $raw = $null
        foreach ($name in $p.PSObject.Properties.Name) {
            if ($name -like '__LastUid___*') { $raw = $p.$name; break }
        }
        if ($null -eq $raw) { return $null }
        if ($raw -is [byte[]]) {
            $txt = -join ($raw | ForEach-Object { if ($_ -ge 32 -and $_ -lt 127) { [char]$_ } })
            return $txt.Trim()
        }
        return [string]$raw
    }
    catch { return $null }
}
#endregion

Export-ModuleMember -Function @(
    'Test-IsElevated'
    'Assert-Elevated'
    'Get-GenshinWindow'
    'Set-GenshinForeground'
    'Invoke-GenshinClick'
    'Invoke-AccountPageEnterGame'
    'Invoke-GatePageDoor'
    'Invoke-GatePageBottom'
    'Invoke-ElevatedSelf'
    'Start-GenshinAutoEnter'
    'Get-GenshinLoginStage'
    'Get-GenshinLiveUidForClick'
)

