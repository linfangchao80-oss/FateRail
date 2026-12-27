#Requires -Version 7.0
<#
.SYNOPSIS
    「星穹铁道账号切换助手 → 交棒三月七小助手」B1 主入口（任何触发 B1 恢复的入口）。
.DESCRIPTION
    2026-12-11 设计更正后的完整「切下一个账号」顺序（**先续期、后切号**）：
      0a 续期：先抓**当前账号**的新鲜 .lkcred（游戏可能还开着 → 捕获允许 -Force；
         -ExpectedUid 硬校验绝不绕过；m7a 未完全退出 / 护栏失败路径不续期）；
      0b 关游戏（切号必须关游戏；只关 StarRail，绝不 kill 小助手）→ 确认六个相关进程全部退出；
      ① 检查 StarRail / March7th Assistant / March7th Launcher 都没在跑；
      ② 把目标账号的 .lkcred 凭证恢复进注册表（逐值写入 + 回读校验，全部经审计）；
      ⑤ 读 App_LastUserID_*（REG_DWORD）与 -TargetUid 比对，确认当前登录 UID == 目标 UID。
    绝不启动游戏、绝不做窗口/像素操作、绝不调用 m7a 任务（③④⑥ 是 B2，⑦⑧⑨ 是 C 阶段）。
    续期只读注册表、零注册表写入、只写 out\srcreds\*.lkcred，绝不碰小助手任何文件。
.PARAMETER Snapshot
    快照（.lkcred）路径，或快照名（在 <root>\out\srcreds 下找 <名>.lkcred）。
.PARAMETER TargetUid
    目标账号 UID。必须与快照 UID 一致，否则在任何注册表写入之前拒绝（T3 硬门槛）。
.PARAMETER DryRun
    只做检查与「将要写哪些值」清单输出，绝不写任何注册表。
.PARAMETER NoRenewCred
    本次跳过 0a 自动续期（测试 / 不想覆盖当前账号快照时用）。
.PARAMETER KeepGameRunning
    本次跳过 0b 自动关游戏（测试用；① 会照常拒绝游戏在跑）。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string] $Snapshot,
    [Parameter(Mandatory)][ValidatePattern('^\d+$')][string] $TargetUid,
    [switch] $DryRun,
    [switch] $NoRenewCred,
    [switch] $KeepGameRunning
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
Import-Module (Join-Path $root 'lib\Audit.psm1')
Import-Module (Join-Path $root 'lib\StarRailCred.psm1')
Import-Module (Join-Path $root 'lib\PhaseLock.psm1')
Import-Module (Join-Path $root 'lib\AccountRegistry.psm1')
Import-Module (Join-Path $root 'lib\M7AHandoff.psm1')

$outDir = Join-Path $root 'out\srcreds'
$regRoot = 'HKCU:\Software\miHoYo\崩坏：星穹铁道'

# ── 日志（绝不写任何凭证明文，只写元数据）──
$logDir = Join-Path $root 'logs'
if (-not (Test-Path -LiteralPath $logDir)) { New-Item -ItemType Directory -Path $logDir -Force | Out-Null }
$logFile = Join-Path $logDir ('switch-' + (Get-Date).ToString('yyyyMMdd') + '.log')
function Write-SwitchLog([string] $Message) {
    $line = '[' + (Get-Date).ToString('yyyy-MM-dd HH:mm:ss') + '] ' + $Message
    Add-Content -LiteralPath $logFile -Value $line -Encoding utf8NoBOM
    Write-Host $line
}

function Get-AppLastUserIdValueName {
    $k = Get-Item -LiteralPath $regRoot
    return (@($k.GetValueNames()) | Where-Object { $_ -match '^App_LastUserID_' } | Select-Object -First 1)
}

$exitCode = 0
$uidBefore = $null
try {
    Write-SwitchLog "==== Switch-Account 开始 Snapshot=$Snapshot TargetUid=$TargetUid DryRun=$([bool]$DryRun) ===="

    # 解析快照路径
    $snapPath = if (Test-Path -LiteralPath $Snapshot) {
        (Resolve-Path -LiteralPath $Snapshot).Path
    } else {
        Join-Path $outDir "$Snapshot.lkcred"
    }
    if (-not (Test-Path -LiteralPath $snapPath)) { throw "找不到快照：$snapPath" }

    # 恢复前当前 UID（用于「恢复前后 UID」证明）
    $uidBefore = Get-StarRailLiveUid
    Write-SwitchLog "恢复前 App_LastUserID=$uidBefore"

    # 快照安全元数据（不含任何凭证明文 / 密文）
    $info = Get-StarRailSnapshotInfo -Path $snapPath
    Write-SwitchLog "快照元数据: name=$($info.Name) game=$($info.Game) uid=$($info.Uid) valueCount=$($info.ValueCount) capturedAtUtc=$($info.CapturedAtUtc)"

    # ── 阶段 0（2026-12-11 设计更正：**先续期、后切号**）────────────────────
    # 0a) 续期：先抓「当前账号」的新鲜 .lkcred（游戏可能还开着 → 捕获允许 -Force，
    #     紧接着就关游戏、抓到的是登录后的稳定值；**-ExpectedUid 硬校验绝不绕过**）。
    #     m7a 未完全退出（active_run 非空 / gui_running=true）或护栏失败路径不续期。
    #     续期必须在 ②（B1 恢复凭证）之前完成；失败/被拒不阻断切号，但如实记录。
    if ($DryRun) {
        Write-SwitchLog 'DryRun：阶段 0 跳过（不续期、不关游戏），只输出「将要写哪些值」清单。'
    } elseif (-not $NoRenewCred) {
        if ([string]::IsNullOrWhiteSpace([string]$uidBefore)) {
            Write-SwitchLog '0a 续期跳过：读不到当前登录 UID（App_LastUserID_*）。'
        } else {
            $ctx = Get-M7ASwitchRenewalContext -CurrentUid ([string]$uidBefore)
            Write-SwitchLog "0a 续期（先续期、后切号）：当前账号 UID=$uidBefore 判定上下文=$($ctx.Context)"
            try {
                # 「小助手完全退出」前置检查 = 所有已绑定实例都空闲（一账号一实例，不依赖任何默认路径）
                $renew = Invoke-M7ACredRenewal -TargetUid ([string]$uidBefore) -ExpectedUid ([string]$uidBefore) `
                    -VerdictCode $ctx.VerdictCode -Reason $ctx.Reason -ExitCode $ctx.ExitCode `
                    -CurrentUid ([string]$uidBefore) -OutDir $outDir -AllBoundInstances
                Write-SwitchLog "0a 续期结果: renewed=$($renew.Renewed) category=$($renew.ReasonCategory) gameRunning=$($renew.GameRunningAtCapture) capturedAtUtc=$($renew.CapturedAtUtc) targetUid=$($renew.TargetUid) actualUid=$($renew.ActualUid) path=$($renew.SnapshotPath) valueCount=$($renew.ValueCount)"
                Write-SwitchLog "0a 续期原因: $($renew.Reason)"
                if ($renew.Renewed -and $null -ne (Get-Command -Name 'Update-StarRailAccountToLatestSnapshot' -ErrorAction SilentlyContinue)) {
                    # 续期成功 → 清单自动指向最新快照（失败只记日志，绝不影响切号）
                    try {
                        $upd = Update-StarRailAccountToLatestSnapshot -TargetUid ([string]$uidBefore) -OutDir $outDir
                        Write-SwitchLog "0a 续期后清单指向最新快照: updated=$($upd.Updated) $($upd.OldSnapshot) -> $($upd.NewSnapshot)（$($upd.OldCapturedAtUtc) -> $($upd.NewCapturedAtUtc)）"
                    }
                    catch {
                        Write-SwitchLog ('0a 续期后清单指向最新快照失败（只记录，不影响切号）：' + $_.Exception.Message)
                    }
                }
            } catch {
                Write-SwitchLog ('0a 续期异常（不阻断切号，如实记录）：' + $_.Exception.Message)
            }
        }
    } else {
        Write-SwitchLog '0a 续期跳过：本次指定 -NoRenewCred。'
    }

    # 0b) 关游戏（**切号必须关游戏**：B1 恢复拒绝在游戏运行时写注册表，游戏会回写覆盖）。
    #     只关 StarRail 游戏进程；小助手/ m7a 一律不 kill（由 ① 确认六个相关进程全部退出）。
    if ($DryRun) {
        # DryRun 上面已跳过阶段 0
    } elseif (-not $KeepGameRunning) {
        $gameState = Test-StarRailGameRunning -ProcessNames @('StarRail')
        if ($gameState.Running) {
            Assert-StarRailPhaseAllows -Operation 'CloseGame'
            Write-SwitchLog "0b 关游戏（抓完就关，避免注册表回写竞争）：$($gameState.Processes -join '、') → Stop-Process"
            foreach ($gp in @(Get-Process -Name 'StarRail' -ErrorAction SilentlyContinue)) {
                try { Stop-Process -Id $gp.Id -Force } catch { Write-SwitchLog ("0b Stop-Process 失败（$($gp.Id)）：" + $_.Exception.Message) }
            }
            $deadline = (Get-Date).AddSeconds(30)
            while ((Get-Date) -lt $deadline -and (Get-Process -Name 'StarRail' -ErrorAction SilentlyContinue)) { Start-Sleep -Milliseconds 500 }
        }
        $gameAfter = Test-StarRailGameRunning -ProcessNames @('StarRail')
        if ($gameAfter.Running) {
            $exitCode = 2
            throw "游戏进程未能退出：$($gameAfter.Processes -join '、')（exit=2）。请手动完全关闭游戏后重试。"
        }
        Write-SwitchLog '0b 关游戏完成：StarRail 已退出'
    } else {
        Write-SwitchLog '0b 关游戏跳过：本次指定 -KeepGameRunning（测试/不自动关游戏场景；① 会照常拒绝游戏在跑）。'
    }

    # ① 进程检查：用模块默认集合（覆盖 StarRail / m7a / March7th Assistant / March7th Launcher / March7thAssistant / March7th Updater 六个），任一在跑就拒绝
    $procCheck = Test-StarRailGameRunning
    if ($procCheck.Running) {
        Write-SwitchLog "① 进程检查失败：以下进程在跑 -> $($procCheck.Processes -join ', ')"
        $exitCode = 2
        throw "有相关进程正在运行，拒绝操作（exit=2）。请先完全退出游戏与小助手（含 m7a）。"
    }
    Write-SwitchLog '① 进程检查通过：StarRail / m7a / March7th Assistant / March7th Launcher / March7thAssistant / March7th Updater 均未运行'

    # T3 硬门槛：目标 UID 必须与快照 UID 一致，否则在任何注册表写入之前拒绝（本次未写入任何注册表值）
    if ([string]$info.Uid -ne $TargetUid) {
        Write-SwitchLog "T3 硬门槛：目标 UID=$TargetUid 与快照 UID=$($info.Uid) 不符 → 拒绝，本次未写入任何注册表值。"
        $exitCode = 3
        throw "目标 UID ($TargetUid) 与快照 UID ($($info.Uid)) 不符（exit=3）。本次未写入任何注册表值。"
    }

    if ($DryRun) {
        Write-SwitchLog 'DryRun：以下为「将要写入」的白名单值清单（本次不实际写入任何注册表值）：'
        $payload = Get-StarRailPayloadObject -Envelope (Read-StarRailCredEnvelope -Path $snapPath) -ExpectedPath $snapPath
        foreach ($item in @($payload.values)) {
            $n = [string]$item.name
            if (($n -match '^App_LastUserID_') -or ($n -match '^MIHOYOSDK_ADL')) {
                Write-SwitchLog ('  [将写入] {0}  {1}  len={2}' -f $item.kind, $n, $item.byteLength)
            }
        }
        Write-SwitchLog 'DryRun 完成：未写入任何注册表值。'
        Write-SwitchLog '==== Switch-Account 结束 exit=0 ===='
        exit 0
    }

    # ② 恢复凭证（逐值写入 + 回读校验，全部经审计写入白名单）
    $restore = Restore-StarRailCredSnapshot -Path $snapPath -TargetUid $TargetUid
    Write-SwitchLog "② 恢复完成: written=$($restore.Written) changed=$($restore.Changed) unchanged=$($restore.Unchanged) skipped=$($restore.SkippedCount) backup=$($restore.SafetyBackup)"

    # 独立回读校验（Test-StarRailRestoreReadback）
    $readback = @(Test-StarRailRestoreReadback -Path $snapPath -TargetUid $TargetUid)
    foreach ($r in $readback) {
        Write-SwitchLog ('  [回读] {0}  {1}  snapLen={2} liveLen={3} sha16={4}  {5}' -f $r.Kind, $r.ValueName, $r.SnapshotLength, $r.LiveLength, $r.SnapshotSha16, $r.Status)
    }
    $readbackBad = @($readback | Where-Object { -not $_.Match })
    if ($readbackBad.Count -gt 0) {
        $exitCode = 4
        throw "回读校验失败：$($readbackBad.Count) 个值不一致（exit=4）。"
    }
    Write-SwitchLog '回读校验全部通过'

    # ⑤ 当前 UID 核对：读 App_LastUserID_*（REG_DWORD）与 -TargetUid 比对
    $nameNow = Get-AppLastUserIdValueName
    $kindNow = (Get-Item -LiteralPath $regRoot).GetValueKind($nameNow).ToString()
    $uidAfter = Get-StarRailLiveUid
    Write-SwitchLog "⑤ 当前 UID 核对: App_LastUserID($nameNow)=$uidAfter Kind=$kindNow TargetUid=$TargetUid"
    if ($kindNow -ne 'DWord') {
        $exitCode = 5
        throw "App_LastUserID 类型是 $kindNow，预期 DWord（exit=5）。"
    }
    if ($uidAfter -ne $TargetUid) {
        $exitCode = 5
        throw "当前登录 UID ($uidAfter) != 目标 UID ($TargetUid)（exit=5）。"
    }
    Write-SwitchLog '⑤ UID 核对通过（当前登录 UID == 目标 UID）'

    Write-SwitchLog '==== Switch-Account 结束 exit=0（B1 完成 ①②⑤，未启动游戏）===='
    exit 0
}
catch {
    Write-SwitchLog ('[失败] ' + $_.Exception.Message + "  (exit=$exitCode)")
    # 失败时如实回报 App_LastUserID 前后变化：仅真一致才说「前后一致」，不一致时说「已改动」+ 备份路径；
    # 绝不无条件断言「注册表未被改动」（若恢复中途已写了一部分，会如实报「已改动」）。
    try {
        $uidNow = Get-StarRailLiveUid
        foreach ($reportLine in (New-StarRailFailureUidReport -UidBefore $uidBefore -UidNow $uidNow -BackupDir $outDir)) {
            Write-SwitchLog $reportLine
        }
    } catch { }
    if ($exitCode -eq 0) { $exitCode = 1 }
    exit $exitCode
}
