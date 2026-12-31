#Requires -Version 7.0
<#
.SYNOPSIS
    批跑收尾关游戏：全部账号跑完后安全退出星穹铁道（先优雅关闭，超时再强制兜底）。
.DESCRIPTION
    两个导出函数：

      * Test-StarRailGameExitAllowed  前置检查（关游戏前必须全部满足，任一不满足即「不关」）：
          ① 小助手相关进程（m7a / March7th Assistant / March7th Launcher / March7thAssistant /
             March7th Updater，名单可注入）一个都不能在跑 —— 小助手运行期间绝不动游戏；
          ② Assert-StarRailPhaseAllows -Operation 'CloseGame'（lib\PhaseLock.psm1）不抛错。
        返回 { Allowed; Message }，绝不抛异常。

      * Close-StarRailGame  关游戏：内部先调 Test-StarRailGameExitAllowed，不允许时直接返回
        Closed=$false 并带原因（绝不关闭任何进程）；允许时对每个目标进程先 CloseMainWindow()
        优雅关闭（最多等 -GraceSeconds 秒）→ 超时仍运行且显式 -Force 时 Stop-Process -Force
        兜底（再等 -ForceWaitSeconds 秒）→ 仍不退出则如实报告失败。
        不传 -Force 时只做优雅关闭、绝不强制结束。

    安全红线（模块自身保证）：
      * 只处理进程名与 -ProcessName 「完全一致」的进程（精确比较，绝不通配、绝不碰其它任何进程名；
        强制结束前再复核一次进程名，防 PID 复用误伤）；
      * 不写注册表、不改任何文件（调用方自己写日志）；
      * 强制结束仅在显式 -Force 时发生。
.NOTES
    模块名 : GameExit   （被 core\Run-AllAccounts.ps1 引用，也供 tests\T31-game-exit.ps1 调用）
#>

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# 工程根（模块位于 <root>\lib\ 下）
$script:GameExitModuleRoot = Split-Path -Parent $PSScriptRoot

# C 阶段互斥锁（lib\PhaseLock.psm1）：小助手任务（HandoffRunning）运行期间禁止关游戏（硬门槛，抛错拒绝）。
Import-Module (Join-Path $PSScriptRoot 'PhaseLock.psm1')

# 小助手相关进程默认名单（任一在跑就绝不关游戏）；可注入以便测试替身验证。
$script:DefaultAssistantProcessNames = @(
    'm7a'
    'March7th Assistant'
    'March7th Launcher'
    'March7thAssistant'
    'March7th Updater'
)

#region ── 内部工具 ─────────────────────────────────────────────────────────

function Get-StarRailProcessByNameExact {
    <#
    .SYNOPSIS
        精确按进程名取进程（-eq 全等比较，绝不通配、绝不命中别的进程名）。
    #>
    [CmdletBinding()]
    [OutputType([object[]])]
    param(
        [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string] $Name
    )
    return @(Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.ProcessName -eq $Name })
}

function Test-StarRailPidAliveByName {
    <#
    .SYNOPSIS
        某 PID 是否仍是「指定进程名」的存活进程（顺带防 PID 被别的进程复用后误伤）。
    #>
    [CmdletBinding()]
    [OutputType([bool])]
    param(
        [Parameter(Mandatory)][int] $Id,
        [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string] $Name
    )
    $q = Get-Process -Id $Id -ErrorAction SilentlyContinue
    return ($null -ne $q -and $q.ProcessName -eq $Name)
}

#endregion

#region ── 前置检查 ─────────────────────────────────────────────────────────

function Test-StarRailGameExitAllowed {
    <#
    .SYNOPSIS
        关游戏前置检查：① 小助手相关进程均未运行；② PhaseLock 允许 CloseGame。
        返回 { Allowed; Message }，绝不抛异常。
    .PARAMETER AssistantProcessNames
        小助手相关进程名列表（默认 m7a / March7th Assistant / March7th Launcher /
        March7thAssistant / March7th Updater）；可注入供测试替身验证。
    .OUTPUTS
        PSCustomObject：Allowed(bool) / Message(string)
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter()][AllowEmptyCollection()][string[]] $AssistantProcessNames = $script:DefaultAssistantProcessNames
    )

    # ① 小助手相关进程一个都不能在跑（小助手运行期间绝不动游戏）
    $running = @(Get-Process -ErrorAction SilentlyContinue | Where-Object {
            $procName = $_.ProcessName
            @($AssistantProcessNames | Where-Object { $_ -eq $procName }).Count -gt 0
        })
    if ($running.Count -gt 0) {
        $desc = ($running | ForEach-Object { "$($_.ProcessName)(PID=$($_.Id))" } | Sort-Object -Unique) -join '、'
        return [pscustomobject]@{
            Allowed = $false
            Message = "前置检查不通过：小助手相关进程仍在运行（$desc）。小助手运行期间绝不关闭游戏，请等它跑完后再试。"
        }
    }

    # ② 相位互斥锁硬门槛（小助手任务 HandoffRunning 期间禁止关游戏；抛错即不允许）
    try {
        Assert-StarRailPhaseAllows -Operation 'CloseGame'
    } catch {
        return [pscustomobject]@{
            Allowed = $false
            Message = "前置检查不通过：$($_.Exception.Message)"
        }
    }

    return [pscustomobject]@{
        Allowed = $true
        Message = '前置检查通过：小助手相关进程均未运行，且相位互斥锁允许关闭游戏。'
    }
}

#endregion

#region ── 关游戏（先优雅，后强制兜底）─────────────────────────────────────

function Close-StarRailGame {
    <#
    .SYNOPSIS
        关闭游戏进程：内部先做前置检查（Test-StarRailGameExitAllowed），不允许时直接返回
        Closed=$false 并带原因（绝不关闭任何进程）；允许时先 CloseMainWindow() 优雅关闭，
        超时仍在运行且显式 -Force 时 Stop-Process -Force 兜底；仍不退出则如实报告失败。
    .PARAMETER ProcessName
        目标进程名（精确匹配）；默认 StarRail。可注入其它名字供测试用哑进程验证。
    .PARAMETER GraceSeconds
        优雅关闭（CloseMainWindow）后最多等待多少秒，默认 30。
    .PARAMETER ForceWaitSeconds
        强制结束后最多等待多少秒，默认 30。
    .PARAMETER Force
        显式允许「优雅关闭超时后 Stop-Process -Force 兜底」；不传 -Force 时只做优雅关闭、绝不强制结束。
    .PARAMETER AssistantProcessNames
        小助手相关进程名列表（透传给 Test-StarRailGameExitAllowed）；可注入供测试。
    .OUTPUTS
        PSCustomObject：Found / Closed / GracefulCount / ForcedCount / Forced / Remaining / ElapsedSeconds / Message
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter()][ValidateNotNullOrEmpty()][string] $ProcessName = 'StarRail',
        [Parameter()][ValidateRange(0, 3600)][int] $GraceSeconds = 30,
        [Parameter()][ValidateRange(0, 3600)][int] $ForceWaitSeconds = 30,
        [Parameter()][switch] $Force,
        [Parameter()][AllowEmptyCollection()][string[]] $AssistantProcessNames = $script:DefaultAssistantProcessNames
    )

    $clock = [System.Diagnostics.Stopwatch]::StartNew()

    # ── 0) 前置检查（最先执行；不允许时绝不关闭任何进程）──────────────────
    $check = Test-StarRailGameExitAllowed -AssistantProcessNames $AssistantProcessNames
    if (-not $check.Allowed) {
        $seen = @(Get-StarRailProcessByNameExact -Name $ProcessName)
        $clock.Stop()
        return [pscustomobject]@{
            Found          = ($seen.Count -gt 0)
            Closed         = $false
            GracefulCount  = 0
            ForcedCount    = 0
            Forced         = $false
            Remaining      = @($seen | ForEach-Object { $_.Id })
            ElapsedSeconds = [math]::Round($clock.Elapsed.TotalSeconds, 1)
            Message        = $check.Message
        }
    }

    # ── 1) 精确枚举目标进程（绝不通配、绝不碰其它任何进程名）──────────────
    $targets = @(Get-StarRailProcessByNameExact -Name $ProcessName)
    if($targets.Count -and !$env:CRUISE_OWNER_DIR){throw '无进程归属凭据，禁止自动关闭'}
    if ($env:CRUISE_OWNER_DIR) {
        . (Join-Path $PSScriptRoot '../../lib/LoginGuard.ps1')
        Assert-CruiseAssistantStopped (Join-Path $PSScriptRoot '../out/assistant-watch')
        foreach($target in $targets){Assert-CruiseProcess $target}
    }
    if ($targets.Count -eq 0) {
        $clock.Stop()
        return [pscustomobject]@{
            Found          = $false
            Closed         = $true
            GracefulCount  = 0
            ForcedCount    = 0
            Forced         = $false
            Remaining      = @()
            ElapsedSeconds = [math]::Round($clock.Elapsed.TotalSeconds, 1)
            Message        = "未发现名为「$ProcessName」的进程，无需关闭（无事可做算成功）。"
        }
    }
    $initialIds = @($targets | ForEach-Object { $_.Id })
    $total = $initialIds.Count

    # ── 2) 先优雅关闭（CloseMainWindow），最多等 GraceSeconds ─────────────
    foreach ($p in $targets) {
        try {
            $p.Refresh()
            if ($p.HasExited) { continue }
            $null = $p.CloseMainWindow()
        } catch {
            # 单个进程的优雅关闭请求失败不阻断其余；交给后续兜底/如实汇报
        }
    }
    $deadline = (Get-Date).AddSeconds($GraceSeconds)
    while ($true) {
        $aliveIds = @($initialIds | Where-Object { Test-StarRailPidAliveByName -Id $_ -Name $ProcessName })
        if ($aliveIds.Count -eq 0) { break }
        if ((Get-Date) -ge $deadline) { break }
        Start-Sleep -Milliseconds 250
    }
    $gracefulCount = [math]::Max(0, $total - $aliveIds.Count)

    # ── 3) 兜底强制（仅显式 -Force；不传 -Force 绝不强制结束）─────────────
    $forcedCount = 0
    $usedForce = $false
    if ($Force -and $aliveIds.Count -gt 0) {
        foreach ($id in $aliveIds) {
            # 强制结束前复核：PID 必须仍是「同名」存活进程（防 PID 复用误伤别的进程）
            if (-not (Test-StarRailPidAliveByName -Id $id -Name $ProcessName)) { continue }
            $usedForce = $true
            try {
                $original=$targets | Where-Object Id -eq $id | Select-Object -First 1
                if(!$original -or $original.HasExited){continue}
                if($env:CRUISE_OWNER_DIR){ Assert-CruiseProcess $original }
                $original.Kill($false)
                $forcedCount++
            } catch {
                # kill 失败不吞结果：留到 Remaining / Message 里如实汇报
            }
        }
        if ($usedForce) {
            $deadline = (Get-Date).AddSeconds($ForceWaitSeconds)
            while ($true) {
                $aliveIds = @($initialIds | Where-Object { Test-StarRailPidAliveByName -Id $_ -Name $ProcessName })
                if ($aliveIds.Count -eq 0) { break }
                if ((Get-Date) -ge $deadline) { break }
                Start-Sleep -Milliseconds 250
            }
        }
    }
    $clock.Stop()

    $remaining = @($aliveIds)
    $closed = ($remaining.Count -eq 0)

    # ── 4) 汇总（中文一句话，绝不含任何凭证明文）──────────────────────────
    $message = if (-not $closed) {
        if ($usedForce) {
            "发现 $total 个「$ProcessName」进程：优雅退出 $gracefulCount 个，强制结束 $forcedCount 个（Stop-Process -Force），仍有 $($remaining.Count) 个（PID=$($remaining -join ',')）未退出，请人工处理。"
        } else {
            "发现 $total 个「$ProcessName」进程：优雅关闭（CloseMainWindow）等待 $GraceSeconds 秒后仍有 $($remaining.Count) 个（PID=$($remaining -join ',')）在运行；未指定 -Force，不做强制结束。"
        }
    } elseif ($usedForce) {
        "发现 $total 个「$ProcessName」进程：优雅退出 $gracefulCount 个，超时后强制结束 $forcedCount 个（Stop-Process -Force），已全部退出。"
    } else {
        "发现 $total 个「$ProcessName」进程：全部优雅关闭（CloseMainWindow）退出，未使用强制，已全部退出。"
    }

    return [pscustomobject]@{
        Found          = $true
        Closed         = $closed
        GracefulCount  = $gracefulCount
        ForcedCount    = $forcedCount
        Forced         = $usedForce
        Remaining      = $remaining
        ElapsedSeconds = [math]::Round($clock.Elapsed.TotalSeconds, 1)
        Message        = $message
    }
}

#endregion

Export-ModuleMember -Function @(
    'Test-StarRailGameExitAllowed'
    'Close-StarRailGame'
)
