#Requires -Version 7.0
<#
.SYNOPSIS
    账号清单命令行入口（E 阶段）：列出 / 登记 / 查新鲜度 / 未收录快照扫描 /
    最新快照对照与指向（LatestSnapshot / UseLatestSnapshot）/
    小助手实例绑定（BindInstance / UnbindInstance / SetDefaultInstance /
    ClearDefaultInstance / ListInstances）。
.DESCRIPTION
    本脚本是 lib\AccountRegistry.psm1（+ lib\M7AHandoff.psm1 的实例状态查询）的薄 CLI。
    只读快照 + 只写 <工程根>\accounts.json；绝不写注册表、绝不改 / 删 .lkcred、绝不打印
    凭证明文、不碰游戏、不真跑任何 m7a 任务（ListInstances 只跑只读子命令 --status）。
    本阶段不做任何自动登录 —— 捕获仍是「用户手动登录 → 跑 core\Capture-Account.ps1 → 跑本脚本登记」。
.PARAMETER Action
    List             列出清单（uid/name/snapshot/capturedAtUtc/年龄/是否超阈值/快照是否存在/状态/
                     小助手实例列）。
    Register         登记/更新一个账号（同一 UID 只更新不重复创建；UID 不一致拒绝；
                     已有账号的 m7a 实例绑定保留不动；-Name/-Server/-Note 只有显式给出才覆盖）。
    Freshness        查新鲜度：列出「建议重抓」的账号与原因。
    LatestSnapshot   只读对照：每个账号「清单当前快照 / 该 UID 最新快照 / 是否有更新可用」。
    UseLatestSnapshot 把清单的 snapshot/capturedAtUtc 指向每个账号的最新快照（-TargetUid 可选：
                     给了只更新该账号，没给更新全部账号；只有更新时才写清单，幂等）。
    ScanUnregistered 只读报告：out\srcreds\ 里未被清单收录的快照（不自动收录）。
    BindInstance     给账号绑定一个小助手实例（一账号一实例）：-TargetUid + -M7aExe 必填。
    UnbindInstance   解除账号的实例绑定：-TargetUid 必填。
    SetDefaultInstance   设置全局默认实例（兜底）：-M7aExe 必填。
    ClearDefaultInstance 清除全局默认实例。
    ListInstances        只读列出所有已绑定实例的 --status 概览（JSON）。
.PARAMETER Snapshot
    Register 时必填：已存在的 .lkcred 快照路径（uid 与 capturedAtUtc 从快照信封读，不手填）。
.PARAMETER Name
    账号备注名（可选；仅显式给出时覆盖已有值）。
.PARAMETER Server
    服务器（仅显式给出时覆盖已有值）。
.PARAMETER Note
    备注（可选；仅显式给出时覆盖已有值）。
.PARAMETER ExpectedUid
    期望 UID（可选）；给出时必须与快照信封 uid 一致，否则拒绝登记。
.PARAMETER TargetUid
    BindInstance / UnbindInstance 必填：目标账号 UID（纯数字）。
    UseLatestSnapshot 可选：给了只更新该账号，没给更新全部账号。
.PARAMETER M7aExe
    BindInstance / SetDefaultInstance 必填：m7a.exe 的绝对路径。
.PARAMETER M7aDataDir
    可选：小助手独立数据目录（绝对路径；必须已存在，不允许 m7a 替我们创建）。
.PARAMETER M7aDisplayName
    可选：实例显示名（缺省自动推导）。
.PARAMETER RegistryPath
    账号清单路径（缺省 <工程根>\accounts.json；测试可传临时清单）。
.PARAMETER Json
    以单行 JSON 输出（供 WinUI3 薄壳解析）；默认人类可读表格。
.EXAMPLE
    .\core\Manage-Accounts.ps1 -Action List
.EXAMPLE
    .\core\Manage-Accounts.ps1 -Action Register -Snapshot out\srcreds\A_165806047.lkcred -Name 大湿小号
.EXAMPLE
    .\core\Manage-Accounts.ps1 -Action BindInstance -TargetUid 100200570 -M7aExe 'E:\March7thAssistant 林方超\March7thAssistant_full\m7a.exe'
.EXAMPLE
    .\core\Manage-Accounts.ps1 -Action ListInstances -Json
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('List', 'Register', 'Freshness', 'ScanUnregistered',
        'LatestSnapshot', 'UseLatestSnapshot',
        'BindInstance', 'UnbindInstance', 'SetDefaultInstance', 'ClearDefaultInstance', 'ListInstances',
        'Delete', 'SetEnabled')][string] $Action,
    [string] $Snapshot,
    [AllowEmptyString()][string] $Name = '',
    [string] $Server = 'cn',
    [AllowEmptyString()][string] $Note = '',
    [ValidatePattern('^\d+$')][string] $ExpectedUid,
    [ValidatePattern('^\d+$')][string] $TargetUid,
    [string] $M7aExe = '',
    [string] $M7aDataDir = '',
    [string] $M7aDisplayName = '',
    [switch] $DeleteSnapshot,
    [string] $Enabled = '',
    [string] $RegistryPath = '',
    [switch] $Json
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
Import-Module (Join-Path $root 'lib\AccountRegistry.psm1')
Import-Module (Join-Path $root 'lib\M7AHandoff.psm1')

if ([string]::IsNullOrWhiteSpace($RegistryPath)) { $RegistryPath = Get-StarRailAccountRegistryPath }

# 日志（只记元数据，绝不写凭证明文）
$logDir = Join-Path $root 'logs'
if (-not (Test-Path -LiteralPath $logDir)) { New-Item -ItemType Directory -Path $logDir -Force | Out-Null }
$logFile = Join-Path $logDir ('account-registry-' + (Get-Date).ToString('yyyyMMdd') + '.log')
function Write-MaLog([string] $Message) {
    $line = '[' + (Get-Date).ToString('yyyy-MM-dd HH:mm:ss') + '] ' + $Message
    Add-Content -LiteralPath $logFile -Value $line -Encoding utf8NoBOM
    if (-not $Json) { Write-Host $line }
}

function Get-OutDir { return (Join-Path (Join-Path $root 'out') 'srcreds') }

function Assert-MaConfigChangeAllowed {
    Import-Module (Join-Path $root 'lib\PhaseLock.psm1')
    Assert-StarRailPhaseAllows -Operation ChangeConfig
}

function Convert-MaIsoUtc([object] $Text) {
    # ISO8601 UTC 串 / DateTime → DateTime(UTC)；解析失败返回 $null（「最新快照是否更新」比较用）
    if ($null -eq $Text) { return $null }
    if ($Text -is [datetime]) { return $Text.ToUniversalTime() }
    $s = [string]$Text
    if ([string]::IsNullOrWhiteSpace($s)) { return $null }
    $dt = [datetime]::MinValue
    $styles = [System.Globalization.DateTimeStyles]::AssumeUniversal -bor [System.Globalization.DateTimeStyles]::AdjustToUniversal
    if ([datetime]::TryParse($s, [System.Globalization.CultureInfo]::InvariantCulture, $styles, [ref] $dt)) { return $dt }
    return $null
}

try {
    switch ($Action) {

        'List' {
            Write-MaLog "清单列出：registry=$RegistryPath outDir=$(Get-OutDir)"
            $rows = @(Get-StarRailAccountList -RegistryPath $RegistryPath)
            if ($Json) {
                # -InputObject 传数组：保证单条时也输出 [{...}]、空时输出 []（前端解析稳定）
                Write-Output (ConvertTo-Json -InputObject @($rows) -Depth 10 -Compress)
            }
            else {
                if ($rows.Count -eq 0) {
                    Write-Host '（空清单：还没有登记任何账号）'
                }
                foreach ($r in $rows) {
                    $ageText = if ($null -eq $r.AgeHours) { '?' } else { $r.AgeHours }
                    $staleText = if ($r.ExceedsThreshold) { "是(>$($r.ThresholdHours)h)" } else { '否' }
                    $existText = if ($r.SnapshotExists) { '存在' } else { '缺失!' }
                    $instText = if ($r.M7aBinding -eq '未绑定') { '未绑定' }
                                elseif ([string]::IsNullOrWhiteSpace($r.M7aIssue)) { "$($r.M7aDisplayName)[$($r.M7aBinding)]" }
                                else { "$($r.M7aDisplayName)[$($r.M7aBinding)/无效]" }
                    $enabledText = if ($r.Enabled) { '启用' } else { '禁用' }
                    Write-Host ("uid={0,-12} name={1,-12} snapshot={2,-24} capturedAtUtc={3,-26} age={4}h stale={5,-10} file={6,-5} status={7,-6} enabled={8,-2} 小助手实例={9}" -f `
                            $r.Uid, $r.Name, $r.Snapshot, $r.CapturedAtUtc, $ageText, $staleText, $existText, $r.Status, $enabledText, $instText)
                    if (-not [string]::IsNullOrWhiteSpace($r.M7aIssue)) {
                        Write-Host "    - 实例问题：$($r.M7aIssue)"
                    }
                }
                Write-Host ("合计 {0} 个账号。" -f $rows.Count)
            }
        }

        'Register' {
            Assert-MaConfigChangeAllowed
            if ([string]::IsNullOrWhiteSpace($Snapshot)) { throw 'Register 必须带 -Snapshot <已存在的 .lkcred 路径>' }
            # 只有显式给出的 -Name / -Server / -Note 才覆盖（不显式传绝不清空已有显示名）
            $regArgs = @{ SnapshotPath = $Snapshot }
            if ($PSBoundParameters.ContainsKey('Name')) { $regArgs['Name'] = $Name }
            if ($PSBoundParameters.ContainsKey('Server')) { $regArgs['Server'] = $Server }
            if ($PSBoundParameters.ContainsKey('Note')) { $regArgs['Note'] = $Note }
            if (-not [string]::IsNullOrWhiteSpace($ExpectedUid)) { $regArgs['ExpectedUid'] = $ExpectedUid }
            $regArgs['RegistryPath'] = $RegistryPath
            $result = Register-StarRailAccount @regArgs
            Write-MaLog "登记$($result.Action)：uid=$($result.Entry.uid) snapshot=$($result.Entry.snapshot)"
            if ($Json) {
                Write-Output (($result | ConvertTo-Json -Depth 10 -Compress))
            }
            else {
                Write-Host "登记结果 = $($result.Action)（同一 UID 只更新不重复创建）"
                Write-Host "  uid           = $($result.Entry.uid)"
                Write-Host "  name          = $($result.Entry.name)"
                Write-Host "  server        = $($result.Entry.server)"
                Write-Host "  snapshot      = $($result.Entry.snapshot)"
                Write-Host "  capturedAtUtc = $($result.Entry.capturedAtUtc)（从快照信封读取，非手填）"
                Write-Host "  note          = $($result.Entry.note)"
                Write-Host "  清单          = $($result.RegistryPath)"
            }
        }

        'Delete' {
            Assert-MaConfigChangeAllowed
            if ([string]::IsNullOrWhiteSpace($TargetUid)) { throw 'Delete 必须带 -TargetUid <纯数字UID>' }
            $delRes = Remove-StarRailAccount -TargetUid $TargetUid -DeleteSnapshot:$DeleteSnapshot -RegistryPath $RegistryPath -OutDir (Get-OutDir)
            $warnLog = if (-not [string]::IsNullOrWhiteSpace($delRes.snapshotWarning)) { " warn=$($delRes.snapshotWarning)" } else { '' }
            Write-MaLog "删除账号：uid=$($delRes.uid) name=$($delRes.name) backup=$($delRes.backupPath) snapshotDeleted=$($delRes.snapshotDeleted)$warnLog"
            if ($Json) {
                Write-Output ($delRes | ConvertTo-Json -Depth 10 -Compress)
            }
            else {
                Write-Host "已删除账号：uid=$($delRes.uid) name=$($delRes.name)"
                if (-not [string]::IsNullOrWhiteSpace($delRes.backupPath)) { Write-Host "  备份      = $($delRes.backupPath)" }
                if ($DeleteSnapshot) {
                    Write-Host "  快照删除  = $(if ($delRes.snapshotDeleted) { "已删除 $($delRes.snapshot)" } else { '未删除' })"
                    if (-not [string]::IsNullOrWhiteSpace($delRes.snapshotWarning)) { Write-Host "  提示      = $($delRes.snapshotWarning)" }
                }
            }
        }

        'SetEnabled' {
            Assert-MaConfigChangeAllowed
            if ([string]::IsNullOrWhiteSpace($TargetUid)) { throw 'SetEnabled 必须带 -TargetUid <纯数字UID>' }
            $enabledText = $Enabled.Trim().ToLowerInvariant()
            if ($enabledText -in @('true', '1')) { $enabledBool = $true }
            elseif ($enabledText -in @('false', '0')) { $enabledBool = $false }
            else { throw "SetEnabled 必须带有效的 -Enabled 参数（true/false/1/0），实收：'$Enabled'" }
            $setRes = Set-StarRailAccountEnabled -TargetUid $TargetUid -Enabled $enabledBool -RegistryPath $RegistryPath
            Write-MaLog "设置账号启用状态：uid=$($setRes.uid) name=$($setRes.name) enabled=$($setRes.enabled) backup=$($setRes.backupPath)"
            if ($Json) {
                Write-Output ($setRes | ConvertTo-Json -Depth 10 -Compress)
            }
            else {
                Write-Host "已更新账号启用状态：uid=$($setRes.uid) name=$($setRes.name) enabled=$(if ($setRes.enabled) { '启用' } else { '禁用' })"
                if (-not [string]::IsNullOrWhiteSpace($setRes.backupPath)) { Write-Host "  备份      = $($setRes.backupPath)" }
            }
        }

        'Freshness' {
            Write-MaLog '查新鲜度：扫全部账号'
            $rows = @(Get-StarRailAccountFreshness -RegistryPath $RegistryPath)
            $stale = @($rows | Where-Object { $_.NeedsRecapture })
            if ($Json) {
                Write-Output ([pscustomobject]@{ stale = $stale } | ConvertTo-Json -Depth 10 -Compress)
            }
            else {
                if ($stale.Count -eq 0) {
                    Write-Host '没有需要重抓的账号（全部新鲜）。'
                }
                foreach ($r in $stale) {
                    $ageText = if ($null -eq $r.AgeHours) { '?' } else { $r.AgeHours }
                    Write-Host ("建议重抓：uid={0,-12} name={1,-12} snapshot={2,-24} age={3}h 小助手实例={4}" -f $r.Uid, $r.Name, $r.Snapshot, $ageText, $r.M7aBinding)
                    foreach ($reason in $r.Reasons) { Write-Host "    - $reason" }
                }
                Write-Host ("合计 {0} 个账号，其中 {1} 个建议重抓。" -f $rows.Count, $stale.Count)
            }
        }

        'ScanUnregistered' {
            Write-MaLog "未收录快照扫描（只读，不自动收录）：outDir=$(Get-OutDir)"
            $rows = @(Find-UnregisteredStarRailSnapshot -RegistryPath $RegistryPath)
            if ($Json) {
                Write-Output ([pscustomobject]@{ unregistered = $rows } | ConvertTo-Json -Depth 10 -Compress)
            }
            else {
                if ($rows.Count -eq 0) {
                    Write-Host 'out\srcreds\ 下没有未收录的快照。'
                }
                foreach ($r in $rows) {
                    Write-Host ("未收录：snapshot={0,-40} uid={1,-12} capturedAtUtc={2,-26} kind={3}" -f `
                            $r.Snapshot, $(if ($r.Uid) { $r.Uid } else { '?' }), $(if ($r.CapturedAtUtc) { $r.CapturedAtUtc } else { '?' }), $r.Kind)
                    Write-Host "    - $($r.Reason)"
                }
                Write-Host ("合计 {0} 个未收录快照（只读报告，不会自动收进清单）。" -f $rows.Count)
            }
        }

        'LatestSnapshot' {
            Write-MaLog "最新快照对照（只读，不写清单）：registry=$RegistryPath outDir=$(Get-OutDir)"
            $registry = Read-StarRailAccountRegistry -RegistryPath $RegistryPath
            $rowsLs = [System.Collections.Generic.List[object]]::new()
            foreach ($e in @($registry.accounts)) {
                $latest = Get-StarRailLatestSnapshotForUid -Uid ([string]$e.uid) -OutDir (Get-OutDir)
                $latestSnap = ''
                $latestCap = ''
                if ($null -ne $latest) { $latestSnap = [string]$latest.FileName; $latestCap = [string]$latest.CapturedAtUtc }
                $curDt = Convert-MaIsoUtc $e.capturedAtUtc
                $newDt = Convert-MaIsoUtc $latestCap
                $hasUpdate = $false
                if ($null -ne $latest) {
                    # 只有「最新快照严格更新」才算有更新可用（与 UseLatestSnapshot 的写入条件一致）
                    $hasUpdate = -not ($null -ne $curDt -and $null -ne $newDt -and $newDt -le $curDt)
                }
                $statusLs = if ($null -eq $latest) { '无可用快照' } elseif ($hasUpdate) { '有更新可用' } else { '已是最新' }
                $rowsLs.Add([pscustomobject]@{
                        Uid                 = [string]$e.uid
                        Name                = [string]$e.name
                        CurrentSnapshot     = [string]$e.snapshot
                        CurrentCapturedAtUtc = [string]$e.capturedAtUtc
                        LatestSnapshot      = $latestSnap
                        LatestCapturedAtUtc = $latestCap
                        HasUpdate           = $hasUpdate
                        Status              = $statusLs
                    })
            }
            if ($Json) {
                Write-Output (ConvertTo-Json -InputObject @($rowsLs.ToArray()) -Depth 10 -Compress)
            }
            else {
                if ($rowsLs.Count -eq 0) {
                    Write-Host '（空清单：还没有登记任何账号）'
                }
                foreach ($r in $rowsLs) {
                    Write-Host ("uid={0,-12} name={1,-12} 清单当前={2,-40}（{3}） 该UID最新={4,-40}（{5}） 状态={6}" -f `
                            $r.Uid, $r.Name, $r.CurrentSnapshot, $r.CurrentCapturedAtUtc, `
                            $(if ($r.LatestSnapshot) { $r.LatestSnapshot } else { '（无）' }), $(if ($r.LatestCapturedAtUtc) { $r.LatestCapturedAtUtc } else { '?' }), $r.Status)
                }
                Write-Host ("合计 {0} 个账号：{1} 个已是最新，{2} 个有更新可用，{3} 个无可用快照。" -f `
                        $rowsLs.Count, @($rowsLs | Where-Object { $_.Status -eq '已是最新' }).Count, `
                        @($rowsLs | Where-Object { $_.Status -eq '有更新可用' }).Count, @($rowsLs | Where-Object { $_.Status -eq '无可用快照' }).Count)
            }
        }

        'UseLatestSnapshot' {
            Assert-MaConfigChangeAllowed
            $scopeText = if (-not [string]::IsNullOrWhiteSpace($TargetUid)) { "账号 $TargetUid" } else { '全部账号' }
            Write-MaLog "清单指向最新快照：registry=$RegistryPath outDir=$(Get-OutDir) 范围=$scopeText"
            if (-not [string]::IsNullOrWhiteSpace($TargetUid)) {
                $resultsUs = @(Update-StarRailAccountToLatestSnapshot -TargetUid $TargetUid -OutDir (Get-OutDir))
            }
            else {
                $resultsUs = @(Update-StarRailAllAccountsToLatestSnapshot -OutDir (Get-OutDir))
            }
            if ($Json) {
                Write-Output (ConvertTo-Json -InputObject @($resultsUs) -Depth 10 -Compress)
            }
            else {
                foreach ($r in $resultsUs) {
                    $errText = ''
                    if ($r.PSObject.Properties['Errors'] -and @($r.Errors).Count -gt 0) { $errText = ' 错误：' + (@($r.Errors) -join '；') }
                    if ($r.Updated) {
                        Write-Host ("已更新 uid={0,-12} {1} → {2}（{3} → {4}）{5}" -f `
                                $r.Uid, $r.OldSnapshot, $r.NewSnapshot, $r.OldCapturedAtUtc, $r.NewCapturedAtUtc, $errText)
                    }
                    else {
                        Write-Host ("已是最新 uid={0,-12} {1}（{2}）{3}" -f $r.Uid, $r.OldSnapshot, $r.OldCapturedAtUtc, $errText)
                    }
                }
                $updCount = @($resultsUs | Where-Object { $_.Updated }).Count
                $errCount = @($resultsUs | Where-Object { $_.PSObject.Properties['Errors'] -and @($_.Errors).Count -gt 0 }).Count
                Write-Host ("合计 {0} 个结果：更新 {1} 个，已是最新/未更新 {2} 个，其中报错 {3} 个。" -f `
                        $resultsUs.Count, $updCount, ($resultsUs.Count - $updCount), $errCount)
            }
        }

        'BindInstance' {
            Assert-MaConfigChangeAllowed
            if ([string]::IsNullOrWhiteSpace($TargetUid)) { throw 'BindInstance 必须带 -TargetUid <纯数字UID>' }
            if ([string]::IsNullOrWhiteSpace($M7aExe)) { throw 'BindInstance 必须带 -M7aExe <m7a.exe 绝对路径>' }
            $binding = @{ exe = $M7aExe; installDir = ''; dataDir = $M7aDataDir; displayName = $M7aDisplayName }
            $entry = Set-StarRailAccountM7ABinding -TargetUid $TargetUid -Binding $binding -RegistryPath $RegistryPath
            Write-MaLog "绑定实例：uid=$TargetUid instance=$($entry.m7a.displayName) exe=$($entry.m7a.exe) dataDir=$($entry.m7a.dataDir)"
            if ($Json) {
                Write-Output ($entry | ConvertTo-Json -Depth 10 -Compress)
            }
            else {
                Write-Host "绑定成功（一账号一实例）"
                Write-Host "  uid         = $($entry.uid)"
                Write-Host "  name        = $($entry.name)"
                Write-Host "  实例显示名  = $($entry.m7a.displayName)"
                Write-Host "  exe         = $($entry.m7a.exe)"
                Write-Host "  installDir  = $($entry.m7a.installDir)"
                Write-Host "  dataDir     = $($entry.m7a.dataDir)"
            }
        }

        'UnbindInstance' {
            Assert-MaConfigChangeAllowed
            if ([string]::IsNullOrWhiteSpace($TargetUid)) { throw 'UnbindInstance 必须带 -TargetUid <纯数字UID>' }
            $entry = Remove-StarRailAccountM7ABinding -TargetUid $TargetUid -RegistryPath $RegistryPath
            Write-MaLog "解除绑定：uid=$TargetUid"
            if ($Json) {
                Write-Output ($entry | ConvertTo-Json -Depth 10 -Compress)
            }
            else {
                Write-Host "已解除绑定：uid=$($entry.uid) name=$($entry.name)"
            }
        }

        'SetDefaultInstance' {
            Assert-MaConfigChangeAllowed
            if ([string]::IsNullOrWhiteSpace($M7aExe)) { throw 'SetDefaultInstance 必须带 -M7aExe <m7a.exe 绝对路径>' }
            $binding = @{ exe = $M7aExe; installDir = ''; dataDir = $M7aDataDir; displayName = $M7aDisplayName }
            $def = Set-StarRailDefaultM7ABinding -Binding $binding -RegistryPath $RegistryPath
            Write-MaLog "设置全局默认实例：instance=$($def.displayName) exe=$($def.exe)"
            if ($Json) {
                Write-Output ($def | ConvertTo-Json -Depth 10 -Compress)
            }
            else {
                Write-Host "全局默认实例已设置：$($def.displayName) ← $($def.exe)"
            }
        }

        'ClearDefaultInstance' {
            Assert-MaConfigChangeAllowed
            $null = Remove-StarRailDefaultM7ABinding -RegistryPath $RegistryPath
            Write-MaLog '清除全局默认实例'
            if ($Json) {
                Write-Output ([pscustomobject]@{ cleared = $true } | ConvertTo-Json -Compress)
            }
            else {
                Write-Host '全局默认实例已清除。'
            }
        }

        'ListInstances' {
            Write-MaLog "实例概览（只读 --status）：registry=$RegistryPath"
            $report = Get-M7ABoundInstanceStatus -RegistryPath $RegistryPath
            Write-Output ($report | ConvertTo-Json -Compress -Depth 6)
        }
    }
    exit 0
}
catch {
    Write-MaLog ('[失败] ' + $_.Exception.Message)
    Write-Host ('操作失败：' + $_.Exception.Message)
    exit 1
}

