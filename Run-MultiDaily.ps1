#Requires -Version 7.0
<#
.SYNOPSIS
    原神多账号日常编排器（PowerShell 7）。
.DESCRIPTION
    依序对多个账号执行：恢复凭证快照 → 启动游戏 → 人工/自动点选账号进入 →
    等待进入世界 → 跑 BetterGI 一条龙日常 → 关闭游戏 → 等待 12 秒重新捕获凭证续期。

    依赖 lib\GenshinCred.psm1（凭证引擎，已实测可用）。

    关键现实约束（务必知晓）：
      - 恢复凭据后启动游戏仍需 2 次人工点击（点选账号 + 点「点击进入」大门），
        默认通过 -ManualConfirm 在控制台提示并轮询等待 UID 到位；
      - 游戏运行中会改写注册表凭证，必须在游戏完全退出后 12 秒再捕获；
      - 凭证约 72 小时失效，每次跑完都会重新捕获续期。

    安全边界：
      - 绝不修改 Screenmanager Resolution / IsFullscreen 注册表值；
      - 绝不强杀游戏进程（丢凭证），只用 CloseMainWindow + Alt+F4；
      - 游戏/BetterGI 运行中绝不写注册表（凭证引擎已内置保护，本脚本也不绕过）；
      - 每个账号失败不中断整批，记录后继续。

.PARAMETER ConfigPath
    配置文件路径，默认脚本同目录 accounts.json。
.PARAMETER Accounts
    只跑指定账号 id（逗号分隔，如 "A,C"）；默认全部 enabled。
.PARAMETER Mode
    dry=只打印计划不执行；single=只跑第一个选定账号；full=全流程（默认）。
.PARAMETER SkipBetterGI
    只做切号 + 启动 + 退出，不跑日常（用于验证切号）。
.PARAMETER ManualConfirm
    需要人工点击时在控制台提示并轮询等待；默认 true。
.PARAMETER AutoClick
    尝试用窗口坐标自动点击账号选择窗口；默认 false（不可靠，见说明文档）。
.PARAMETER KeepGameRunning
    跑完不关游戏（跳过凭证续期，因为续期必须在退出后）。
.PARAMETER Force
    跳过安全确认与过期快照拦截。
.PARAMETER Seed
    随机种子（int），默认用当天日期推导，保证同一天可复现。
.PARAMETER WhatIf
    PowerShell 标准：只打印会做什么，不执行。
.EXAMPLE
    .\Run-MultiDaily.ps1 -Mode dry
.EXAMPLE
    .\Run-MultiDaily.ps1 -Accounts A,C -Mode single
.EXAMPLE
    .\Run-MultiDaily.ps1 -SkipBetterGI -Accounts A
.NOTES
    作者：协作脑（Workbody 双脑协作）
    格式：编排器 v1
#>
[CmdletBinding(SupportsShouldProcess, DefaultParameterSetName = 'Run')]
param(
    [Parameter(HelpMessage = '配置文件路径，默认脚本同目录 accounts.json')]
    [string] $ConfigPath,

    [Parameter(HelpMessage = '只跑指定账号 id（逗号分隔）')]
    [string[]] $Accounts,

    [Parameter(HelpMessage = 'dry=只打印；single=只跑第一个；full=全流程')]
    [ValidateSet('dry', 'single', 'full')]
    [string] $Mode = 'full',

    [switch] $SkipBetterGI,

    [Parameter(HelpMessage = '需要人工点击时提示并等待，默认 true')]
    [bool] $ManualConfirm = $true,

    [Parameter(HelpMessage = '自动点击登录页（需管理员权限）。默认开启；-AutoClick:$false 关闭')]
    [bool] $AutoClick = $true,

    [switch] $KeepGameRunning,

    [switch] $Force,

    [Parameter(HelpMessage = '跳过窗口内随机起始延迟（手动测试时用，省去等待）')]
    [switch] $NoStartDelay,

    [Parameter(HelpMessage = '随机种子（默认当天日期推导）')]
    [int] $Seed = 0
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

#region ── 常量与路径 ───────────────────────────────────────────────────────

$ScriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$ModulePath = Join-Path $ScriptRoot 'lib\GenshinCred.psm1'
$DefaultConfigPath = Join-Path $ScriptRoot 'accounts.json'

# 工程根（脚本位于 <root>\ 下）
$RootDir = $ScriptRoot
$LogDir = Join-Path $RootDir 'logs'
$OutDir = Join-Path $RootDir 'out'
$RunsDir = Join-Path $OutDir 'runs'
$StateDir = Join-Path $OutDir 'state'
$CredDir = Join-Path $OutDir 'creds'

# 原神注册表根（只读用途：读分辨率/全屏，绝不写）
$GenshinRegRoot = 'HKCU:\Software\miHoYo\原神'

# 各阶段超时（秒）
$TimeoutGameProcess = 120      # 启动后等进程出现
$TimeoutGameWindow = 180       # 等窗口句柄出现
$TimeoutManualLogin = 900      # 人工点选账号后等 UID 到位（15 分钟）
$TimeoutSettle = 90            # 登录后等凭证/数据落盘（60-90 秒区间取上限）
$TimeoutBgi = 2700             # BetterGI 一条龙超时（45 分钟/账号）
$TimeoutGameExit = 180         # 关游戏后等进程消失
$PostExitCaptureDelay = 12     # 退出后等 12 秒再捕获

# 当前运行 ID（时间戳）
$RunId = Get-Date -Format 'yyyyMMdd-HHmmss'
$RunLogFile = Join-Path $LogDir "run-$RunId.log"
$RunAccountDir = Join-Path $RunsDir $RunId

#endregion

#region ── 日志 ─────────────────────────────────────────────────────────────

$script:LogLines = [System.Collections.Generic.List[string]]::new()

function Write-RunLog {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $Message,
        [ValidateSet('INFO', 'WARN', 'ERROR', 'STEP', 'OK', 'FAIL')]
        [string] $Level = 'INFO'
    )
    $ts = Get-Date -Format 'HH:mm:ss'
    $line = "[$ts] [$Level] $Message"
    $script:LogLines.Add($line)
    $color = switch ($Level) {
        'WARN'  { 'Yellow' }
        'ERROR' { 'Red' }
        'FAIL'  { 'Red' }
        'STEP'  { 'Cyan' }
        'OK'    { 'Green' }
        default { 'Gray' }
    }
    Write-Host $line -ForegroundColor $color
}

function Save-RunLog {
    param([string] $Path)
    if (-not (Test-Path -LiteralPath (Split-Path -Parent $Path))) {
        New-Item -ItemType Directory -Path (Split-Path -Parent $Path) -Force | Out-Null
    }
    Set-Content -LiteralPath $Path -Value $script:LogLines -Encoding utf8NoBOM
}

#endregion

#region ── 工具：控制台 / 随机 / 时间 ───────────────────────────────────────

function Invoke-ShouldProcessGuard {
    <#
    .SYNOPSIS
        统一封装 ShouldProcess：dry / WhatIf 场景下返回 false 表示「不执行」。
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $Action
    )
    # -Mode dry 视为全局 WhatIf
    if ($Mode -eq 'dry') { return $false }
    if ($WhatIfPreference) { return $false }
    return $PSCmdlet.ShouldProcess($Action, '执行')
}

function Get-DailySeed {
    <#
    .SYNOPSIS
        当天默认种子：日期 yyyyMMdd 转 int（同一天恒定、可复现）。
    #>
    param([int] $OverrideSeed)
    if ($OverrideSeed -ne 0) { return $OverrideSeed }
    $d = Get-Date -Format 'yyyyMMdd'
    return [int]$d
}

function New-DeterministicRandom {
    <#
    .SYNOPSIS
        用给定种子构造 System.Random，保证同 seed 同序列。
    #>
    param([int] $S)
    return [System.Random]::new($S)
}

function Get-RandomInt {
    param([System.Random] $Rng, [int] $Min, [int] $Max)
    if ($Max -le $Min) { return $Min }
    return $Rng.Next($Min, $Max + 1)
}

function Get-Shuffled {
    <#
    .SYNOPSIS
        用给定 Rng 做 Fisher-Yates 洗牌，返回新数组（不改原数组）。
    #>
    param([object[]] $Items, [System.Random] $Rng)
    $arr = @($Items)
    for ($i = $arr.Count - 1; $i -gt 0; $i--) {
        $j = $Rng.Next(0, $i + 1)
        $tmp = $arr[$i]; $arr[$i] = $arr[$j]; $arr[$j] = $tmp
    }
    return $arr
}

function Get-IsoNow {
    return [datetime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ss.fffZ', [System.Globalization.CultureInfo]::InvariantCulture)
}

#endregion

#region ── 前置检查 ────────────────────────────────────────────────────────

function Get-ScreenInfo {
    <#
    .SYNOPSIS
        读当前显示器与注册表分辨率/全屏（只读，绝不修改）。
    .OUTPUTS
        { SingleDisplay; Width; Height; Fullscreen; RegWidth; RegHeight; RegFullscreen; Ok; Reason }
    #>
    Add-Type -AssemblyName System.Windows.Forms -ErrorAction SilentlyContinue
    $screens = @([System.Windows.Forms.Screen]::AllScreens)
    $single = ($screens.Count -eq 1)
    $w = $h = $null
    if ($screens.Count -gt 0) {
        $w = $screens[0].Bounds.Width
        $h = $screens[0].Bounds.Height
    }
    $regW = $regH = $regFs = $null
    if (Test-Path -LiteralPath $GenshinRegRoot) {
        $key = Get-Item -LiteralPath $GenshinRegRoot
        $regW = $key.GetValue('Screenmanager Resolution Width_h182942802', $null)
        $regH = $key.GetValue('Screenmanager Resolution Height_h2627697771', $null)
        $regFs = $key.GetValue('Screenmanager Is Fullscreen mode_h3981298716', $null)
    }
    $ok = $single -and ($w -eq 1920) -and ($h -eq 1080)
    $reason = @()
    if (-not $single) { $reason += "显示器数量=$($screens.Count)（期望 1）" }
    if ($w -ne 1920 -or $h -ne 1080) { $reason += "显示器分辨率=${w}x${h}（期望 1920x1080）" }
    if ($regFs -ne 1) { $reason += "注册表全屏=$regFs（期望 1）" }

    return [pscustomobject]@{
        SingleDisplay = $single
        Width         = $w
        Height        = $h
        RegWidth      = $regW
        RegHeight     = $regH
        RegFullscreen = $regFs
        Ok            = $ok
        Reason        = ($reason -join '；')
    }
}

#endregion

#region ── 账号状态（每日只跑一次） ─────────────────────────────────────────

function Get-DayKey {
    # 本地日期做「每天」的边界（符合「每天只跑一次」的直觉）
    return (Get-Date).ToString('yyyyMMdd')
}

function Get-DoneState {
    param([string] $StateFile)
    if (Test-Path -LiteralPath $StateFile) {
        try { return @(Get-Content -LiteralPath $StateFile -Raw | ConvertFrom-Json) } catch { return @() }
    }
    return @()
}

function Add-DoneState {
    param([string] $StateFile, [string] $AccountId)
    $list = @(Get-DoneState -StateFile $StateFile)
    if ($list -notcontains $AccountId) { $list += $AccountId }
    if (-not (Test-Path -LiteralPath (Split-Path -Parent $StateFile))) {
        New-Item -ItemType Directory -Path (Split-Path -Parent $StateFile) -Force | Out-Null
    }
    # 2026-12-10 兼容修复：`$list | ConvertTo-Json` 只有一个元素时会产出【裸 JSON 字符串】
    # （"A" 而不是 ["A"]，PowerShell 管道自动解包单元素数组），与新版 Core（DailyRunner.
    # ReadDoneState 读字符串数组）形成单向断裂。改用 -InputObject 强制按数组序列化：
    # 1 个元素也写 ["A"]，保持原「JSON 字符串数组」schema 不变；Core 侧对旧裸字符串已做读取兼容。
    # 为什么不用 ConvertTo-Json -AsArray：该参数 7.2 才引入，本脚本 #Requires -Version 7.0，
    # 需兼容 7.0/7.1（乃至 5.1 手工拷用）；-InputObject @($list) 全版本行为一致。
    ConvertTo-Json -InputObject @($list) | Set-Content -LiteralPath $StateFile -Encoding utf8NoBOM
}

#endregion

#region ── 凭证快照读取 / 过期判定 ─────────────────────────────────────────

function Get-CredMeta {
    <#
    .SYNOPSIS
        用引擎 Get-GenshinCredSnapshotList 找某快照的元数据。
    .OUTPUTS
        匹配的快照条目或 $null。
    #>
    param([string] $SnapshotName)
    $all = @(Get-GenshinCredSnapshotList -OutDir $CredDir)
    foreach ($c in $all) {
        if ($c.Name -eq $SnapshotName) { return $c }
    }
    return $null
}

function Get-CredentialAgeHours {
    param([string] $SnapshotName)
    $m = Get-CredMeta -SnapshotName $SnapshotName
    if ($null -eq $m) { return $null }
    return $m.AgeHours
}

function Get-GenshinCredencialFingerprint {
    <#
    .SYNOPSIS
        读取 .lkcred 快照，取出登录凭证主值（MIHOYOSDK_ADL_PROD_CN_*）的长度与 SHA256 指纹。
    .DESCRIPTION
        rumi 2026-11-29：用于「续期前后对比」。只解密到内存算哈希，不落盘、不打印内容。
        快照结构：信封 JSON（载荷用 DPAPI 加密）→ 载荷含 uid/deviceFpHex/values[]，
        每个 value 有 name / kind / bytes(base64) / byteLength。
    .OUTPUTS
        PSCustomObject{ Length; Hash } 或 $null（读不到时）。
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $SnapshotName)

    try {
        $path = Join-Path $CredDir ($SnapshotName + '.lkcred')
        if (-not (Test-Path -LiteralPath $path)) { return $null }

        $env = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
        $payload = & (Get-Module GenshinCred) { param($e,$p) Get-GenshinPayloadObject -Envelope $e -ExpectedPath $p } $env $path
        if ($payload -is [array]) { $payload = $payload[0] }

        foreach ($it in $payload.values) {
            if ([string]$it.name -match '^MIHOYOSDK_ADL_PROD_CN_') {
                $bytes = [Convert]::FromBase64String([string]$it.bytes)
                $sha = [System.Security.Cryptography.SHA256]::HashData([byte[]]$bytes)
                $hex = ($sha | ForEach-Object { '{0:x2}' -f $_ }) -join ''
                return [pscustomobject]@{
                    Length = [int]$bytes.Length
                    Hash   = $hex
                    Short  = $hex.Substring(0, 8)
                }
            }
        }
        return $null
    }
    catch {
        Write-Verbose "Get-GenshinCredencialFingerprint 失败（$SnapshotName）：$($_.Exception.Message)"
        return $null
    }
}

#endregion

#region ── 游戏进程 / 窗口 / UID 轮询 ──────────────────────────────────────

function Wait-ProcessAppear {
    param([string] $ProcessName, [int] $TimeoutSec)
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline) {
        $p = Get-Process -Name $ProcessName -ErrorAction SilentlyContinue
        if ($p) { return $p[0] }
        Start-Sleep -Seconds 2
    }
    return $null
}

function Wait-ProcessGone {
    param([string] $ProcessName, [int] $TimeoutSec)
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline) {
        $p = Get-Process -Name $ProcessName -ErrorAction SilentlyContinue
        if (-not $p) { return $true }
        Start-Sleep -Seconds 2
    }
    return $false
}

function Get-GameWindowHandle {
    param([System.Diagnostics.Process] $Proc)
    if ($null -eq $Proc) { return [IntPtr]::Zero }
    $Proc.Refresh()
    return $Proc.MainWindowHandle
}

function Wait-GameWindow {
    param([System.Diagnostics.Process] $Proc, [int] $TimeoutSec)
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline) {
        $h = Get-GameWindowHandle -Proc $Proc
        if ($h -ne [IntPtr]::Zero) { return $h }
        Start-Sleep -Seconds 2
    }
    return [IntPtr]::Zero
}

function Get-LiveUid {
    # 引擎导出函数
    return Get-GenshinLiveUid
}

#endregion

#region ── 自动点击（-AutoClick，尽力而为） ────────────────────────────────

<#
    -AutoClick 的实现在「游戏内 Unity 账号选择窗口」场景下极不可靠：
    Unity 画面不是标准 Win32 控件，无法枚举控件坐标，只能按「固定屏幕坐标」
    模拟鼠标点击，且坐标依赖窗口位置、分辨率、账号槽位排列，点错即跑错号。
    因此：默认 false；即便开启，也只在「窗口在前台且客户区严格 1920x1080」
    的前提下，按 accounts[].pickerSlotIndex 与 pickerClickX/Y 配置坐标去点，
    点完仍回退到轮询 UID 验证（点错会因 UID 不符而失败，不会静默跑错号）。
#>

Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class Win32Click {
    [StructLayout(LayoutKind.Sequential)] public struct CursorPoint {public int X,Y;}
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(CursorPoint p);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out CursorPoint p);
    public static bool OnTarget(IntPtr w,int x,int y){
        CursorPoint p;
        return GetCursorPos(out p) && p.X==x && p.Y==y && WindowFromPoint(p)==w && GetForegroundWindow()==w;
    }
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr hWnd, out RECT rect);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
}
"@

function Get-ClientRectPixels {
    param([IntPtr] $Hwnd)
    $r = New-Object Win32Click+RECT
    [Win32Click]::GetClientRect($Hwnd, [ref]$r) | Out-Null
    return [pscustomobject]@{ W = ($r.Right - $r.Left); H = ($r.Bottom - $r.Top) }
}

function Invoke-AutoClick {
    <#
    .SYNOPSIS
        尽力自动点击账号选择窗口。返回 $true 表示已尝试点击，$false 表示条件不满足未点击。
        点击策略（见说明文档）：
          1. 确认窗口在前台且客户区 = 1920x1080；
          2. 按账号配置的 pickerSlotIndex 推断槽位坐标，缺省用 pickerClickX/Y；
          3. 两次单击（选中账号 + 大门「点击进入」），坐标缺省为大门按钮的固定近似位。
        风险：坐标是硬编码近似，任何窗口偏移/UI 改版都会点错。点错不静默——
        后续轮询 UID 会校验，不符即判定失败并回退人工。
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][IntPtr] $Hwnd,
        [Parameter(Mandatory)][object] $Account
    )
    try {
        $rect = Get-ClientRectPixels -Hwnd $Hwnd
        if ($rect.W -ne 1920 -or $rect.H -ne 1080) {
            Write-RunLog "自动点击跳过：客户区 $($rect.W)x$($rect.H) 非 1920x1080" -Level WARN
            return $false
        }
        [Win32Click]::SetForegroundWindow($Hwnd) | Out-Null
        Start-Sleep -Milliseconds 500

        # 账号槽位坐标：pickerSlotIndex 1..3 → 竖直排列的近似 Y（上中下），X 固定约 960
        $slot = 1
        if ($Account.PSObject.Properties['pickerSlotIndex']) { $slot = [int]$Account.pickerSlotIndex }
        if ($slot -lt 1) { $slot = 1 }
        if ($slot -gt 3) { $slot = 3 }
        # 缺省槽位 Y：窗口中央偏下三档（近似，需实测校准）
        $slotY = @(520, 620, 720)[$slot - 1]
        $slotX = $Account.pickerClickX
        $slotYY = $Account.pickerClickY
        if ($null -eq $slotX -or $slotX -eq 0) { $slotX = 960 }
        if ($null -eq $slotYY -or $slotYY -eq 0) { $slotYY = $slotY }

        Write-RunLog "自动点击：槽位#$slot → ($slotX, $slotYY)" -Level INFO
        if([Win32Click]::GetForegroundWindow() -ne $Hwnd){return $false}
        [Win32Click]::SetCursorPos([int]$slotX, [int]$slotYY) | Out-Null
        Start-Sleep -Milliseconds 300
        if([Win32Click]::GetForegroundWindow() -ne $Hwnd){return $false}
        if(![Win32Click]::OnTarget($Hwnd,$slotX,$slotYY)){return $false}
        [Win32Click]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero) # LEFTDOWN
        Start-Sleep -Milliseconds 80
        [Win32Click]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero) # LEFTUP
        Start-Sleep -Seconds 1

        # 大门「点击进入」按钮（屏幕中央偏下，近似）
        if([Win32Click]::GetForegroundWindow() -ne $Hwnd){return $false}
        [Win32Click]::SetCursorPos(960, 700) | Out-Null
        Start-Sleep -Milliseconds 300
        if([Win32Click]::GetForegroundWindow() -ne $Hwnd){return $false}
        if(![Win32Click]::OnTarget($Hwnd,960,700)){return $false}
        [Win32Click]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
        Start-Sleep -Milliseconds 80
        [Win32Click]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
        return $true
    }
    catch {
        Write-RunLog "自动点击异常：$($_.Exception.Message)" -Level WARN
        return $false
    }
}

#endregion

#region ── 游戏退出（优雅，不强杀） ────────────────────────────────────────

function Stop-GameGracefully {
    <#
    .SYNOPSIS
        优雅关闭游戏：CloseMainWindow → 等待 → 失败再 Alt+F4 → 等待。
        绝不强杀（强杀丢凭证）。
    .OUTPUTS
        $true=已退出；$false=仍存活。
    #>
    param($Owner)
    $procs = @(Get-Process -Name 'YuanShen' -ErrorAction SilentlyContinue)
    if ($procs.Count -eq 0) { return $true }

    if(!$Owner -or $Owner.HasExited -or $procs.Count -ne 1 -or $Owner.Id -ne $procs[0].Id -or
       $Owner.StartTime -ne $procs[0].StartTime -or !$Owner.Path -or $Owner.Path -ne $procs[0].Path){return $false}
    # 1) CloseMainWindow
    foreach ($p in $procs) {
        try { $p.CloseMainWindow() | Out-Null } catch { }
    }
    if (Wait-ProcessGone -ProcessName 'YuanShen' -TimeoutSec 30) { return $true }

    # 2) Alt+F4（通过 .NET SendKeys 不可靠，改用向主窗口发 WM_CLOSE 兜底 + 提示）
    foreach ($p in $procs) {
        $p.Refresh()
        $h = $p.MainWindowHandle
        if ($h -ne [IntPtr]::Zero) {
            try {
                $null = [Win32Click]::SetForegroundWindow($h)
                Add-Type -AssemblyName System.Windows.Forms
                if($Owner.HasExited -or [Win32Click]::GetForegroundWindow() -ne $h){return $false}
                [System.Windows.Forms.SendKeys]::SendWait('%{F4}')
                Start-Sleep -Seconds 2
            } catch { }
        }
    }
    if (Wait-ProcessGone -ProcessName 'YuanShen' -TimeoutSec $TimeoutGameExit) { return $true }

    Write-RunLog "游戏仍未退出（已尝试 CloseMainWindow + Alt+F4，未强杀）" -Level WARN
    return $false
}

#endregion

#region ── 单账号一轮流程 ──────────────────────────────────────────────────

function Invoke-AccountRound {
    <#
    .SYNOPSIS
        对一个账号执行完整一轮（恢复→启动→登录→跑日常→退出→续期）。
    .OUTPUTS
        PSCustomObject 报告（写入 out\runs\<RunId>\<id>.json）。
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object] $Account,
        [Parameter(Mandatory)][object] $Config,
        [Parameter(Mandatory)][object] $Rng
    )

    $id = $Account.id
    $uid = [string]$Account.uid
    $snap = [string]$Account.snapshot
    $rep = [ordered]@{
        accountId     = $id
        uid           = $uid
        snapshot      = $snap
        startedAt     = Get-IsoNow
        endedAt       = $null
        stages        = [ordered]@{}
        restore       = $null
        bgi           = $null
        credential    = [ordered]@{}
        result        = 'pending'
        failureReason = $null
    }
    $sw = [System.Diagnostics.Stopwatch]::StartNew()

    function Set-StageDone($rep, $name, $ms) {
        $rep.stages[$name] = [math]::Round($ms / 1000.0, 1)
    }
    function StageWatch {
        $s = [System.Diagnostics.Stopwatch]::StartNew()
        return $s
    }

    Write-RunLog "══════ 账号 $id (UID $uid) 开始 ══════" -Level STEP

    . (Join-Path $PSScriptRoot 'lib/LoginGuard.ps1')
    $legacyLog=$null
    $guardKey=if([string]::IsNullOrWhiteSpace($uid)){"G:$id"}else{"G:$uid"}
    try { Assert-CruiseReady $PSScriptRoot $guardKey }
    catch {
        $rep.result='skipped'; $rep.failureReason=$_.Exception.Message
        $rep.endedAt=Get-IsoNow
        return $rep
    }
    # 0) 前置：快照存在 + 未过期
    $age = Get-CredentialAgeHours -SnapshotName $snap
    if ($null -eq $age) {
        Write-RunLog "账号 $id：快照 '$snap' 不存在，跳过" -Level FAIL
        $rep.result = 'skipped'; $rep.failureReason = "快照 '$snap' 不存在"
        $rep.endedAt = Get-IsoNow
        return $rep
    }
    $warnHours = [double]$Config.policy.credentialWarnHours
    $expireHours = [double]$Config.policy.credentialExpireHours
    if ($age -gt $expireHours) {
        Write-RunLog "账号 $id：快照已 $([math]::Round($age,1))h，超过 $expireHours h（已过期）" -Level FAIL
        if (-not $Force) {
            Write-RunLog "账号 $id：凭证已过期，跳过（-Force 可强制继续）" -Level FAIL
            $rep.result = 'skipped'; $rep.failureReason = "凭证已过期 $([math]::Round($age,1))h > $expireHours h"
            $rep.endedAt = Get-IsoNow
            return $rep
        }
        Write-RunLog "账号 $id：-Force 指定，忽略过期继续（风险自负）" -Level WARN
    }
    elseif ($age -gt $warnHours) {
        Write-RunLog "账号 $id：快照已 $([math]::Round($age,1))h，接近过期（>${warnHours}h），建议尽快续期" -Level WARN
    }

    # 1) 恢复凭证
    Write-RunLog "账号 $id：恢复凭证快照 $snap" -Level STEP
    $swRestore = StageWatch
    $restoreResult = $null
    try {
        if (Invoke-ShouldProcessGuard -Action "恢复凭证 $snap") {
            $restoreResult = Restore-GenshinCredSnapshot -Name $snap -OutDir $CredDir
            $rep.restore = [ordered]@{
                name       = $restoreResult.Name
                written    = $restoreResult.Written
                changed    = $restoreResult.Changed
                unchanged  = $restoreResult.Unchanged
                skipped    = $restoreResult.SkippedCount
                ageHours   = $restoreResult.SnapshotAgeHours
            }
            Write-RunLog ("账号 $id：恢复完成 written=$($restoreResult.Written) changed=$($restoreResult.Changed) " +
                "skipped=$($restoreResult.SkippedCount)") -Level OK
        }
        else {
            Write-RunLog "账号 $id：[dry/WhatIf] 跳过恢复（将执行 Restore -Name $snap）" -Level INFO
            $rep.restore = [ordered]@{ name = $snap; dryRun = $true }
        }
    }
    catch {
        Write-RunLog "账号 $id：恢复失败，跳过该账号：$($_.Exception.Message)" -Level FAIL
        $rep.result = 'skipped'; $rep.failureReason = "恢复失败：$($_.Exception.Message)"
        $rep.endedAt = Get-IsoNow
        return $rep
    }
    Set-StageDone $rep 'restore' $swRestore.ElapsedMilliseconds

    # 2) 启动游戏
    Write-RunLog "账号 $id：启动游戏" -Level STEP
    $swLaunch = StageWatch
    $gameExe = [string]$Config.game.exe
    $workDir = [string]$Config.game.workDir
    $launchArgs = @()
    $launchArgsDisplay = ''
    try {
        $settingsDir = if ($ConfigPath) { Split-Path -Parent $ConfigPath } else { $PSScriptRoot }
        if (-not $settingsDir) { $settingsDir = $PSScriptRoot }
        $appSettingsFile = Join-Path $settingsDir 'app-settings.json'
        $rawLaunchArgs = ''
        if (Test-Path -LiteralPath $appSettingsFile) {
            $appSettingsObj = Get-Content -LiteralPath $appSettingsFile -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($null -ne $appSettingsObj -and $null -ne $appSettingsObj.PSObject.Properties['GenshinLaunchArgs']) {
                $rawLaunchArgs = [string]$appSettingsObj.GenshinLaunchArgs
            }
        }
        if (-not [string]::IsNullOrWhiteSpace($rawLaunchArgs)) {
            $trimmedArgs = $rawLaunchArgs.Trim()
            if ($trimmedArgs.Length -gt 1024) { throw '启动参数长度不能超过 1024 个字符。' }
            $forbiddenChars = ';|&`<>'
            for ($ci = 0; $ci -lt $trimmedArgs.Length; $ci++) {
                $ch = $trimmedArgs[$ci]
                if ($ch -eq "`r" -or $ch -eq "`n") { throw '启动参数不能包含换行符。' }
                if ($ch -eq [char]0 -or ([char]::IsControl($ch) -and $ch -ne "`t")) { throw '启动参数包含非法控制字符。' }
                if ($forbiddenChars.IndexOf($ch) -ge 0) { throw "启动参数包含不允许的特殊字符「$ch」。" }
                if ($ch -eq '$' -and ($ci + 1) -lt $trimmedArgs.Length -and ($trimmedArgs[$ci + 1] -eq '(' -or $trimmedArgs[$ci + 1] -eq '{')) {
                    throw "启动参数包含不允许的表达式语法「`$$($trimmedArgs[$ci + 1])」。"
                }
            }
            $argList = [System.Collections.Generic.List[string]]::new()
            $curArg = [System.Text.StringBuilder]::new()
            $qChar = [char]0
            $tokStarted = $false
            for ($ci = 0; $ci -lt $trimmedArgs.Length; $ci++) {
                $ch = $trimmedArgs[$ci]
                if ($qChar -eq [char]0) {
                    if ($ch -eq ' ' -or $ch -eq "`t") {
                        if ($tokStarted) {
                            if ($curArg.Length -eq 0) { throw '启动参数包含空的引号项，请检查。' }
                            $argList.Add($curArg.ToString())
                            $null = $curArg.Clear()
                            $tokStarted = $false
                        }
                    }
                    elseif ($ch -eq '"' -or $ch -eq "'") {
                        $qChar = $ch
                        $tokStarted = $true
                    }
                    else {
                        $null = $curArg.Append($ch)
                        $tokStarted = $true
                    }
                }
                else {
                    if ($qChar -eq '"' -and $ch -eq '\' -and ($ci + 1) -lt $trimmedArgs.Length -and ($trimmedArgs[$ci + 1] -eq '"' -or $trimmedArgs[$ci + 1] -eq '\')) {
                        $ci++
                        $null = $curArg.Append($trimmedArgs[$ci])
                    }
                    elseif ($ch -eq $qChar) {
                        $qChar = [char]0
                    }
                    else {
                        $null = $curArg.Append($ch)
                    }
                }
            }
            if ($qChar -ne [char]0) { throw '启动参数中存在未闭合的引号，请检查。' }
            if ($tokStarted) {
                if ($curArg.Length -eq 0) { throw '启动参数包含空的引号项，请检查。' }
                $argList.Add($curArg.ToString())
            }
            $launchArgs = @($argList)
            $launchArgsDisplay = ($launchArgs | ForEach-Object {
                if ($_ -match '\s|"') { '"' + ($_.Replace('\', '\\').Replace('"', '\"')) + '"' } else { $_ }
            }) -join ' '
        }
    }
    catch {
        Write-RunLog "账号 $id：启动参数校验失败：$($_.Exception.Message)" -Level FAIL
        $rep.result = 'failed'; $rep.failureReason = "启动失败：$($_.Exception.Message)"
        $rep.endedAt = Get-IsoNow
        return $rep
    }

    if (Invoke-ShouldProcessGuard -Action "启动游戏 $gameExe") {
        try {
            if ([Diagnostics.Process]::GetProcessesByName("StarRail").Length) { throw "星铁正在运行，不启动原神" }
            $legacyLog=Join-Path $env:USERPROFILE "AppData/LocalLow/miHoYo/原神/output_log.txt"
            $legacyStarted=[datetime]::UtcNow
            if ($launchArgs.Count -gt 0) {
                Write-RunLog "账号 $id：启动原神附加参数：$launchArgsDisplay" -Level INFO
                $psi = [System.Diagnostics.ProcessStartInfo]::new()
                $psi.FileName = $gameExe
                $psi.WorkingDirectory = if ([string]::IsNullOrWhiteSpace($workDir)) { [IO.Path]::GetDirectoryName($gameExe) } else { $workDir }
                $psi.UseShellExecute = $true
                foreach ($a in $launchArgs) { $psi.ArgumentList.Add($a) }
                $startedProc = [System.Diagnostics.Process]::Start($psi)
                # Keep launch evidence until cleanup.
            }
            else {
                Write-RunLog "账号 $id：启动原神（未配置自定义启动参数，按默认方式启动）" -Level INFO
                $startedProc=Start-Process -FilePath $gameExe -WorkingDirectory $workDir -PassThru
            }
            $proc = Wait-ProcessAppear -ProcessName 'YuanShen' -TimeoutSec $TimeoutGameProcess
            if ($null -eq $proc) {
                throw "启动后 $TimeoutGameProcess 秒内未检测到 YuanShen 进程"
            }
            if(!$startedProc -or $startedProc.HasExited -or $startedProc.Id -ne $proc.Id -or $startedProc.Path -ne [IO.Path]::GetFullPath($gameExe)){throw "游戏进程归属未知"}
            $hwnd = Wait-GameWindow -Proc $proc -TimeoutSec $TimeoutGameWindow
            if ($hwnd -eq [IntPtr]::Zero) {
                throw "启动后 $TimeoutGameWindow 秒内窗口句柄仍为 0"
            }
            Write-RunLog "账号 $id：游戏进程 PID=$($proc.Id)，窗口已就绪" -Level OK
        }
        catch {
            Write-RunLog "账号 $id：启动失败：$($_.Exception.Message)" -Level FAIL
            $rep.result = 'failed'; $rep.failureReason = "启动失败：$($_.Exception.Message)"
            $rep.endedAt = Get-IsoNow
            return $rep
        }
    }
    else {
        $drySuffix = if ($launchArgs.Count -gt 0) { " 参数：$launchArgsDisplay" } else { '' }
        Write-RunLog "账号 $id：[dry/WhatIf] 跳过启动（将 Start-Process $gameExe$drySuffix）" -Level INFO
    }
    Set-StageDone $rep 'launch' $swLaunch.ElapsedMilliseconds

    # 3) 自动点掉登录页（账号选择弹窗 / 大门页），等到真正进入世界
    #    rumi 2026-11-29：改用 GenshinClick 模块的全自动方案。
    #    判据必须用「画面识别 InWorld」，不能用注册表 UID —— 恢复凭据时
    #    __LastUid__ 就已经是目标 UID 了，但界面还停在登录页。
    Write-RunLog "账号 $id：自动完成登录页（目标 UID $uid）" -Level STEP

    $swLogin = StageWatch
    $worldConfirmed=$false
    $loginOk = $false
    $autoEnterAvailable = $null -ne (Get-Command 'Start-GenshinAutoEnter' -ErrorAction SilentlyContinue)

    if ($autoEnterAvailable -and $AutoClick) {
        # 全自动：调 GenshinClick 的自动进入（需要管理员权限）
        Write-RunLog "账号 $id：使用 GenshinClick 自动点击登录页" -Level INFO
        try {
            $enterResult = Start-GenshinAutoEnter -OwnerId $startedProc.Id -OwnerTicks $startedProc.StartTime.ToUniversalTime().Ticks -TargetUid $uid `
                -TimeoutSeconds $TimeoutManualLogin -IntervalSeconds 5
            if ($enterResult.Success) {
                $worldConfirmed=$true
                $loginOk = $true
                Write-RunLog ("账号 $id：自动进入成功（阶段=$($enterResult.Stage) 点击=$($enterResult.Clicks) 次 " +
                    "耗时=$($enterResult.ElapsedSeconds)s）") -Level OK
            }
            else {
                Write-RunLog "账号 $id：自动进入未成功 —— $($enterResult.Message)" -Level WARN
                $rep.autoEnter = [ordered]@{
                    success = $false; stage = $enterResult.Stage
                    clicks = $enterResult.Clicks; message = $enterResult.Message
                }
            }
        }
        catch {
            Write-RunLog "账号 $id：自动进入异常：$($_.Exception.Message)" -Level FAIL
            Write-RunLog "账号 $id：可能是权限不足（需管理员），回退到人工等待" -Level WARN
        }
    }
    elseif (-not $autoEnterAvailable) {
        Write-RunLog "账号 $id：[提示] 未加载 GenshinClick 模块，无法自动点击，回退人工" -Level WARN
    }

    if (-not $loginOk) {
        # 回退：人工点选 + 轮询（用画面识别判断，不再用 UID）
        Write-RunLog ("账号 $id：👉 请手动点掉登录页（账号弹窗→「进入游戏」，大门页→点大门）。" +
            " 最多等 $([math]::Round($TimeoutManualLogin/60)) 分钟") -Level WARN

        $deadline = (Get-Date).AddSeconds($TimeoutManualLogin)
        while ((Get-Date) -lt $deadline) {
            if ($autoEnterAvailable) {
                try {
                    if ((Get-GenshinLoginStage) -eq 'InWorld') { $worldConfirmed=$true; $loginOk = $true; break }
                }
                catch {
                    # 识别失败时退回 UID 兜底
                    if ((Get-LiveUid) -eq $uid) { $loginOk = $true; break }
                }
            }
            else {
                if ((Get-LiveUid) -eq $uid) { $loginOk = $true; break }
            }
            Start-Sleep -Seconds 3
        }
    }

    Set-StageDone $rep 'login' $swLogin.ElapsedMilliseconds
    if($legacyLog -and [IO.File]::Exists($legacyLog)){
        try {Assert-CruiseGameLog $legacyLog $legacyStarted $PSScriptRoot $guardKey -WorldConfirmed:$worldConfirmed}
        catch {if($_.Exception.Message -match '登录已失效'){
            $rep.result='failed';$rep.failureReason='登录已失效，账号暂停';$rep.endedAt=Get-IsoNow
            Stop-GameGracefully -Owner $startedProc | Out-Null
            return $rep
        }}
    }

    if (-not $loginOk) {
        Write-RunLog "账号 $id：$([math]::Round($TimeoutManualLogin/60)) 分钟内未能进入游戏，判定失败" -Level FAIL
        $rep.result = 'failed'; $rep.failureReason = "登录超时：未能进入游戏世界（当前 UID=$(Get-LiveUid)）"
        $rep.endedAt = Get-IsoNow
        Stop-GameGracefully -Owner $startedProc | Out-Null
        return $rep
    }

    # 进世界后再确认一次 UID 是否为目标账号
    $worldUid = Get-LiveUid
    if ($worldUid -ne $uid) {
        Write-RunLog "账号 $id：⚠ 已进世界但 UID=$worldUid，与目标 $uid 不一致" -Level FAIL
        $rep.result = 'failed'; $rep.failureReason = "进错账号：期望 $uid 实际 $worldUid"
        $rep.endedAt = Get-IsoNow
        Stop-GameGracefully -Owner $startedProc | Out-Null
        return $rep
    }
    Write-RunLog "账号 $id：已确认进入目标账号 $uid 的世界" -Level OK

    # 4) 等待进入世界稳定（60-90 秒）
    $settleSec = Get-RandomInt -Rng $Rng -Min 60 -Max 90
    Write-RunLog "账号 $id：等待 $settleSec 秒让凭证/数据落盘稳定" -Level INFO
    if (Invoke-ShouldProcessGuard -Action "等待 $settleSec 秒") {
        Start-Sleep -Seconds $settleSec
    }
    Set-StageDone $rep 'settle' $settleSec

    # 5) 跑 BetterGI 日常
    if ($SkipBetterGI) {
        Write-RunLog "账号 $id：-SkipBetterGI，跳过日常" -Level INFO
        $rep.bgi = [ordered]@{ skipped = $true; reason = '-SkipBetterGI' }
    }
    else {
        $bgiRoot = [string]$Account.bettergi.root
        $bgiDragon = [string]$Account.bettergi.oneDragon
        if ([string]::IsNullOrWhiteSpace($bgiRoot)) { $bgiRoot = [string]$Config.bettergi.root }
        if ([string]::IsNullOrWhiteSpace($bgiDragon)) { $bgiDragon = [string]$Config.bettergi.oneDragon }
        $bgiExe = Join-Path $bgiRoot 'BetterGI.exe'

        if (-not (Test-Path -LiteralPath $bgiExe)) {
            Write-RunLog "账号 $id：BetterGI.exe 不存在：$bgiExe，跳过日常" -Level FAIL
            $rep.bgi = [ordered]@{ result = 'failed'; reason = "BetterGI.exe 不存在：$bgiExe" }
        }
        else {
            Write-RunLog "账号 $id：启动 BetterGI 一条龙「$bgiDragon」" -Level STEP
            $swBgi = StageWatch
            $bgiArgs = @('startOneDragon', $bgiDragon)
            if (Invoke-ShouldProcessGuard -Action "启动 BetterGI $($bgiArgs -join ' ')") {
                try {
                    $bgiProc = Start-Process -FilePath $bgiExe -ArgumentList $bgiArgs -WorkingDirectory $bgiRoot -PassThru
                    Write-RunLog "账号 $id：BetterGI PID=$($bgiProc.Id) 已启动，轮询等待完成（最多 $([math]::Round($TimeoutBgi/60)) 分钟）" -Level INFO

                    # 判定完成：BetterGI 进程退出；或游戏被 BGI 收工动作关掉（一条龙收工=关闭游戏）
                    $bgiDone = $false
                    $bgiExitCode = $null
                    $bDeadline = (Get-Date).AddSeconds($TimeoutBgi)
                    while ((Get-Date) -lt $bDeadline) {
                        $bAlive = Get-Process -Id $bgiProc.Id -ErrorAction SilentlyContinue
                        $gameAlive = Get-Process -Name 'YuanShen' -ErrorAction SilentlyContinue
                        if (-not $bAlive) {
                            $bgiDone = $true
                            $bgiExitCode = $bgiProc.ExitCode
                            Write-RunLog "账号 $id：BetterGI 进程已退出（exit=$bgiExitCode），判定完成" -Level OK
                            break
                        }
                        if (-not $gameAlive) {
                            $bgiDone = $true
                            Write-RunLog "账号 $id：检测到游戏已被 BetterGI 收工动作关闭，判定完成" -Level OK
                            break
                        }
                        Start-Sleep -Seconds 5
                    }
                    if (-not $bgiDone) {
                        Write-RunLog "账号 $id：BetterGI 超时（$([math]::Round($TimeoutBgi/60)) 分钟）" -Level FAIL
                        $rep.bgi = [ordered]@{ result = 'timeout'; exitCode = $bgiExitCode }
                    }
                    else {
                        $rep.bgi = [ordered]@{ result = 'success'; exitCode = $bgiExitCode }
                    }
                }
                catch {
                    Write-RunLog "账号 $id：BetterGI 启动失败：$($_.Exception.Message)" -Level FAIL
                    $rep.bgi = [ordered]@{ result = 'failed'; reason = $_.Exception.Message }
                }
            }
            else {
                Write-RunLog "账号 $id：[dry/WhatIf] 跳过 BetterGI（将启动 $bgiExe startOneDragon `"$bgiDragon`"）" -Level INFO
                $rep.bgi = [ordered]@{ result = 'dryRun' }
            }
            Set-StageDone $rep 'bgi' $swBgi.ElapsedMilliseconds
        }
    }

    # 6) 确保游戏完全退出
    if ($KeepGameRunning) {
        Write-RunLog "账号 $id：-KeepGameRunning，不关游戏（跳过凭证续期）" -Level WARN
        $rep.result = 'done_no_renewal'
        $rep.failureReason = '-KeepGameRunning：未退出游戏，无法续期凭证'
    }
    else {
        Write-RunLog "账号 $id：确保游戏完全退出" -Level STEP
        $swExit = StageWatch
        if (Invoke-ShouldProcessGuard -Action '关闭游戏') {
            $exited = Stop-GameGracefully -Owner $startedProc
            if (-not $exited) {
                Write-RunLog "账号 $id：游戏未退出，跳过凭证续期（避免写坏）" -Level FAIL
                $rep.result = 'failed'; $rep.failureReason = '游戏未能退出，无法续期凭证'
                $rep.endedAt = Get-IsoNow
                return $rep
            }
        }
        Set-StageDone $rep 'exit' $swExit.ElapsedMilliseconds

        # 7) 等 12 秒重新捕获续期
        Write-RunLog "账号 $id：退出后等待 $PostExitCaptureDelay 秒，重新捕获凭证续期" -Level STEP
        if (Invoke-ShouldProcessGuard -Action "等待 $PostExitCaptureDelay 秒") {
            Start-Sleep -Seconds $PostExitCaptureDelay
        }

        # rumi 2026-11-29: 续期前记录凭证主值的长度 + SHA256 指纹（只读，不解密敏感内容）
        $credBefore = Get-CredMeta -SnapshotName $snap
        $lenBefore = $null
        $hashBefore = $null
        if ($null -ne $credBefore) {
            $cred = Get-GenshinCredencialFingerprint -SnapshotName $snap
            if ($null -ne $cred) {
                $lenBefore = $cred.Length
                $hashBefore = $cred.Hash
            }
        }

        $renew = $null
        $renewOk = $false
        try {
            if (Invoke-ShouldProcessGuard -Action "续期快照 $snap") {
                Assert-CruiseReady $PSScriptRoot $guardKey
                $log=Get-Item -LiteralPath $legacyLog -ErrorAction Stop
                if(!$log.Length -or $log.LastWriteTimeUtc -lt $legacyStarted){throw '缺少本轮可读游戏日志，保留原凭证'}
                Assert-CruiseGameLog $legacyLog $legacyStarted $PSScriptRoot $guardKey -WorldConfirmed:$worldConfirmed
                $renew = New-GenshinCredSnapshot -Name $snap -Scope Identity -OutDir $CredDir -ExpectedUid $uid -Force
                $renewUid = [string]$renew.Uid
                if ($renewUid -eq $uid) {
                    Write-RunLog "账号 $id：续期成功（UID=$renewUid，值数=$($renew.ValueCount)）" -Level OK
                    $renewOk = $true
                }
                else {
                    Write-RunLog "账号 $id：续期快照 UID=$renewUid 与目标 $uid 不一致！" -Level FAIL
                }
            }
            else {
                Write-RunLog "账号 $id：[dry/WhatIf] 跳过续期（将 New-GenshinCredSnapshot -Name $snap -Scope Identity -Force）" -Level INFO
                $renew = [ordered]@{ dryRun = $true; Name = $snap }
                $renewOk = $true
            }
        }
        catch {
            Write-RunLog "账号 $id：续期失败：$($_.Exception.Message)" -Level FAIL
        }

        # 续期后新快照的凭证主值长度 + 哈希
        $lenAfter = $null
        $hashAfter = $null
        if ($renewOk -and -not ($renew -is [hashtable] -and $renew.dryRun)) {
            $cred = Get-GenshinCredencialFingerprint -SnapshotName $snap
            if ($null -ne $cred) {
                $lenAfter = $cred.Length
                $hashAfter = $cred.Hash
            }
        }

        $rep.credential = [ordered]@{
            renewed     = $renewOk
            lenBefore   = $lenBefore
            lenAfter    = $lenAfter
            hashBefore  = $hashBefore
            hashAfter   = $hashAfter
            changed     = if ($hashBefore -and $hashAfter) { $hashBefore -ne $hashAfter } else { $null }
            newUid      = if ($renew -and $renew.PSObject.Properties['Uid']) { [string]$renew.Uid } else { $null }
        }

        if ($renewOk) {
            $rep.result = 'success'
        }
        else {
            $rep.result = 'partial'
            $rep.failureReason = '凭证续期未成功（或 UID 校验不一致）'
        }
    }

    $rep.endedAt = Get-IsoNow
    Write-RunLog "══════ 账号 $id 结束：$($rep.result)（总耗时 $([math]::Round($sw.ElapsedMilliseconds/1000,1))s）══════" -Level $(if ($rep.result -eq 'success') { 'OK' } else { 'WARN' })
    return $rep
}

#endregion

#region ── 主流程 ──────────────────────────────────────────────────────────

function Main {
    # 解析配置路径
    if ([string]::IsNullOrWhiteSpace($ConfigPath)) { $ConfigPath = $DefaultConfigPath }
    if (-not (Test-Path -LiteralPath $ConfigPath)) {
        throw "配置文件不存在：$ConfigPath"
    }

    # 导入凭证引擎
    if (-not (Test-Path -LiteralPath $ModulePath)) {
        throw "凭证引擎模块不存在：$ModulePath"
    }
    Import-Module $ModulePath -Force

    # 导入自动点击模块（可选；缺失则只能人工点登录页）
    $ClickModulePath = Join-Path $ScriptRoot 'lib\GenshinClick.psm1'
    if (Test-Path -LiteralPath $ClickModulePath) {
        try {
            Import-Module $ClickModulePath -Force -ErrorAction Stop
            # 提前告知权限状态，避免跑到一半才发现点不动
            $elevated = Test-IsElevated
            if ($AutoClick -and -not $elevated) {
                Write-RunLog ('⚠ 当前进程非管理员：自动点击会被 UIPI 拦截（SetCursorPos 会返回 False）。' +
                    '请用管理员身份运行本脚本，否则每账号都要人工点登录页。') -Level WARN
            }
            elseif ($AutoClick -and $elevated) {
                Write-RunLog '已加载 GenshinClick（管理员权限，自动点击可用）' -Level OK
            }
        }
        catch {
            Write-RunLog "GenshinClick 模块加载失败：$($_.Exception.Message)（将回退人工点击）" -Level WARN
        }
    }
    else {
        Write-RunLog "未找到 $ClickModulePath，无法自动点击登录页" -Level WARN
    }

    # 读配置
    $config = Get-Content -LiteralPath $ConfigPath -Raw | ConvertFrom-Json
    if ($Mode -ne 'dry' -and !$WhatIfPreference) {
        $exe = [string]$config.game.exe
        if (!$exe -or ![IO.Path]::IsPathFullyQualified($exe) -or [IO.Path]::GetFileName($exe) -ine 'YuanShen.exe' -or ![IO.File]::Exists($exe)) {
            throw '原神游戏路径不可用，请在原神设置中选择 YuanShen.exe 并保存。'
        }
        if (!$config.game.workDir) { $config.game.workDir = [IO.Path]::GetDirectoryName($exe) }
        if (![IO.Directory]::Exists($config.game.workDir)) { throw '原神工作目录不存在，请重新保存原神游戏路径。' }
    }
    $policy = $config.policy

    # 选定账号
    $allAccounts = @($config.accounts | Where-Object { $_.enabled })
    if ($Accounts -and $Accounts.Count -gt 0) {
        $wanted = @($Accounts | ForEach-Object { $_.Trim() } | Where-Object { $_ })
        $selected = @($allAccounts | Where-Object { $wanted -contains $_.id })
        $missing = @($wanted | Where-Object { -not (@($selected | ForEach-Object { $_.id }) -contains $_) })
        if ($missing.Count -gt 0) {
            Write-RunLog "指定的账号不存在或未启用：$($missing -join ',')" -Level WARN
        }
    }
    else {
        $selected = @($allAccounts)
    }
    if ($selected.Count -eq 0) {
        Write-RunLog "没有可运行的账号" -Level WARN
        return
    }
    if ($Mode -eq 'single') {
        $selected = @($selected[0])
    }
    if ($policy.maxAccountsPerDay -and $selected.Count -gt [int]$policy.maxAccountsPerDay) {
        Write-RunLog "账号数 $($selected.Count) 超过 maxAccountsPerDay=$($policy.maxAccountsPerDay)，截断" -Level WARN
        $selected = @($selected | Select-Object -First ([int]$policy.maxAccountsPerDay))
    }

    # 每日只跑一次：过滤已完成账号
    $dayKey = Get-DayKey
    $stateFile = Join-Path $StateDir "$dayKey.json"
    $doneList = @(Get-DoneState -StateFile $stateFile)
    $filtered = @()
    foreach ($a in $selected) {
        if ($doneList -contains $a.id) {
            Write-RunLog "账号 $($a.id) 今天已跑过（$stateFile），跳过" -Level INFO
        }
        else {
            $filtered += $a
        }
    }
    $selected = @($filtered)
    if ($selected.Count -eq 0) {
        Write-RunLog "所有选定账号今天都已跑过，无任务" -Level INFO
        return
    }

    # 种子 + 随机顺序
    $seed = Get-DailySeed -OverrideSeed $Seed
    $rng = New-DeterministicRandom -S $seed
    Write-RunLog "随机种子 = $seed（0 表示由当天日期 $dayKey 推导）" -Level INFO

    if ($policy.randomizeOrder) {
        $selected = @(Get-Shuffled -Items $selected -Rng $rng)
        Write-RunLog "已随机打乱账号顺序：$(($selected | ForEach-Object { $_.id }) -join ',')" -Level INFO
    }

    # 每个账号的随机间隔（gapMinutesMin~Max）
    $gaps = @()
    for ($i = 0; $i -lt $selected.Count - 1; $i++) {
        if ($policy.PSObject.Properties['gapEnabled'] -and !$policy.gapEnabled) {
            $gaps += 0
        } else {
            $gaps += Get-RandomInt -Rng $rng -Min ([int]$policy.gapMinutesMin) -Max ([int]$policy.gapMinutesMax)
        }
    }

    # rumi 2026-11-29: 防风控——dailyWindow 内随机起始延迟
    # 若当前时间早于窗口开始，随机等到窗口内某时刻；若已在窗口内，随机再等一小段（不超过窗口剩余）
    $startDelayMin = 0
    if ($policy.dailyWindow -and $policy.dailyWindow.startHour -ne $null -and $policy.dailyWindow.endHour -ne $null) {
        try {
            $startH = [int]$policy.dailyWindow.startHour
            $endH = [int]$policy.dailyWindow.endHour
            $now = Get-Date
            $winStart = $now.Date.AddHours($startH)
            $winEnd = $now.Date.AddHours($endH)
            if ($now -lt $winStart) {
                # 窗口还没开始：从窗口开始起，随机取一个偏移（0 ~ 窗口长度*0.4，避免总在同一时刻）
                $spanMin = [int](($winEnd - $winStart).TotalMinutes)
                $offset = Get-RandomInt -Rng $rng -Min 0 -Max ([math]::Max(1, [int]($spanMin * 0.4)))
                $startDelayMin = [int](($winStart - $now).TotalMinutes) + $offset
                Write-RunLog "防风控：当前早于执行窗口 ${startH}:00-${endH}:00，将在 $startDelayMin 分钟后开始（随机）" -Level INFO
            }
            elseif ($now -lt $winEnd) {
                $remainMin = [int](($winEnd - $now).TotalMinutes)
                if ($remainMin -gt 3) {
                    $startDelayMin = Get-RandomInt -Rng $rng -Min 0 -Max ([math]::Max(1, [int]($remainMin * 0.3)))
                    if ($startDelayMin -gt 0) {
                        Write-RunLog "防风控：窗口内随机延迟 $startDelayMin 分钟后开始" -Level INFO
                    }
                }
            }
            else {
                Write-RunLog "⚠ 当前已晚于执行窗口 ${startH}:00-${endH}:00，将立即开始（如需严格窗口请明日再跑）" -Level WARN
            }
        }
        catch {
            Write-RunLog "dailyWindow 解析失败，跳过起始延迟：$($_.Exception.Message)" -Level WARN
        }
    }

    # 前置检查（只读，dry 也执行并打印）
    Write-RunLog "── 前置检查 ──" -Level STEP
    $screen = Get-ScreenInfo
    Write-RunLog ("显示器：数量=" + $(if ($screen.SingleDisplay) { '1' } else { '>1' }) +
        " 分辨率=$($screen.Width)x$($screen.Height) 注册表全屏=$($screen.RegFullscreen)") -Level INFO
    if (-not $screen.Ok) {
        Write-RunLog "⚠ 显示环境不满足 1920x1080 全屏：$($screen.Reason)（不修改，仅警告）" -Level WARN
    }
    else {
        Write-RunLog "显示环境 OK：单屏 1920x1080 全屏" -Level OK
    }

    $gameRun = Test-GenshinGameRunning
    if ($gameRun.Running) {
        Write-RunLog "⚠ 检测到游戏/BetterGI 进程在运行，切号/恢复会被凭证引擎拒绝；请先完全退出" -Level WARN
    }
    else {
        Write-RunLog "无游戏/BetterGI 进程在运行" -Level OK
    }

    # 逐账号快照过期状态（打印计划）
    Write-RunLog "── 计划（$($selected.Count) 个账号）──" -Level STEP
    foreach ($a in $selected) {
        $age = Get-CredentialAgeHours -SnapshotName $a.snapshot
        $status = if ($null -eq $age) { '快照缺失' }
        elseif ($age -gt [double]$policy.credentialExpireHours) { "已过期 $([math]::Round($age,1))h" }
        elseif ($age -gt [double]$policy.credentialWarnHours) { "接近过期 $([math]::Round($age,1))h" }
        else { "正常 $([math]::Round($age,1))h" }
        Write-RunLog "  账号 $($a.id) (UID $($a.uid)) 快照=$($a.snapshot) → $status" -Level INFO
    }

    # dry：打印间隔计划后直接返回（不执行任何动作）
    if ($Mode -eq 'dry') {
        Write-RunLog "── [dry] 账号间隔计划 ──" -Level STEP
        if ($startDelayMin -gt 0) {
            Write-RunLog "  [dry] 起始随机延迟 $startDelayMin 分钟（防风控）" -Level INFO
        }
        for ($i = 0; $i -lt $selected.Count - 1; $i++) {
            Write-RunLog "  账号 $($selected[$i].id) → 间隔 $($gaps[$i]) 分钟后 → 账号 $($selected[$i+1].id)" -Level INFO
        }
        Write-RunLog "[dry] 演练结束：未执行任何动作（未启动游戏、未写注册表、未跑 BetterGI）" -Level OK
        Save-RunLog -Path $RunLogFile
        return
    }

    # 安全确认（非 dry 且非 Force）
    if (-not $Force -and $Mode -ne 'dry') {
        Write-RunLog "即将开始全流程：$(($selected | ForEach-Object { $_.id }) -join ',')" -Level WARN
        if ($startDelayMin -gt 0) {
            Write-RunLog "（开头会先随机等待 $startDelayMin 分钟以规避固定时间模式）" -Level INFO
        }
        $answer = Read-Host "确认开始？输入 y 继续（或 -Force 跳过确认，或 Ctrl+C 取消）"
        if ($answer -ne 'y') {
            Write-RunLog "用户取消" -Level INFO
            Save-RunLog -Path $RunLogFile
            return
        }
    }

    # rumi 2026-11-29: 执行随机起始延迟（防风控，避免每天同一分钟启动）
    if ($NoStartDelay) {
        Write-RunLog '已指定 -NoStartDelay，跳过起始随机延迟（手动测试模式）' -Level INFO
        $startDelayMin = 0
    }
    if ($startDelayMin -gt 0) {
        Write-RunLog "防风控：随机等待 $startDelayMin 分钟后开始第一轮…" -Level INFO
        Start-Sleep -Seconds ($startDelayMin * 60)
    }

    # 主循环
    New-Item -ItemType Directory -Path $RunAccountDir -Force -ErrorAction SilentlyContinue | Out-Null
    $reports = @()
    for ($i = 0; $i -lt $selected.Count; $i++) {
        $a = $selected[$i]
        $rep = Invoke-AccountRound -Account $a -Config $config -Rng $rng

        # 写单账号报告
        $repJson = $rep | ConvertTo-Json -Depth 6
        $repPath = Join-Path $RunAccountDir "$($a.id).json"
        try {
            Set-Content -LiteralPath $repPath -Value $repJson -Encoding utf8NoBOM
        } catch { }

        # 标记今日已完成（无论成败都标记，避免重复跑；失败由结果体现）
        if ($rep.result -in @('success', 'partial', 'done_no_renewal')) {
            Add-DoneState -StateFile $stateFile -AccountId $a.id
        }

        $reports += $rep

        # 账号间隔（最后一个不睡）
        if ($i -lt $selected.Count - 1) {
            $gap = $gaps[$i]
            Write-RunLog "账号 $($a.id) 完成，间隔 $gap 分钟后继续下一账号" -Level INFO
            Start-Sleep -Seconds ($gap * 60)
        }
    }

    # 汇总表
    Write-RunLog "" -Level INFO
    Write-RunLog "══════ 汇总 ══════" -Level STEP
    Write-RunLog ("{0,-3} {1,-12} {2,-8} {3,-10} {4}" -f 'ID', 'UID', '结果', '切号', '备注') -Level INFO
    foreach ($r in $reports) {
        $restoreTxt = if ($r.restore -and $r.restore.PSObject.Properties['written']) { "W$($r.restore.written)/C$($r.restore.changed)" } else { '-' }
        $note = $r.failureReason
        Write-RunLog ("{0,-3} {1,-12} {2,-8} {3,-10} {4}" -f $r.accountId, $r.uid, $r.result, $restoreTxt, $note) -Level INFO
    }

    Write-RunLog "运行 ID = $RunId" -Level INFO
    Save-RunLog -Path $RunLogFile
}

$gameLease = $null
try {
    if ($Mode -ne 'dry') {
        [void][IO.Directory]::CreateDirectory($OutDir)
        $gameLease = [IO.File]::Open((Join-Path $OutDir 'game.lock'),'OpenOrCreate','ReadWrite','None')
        if ([Diagnostics.Process]::GetProcessesByName('StarRail').Length) { throw '星铁正在运行，原神任务已取消' }
    }
    Main
} finally {
    if ($null -ne $gameLease) { $gameLease.Dispose() }
}
