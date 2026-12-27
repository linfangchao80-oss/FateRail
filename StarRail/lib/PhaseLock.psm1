#Requires -Version 7.0
<#
.SYNOPSIS
    阶段互斥锁 / 状态机（C 阶段新增）：保证「我们的切号阶段」与「小助手运行阶段」永不重叠。
.DESCRIPTION
    用「命名互斥锁（跨进程）+ 进程内标志 + 状态文件」三件套实现可核验的互斥机制：

      * Enter-StarRailPhaseLock  进入「小助手运行（HandoffRunning）」阶段，取得命名互斥锁；
      * Exit-StarRailPhaseLock   释放互斥锁、清理状态文件；
      * Test-StarRailPhaseLockHeld  判断锁当前是否被占用（进程内标志 OR 跨进程命名互斥锁探测）；
      * Assert-StarRailPhaseAllows  硬门槛：小助手运行期间禁止 写注册表 / 恢复凭证 / 关游戏 /
        改配置 / 启动新的交棒 或 切号操作（违规直接抛错，绝不只是警告）。

    强制点：lib\Audit.psm1 的唯一注册表写入口在「触碰注册表之前」调用
    Assert-StarRailPhaseAllows -Operation RegistryWrite —— 小助手运行期间任何注册表写入
    都会在第一个字节写进去之前被拦下（跨进程同样生效，因为命名互斥锁对所有进程可见）。

    设计取舍（与 m7a 的 active.json 同类教训）：**不信任任何陈旧状态文件**。状态文件只用于
    展示/诊断；「是否被占用」的唯一权威是命名互斥锁（持有者进程崩溃后锁会被释放/废弃，
    探测方拿到废弃锁视为「未占用」，不会被陈旧文件卡死）。
.NOTES
    模块名 : PhaseLock   （被 lib\Audit.psm1 / lib\M7AHandoff.psm1 / core\Handoff.ps1 引用）
#>

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# 命名互斥锁名（同会话跨进程可见；不加 Global\ 前缀，全部相关进程都在同一登录会话内）
$script:PhaseMutexName = 'StarRailHandoff.PhaseLock.v1'

# 进程内持有状态（同进程多线程下命名互斥锁是可重入的，必须叠加进程内标志才能拦住自己）
$script:PhaseMutex = $null
$script:PhaseHeldLocally = $false

# 状态文件（仅诊断展示用，不作为占用判定依据）
$script:PhaseRoot = Split-Path -Parent $PSScriptRoot
$script:PhaseStateFile = Join-Path $script:PhaseRoot 'out\phase-state.json'

# 操作 → 中文展示名（Assert-StarRailPhaseAllows 的拒绝文案用）
$script:OperationNames = @{
    'RegistryWrite' = '写注册表'
    'RestoreCred'   = '恢复凭证'
    'CloseGame'     = '关闭游戏'
    'ChangeConfig'  = '修改配置'
    'StartHandoff'  = '启动交棒/切号（与另一阶段重叠）'
    'UpdateCred'    = '更新凭证（.lkcred 续期）'
}

#region ── 内部 ─────────────────────────────────────────────────────────────

function Get-PhaseStateFilePath {
    [CmdletBinding()]
    [OutputType([string])]
    param()
    return $script:PhaseStateFile
}

function Write-PhaseStateFile {
    param(
        [Parameter(Mandatory)][string] $Phase,
        [Parameter(Mandatory)][string] $Owner
    )
    try {
        $dir = Split-Path -Parent $script:PhaseStateFile
        if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
        $state = [ordered]@{
            Phase       = $Phase
            Owner       = $Owner
            Pid         = $PID
            Machine     = $env:COMPUTERNAME
            StartedAtUtc = [datetime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ss.fffZ', [System.Globalization.CultureInfo]::InvariantCulture)
        }
        Set-Content -LiteralPath $script:PhaseStateFile -Value ($state | ConvertTo-Json -Compress) -Encoding utf8NoBOM
    } catch {
        # 状态文件只用于诊断，写不进去不影响互斥正确性（权威是命名互斥锁）
    }
}

function Remove-PhaseStateFile {
    try {
        if (Test-Path -LiteralPath $script:PhaseStateFile) { Remove-Item -LiteralPath $script:PhaseStateFile -Force }
    } catch { }
}

#endregion

#region ── 互斥锁 / 状态机 ──────────────────────────────────────────────────

function Enter-StarRailPhaseLock {
    <#
    .SYNOPSIS
        进入「小助手运行」阶段：取得跨进程命名互斥锁并写状态文件。已被占用时直接抛错（绝不重叠）。
    .OUTPUTS
        PSCustomObject 相位令牌：Phase/Owner/Pid/StartedAtUtc（退出时传给 Exit-StarRailPhaseLock）
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter()][string] $Phase = 'HandoffRunning',
        [Parameter()][string] $Owner = 'unknown'
    )

    if ($script:PhaseHeldLocally) {
        throw "相位互斥锁已被本进程占用（Phase=HandoffRunning），禁止重叠进入（互斥锁/状态机）。"
    }

    $mutex = [System.Threading.Mutex]::new($false, $script:PhaseMutexName)
    $acquired = $false
    try {
        $acquired = $mutex.WaitOne(0)
    } catch [System.Threading.AbandonedMutexException] {
        # 前一持有者崩溃：锁被废弃，视为无人占用（绝不被陈旧状态卡死）
        $acquired = $true
    }
    if (-not $acquired) {
        $mutex.Dispose()
        $hint = ''
        try { $s = Get-StarRailPhaseState; if ($null -ne $s) { $hint = "（当前占用者：$($s.Owner) pid=$($s.Pid)）" } } catch { }
        throw "相位互斥锁已被其它进程占用：小助手任务正在运行期间禁止任何切号/交棒重叠操作$hint。"
    }

    $script:PhaseMutex = $mutex
    $script:PhaseHeldLocally = $true
    Write-PhaseStateFile -Phase $Phase -Owner $Owner

    return [pscustomobject]@{
        Phase        = $Phase
        Owner        = $Owner
        Pid          = $PID
        StartedAtUtc = [datetime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ss.fffZ', [System.Globalization.CultureInfo]::InvariantCulture)
    }
}

function Exit-StarRailPhaseLock {
    <#
    .SYNOPSIS
        退出「小助手运行」阶段：释放命名互斥锁、清状态文件。幂等（未持有时直接返回）。
    #>
    [CmdletBinding()]
    param()

    if ($script:PhaseHeldLocally -and $null -ne $script:PhaseMutex) {
        try { $script:PhaseMutex.ReleaseMutex() } catch { }
        try { $script:PhaseMutex.Dispose() } catch { }
    }
    $script:PhaseMutex = $null
    $script:PhaseHeldLocally = $false
    Remove-PhaseStateFile
}

function Test-StarRailPhaseLockHeld {
    <#
    .SYNOPSIS
        相位锁当前是否被占用。判定权威 = 进程内标志 OR 跨进程命名互斥锁探测；
        状态文件只作展示，绝不参与判定（避免 m7a active.json 那种陈旧文件误判）。
    .OUTPUTS
        [bool]
    #>
    [CmdletBinding()]
    [OutputType([bool])]
    param()

    # 1) 进程内标志（拦住本进程自己：命名互斥锁对同线程可重入）
    if ($script:PhaseHeldLocally) { return $true }

    # 2) 跨进程探测：试图以 0 超时拿一次锁；拿到 = 没人占用（立刻放回），拿不到 = 被占用
    $mutex = $null
    try {
        $mutex = [System.Threading.Mutex]::OpenExisting($script:PhaseMutexName)
    } catch [System.Threading.WaitHandleCannotBeOpenedException] {
        return $false   # 锁不存在 = 没人占用
    } catch {
        return $false
    }
    try {
        $got = $false
        try { $got = $mutex.WaitOne(0) } catch [System.Threading.AbandonedMutexException] { $got = $true }
        if ($got) { try { $mutex.ReleaseMutex() } catch { }; return $false }
        return $true
    } finally {
        try { $mutex.Dispose() } catch { }
    }
}

function Assert-StarRailPhaseAllows {
    <#
    .SYNOPSIS
        硬门槛：小助手运行（HandoffRunning）期间禁止 RegistryWrite / RestoreCred / CloseGame /
        ChangeConfig / StartHandoff / UpdateCred；违规直接抛错（绝不只是警告）。
    .PARAMETER Operation
        RegistryWrite | RestoreCred | CloseGame | ChangeConfig | StartHandoff | UpdateCred
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [ValidateSet('RegistryWrite', 'RestoreCred', 'CloseGame', 'ChangeConfig', 'StartHandoff', 'UpdateCred')]
        [string] $Operation
    )

    if (Test-StarRailPhaseLockHeld) {
        $display = $script:OperationNames[$Operation]
        throw "操作被拒绝（互斥锁/状态机）：三月七小助手任务运行期间（Phase=HandoffRunning）禁止「$display」。请等小助手跑完或用「停止」按钮结束后再试。"
    }
}

function Get-StarRailPhaseState {
    <#
    .SYNOPSIS
        读状态文件（仅诊断展示）。文件不存在或解析失败返回 $null。
    #>
    [CmdletBinding()]
    param()
    try {
        if (-not (Test-Path -LiteralPath $script:PhaseStateFile)) { return $null }
        $raw = Get-Content -LiteralPath $script:PhaseStateFile -Raw -Encoding utf8
        if ([string]::IsNullOrWhiteSpace($raw)) { return $null }
        return ($raw | ConvertFrom-Json)
    } catch {
        return $null
    }
}

#endregion

Export-ModuleMember -Function @(
    'Enter-StarRailPhaseLock'
    'Exit-StarRailPhaseLock'
    'Test-StarRailPhaseLockHeld'
    'Assert-StarRailPhaseAllows'
    'Get-StarRailPhaseState'
    'Get-PhaseStateFilePath'
)
