#Requires -Version 7.0
<#
.SYNOPSIS
    全账号完整流程批跑（提权运行）：对每个账号依次执行
      ① 切号（core\Switch-Account.ps1：必要时续期初始账号 → 强制关游戏 → 恢复目标账号凭证 → UID 核对）
      ② 进游戏（core\Enter-Game.ps1：启动游戏 → 自动点击 → InWorld 判定 → UID 核对）
      ③ 交棒（core\Handoff.ps1：<任务> --account <UID> … --after-finish None --non-interactive --json）
    账号级失败记录后跳过。取消、身份校验冲突、进程未退出或看门狗超时停止整批。
    每个账号任务成功或普通失败后，先核验本次登录并续期，再关游戏或切号。
    续期结果不影响任务退出码。-KeepGameRunning 可保留最后的游戏进程。
.DESCRIPTION
    只编排现有的三个入口，不内嵌任何判据；护栏（UID 强校验 / --account <UID> / 退出码映射 /
    切号检测 / 零注册表写入断言）全部由三个入口自己完成，本脚本不放宽任何一条。
    三个入口脚本一律以「重定向到文件 + 轮询回显」方式执行（lib\StepRunner.psm1 的
    Invoke-StepProcess），**绝不以管道接子进程输出** —— 游戏等孙进程会继承管道写端句柄，
    子进程退出后管道永不 EOF，Tee-Object/ForEach-Object 会永久卡死（2026-12-12 两次真实事故）；
    改为文件重定向后父进程只等「进程退出」，与句柄继承无关。每步另有看门狗：超过
    -SwitchStepTimeoutMinutes / -EnterGameStepTimeoutMinutes / -HandoffStepTimeoutMinutes
    未结束就停止等待、按失败即停处理，**绝不 kill 子进程**。
    必须在管理员权限下运行（切号写注册表、进游戏点击提权窗口、m7a 运行任务需要管理员）；
    由 Start-Process -Verb RunAs 启动，本机 UAC 策略为「不提示」时静默提权。
.PARAMETER Accounts
    逗号分隔的 UID 列表，按给定顺序执行；缺省 = accounts.json 里的全部账号（按清单顺序）。
.PARAMETER TaskId
    交棒任务 ID（缺省 main = 完整运行）。
.PARAMETER Order
    可选：把某个 UID 排到最前面（例如先跑当前已登录的账号）。
.PARAMETER TimeoutMinutes
    单次交棒超时上限（到点只提示、绝不 kill）。
.PARAMETER SwitchStepTimeoutMinutes
    切号步骤看门狗（默认 15 分钟）：超过就停止等待、按失败即停处理，绝不 kill 子进程。
.PARAMETER EnterGameStepTimeoutMinutes
    进游戏步骤看门狗（默认 10 分钟）：同上。
.PARAMETER HandoffStepTimeoutMinutes
    交棒步骤看门狗（默认 0 = 自动取 -TimeoutMinutes + 10 分钟余量；交棒允许 10~40 分钟长跑，
    看门狗只防「永久不退出」的静默卡死）：同上，到点只停止等待、绝不 kill。
.PARAMETER DryRun
    只打印执行计划，不执行任何一步（也不关游戏）。
.PARAMETER KeepGameRunning
    跳过收尾的「退出游戏」步骤：全部账号跑完后游戏保持运行。
.PARAMETER NoFinalRenewal
    跳过收尾的「最后一个账号续期」（默认最后一个已登录账号任务结束后、退出游戏之前会先补一次续期）。
#>
[CmdletBinding()]
param(
    [ValidatePattern("^[a-f0-9]{32}$")][string] $QueueId,
    [ValidatePattern('^[0-9]+:[0-9]+$')][string] $HostStamp,
    [string[]] $Accounts,
    [string] $Unavailable = "",
    [string] $TaskId = 'main',
    [string] $Order,
    [double] $TimeoutMinutes = 60,
    [switch] $DryRun,
    [switch] $KeepGameRunning,
    [switch] $NoFinalRenewal,
    [double] $SwitchStepTimeoutMinutes = 15,
    [double] $EnterGameStepTimeoutMinutes = 10,
    [double] $HandoffStepTimeoutMinutes = 0,
    [string] $GameExe = '',
    [int] $GapMinutesMin = 0,
    [int] $GapMinutesMax = 0,
    [string] $VerifySnapshot = '',
    [string] $StopFile = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$root = Split-Path -Parent $PSScriptRoot
$cruiseRoot = Split-Path -Parent $root
. (Join-Path $cruiseRoot 'lib/LoginGuard.ps1')

$gameLease = $null
$previousPath = $env:PATH
$oldOwnerDir = $env:CRUISE_OWNER_DIR
$oldQueueWatch = $env:CRUISE_QUEUE_WATCH
try {
# Independent worker owns the lease even when its UI exits.
if (!$DryRun) {
    $gateDir = Join-Path (Split-Path -Parent $root) 'out'
    [void][IO.Directory]::CreateDirectory($gateDir)
    try {
        $gameLease = [IO.File]::Open((Join-Path $gateDir 'game.lock'),'OpenOrCreate','ReadWrite','None')
    } catch { throw '另一任务占用中或无法锁定 out/game.lock，星铁批跑未启动' }
    $env:PATH = "$PSHOME;$env:PATH"
}
function Test-QueueBlocked {
    if ($QueueId -and $HostStamp -and !(Test-CruiseHost $HostStamp)) { return $true }
    if ($QueueId -and (Test-Path -LiteralPath (Join-Path $root "out/full-run-ui/$QueueId.stop"))) { return $true }
    if ($StopFile -and (Test-Path -LiteralPath $StopFile)) { return $true }
    return [bool]([Diagnostics.Process]::GetProcessesByName('YuanShen').Length -or
        [Diagnostics.Process]::GetProcessesByName('GenshinImpact').Length -or
        [Diagnostics.Process]::GetProcessesByName('BetterGI').Length)
}
if (!$DryRun -and (Test-QueueBlocked)) { throw '已取消或原神/BetterGI 尚未退出' }
Import-Module (Join-Path $root 'lib\StarRailCred.psm1')
Import-Module (Join-Path $root 'lib\GameExit.psm1')
Import-Module (Join-Path $root 'lib\AccountRegistry.psm1')
Import-Module (Join-Path $root 'lib\M7AHandoff.psm1')
Import-Module (Join-Path $root 'lib\StepRunner.psm1')

# ── 步骤看门狗（到点只停止等待、绝不 kill）：切号/进游戏固定档；交棒默认
#    = -TimeoutMinutes + 10 分钟余量（交棒允许长跑，看门狗只防静默卡死）───
$hoWatchdogMin = if ($HandoffStepTimeoutMinutes -gt 0) { $HandoffStepTimeoutMinutes } else { $TimeoutMinutes + 10 }

$runId = (Get-Date).ToString('yyyyMMdd-HHmmss')
$runDir = Join-Path $root ('out\full-run\' + $runId)
$null = New-Item -ItemType Directory -Path $runDir -Force
if ($QueueId -and !$DryRun) { Set-Content -LiteralPath (Join-Path $runDir "queue.id") -Value $QueueId }
$summary = [System.Collections.Generic.List[object]]::new()
if($QueueId -cmatch '^[a-f0-9]{32}$' -and !$DryRun){
    $env:CRUISE_OWNER_DIR=[IO.Directory]::CreateDirectory((Join-Path $root "out/full-run-ui/$QueueId.ownership")).FullName
    $env:CRUISE_QUEUE_WATCH=$HostStamp
} elseif(!$DryRun) {
    $env:CRUISE_OWNER_DIR=[IO.Directory]::CreateDirectory((Join-Path $runDir 'ownership')).FullName
    $env:CRUISE_QUEUE_WATCH=$null
}

function Write-Run([string] $Line) {
    $stamp = (Get-Date).ToString('HH:mm:ss')
    Write-Host "[$stamp] $Line"
    Add-Content -LiteralPath (Join-Path $runDir 'run.log') -Value "[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')] $Line" -Encoding utf8NoBOM
}

function Read-SharedUtf8Text([string] $Path) {
    $delays = @(25, 45, 70, 100, 120)
    $attempt = 0
    while ($true) {
        $fs = $null
        $reader = $null
        try {
            $fs = [System.IO.FileStream]::new(
                $Path,
                [System.IO.FileMode]::Open,
                [System.IO.FileAccess]::Read,
                ([System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete)
            )
            $reader = [System.IO.StreamReader]::new($fs, [System.Text.UTF8Encoding]::new($false), $true)
            return $reader.ReadToEnd()
        }
        catch {
            $ex = $_.Exception.GetBaseException()
            $retryable = (
                ($ex -is [System.IO.IOException] -and $ex -isnot [System.IO.FileNotFoundException] -and $ex -isnot [System.IO.DirectoryNotFoundException]) -or
                ($ex -is [System.UnauthorizedAccessException])
            )
            if (-not $retryable -or $attempt -ge $delays.Count) { throw }
            Start-Sleep -Milliseconds $delays[$attempt]
            $attempt++
        }
        finally {
            if ($null -ne $reader) { $reader.Dispose() }
            if ($null -ne $fs) { $fs.Dispose() }
        }
    }
}

function Test-RailAccountEnabled($acct) {
    if ($null -eq $acct) { return $false }
    $prop = $acct.PSObject.Properties['enabled']
    if ($null -eq $prop -or $null -eq $prop.Value) { return $true }
    return [bool]$prop.Value
}

# ── 账号清单（只读 accounts.json）──────────────────────────────────────────
$registry = Read-SharedUtf8Text (Join-Path $root 'accounts.json') | ConvertFrom-Json
$all = @($registry.accounts)
$ordered = $all
if (-not [string]::IsNullOrWhiteSpace($Order)) {
    $first = @($all | Where-Object { $_.uid -eq $Order })
    if ($first.Count -eq 0) { throw "accounts.json 里没有 UID=$Order" }
    $ordered = @($first) + @($all | Where-Object { $_.uid -ne $Order })
}
if ($Accounts -and $Accounts.Count -gt 0 -and -not [string]::IsNullOrWhiteSpace(($Accounts -join ''))) {
    $want = @($Accounts | ForEach-Object { $_.Split(',') } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    $ordered = @($want | ForEach-Object { $w = $_; $m = @($all | Where-Object { $_.uid -eq $w }); if ($m.Count -eq 0) { throw "accounts.json 里没有 UID=$w" }; $m[0] })
}
$disabledSkipped = @($ordered | Where-Object { -not (Test-RailAccountEnabled $_) })
$ordered = @($ordered | Where-Object { Test-RailAccountEnabled $_ })

# ── 管理员检查 ─────────────────────────────────────────────────────────────
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
Write-Run "==== 全账号完整流程批跑开始 runId=$runId 管理员=$isAdmin 任务=$TaskId ===="
foreach ($d in $disabledSkipped) {
    Write-Run "[跳过] uid=$($d.uid) name=$($d.name)：账号已禁用"
}
if ($ordered.Count -eq 0 -and $disabledSkipped.Count -gt 0) {
    Write-Run '所有目标账号均已禁用，本轮无需执行。'
    if (-not $DryRun) {
        ConvertTo-Json -InputObject @() -Depth 4 | Set-Content -LiteralPath (Join-Path $runDir 'summary.json') -Encoding utf8NoBOM
    }
    Write-Run "==== 批跑结束 runId=$runId（日志目录 $runDir）===="
    exit 0
}
Write-Run ("执行顺序：" + (($ordered | ForEach-Object { "$($_.name)($($_.uid))" }) -join ' → '))
if ($DryRun) {
    Write-Run 'DryRun：只打印计划，不执行任何一步。'
    Write-Run '计划：每个账号任务成功或普通失败后，先验证 UID、续期并刷新清单，再退出或切换。'
    if ($NoFinalRenewal) { Write-Run '最后一个账号跳过续期。' }
    if ([string]::IsNullOrWhiteSpace($QueueId) -and $GapMinutesMax -gt 0) {
        $dryMin = [Math]::Max(0, $GapMinutesMin)
        $dryMax = [Math]::Max($dryMin, $GapMinutesMax)
        Write-Run ("计划账号间随机间隔：{0}–{1} 分钟（等待期支持随时停止）。" -f $dryMin, $dryMax)
    } else {
        Write-Run '计划账号间随机间隔：0 分钟（无脚本内等待）。'
    }
    if ($KeepGameRunning) {
        Write-Run '计划收尾：指定 -KeepGameRunning —— 全部账号跑完后保持游戏运行（跳过「退出游戏」）。'
    } else {
        Write-Run '计划收尾：账号清单处理完后自动退出游戏（前置检查：小助手相关进程未运行 + 相位锁允许 CloseGame → 先 CloseMainWindow 优雅关闭 → 超时 Stop-Process -Force 兜底）；安全中止则游戏保持运行；指定 -KeepGameRunning 可全程保持游戏运行。'
    }
    Write-Run ("计划步骤执行方式与看门狗：三个入口脚本以「重定向到文件 + 轮询回显」执行（每步 stdout 写 <步骤>.log、stderr 写 <步骤>.err.log 结束后并入主日志），绝不以管道接子进程输出（游戏等孙进程继承管道写端会令批跑永久卡死）；每步最长等待——切号 {0} 分钟 / 进游戏 {1} 分钟 / 交棒 {2} 分钟（-TimeoutMinutes {3} + 10 分钟余量），到点只停止等待、按失败即停处理，绝不 kill 子进程（-SwitchStepTimeoutMinutes / -EnterGameStepTimeoutMinutes / -HandoffStepTimeoutMinutes 可调，交棒 0=自动）。" -f $SwitchStepTimeoutMinutes, $EnterGameStepTimeoutMinutes, $hoWatchdogMin, $TimeoutMinutes)
    exit 0
}
if (-not $isAdmin) {
    Write-Run '[拒绝] 本脚本必须在管理员权限下运行（切号写注册表、进游戏点击、m7a 运行任务都需要）。'
    exit 1
}

# Only skip recoverable account failures. Never advance while a worker may still be active.
$unavailableIds = @($Unavailable.Split(','))
. (Join-Path $PSScriptRoot 'Complete-Task.ps1')
$skipRenew = [bool]$QueueId
$lastSuccess = $null
$halted = $false
function Add-AccountFailure([string]$Step,[int]$Code,[string]$Reason,[bool]$CanSkip) {
    if ($CanSkip -and (Test-QueueBlocked)) { $CanSkip = $false }
    if ($CanSkip -and $Step -in @('切号','进游戏','交棒')) {
        try {
            if (!(Test-StarRailGameExitAllowed).Allowed) { throw '小助手仍在执行或相位锁冲突' }
            if (Get-Process -Name StarRail -ErrorAction SilentlyContinue) {
                $exitInfo = Close-StarRailGame -ProcessName StarRail -GraceSeconds 30 -ForceWaitSeconds 30 -Force
                if (!$exitInfo.Closed) { throw '游戏未安全退出' }
            }
        } catch {
            $CanSkip = $false
            $Reason += "，清理失败：$($_.Exception.Message)"
        }
    }
    $action = if ($CanSkip) { '跳过' } else { '停止' }
    Write-Run "[$action] 第 $index 个账号 $Step 失败（exit=$Code）$Reason"
    $summary.Add([pscustomobject]@{EnterAt=$enteredAt;CredentialStatus=$credStatus;Index=$index;Uid=$uid;Name=$name;Instance=$inst;Step=$Step;Exit=$Code;Result="失败（$action）$Reason"})
    if (!$CanSkip) { $script:halted = $true }
}
$seenUids = @{}
$index = 0
$executedCount = 0
$skippedMidRun = 0
foreach ($acct in $ordered) {
    $index++
    if (Test-QueueBlocked) {
        Write-Run '[停止] 收到停止信号或原神已启动，安全结束后续账号'
        $halted = $true
        break
    }
    # 账号间随机等待：仅星铁独立批跑（QueueId 为空）且已实际执行过前序账号时生效，与双游外层编排器严格互斥（绝不双重等待）。
    if ($index -gt 1 -and $executedCount -gt 0 -and [string]::IsNullOrWhiteSpace($QueueId) -and $GapMinutesMax -gt 0) {
        $gMin = [Math]::Max(0, $GapMinutesMin)
        $gMax = [Math]::Max($gMin, $GapMinutesMax)
        $waitMin = if ($gMax -le $gMin) { $gMin } else { Get-Random -Minimum $gMin -Maximum ($gMax + 1) }
        if ($waitMin -gt 0) {
            if (-not $KeepGameRunning -and (Get-Process -Name StarRail -ErrorAction SilentlyContinue)) {
                try {
                    if ((Test-StarRailGameExitAllowed).Allowed) {
                        $gapClose = Close-StarRailGame -ProcessName 'StarRail' -GraceSeconds 30 -ForceWaitSeconds 30 -Force
                        Write-Run ("[间隔] 等待前已关闭星铁客户端（closed={0}）" -f $gapClose.Closed)
                    }
                } catch {
                    Write-Run ("[间隔][WARN] 等待前关闭星铁失败（继续等待）：{0}" -f $_.Exception.Message)
                }
            }
            $until = (Get-Date).AddMinutes($waitMin)
            Write-Run ("[间隔] 账号间随机等待 {0} 分钟（预计至 {1}），期间点击停止可立即退出" -f $waitMin, $until.ToString('HH:mm:ss'))
            while ((Get-Date) -lt $until) {
                if (Test-QueueBlocked) {
                    Write-Run '[停止] 账号间等待期间收到停止信号或原神已启动，安全结束后续账号'
                    $halted = $true
                    break
                }
                Start-Sleep -Seconds 1
            }
            if ($halted) { break }
        }
    }
    $enteredAt = $null
    $credStatus = 'NOT_ATTEMPTED'
    $uid = [string]$acct.uid
    $name = [string]$acct.name
    $snap = [string]$acct.snapshot
    # 同一批次重复指定账号时，必须使用上次收尾后清单里的快照。
    if ($seenUids.ContainsKey($uid)) {
        $latestList = Read-SharedUtf8Text (Join-Path $root 'accounts.json') | ConvertFrom-Json
        $current = @($latestList.accounts | Where-Object { $_.uid -eq $uid })
        if ($current.Count -eq 1 -and -not (Test-RailAccountEnabled $current[0])) {
            Write-Run "[跳过] uid=$uid name=$name：账号已禁用"
            $skippedMidRun++
            continue
        }
        $snap = if ($current.Count -eq 1) { [string]$current[0].snapshot } else { '' }
    }
    if (!$DryRun) {
        if ($VerifySnapshot -and (!$QueueId -or $ordered.Count -ne 1 -or ($VerifySnapshot -cne 'original' -and $snap -cne $VerifySnapshot))) {throw '验证批次或凭证已变化'}
        Assert-CruiseReady $cruiseRoot "R:$uid" $VerifySnapshot
        if(!$VerifySnapshot){
            $replayed=Complete-CruiseIndex (Join-Path $root 'out/srcreds') $uid
            if($replayed){$snap=$replayed.NewSnapshot}
        }
    }
    $seenUids[$uid] = $true
    $inst = if ($acct.PSObject.Properties['m7a'] -and $acct.m7a) { [string]$acct.m7a.displayName } else { '（未绑定实例）' }
    Write-Run ''
    Write-Run "######## [$index/$($ordered.Count)] $name（UID=$uid）实例=$inst ########"

    # ── ① 切号（前一任务已收尾 → 强制关游戏 → 恢复凭证 → UID 核对）────────────────
    $swOut = Join-Path $runDir ("{0}-{1}-1-switch.log" -f $index, $uid)
    $swErr = Join-Path $runDir ("{0}-{1}-1-switch.err.log" -f $index, $uid)
    Write-Run "① 切号开始 → $swOut"
    # 快照传完整路径：清单里存的是带 .lkcred 的文件名，Switch-Account 对「不带路径的名字」会自动补 .lkcred，
    # 直接传文件名会被拼成 xxx.lkcred.lkcred。
    $snapPath = Join-Path (Join-Path $root 'out') ('srcreds\' + $snap)
    if (Test-QueueBlocked) { Write-Run '[停止] 已取消或原神正在运行'; break }
    if ($uid -in $unavailableIds) {
        Add-AccountFailure '任务配置' 1 '实例或任务不可用' $true
        if ($halted) { break }
        continue
    }
    if (!$snap -or !(Test-Path -LiteralPath $snapPath -PathType Leaf)) {
        Add-AccountFailure '快照' 1 '缺少凭证快照' $true
        if ($halted) { break }
        continue
    }
    $executedCount++
    $lastSuccess = $null
    $swArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $root 'core\Switch-Account.ps1'),
        '-Snapshot', $snapPath, '-TargetUid', $uid)
    if ($VerifySnapshot) { $swArgs+=@('-VerifySnapshot',$VerifySnapshot) }
    if ($skipRenew) { $swArgs += '-NoRenewCred' }
    $skipRenew = $true
    # 重定向到文件 + 轮询回显（绝不以管道接子进程输出：孙进程继承管道写端会永久卡死）
    if (Test-QueueBlocked) { Write-Run "[停止] 用户取消或原神已启动，停止后续步骤"; break }
    $swRun = Invoke-StepProcess -FilePath 'pwsh' -ArgumentList $swArgs -OutFile $swOut -ErrFile $swErr `
        -EchoPrefix '  [切号] ' -OnLine { param($line) Write-Run $line } -StepLabel '切号' `
        -TimeoutMinutes $SwitchStepTimeoutMinutes
    if ($swRun.TimedOut) {
        Write-Run ("第 {0} 个账号 {1}（UID={2}）{3}" -f $index, $name, $uid, $swRun.TimeoutMessage)
        $halted = $true
        Write-Run '[停止] 步骤超时，等待人工检查'
        $summary.Add([pscustomobject]@{EnterAt=$enteredAt;CredentialStatus=$credStatus; Index = $index; Uid = $uid; Name = $name; Instance = $inst; Step = '切号'; Exit = -1; Result = '失败（已停止）' })
        break
    }
    $swExit = $swRun.ExitCode
    Write-Run "① 切号结束 exit=$swExit"
    if ($swExit -ne 0) {
        Add-AccountFailure '切号' $swExit '切换账号失败' ($swExit -in @(1,3))
        if ($halted) { break }
        continue
    }

    # ── ② 进游戏（启动游戏 → 自动点击 → InWorld 判定 → UID 核对）──────────
    $egOut = Join-Path $runDir ("{0}-{1}-2-enter-game.log" -f $index, $uid)
    $egErr = Join-Path $runDir ("{0}-{1}-2-enter-game.err.log" -f $index, $uid)
    Write-Run "② 进游戏开始 → $egOut"
    $egArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $root 'core\Enter-Game.ps1'),
        '-TargetUid', $uid, '-NoSelfElevate')
    $script:loginExpired=$false
    if ($VerifySnapshot) { $egArgs+=@('-VerifySnapshot',$VerifySnapshot) }
    if (-not [string]::IsNullOrWhiteSpace($GameExe)) {
        $egArgs += @('-GameExe', $GameExe.Trim())
    }
    if (Test-QueueBlocked) { Write-Run "[停止] 用户取消或原神已启动，停止后续步骤"; break }
    $entryUtc = [datetime]::UtcNow
    $egRun = Invoke-StepProcess -FilePath 'pwsh' -ArgumentList $egArgs -OutFile $egOut -ErrFile $egErr `
        -EchoPrefix '  [进游戏] ' -OnLine { param($line)
        if(!$script:loginExpired -and ((Test-CruiseExpiry $line) -or
           (Get-CruiseEntryReason ($line -creplace '^\s*\[进游戏\]\s*','')))){
            $script:loginExpired=$true
            if(!$DryRun){ Write-CruiseExpiry $cruiseRoot $uid }
        }
        Write-Run $line
    } -StepLabel '进游戏' `
        -TimeoutMinutes $EnterGameStepTimeoutMinutes
    if ($egRun.TimedOut) {
        Write-Run ("第 {0} 个账号 {1}（UID={2}）{3}" -f $index, $name, $uid, $egRun.TimeoutMessage)
        $halted = $true
        Write-Run '[停止] 步骤超时，等待人工检查'
        $summary.Add([pscustomobject]@{EnterAt=$enteredAt;CredentialStatus=$credStatus; Index = $index; Uid = $uid; Name = $name; Instance = $inst; Step = '进游戏'; Exit = -1; Result = '失败（已停止）' })
        break
    }
    $egExit = $egRun.ExitCode
    if ($script:loginExpired) { $credStatus='LOGIN_EXPIRED'; if (!$egExit){$egExit=7} }
    if($egExit -eq 0){$enteredAt=[datetimeoffset]::Now.ToString('o')}
    Write-Run "② 进游戏结束 exit=$egExit"
    if ($egExit -ne 0) {
        $reason = if ($egExit -eq 7) { '需要重新登录' } else { '未能进入游戏' }
        Add-AccountFailure '进游戏' $egExit $reason ($egExit -in @(1,3,4,7))
        if ($halted) { break }
        continue
    }

    # ── ③ 交棒（<任务> --account <UID> --after-finish None --non-interactive --json）──
    $hoOut = Join-Path $runDir ("{0}-{1}-3-handoff.log" -f $index, $uid)
    $hoErr = Join-Path $runDir ("{0}-{1}-3-handoff.err.log" -f $index, $uid)
    Write-Run "③ 交棒开始（任务=$TaskId）→ $hoOut"
    $hoArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $root 'core\Handoff.ps1'),
        '-TaskId', $TaskId, '-TargetUid', $uid, '-TimeoutMinutes', "$TimeoutMinutes", '-AllowRealM7ATask')
    if($NoFinalRenewal -and $index -eq $ordered.Count){$hoArgs+='-NoCredRenewal'}
    if ($VerifySnapshot) { $hoArgs+=@('-VerifySnapshot',$VerifySnapshot) }
    if (Test-QueueBlocked) { Write-Run "[停止] 用户取消或原神已启动，停止后续步骤"; break }
    $startedUtc = [datetime]::UtcNow
    $script:loginExpired = $false
    $script:explicitExpiry = $false
    $script:idleStopped=$false
    $hoRun = Invoke-StepProcess -FilePath 'pwsh' -ArgumentList $hoArgs -OutFile $hoOut -ErrFile $hoErr `
        -EchoPrefix '  [交棒] ' -OnLine {
            param($line)
            if (!$script:loginExpired -and (Test-CruiseExpiry $line)) {
                $script:loginExpired = $true
                if(!$DryRun){Write-CruiseExpiry $cruiseRoot $uid}
            }
            if($line -cmatch '^\s*\[交棒\]\s*\[静默停止\]'){ $script:idleStopped=$true }
            if ($line -cmatch '^\s*\[交棒\]\s*reason\s*[:：]\s*account_login_expired\s*$') {
                $script:explicitExpiry = $true
            }
            Write-Run $line
        } -StepLabel '交棒' `
        -TimeoutMinutes $hoWatchdogMin
    if ($hoRun.TimedOut) {
        Write-Run ("第 {0} 个账号 {1}（UID={2}）{3}" -f $index, $name, $uid, $hoRun.TimeoutMessage)
        $halted = $true
        Write-Run '[停止] 步骤超时，等待人工检查'
        $summary.Add([pscustomobject]@{EnterAt=$enteredAt;CredentialStatus=$credStatus; Index = $index; Uid = $uid; Name = $name; Instance = $inst; Step = '交棒'; Exit = -1; Result = '失败（已停止）' })
        break
    }
    $hoExit = $hoRun.ExitCode
    if($script:idleStopped){
        if($script:loginExpired){$credStatus='LOGIN_EXPIRED'}
        Add-AccountFailure '交棒' 6 '静默超时，请人工检查' $false
        break
    }
    if ($script:loginExpired -and $hoExit -eq 0) { $hoExit = 1 }
    $verdict = ''
    $verdictText = ''
    try {
        $last = Get-Content -LiteralPath (Join-Path $root 'out\handoff-last-result.json') -Raw -Encoding utf8 | ConvertFrom-Json
        if ([string]$last.TargetUid -eq $uid -and $last.TaskId -eq $TaskId -and
            [IO.File]::GetLastWriteTimeUtc((Join-Path $root 'out\handoff-last-result.json')) -ge $startedUtc) { $verdict = [string]$last.VerdictCode; $verdictText = [string]$last.Verdict }
    } catch { }

    if ($script:loginExpired) {
        $credStatus = 'LOGIN_EXPIRED'
    } elseif ($VerifySnapshot -and !(Test-QueueBlocked)) {
        $credStatus=Complete-StarRailTask -RootPath $root -Uid $uid -TaskId $TaskId -Code $hoExit -StartedUtc $startedUtc -EntryUtc $entryUtc -VerifyOnly
        if($credStatus -ne 'VERIFIED' -and $hoExit -in @(0,1)){
            $hoExit=15
            $verdict='VERIFICATION_INCOMPLETE'
            $verdictText='身份核验未通过，保留暂停'
        }
    } elseif ($NoFinalRenewal -and $index -eq $ordered.Count) {
        $credStatus = 'DISABLED'
    } elseif (!(Test-QueueBlocked)) {
        $credStatus = Complete-StarRailTask -RootPath $root -Uid $uid -TaskId $TaskId -Code $hoExit -StartedUtc $startedUtc -EntryUtc $entryUtc
    }
    Write-Run "③ 交棒结束 exit=$hoExit 结论=$verdict（$verdictText）"
    Write-Run "[收尾续期] UID=$uid 任务=$verdict 凭证=$credStatus"
    if ($hoExit -ne 0) {
        # 只放行本次明确的登录过期，UID 不符、切号与注册表异常仍中止。清理保护见 Add-AccountFailure。
        $expiredGuard = $hoExit -eq 10 -and $script:explicitExpiry -and $verdict -eq 'ACCOUNT_GUARD_TRIPPED'
        Add-AccountFailure '交棒' $hoExit $verdict ($expiredGuard -or $hoExit -in @(1,2,5,12,16))
        if ($halted) { break }
        continue
    }
    $summary.Add([pscustomobject]@{EnterAt=$enteredAt;CredentialStatus=$credStatus; Index=$index; Uid=$uid; Name=$name; Instance=$inst; Step='交棒'; Exit=0; Result="$verdict — $verdictText" })
    $lastSuccess = $acct
}

# ── 汇总落盘 ───────────────────────────────────────────────────────────────
$summary | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $runDir 'summary.json') -Encoding utf8NoBOM
Write-Run ''
Write-Run '==== 批跑汇总 ===='
foreach ($s in $summary) { Write-Run ("{0}. {1}（{2}）实例={3} 步骤={4} exit={5} 结果={6} 凭证={7}" -f $s.Index, $s.Name, $s.Uid, $s.Instance, $s.Step, $s.Exit, $s.Result, $s.CredentialStatus) }

$complete = (!$halted -and $ordered.Count -gt 0 -and $summary.Count -eq ($ordered.Count - $skippedMidRun) -and !(Test-QueueBlocked))
$failedCount = @($summary | Where-Object { $_.Exit -ne 0 }).Count
if (!$complete) { Write-Run '[停止] 批跑未完整结束，请检查日志。' }

$pauseFile = Join-Path $root "out/full-run-ui/$QueueId.stop"
if ($QueueId -and !$DryRun -and !$complete -and !$KeepGameRunning -and
    (Test-Path -LiteralPath $pauseFile) -and (Get-Content -LiteralPath $pauseFile -Raw) -eq 'pause') {
    # Only the interactive pause path requests graceful cleanup. Keep the normal safety checks.
    Write-Run '[暂停] 等待小助手退出，尝试安全关闭本轮游戏。'
    $pauseEnd = [DateTime]::UtcNow.AddSeconds(45)
    do {
        $allowed = Test-StarRailGameExitAllowed
        if ($allowed.Allowed) { break }
        Start-Sleep -Milliseconds 500
    } while ([DateTime]::UtcNow -lt $pauseEnd)
    if ($allowed.Allowed) {
        $closed = Close-StarRailGame -ProcessName StarRail -GraceSeconds 30
        Write-Run ("[暂停] 游戏已退出={0}" -f $closed.Closed)
    } else { Write-Run '[暂停] 未满足安全退出条件，请手动检查游戏。' }
} elseif ($KeepGameRunning) {
    Write-Run '[收尾] 指定 -KeepGameRunning：跳过「退出游戏」步骤，游戏保持运行。'
} elseif ($complete -and $null -ne $lastSuccess) {
    Write-Run '[收尾] 账号清单处理完，开始退出游戏（先优雅关闭，超时强制兜底）…'
    try {
        $preCheck = Test-StarRailGameExitAllowed
        Write-Run ("[收尾] 前置检查：{0}" -f $preCheck.Message)
        $gameExit = Close-StarRailGame -ProcessName 'StarRail' -GraceSeconds 30 -ForceWaitSeconds 30 -Force
        Write-Run ("[收尾] 优雅关闭结果：{0}" -f $gameExit.Message)
        Write-Run ("[收尾] 是否走强制兜底={0}（强制结束 {1} 个）优雅关闭 {2} 个；最终游戏仍在运行={3}（剩余 PID=[{4}]）耗时={5}s" -f
            $gameExit.Forced, $gameExit.ForcedCount, $gameExit.GracefulCount, (-not $gameExit.Closed), ($gameExit.Remaining -join ','), $gameExit.ElapsedSeconds)
        if ($gameExit.Closed) {
            Write-Run '[收尾] 游戏已全部退出。'
        } else {
            Write-Run '[收尾] 游戏未能完全退出，请人工检查处理（原因见上两行，本脚本不再做其它动作）。'
        }
    } catch {
        Write-Run ("[收尾] 退出游戏时发生异常（批跑结果不受影响，游戏保持现状）：{0}" -f $_.Exception.Message)
    }
}

Write-Run "==== 批跑结束 runId=$runId（日志目录 $runDir）===="
if (!$complete) { exit 1 }
if ($failedCount -gt 0) { exit 2 }
exit 0



} finally {
    if ($null -ne $gameLease) { $gameLease.Dispose() }
    $env:PATH = $previousPath
    $env:CRUISE_OWNER_DIR = $oldOwnerDir
    $env:CRUISE_QUEUE_WATCH = $oldQueueWatch
}