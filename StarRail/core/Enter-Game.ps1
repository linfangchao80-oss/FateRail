#Requires -Version 7.0
<#
.SYNOPSIS
    B2 主入口：③启动游戏 + 自动点掉登录页/公告/「点击进入」→ ④InWorld 判定
    → ⑤UID 核对 → ⑥切前台 / 全屏 1920x1080 后主动让出前台。
.DESCRIPTION
    本阶段（B2）只做第 1 段的 ③④⑤⑥：
      ③ 启动 E:\Star Rail Game\StarRail.exe，自动点掉登录页/公告/「点击进入」（绝不输入账号密码）；
      ④ InWorld 判定（必要条件 1：进程+前台+客户区 16:9>=1920x1080；必要条件 2：注册表
         App_LastUserID_*（REG_DWORD）== 目标 UID；充分条件：画面判据任一命中且连续 2 次采样确认）；
      ⑤ 确认当前登录 UID == 目标 UID（只读，B1 的函数语义）；
      ⑥ 把游戏切到前台、全屏 1920x1080（**只验证不改分辨率**），随后本软件主动让出前台、不再抢焦点。
    超时未达 InWorld → 按「第 5 步失败」处理，失败退出，绝不交棒（m7a 交棒是 C 阶段，本脚本不涉及）。
    本脚本**不写任何注册表**（切号/恢复凭证是 B1 的事），只读 App_LastUserID_* 做核对。
.PARAMETER TargetUid
    目标账号 UID（必填）。与注册表 App_LastUserID_*（REG_DWORD）比对。
.PARAMETER TimeoutSeconds
    【新写③】InWorld 判定总超时，默认 180 秒（可配）。
.PARAMETER IntervalSeconds
    采样/点击间隔（默认 6 秒）。
.PARAMETER GameExe
    游戏可执行文件（可选；未传时依次读取环境变量 STARRAIL_GAME_EXE、StarRail\settings.json、app-settings.json 的 StarRailExe，最后回退 E:\Star Rail Game\StarRail.exe）。
.PARAMETER NoSelfElevate
    测试用：不做自动提权重启（调用方自行保证提权）。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^\d+$')][string] $TargetUid,
    [int] $TimeoutSeconds = 180,
    [int] $IntervalSeconds = 6,
    [int] $MaxClicks = 20,
    [int] $ConfirmSamples = 2,
    [string] $GameExe = '',
    [string] $VerifySnapshot = '',
    [switch] $NoSelfElevate,
    # 自提权重启内部参数（外部不要传）
    [string] $SelfOutLog,
    [string] $SelfExitFile
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$cruiseRoot=Split-Path -Parent $root
. (Join-Path $cruiseRoot 'lib/LoginGuard.ps1')
Assert-CruiseReady $cruiseRoot "R:$TargetUid" $VerifySnapshot

function Resolve-StarRailGameExe {
    param(
        [string] $Explicit,
        [Parameter(Mandatory)][string] $StarRailRoot
    )
    $candidate = $Explicit
    if ([string]::IsNullOrWhiteSpace($candidate)) {
        $candidate = [Environment]::GetEnvironmentVariable('STARRAIL_GAME_EXE')
    }
    if ([string]::IsNullOrWhiteSpace($candidate)) {
        $srSettings = Join-Path $StarRailRoot 'settings.json'
        if (Test-Path -LiteralPath $srSettings -PathType Leaf) {
            try {
                $obj = Get-Content -LiteralPath $srSettings -Raw -Encoding UTF8 | ConvertFrom-Json
                foreach ($key in 'gameExe', 'starRailExe') {
                    $prop = $obj.PSObject.Properties | Where-Object { $_.Name -ieq $key } | Select-Object -First 1
                    if ($null -ne $prop -and -not [string]::IsNullOrWhiteSpace([string]$prop.Value)) {
                        $candidate = [string]$prop.Value
                        break
                    }
                }
            } catch { }
        }
    }
    if ([string]::IsNullOrWhiteSpace($candidate)) {
        $appSettings = Join-Path (Split-Path -Parent $StarRailRoot) 'app-settings.json'
        if (Test-Path -LiteralPath $appSettings -PathType Leaf) {
            try {
                $obj = Get-Content -LiteralPath $appSettings -Raw -Encoding UTF8 | ConvertFrom-Json
                $prop = $obj.PSObject.Properties | Where-Object { $_.Name -ieq 'StarRailExe' } | Select-Object -First 1
                if ($null -ne $prop -and -not [string]::IsNullOrWhiteSpace([string]$prop.Value)) {
                    $candidate = [string]$prop.Value
                }
            } catch { }
        }
    }
    if ([string]::IsNullOrWhiteSpace($candidate)) {
        $candidate = 'E:\Star Rail Game\StarRail.exe'
    }
    $candidate = $candidate.Trim().Trim('"')
    if (Test-Path -LiteralPath $candidate -PathType Container) {
        $candidate = Join-Path $candidate 'StarRail.exe'
    }
    return $candidate
}

$GameExe = Resolve-StarRailGameExe -Explicit $GameExe -StarRailRoot $root

# ── 自提权：星铁以管理员权限运行，点击/切前台必须提权（UIPI）────────────────
if (-not $NoSelfElevate) {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    $pr = New-Object Security.Principal.WindowsPrincipal($id)
    if (-not $pr.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        $stamp = (Get-Date).ToString('yyyyMMdd-HHmmss')
        $outLog = Join-Path $root "logs\enter-game-$stamp.elev.log"
        $exitFile = Join-Path $root "logs\enter-game-$stamp.elev.exit"
        $argList = @('-NoProfile', '-WindowStyle', 'Hidden', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath,
                     '-TargetUid', $TargetUid,
                     '-TimeoutSeconds', "$TimeoutSeconds", '-IntervalSeconds', "$IntervalSeconds",
                     '-MaxClicks', "$MaxClicks", '-ConfirmSamples', "$ConfirmSamples",
                     '-GameExe', $GameExe, '-NoSelfElevate',
                     '-SelfOutLog', $outLog, '-SelfExitFile', $exitFile)
        # Start-Process -ArgumentList 不会给含空格参数加引号（会破坏参数绑定）——手动补引号
        $argList = @($argList | ForEach-Object {
            if ($_ -match '[\s"]') { '"' + ($_ -replace '"', '\"') + '"' } else { $_ }
        })
        Write-Host "[Enter-Game] 非管理员，自提权重启（UAC 零确认配置实测可用）…"
        $p = Start-Process -FilePath 'pwsh' -ArgumentList $argList -Verb RunAs -PassThru
        # 转发提权进程的输出（落盘文件 tail），并等待退出码
        $read = 0
        while (-not $p.HasExited -or (Test-Path -LiteralPath $exitFile) -eq $false) {
            Start-Sleep -Milliseconds 500
            if (Test-Path -LiteralPath $outLog) {
                $fs = [System.IO.File]::Open($outLog, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
                try {
                    if ($fs.Length -gt $read) {
                        $fs.Seek($read, [System.IO.SeekOrigin]::Begin) | Out-Null
                        $buf = New-Object byte[] ($fs.Length - $read)
                        $n = $fs.Read($buf, 0, $buf.Length)
                        if ($n -gt 0) {
                            $text = [System.Text.Encoding]::UTF8.GetString($buf, 0, $n)
                            Write-Host $text -NoNewline
                            $read += $n
                        }
                    }
                } finally { $fs.Dispose() }
            }
            if ($p.HasExited -and (Test-Path -LiteralPath $exitFile)) { break }
            if ($p.HasExited -and -not (Test-Path -LiteralPath $exitFile)) {
                Write-Host '[Enter-Game] 提权进程退出但未写退出码文件（可能被拦截）'
                break
            }
        }
        $code = 1
        if (Test-Path -LiteralPath $exitFile) { $code = [int](Get-Content -LiteralPath $exitFile -Raw).Trim() }
        exit $code
    }
}

Import-Module (Join-Path $root 'lib\Audit.psm1')
Import-Module (Join-Path $root 'lib\StarRailCred.psm1')
Import-Module (Join-Path $root 'lib\StarRailClick.psm1')

# ── 日志（绝不写任何凭证明文，只写元数据）────────────────────────────────
$logDir = Join-Path $root 'logs'
if (-not (Test-Path -LiteralPath $logDir)) { New-Item -ItemType Directory -Path $logDir -Force | Out-Null }
$logFile = Join-Path $logDir ('enter-game-' + (Get-Date).ToString('yyyyMMdd') + '.log')
function Write-EnterLog([string] $Message) {
    $line = '[' + (Get-Date).ToString('yyyy-MM-dd HH:mm:ss') + '] ' + $Message
    Add-Content -LiteralPath $logFile -Value $line -Encoding utf8NoBOM
    Write-Host $line
    if ($SelfOutLog) { Add-Content -LiteralPath $SelfOutLog -Value $line -Encoding utf8NoBOM }
}

$exitCode = 0
$evidenceDir = Join-Path $root ('logs\inworld-evidence\' + (Get-Date).ToString('yyyyMMdd-HHmmss'))
$resultPath = Join-Path $root 'out\enter-game-last-result.json'
$gamePid = $null; $gameStartTime = $null
$launchAt = $null

function Write-ResultJson($resultObj) {
    if (-not (Test-Path -LiteralPath (Split-Path -Parent $resultPath))) {
        New-Item -ItemType Directory -Path (Split-Path -Parent $resultPath) -Force | Out-Null
    }
    $resultObj | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $resultPath -Encoding utf8NoBOM
}

try {
    Write-EnterLog "==== Enter-Game 开始 TargetUid=$TargetUid TimeoutSeconds=$TimeoutSeconds IntervalSeconds=$IntervalSeconds ===="
    Write-EnterLog "取证目录：$evidenceDir"

    # ① 前置：相关进程都没在跑（六进程集合；切号已由 B1 做过，这里再挡一次双保险）
    $procCheck = Test-StarRailGameRunning
    if ($procCheck.Running) {
        $exitCode = 2
        throw "有相关进程正在运行，拒绝启动游戏（exit=2）：$($procCheck.Processes -join ', ')"
    }
    Write-EnterLog '① 前置进程检查通过（StarRail / m7a / March7th* 均未运行）'

    # ③ 启动游戏
    if (-not (Test-Path -LiteralPath $GameExe -PathType Leaf)) { throw "找不到游戏可执行文件：$GameExe（可通过 -GameExe 参数、app-settings.json 的 StarRailExe、StarRail\settings.json 的 gameExe 或环境变量 STARRAIL_GAME_EXE 配置）" }
    $launchAt = Get-Date
    Write-EnterLog "③ 启动游戏：$GameExe"
    if ([Diagnostics.Process]::GetProcessesByName("YuanShen").Length -or [Diagnostics.Process]::GetProcessesByName("GenshinImpact").Length -or [Diagnostics.Process]::GetProcessesByName("BetterGI").Length) { throw "原神或 BetterGI 正在运行，星铁启动已取消" }
    $gameProc = Start-Process -FilePath $GameExe -WorkingDirectory (Split-Path -Parent $GameExe) -PassThru
    $ownerDir=$env:CRUISE_OWNER_DIR
    if(!$ownerDir){$ownerDir=[IO.Directory]::CreateDirectory((Join-Path $root 'out/single-ownership')).FullName}
    if($gameProc.Path -eq [IO.Path]::GetFullPath($GameExe)){
        [IO.File]::WriteAllLines((Join-Path $ownerDir "$($gameProc.Id).owner"),[string[]]@($gameProc.Id,$gameProc.StartTime.ToUniversalTime().Ticks,$gameProc.Path))
    }
    $gamePid = $gameProc.Id
    $gameStartTime = $gameProc.StartTime
    Write-EnterLog "③ 游戏进程已拉起：PID=$gamePid StartTime=$($gameStartTime.ToString('yyyy-MM-dd HH:mm:ss'))"

    # 等窗口出现（游戏进到可操作状态 1-2 分钟，窗口通常几十秒内出现）
    $w = $null
    $deadlineWin = (Get-Date).AddSeconds(90)
    while ((Get-Date) -lt $deadlineWin) {
        $w = Get-StarRailWindow
        if ($w) { break }
        Start-Sleep -Seconds 2
    }
    if (-not $w) { $exitCode = 3; throw '启动后 90 秒内未出现游戏窗口（exit=3）。' }
    Write-EnterLog "③ 游戏窗口出现：client=$($w.ClientWidth)x$($w.ClientHeight) fg=$($w.IsForeground)"

    # ④ 自动点掉登录页/公告/「点击进入」+ InWorld 判定（三个条件全部满足才算）
    $auto = Start-StarRailAutoEnter -OwnerId $gamePid -OwnerTicks $gameStartTime.ToUniversalTime().Ticks -TargetUid $TargetUid `
        -TimeoutSeconds $TimeoutSeconds -IntervalSeconds $IntervalSeconds `
        -MaxClicks $MaxClicks -ConfirmSamples $ConfirmSamples `
        -EvidenceDir $evidenceDir

    foreach ($t in @($auto.Trace)) { Write-EnterLog ('  [trace] ' + $t) }
    Write-EnterLog "④ InWorld 判定结果：Confirmed=$($auto.InWorldConfirmed) Judge=$($auto.ConfirmedJudge) Elapsed=$($auto.ElapsedSeconds)s Clicks=$($auto.Clicks)"
    foreach ($s in @($auto.InWorldSamples)) {
        Write-EnterLog ("  [InWorld采样] round=$($s.Round) judge=$($s.Judge) streak=$($s.Streak) uidOk=$($s.UidOk) geoOk=$($s.GeoOk) fg=$($s.Foreground) uidRatio=$($s.UidRatio) mmRatio=$($s.MmRatio) teamRatio=$($s.TeamRatio) skillRatio=$($s.SkillRatio) frame=$($s.Frame)")
    }

    if (-not $auto.InWorldConfirmed) {
        $exitCode = if ($auto.Stage -eq 'LoginForm') { 7 } else { 4 }
        throw "未能达到 InWorld（exit=$exitCode）：$($auto.Message)"
    }

    # ⑤ UID 核对（REG_DWORD 硬断言在 Get-StarRailLiveUid 内部）
    $regKey = Get-Item -LiteralPath 'HKCU:\Software\miHoYo\崩坏：星穹铁道'
    $uidName = @($regKey.GetValueNames()) | Where-Object { $_ -match '^App_LastUserID_' } | Select-Object -First 1
    $uidKind = $regKey.GetValueKind($uidName).ToString()
    $uidNow = Get-StarRailLiveUid
    Write-EnterLog "⑤ UID 核对: App_LastUserID($uidName)=$uidNow Kind=$uidKind TargetUid=$TargetUid"
    if ($uidKind -ne 'DWord') { $exitCode = 5; throw "App_LastUserID 类型是 $uidKind，预期 DWord（exit=5）。" }
    if ($uidNow -ne $TargetUid) { $exitCode = 5; throw "当前登录 UID ($uidNow) != 目标 UID ($TargetUid)（exit=5）。" }
    Write-EnterLog '⑤ UID 核对通过（当前登录 UID == 目标 UID）'

    # ⑥ 切前台 + 全屏 1920x1080（只验证，绝不改画质/分辨率）→ 主动让出前台
    $fgOk = Set-StarRailForeground -MaxAttempts 8 -DelayMs 400
    $w2 = Get-StarRailWindow
    $geo = Test-StarRailClientGeometry -Window $w2
    Write-EnterLog "⑥ 切前台=$fgOk client=$($geo.ClientWidth)x$($geo.ClientHeight) 16:9=$($geo.Is16By9) >=1080p=$($geo.IsAtLeast1080p) fg=$($w2.IsForeground)"
    if (-not $geo.Ok -or -not $fgOk) {
        $exitCode = 6
        throw "⑥ 前台/全屏条件不满足（exit=6）：fg=$fgOk client=$($geo.ClientWidth)x$($geo.ClientHeight)"
    }

    # 「全屏 1920x1080」验证：客户区 == 屏幕分辨率（本机屏幕 1920x1080）
    Add-Type -AssemblyName System.Windows.Forms -ErrorAction SilentlyContinue
    $screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $isFullscreen = ($geo.ClientWidth -eq $screen.Width -and $geo.ClientHeight -eq $screen.Height)
    Write-EnterLog "⑥ 全屏验证：屏幕=$($screen.Width)x$($screen.Height) 客户区=$($geo.ClientWidth)x$($geo.ClientHeight) 全屏=$isFullscreen（只验证，不改分辨率）"

    # 主动让出前台、不再抢焦点：最小化自身控制台窗口；此后不再调用任何 SetForegroundWindow。
    try {
        $own = [StarRailClick.Native]::GetConsoleWindow()
        if ($own -ne [IntPtr]::Zero) { [void][StarRailClick.Native]::ShowWindow($own, 6) }  # SW_MINIMIZE
    } catch { }
    Write-EnterLog '⑥ 已主动让出前台（本软件不再抢焦点；游戏保持前台）'

    # 验收标准 1：全程游戏没有被关掉重开 → 结束时 PID/StartTime 必须与启动时一致
    $wEnd = Get-StarRailWindow
    $procEnd = Get-Process -Name StarRail -ErrorAction SilentlyContinue | Select-Object -First 1
    $noRestart = ($procEnd -and $procEnd.Id -eq $gamePid -and $procEnd.StartTime -eq $gameStartTime)
    Write-EnterLog "⑥ 收尾进程核对：PID=$($procEnd.Id) StartTime=$($procEnd.StartTime) 与启动时一致=$noRestart"

    $evidence = [pscustomobject]@{
        CapturedAt        = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
        TargetUid         = $TargetUid
        ActualUid         = $uidNow
        UidValueName      = $uidName
        RegistryUidKind   = $uidKind
        UidMatch          = ($uidNow -eq $TargetUid)
        InWorldConfirmed  = $auto.InWorldConfirmed
        ConfirmedJudge    = $auto.ConfirmedJudge
        InWorldSamples    = @($auto.InWorldSamples)
        GamePid           = $gamePid
        GameStartTime     = $gameStartTime.ToString('yyyy-MM-dd HH:mm:ss')
        GamePidAtEnd      = if ($procEnd) { $procEnd.Id } else { $null }
        NoGameRestart     = $noRestart
        ClientWidth       = $geo.ClientWidth
        ClientHeight      = $geo.ClientHeight
        Is16By9           = $geo.Is16By9
        IsAtLeast1080p    = $geo.IsAtLeast1080p
        IsForeground      = [bool]$w2.IsForeground
        IsFullscreen      = $isFullscreen
        ElapsedSeconds    = $auto.ElapsedSeconds
        Clicks            = $auto.Clicks
        LaunchAt          = $launchAt.ToString('yyyy-MM-dd HH:mm:ss')
        Trace             = @($auto.Trace)
        EvidenceDir       = $evidenceDir
    }
    $evidencePath = Join-Path $evidenceDir 'evidence.json'
    if (-not (Test-Path -LiteralPath $evidenceDir)) { New-Item -ItemType Directory -Path $evidenceDir -Force | Out-Null }
    $evidence | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $evidencePath -Encoding utf8NoBOM
    Write-EnterLog "取证文件：$evidencePath"

    Write-ResultJson ([pscustomobject]@{
        Success          = $true
        InWorldConfirmed = $true
        UidMatch         = $true
        TargetUid        = $TargetUid
        ActualUid        = $uidNow
        FailReason       = ''
        GamePid          = $gamePid
        GameStartTicks   = $gameStartTime.ToUniversalTime().Ticks
        GameStartTime    = $gameStartTime.ToString('yyyy-MM-dd HH:mm:ss')
        ClientWidth      = $geo.ClientWidth
        ClientHeight     = $geo.ClientHeight
        ElapsedSeconds   = $auto.ElapsedSeconds
        Clicks           = $auto.Clicks
        Judge            = $auto.ConfirmedJudge
        EvidenceDir      = $evidenceDir
    })

    Write-EnterLog '==== Enter-Game 结束 exit=0（③④⑤⑥ 完成，未交棒 m7a）===='
    if ($SelfExitFile) { Set-Content -LiteralPath $SelfExitFile -Value '0' -Encoding utf8NoBOM }
    exit 0
}
catch {
    $msg = $_.Exception.Message
    $entryReason=Get-CruiseEntryReason $msg
    if($entryReason){
        if(!$env:CRUISE_OWNER_DIR){ Write-CruiseExpiry $cruiseRoot $TargetUid }
        Write-Host "reason : $entryReason"
        $exitCode=7
    }
    Write-EnterLog ('[失败] ' + $msg + "  (exit=$exitCode)")
    if ($exitCode -eq 0) { $exitCode = 1 }
    # 失败也如实落盘取证：判定轨迹 + 每轮截图在 EvidenceDir（若有）
    try {
        if (-not (Test-Path -LiteralPath $evidenceDir)) { New-Item -ItemType Directory -Path $evidenceDir -Force | Out-Null }
        $failEvidence = [pscustomobject]@{
            CapturedAt   = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
            TargetUid    = $TargetUid
            FailReason   = $msg
            ExitCode     = $exitCode
            GamePid      = $gamePid
            GameStartTime = if ($gameStartTime) { $gameStartTime.ToString('yyyy-MM-dd HH:mm:ss') } else { $null }
            EvidenceDir  = $evidenceDir
        }
        $failEvidence | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $evidenceDir 'evidence-fail.json') -Encoding utf8NoBOM
    } catch { }
    Write-ResultJson ([pscustomobject]@{
        Success          = $false
        InWorldConfirmed = $false
        UidMatch         = $false
        TargetUid        = $TargetUid
        ActualUid        = ''
        Reason           = $entryReason
        FailReason       = $msg
        GamePid          = $gamePid
        GameStartTime    = if ($gameStartTime) { $gameStartTime.ToString('yyyy-MM-dd HH:mm:ss') } else { '' }
        ClientWidth      = 0
        ClientHeight     = 0
        ElapsedSeconds   = 0
        Clicks           = 0
        Judge            = ''
        EvidenceDir      = $evidenceDir
    })
    if ($SelfExitFile) { Set-Content -LiteralPath $SelfExitFile -Value "$exitCode" -Encoding utf8NoBOM }
    exit $exitCode
}

