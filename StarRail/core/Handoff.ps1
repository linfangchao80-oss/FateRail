#Requires -Version 7.0
<#
.SYNOPSIS
    C 阶段交棒入口：第 2 段（交棒三月七小助手 ⑦⑧⑨）+ 第 3 段（收尾 ⑩⑪）。
.DESCRIPTION
    用法（真跑由主脑另行安排；本阶段只写代码 + 不真跑任务的验证）：
      pwsh -File core\Handoff.ps1 -TargetUid 165806047 -DryRun          # 只校验 + 打印命令行
      pwsh -File core\Handoff.ps1 -TargetUid 165806047                   # 交棒（任务默认 main）
      pwsh -File core\Handoff.ps1 -TaskId daily -TargetUid 165806047 -TimeoutMinutes 30

    一账号一实例（方案 A）：交棒一律按 -TargetUid 从账号清单解析该账号绑定的小助手实例；
    解析/校验失败 → 退出码 16（INSTANCE_INVALID），**绝不调用 m7a**。

    三条护栏（见 lib\M7AHandoff.psm1）：
      1) 交棒前 UID 不符 → 中止（未调用 m7a），绝不让小助手切号；
      2) 必须显式 `--account <目标UID>`，硬拦截 `--account all` 与 `--workflow-name`；
      3) 退出码 2 + reason=account_* → 立刻中止、绝不重试、报用户人工检查。
.PARAMETER TaskId
    任务 ID（默认 main=完整运行）。真跑时必须来自 m7a.exe --list --json 的动态列表。
.PARAMETER TargetUid
    目标账号 UID（纯数字）。交棒前强制与注册表当前登录 UID 比对，不符即中止；
    同时用于解析该账号绑定的小助手实例（-ListTasks / -Stop 也用它选实例）。
.PARAMETER RegistryPath
    账号清单路径（缺省 <工程根>\accounts.json；测试可传临时清单）。
.PARAMETER TimeoutMinutes
    任务超时上限（默认 60，可配）。**到点只提示、绝不 kill**；停止请用「停止」按钮
    （m7a --control current stop）。
.PARAMETER DryRun
    只做校验与打印将要执行的完整命令行，**绝不启动任何 m7a 任务**。
.PARAMETER DegradeFromInWorld
    InWorld 判定失败的降级路径 b：仍交棒给小助手让它自己进去（小助手界面识别更强），
    但交棒前 UID 校验照常，UID 不对直接中止、不走 b。
.PARAMETER ListTasks
    只读模式：输出 m7a.exe --list --json 的任务列表（JSON，含 instance 信息），供 UI 任务
    下拉动态取。给了 -TargetUid 就用该账号的实例（解析失败 exit 16）；没给就用全局默认
    实例（没有则 exit 16）。输出格式：
    {"tasks":[{"id","name"}],"instance":{"displayName","exe","installDir","dataDir","viaGlobalDefault"}}
.PARAMETER ListInstances
    只读模式：输出所有已绑定小助手实例的 --status 概览（单行 JSON）：
    {"default":<对象或null>,"instances":[{Key/DisplayName/Exe/InstallDir/DataDir/Uids/
    StatusOk/ReportedInstallDir/FirstRunCompleted/GuiRunning/ActiveRun/Version/Error}]}
.PARAMETER Stop
    停止正在运行的交棒：m7a.exe --control current stop（绝不直接 kill 进程）。
    需要 -TargetUid（该账号的实例）或全局默认实例来确定对哪个实例发停止指令；都没有则
    拒绝并提示（exit 16），绝不猜。
.PARAMETER AssistantIdleCheck
    只读模式：输出小助手是否完全退出（**所有已绑定实例**的 --status + 原进程检查）。
.PARAMETER UpdateCred
    手动「更新凭证」：**先确认所有已绑定小助手实例完全退出**才允许，重新捕获当前账号 .lkcred。
    自动续期是它的补充、不是替代（只有界面按钮会触发本模式）。
.PARAMETER NoCredRenewal
    本次不做续期判定回报。注意（2026-12-11 设计更正）：**自动续期不在 m7a 收尾捕获**
    （游戏还在跑时抓到的是过渡态），而是挂在「切下一个账号」入口（core\Switch-Account.ps1
    阶段 0）：先续期（游戏在跑允许 -Force、-ExpectedUid 硬校验绝不绕过）→ 关游戏 → B1 恢复；
    护栏失败路径（退出码 2 + account_*、3、4、5、6）与 m7a 未完全退出一律不续期。
.PARAMETER MockScript
    测试替身脚本（仅供 tests\T13~T19 模拟 m7a 输出/退出码；缺省绝不使用，真跑走真实 m7a.exe）。
#>
[CmdletBinding()]
param(
    [Parameter()][string] $TaskId = 'main',
    [Parameter()][string] $TargetUid = '',
    [Parameter()][ValidateRange(0.01, 1440)][double] $TimeoutMinutes = 60,
    [Parameter()][switch] $DryRun,
    [Parameter()][switch] $DegradeFromInWorld,
    [Parameter()][switch] $ListTasks,
    [Parameter()][switch] $ListInstances,
    [Parameter()][switch] $Stop,
    [Parameter()][switch] $AssistantIdleCheck,
    [Parameter()][switch] $UpdateCred,
    [Parameter()][switch] $NoCredRenewal,
    [string] $VerifySnapshot = '',
    [switch] $RenewAfterTask,
    [Parameter()][switch] $AllowRealM7ATask,
    [Parameter()][string] $M7AExe = '',
    [Parameter()][string] $MockScript = '',
    [Parameter()][string] $RegistryPath = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# 输出必须 UTF8，否则 m7a 的中文输出乱码（本机实测硬性要求）
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$root = Split-Path -Parent $PSScriptRoot
$cruiseRoot=Split-Path -Parent $root
. (Join-Path $cruiseRoot 'lib/LoginGuard.ps1')

Import-Module (Join-Path $root 'lib\PhaseLock.psm1')
Import-Module (Join-Path $root 'lib\Audit.psm1')
Import-Module (Join-Path $root 'lib\StarRailCred.psm1')
Import-Module (Join-Path $root 'lib\AccountRegistry.psm1')
Import-Module (Join-Path $root 'lib\M7AHandoff.psm1')

if ([string]::IsNullOrWhiteSpace($RegistryPath)) { $RegistryPath = Get-StarRailAccountRegistryPath }

# ── 测试替身接缝（缺省走真实 m7a.exe；-MockScript 仅供单元测试）──────────
$prefixArgs = @()
if (-not [string]::IsNullOrWhiteSpace($MockScript)) {
    if (-not (Test-Path -LiteralPath $MockScript)) { throw "找不到测试替身脚本：$MockScript" }
    $M7AExe = Join-Path $PSHOME 'pwsh.exe'
    $prefixArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Resolve-Path -LiteralPath $MockScript).Path)
}
# 注意：-M7AExe 留空时不在这里兜底 —— 实例一律由绑定解析（Resolve-M7AAccountBinding）。

# 交棒入口退出码（供 UI/脚本判定；与 m7a 退出码分开）
function Get-HandoffExitCode([string] $VerdictCode) {
    switch ($VerdictCode) {
        'SUCCESS'                { return 0 }
        'DRY_RUN'                { return 0 }
        'TASK_FAILED'            { return 1 }
        'PARAM_ERROR'            { return 2 }
        'UID_MISMATCH_ABORT'     { return 3 }
        'SINGLE_INSTANCE_BLOCKED'{ return 4 }
        'ALREADY_RUNNING'        { return 4 }
        'FIRST_RUN_UNCONFIRMED'  { return 5 }
        'STOPPED_BY_USER'        { return 6 }
        'NO_ADMIN'               { return 7 }
        'ACCOUNT_GUARD_TRIPPED'  { return 10 }
        'ACCOUNT_SWITCH_DETECTED'{ return 11 }
        'REGISTRY_WRITE_DETECTED'{ return 11 }
        'ARG_REJECTED'           { return 12 }
        'TASK_NOT_FOUND'         { return 12 }
        'STATUS_QUERY_FAILED'    { return 13 }
        'PHASE_CONFLICT'         { return 14 }
        'INSTANCE_INVALID'       { return 16 }
        'HANDOFF_OUTPUT_STALLED' { return 17 }
        'INTERNAL_ERROR'         { return 15 }
        default                  { return 1 }
    }
}

function Resolve-HandoffInstance {
    # -TargetUid 给了 → 该账号绑定的实例；否则 → 全局默认实例。失败直接 exit 16（可操作提示）。
    param([string] $Uid)
    try {
        if (-not [string]::IsNullOrWhiteSpace($Uid)) {
            return (Resolve-M7AAccountBinding -TargetUid $Uid -RegistryPath $RegistryPath)
        }
        return (Resolve-M7ADefaultBinding -RegistryPath $RegistryPath)
    } catch {
        Write-Host ('[拒绝] ' + $_.Exception.Message)
        exit 16
    }
}

try {
    # ── 只读模式：任务列表（UI 任务下拉动态取）──────────────────────────
    if ($ListTasks) {
        $inst = Resolve-HandoffInstance -Uid $TargetUid
        $inv = Resolve-M7AInvocation -Binding $inst -M7AExe $M7AExe -M7APrefixArgs $prefixArgs -OwnerText "账号 $TargetUid"
        $tasks = Get-M7ATaskList -M7AExe $inv.Exe -M7APrefixArgs $inv.PrefixArgs
        $payload = [ordered]@{
            tasks    = @($tasks | ForEach-Object { [ordered]@{ id = $_.Id; name = $_.Name } })
            instance = [ordered]@{
                displayName      = $inv.DisplayName
                exe              = $inv.Exe
                installDir       = $inv.InstallDir
                dataDir          = $inv.DataDir
                viaGlobalDefault = [bool]$inv.ViaGlobalDefault
            }
        }
        Write-Host ($payload | ConvertTo-Json -Compress -Depth 4)
        exit 0
    }

    # ── 只读模式：所有已绑定小助手实例概览（--status 汇总）───────────────
    if ($ListInstances) {
        $report = Get-M7ABoundInstanceStatus -RegistryPath $RegistryPath -M7AExe $M7AExe -M7APrefixArgs $prefixArgs
        Write-Host ($report | ConvertTo-Json -Compress -Depth 6)
        exit 0
    }

    # ── 停止：m7a --control current stop（绝不 kill 进程）───────────────
    if ($Stop) {
        $inst = Resolve-HandoffInstance -Uid $TargetUid
        Write-Host "[停止] 发送停止指令到实例 $($inst.displayName)（$($inst.exe)）：m7a.exe --control current stop（不 kill 进程）"
        $r = Stop-M7AHandoff -Binding $inst -M7AExe $M7AExe -M7APrefixArgs $prefixArgs
        Write-Host ("[停止] exit=$($r.ExitCode) output=$($r.Output)")
        exit ([int]$r.ExitCode)
    }

    # ── 只读模式：小助手是否完全退出（更新凭证按钮的可用条件）────────────
    if ($AssistantIdleCheck) {
        $idleState = Get-M7AAssistantIdleState -AllBoundInstances -RegistryPath $RegistryPath -M7AExe $M7AExe -M7APrefixArgs $prefixArgs
        $assistantNames = @('m7a', 'March7th Assistant', 'March7th Launcher', 'March7thAssistant', 'March7th Updater')
        $procCheck = Test-StarRailGameRunning -ProcessNames $assistantNames
        $idle = ($idleState.Idle -and -not $procCheck.Running)
        $msg = if ($idle) { '小助手已完全退出（所有已绑定实例无任务、无图形界面，且无相关进程）' }
               else { "小助手未完全退出：$($idleState.Detail) 进程=$(@($procCheck.Processes) -join ',')" }
        $payload = [ordered]@{
            idle                 = $idle
            active_run           = $idleState.ActiveRun
            gui_running          = $idleState.GuiRunning
            assistant_processes  = @($procCheck.Processes)
            message              = $msg
        }
        Write-Host ($payload | ConvertTo-Json -Compress -Depth 4)
        if ($idle) { exit 0 } else { exit 4 }
    }

    # ── 手动「更新凭证」：先确认所有已绑定实例完全退出才可用；绝不自动续期 ──
    if ($UpdateCred) {
        Write-Host '[更新凭证] 手动模式（自动续期是它的补充、不是替代；本按钮必须先确认所有已绑定小助手实例完全退出才可用）'
        Assert-StarRailPhaseAllows -Operation 'UpdateCred'
        $idleState = Get-M7AAssistantIdleState -AllBoundInstances -RegistryPath $RegistryPath -M7AExe $M7AExe -M7APrefixArgs $prefixArgs
        $assistantNames = @('m7a', 'March7th Assistant', 'March7th Launcher', 'March7thAssistant', 'March7th Updater')
        $procCheck = Test-StarRailGameRunning -ProcessNames $assistantNames
        if (-not $idleState.Idle -or $procCheck.Running) {
            Write-Host "[拒绝] 小助手未完全退出，不允许更新凭证：$($idleState.Detail) 进程=$(@($procCheck.Processes) -join ',')"
            Write-Host '[提示] 请等小助手跑完（或用「停止」），完全退出后再点「更新凭证」。'
            exit 4
        }
        $liveUid = Get-StarRailLiveUid
    if ($liveUid) { Assert-CruiseReady $cruiseRoot "R:$liveUid" }
        if ([string]::IsNullOrWhiteSpace($liveUid)) {
            Write-Host '[拒绝] 读不到当前登录 UID（App_LastUserID_*），不允许更新凭证。'
            exit 3
        }
        $snapName = 'R_' + $liveUid + '_' + (Get-Date).ToString('yyyyMMdd-HHmmss')
        Write-Host "[更新凭证] 小助手已完全退出；重新捕获当前账号 UID=$liveUid → out\srcreds\$snapName.lkcred（只读注册表，不写注册表）"
        $capArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $root 'core\Capture-Account.ps1'),
            '-Name', $snapName, '-ExpectedUid', $liveUid)
        $cap = Invoke-M7ANativeCommand -Exe (Join-Path $PSHOME 'pwsh.exe') -Arguments $capArgs -TimeoutSeconds 120 `
            -OnLine ({ param($line) Write-Host ('[Capture] ' + $line) })
        Write-Host "[更新凭证] Capture-Account exit=$($cap.ExitCode)"
        exit ([int]$cap.ExitCode)
    }

    # ── 交棒（真跑 / DryRun）────────────────────────────────────────────
    if ([string]::IsNullOrWhiteSpace($TargetUid)) {
        Write-Host '[拒绝] 缺 -TargetUid（交棒前必须做 UID 强制校验）。'
        exit 12
    }
    if ($TargetUid -notmatch '^\d+$') {
        Write-Host "[拒绝] -TargetUid 必须纯数字（实收 '$TargetUid'）。"
        exit 12
    }

    # ── 真跑互锁（安全护栏）：非 DryRun 且非测试替身时，必须显式 -AllowRealM7ATask ──
    # 防止测试/脚本误操作真的启动 m7a 任务（本工程验收前禁止真跑）。
    if (-not $DryRun -and [string]::IsNullOrWhiteSpace($MockScript) -and -not $AllowRealM7ATask) {
        Write-Host '[拒绝] 真跑互锁：非 DryRun 且未使用测试替身（-MockScript）时，必须显式传 -AllowRealM7ATask 才会启动真实 m7a 任务。'
        Write-Host '[提示] 只校验 + 打印命令行请用 -DryRun；测试请用 -MockScript <mock-m7a.ps1>。'
        exit 12
    }

    if(!$DryRun -and !$MockScript){
    Assert-CruiseReady $cruiseRoot "R:$TargetUid" $VerifySnapshot
    if($VerifySnapshot){$NoCredRenewal=$true}
}
$startedUtc = [datetime]::UtcNow
    $result = Invoke-M7AHandoff -TaskId $TaskId -TargetUid $TargetUid -TimeoutMinutes $TimeoutMinutes `
        -DryRun:$DryRun -DegradeFromInWorld:$DegradeFromInWorld -NoCredRenewal:$NoCredRenewal `
        -M7AExe $M7AExe -M7APrefixArgs $prefixArgs -RegistryPath $RegistryPath

    Write-Host ''
    Write-Host '==== 交棒结果 ===='
    Write-Host ("任务名        : $($result.TaskName)")
    Write-Host ("小助手实例    : $($result.InstanceDisplayName) ← $($result.InstanceExe)")
    Write-Host ("退出码        : $($result.ExitCode)")
    Write-Host ("耗时(秒)      : $($result.ElapsedSeconds)")
    Write-Host ("结论          : $($result.Verdict)")
    Write-Host ("reason        : $($result.Reason)")
    Write-Host ("error         : $($result.ErrorText)")
    Write-Host ("运行记录      : $($result.RunJsonPath)")
    Write-Host ("运行日志      : $($result.RunLogPath)")
    $code = Get-HandoffExitCode -VerdictCode $result.VerdictCode
if(!$DryRun -and !$MockScript -and (!$env:CRUISE_OWNER_DIR -or $RenewAfterTask) -and
   ((Test-CruiseExpiry "[交棒] reason : $($result.Reason)") -or (Test-CruiseExpiry "[交棒] error : $($result.ErrorText)"))){
    Write-CruiseExpiry $cruiseRoot $TargetUid
    $NoCredRenewal=$true
    if(!$code){$code=1}
}
    if ($RenewAfterTask -and !$NoCredRenewal -and !$DryRun -and !$MockScript -and !$DegradeFromInWorld) {
        . (Join-Path $PSScriptRoot 'Complete-Task.ps1')
        $status = Complete-StarRailTask -RootPath $root -Uid $TargetUid -TaskId $TaskId -Code $code -StartedUtc $startedUtc
        Write-Host "[凭证结果] $status"
    } elseif ($result.CredRenewed) {
        Write-Host ("凭证续期      : 已续期 → $($result.CredRenewalSnapshotPath)（valueCount=$($result.CredRenewalValueCount)，捕获时游戏在跑=$($result.CredRenewalGameRunning)）")
    } else {
        Write-Host ("凭证续期      : 未续期 —— $($result.CredRenewalReason)")
    }
    Write-Host ("结果文件      : $($result.ResultPath)")
    exit $code
}
catch {
    Write-Host ('[失败] ' + $_.Exception.Message)
    # 实例解析/绑定校验失败 → 退出码 16（可操作提示已在消息里）
    if ($_.Exception.Message -match '小助手实例|绑定的小助手实例无效|未指定小助手实例|不在账号清单|同一实例不能绑两个账号|全局默认小助手实例') {
        exit 16
    }
    exit 1
}