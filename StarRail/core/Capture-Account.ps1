#Requires -Version 7.0
<#
.SYNOPSIS
    捕获当前登录账号的星铁凭证为 .lkcred 快照（B1 捕获入口）。
.DESCRIPTION
    用户在游戏里登录某账号后（游戏可已关闭，注册表值仍保留），运行本脚本把当前
    HKCU:\Software\miHoYo\崩坏：星穹铁道 捕获成加密 .lkcred。必须带 -ExpectedUid 校验，
    UID 不符则在写盘前拒绝。捕获不需要游戏在跑。
    捕获仅读注册表、绝不写注册表、绝不写小助手任何文件。
.PARAMETER Name
    快照名（只允许字母数字、下划线、点、短横线），落盘为 <OutDir>\<Name>.lkcred。
.PARAMETER ExpectedUid
    期望的 UID；与注册表实际 UID 不符则拒绝存盘（硬校验）。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9_.\-]+$')][string] $Name,
    [Parameter(Mandatory)][ValidatePattern('^\d+$')][string] $ExpectedUid,
    [string] $OutDir,
    [ValidateSet('Identity', 'Full')][string] $Scope = 'Identity',
    [switch] $Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
Import-Module (Join-Path $root 'lib\Audit.psm1')
Import-Module (Join-Path $root 'lib\StarRailCred.psm1')

if ([string]::IsNullOrWhiteSpace($OutDir)) { $OutDir = Join-Path $root 'out\srcreds' }

# 日志（绝不写任何凭证明文）
$logDir = Join-Path $root 'logs'
if (-not (Test-Path -LiteralPath $logDir)) { New-Item -ItemType Directory -Path $logDir -Force | Out-Null }
$logFile = Join-Path $logDir ('capture-' + (Get-Date).ToString('yyyyMMdd') + '.log')
function Write-CapLog([string] $Message) {
    $line = '[' + (Get-Date).ToString('yyyy-MM-dd HH:mm:ss') + '] ' + $Message
    Add-Content -LiteralPath $logFile -Value $line -Encoding utf8NoBOM
    Write-Host $line
}

try {
    Import-Module (Join-Path $root "lib\PhaseLock.psm1")
    Assert-StarRailPhaseAllows -Operation UpdateCred
    $liveUid = Get-StarRailLiveUid
    Write-CapLog "当前 App_LastUserID=$liveUid（REG_DWORD 读取）"
    Write-CapLog "捕获开始 Name=$Name ExpectedUid=$ExpectedUid Scope=$Scope OutDir=$OutDir"

    $snap = New-StarRailCredSnapshot -Name $Name -ExpectedUid $ExpectedUid -OutDir $OutDir -Scope $Scope -Force:$Force

    $meta = Get-StarRailSnapshotInfo -Path $snap.Path
    Write-CapLog "捕获成功: path=$($snap.Path) uid=$($snap.Uid) valueCount=$($snap.ValueCount)"

    Write-Host ''
    Write-Host "快照已保存：$($snap.Path)"
    Write-Host "  game          = $($meta.Game)   （必须是 starrail-cn，不是 genshin-cn）"
    Write-Host "  uid           = $($meta.Uid)"
    Write-Host "  valueCount    = $($meta.ValueCount)"
    Write-Host "  capturedAtUtc = $($meta.CapturedAtUtc)"
    Write-Host "  scope         = $($meta.Scope)"
    exit 0
}
catch {
    Write-CapLog ('[失败] ' + $_.Exception.Message)
    Write-Host ('捕获失败：' + $_.Exception.Message)
    exit 1
}

