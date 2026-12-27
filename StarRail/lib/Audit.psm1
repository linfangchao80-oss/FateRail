#Requires -Version 7.0
<#
.SYNOPSIS
    星穹铁道注册表写入审计 + 写入白名单硬门槛（本工程「唯一」的星铁注册表写入口）。
.DESCRIPTION
    任何对 HKCU:\Software\miHoYo\崩坏：星穹铁道 的写入都必须经 Write-StarRailRegistryValueAudited：
      1) 先做写入白名单硬门槛校验（不在白名单 → 直接抛错，绝不只是警告）；
      2) 记录写入前后的长度与 sha256 前 16 位（sha16），绝不记录任何凭证明文；
      3) 执行写入并回读；
      4) 追加一条审计记录到 logs\regwrite-YYYYMMDD.jsonl（含 UTC 时间戳、值名、类型、调用栈标识）。

    写入白名单（硬门槛）——只允许写：
      - App_LastUserID_*        （REG_DWORD，账号 UID 指针）
      - MIHOYOSDK_ADL*          （两个登录凭证槽位：MIHOYOSDK_ADL_PROD_CN_* 与 MIHOYOSDK_ADL_0）
      - User_<本账号uid>_*       （仅补建本账号当前缺失项）
    一律拒绝并抛错（硬门槛，不许只是警告）：
      - MIHOYOSDK_DEVICE_FP_*   （设备指纹，只校验、绝不写）
      - USD_*                   （星铁注册表根下不存在，不假设、不写）
      - 别的 UID 的 User_<别的uid>_*
      - 本账号 User_ 但已存在的（非补建，不允许覆盖）
      - 其它任何值
.NOTES
    模块名 : Audit   （被 lib\StarRailCred.psm1 引用，也供 tests / core 直接调用）
#>

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# 工程根（模块位于 <root>\lib\ 下）
$script:AuditModuleRoot = Split-Path -Parent $PSScriptRoot

# 星穹铁道国服注册表根
$script:StarRailRegRoot = 'HKCU:\Software\miHoYo\崩坏：星穹铁道'

# C 阶段互斥锁（lib\PhaseLock.psm1）：小助手（m7a）任务运行期间，唯一写入口必须拒绝任何写入。
# 这是「可核验的机制」而非注释：Write-StarRailRegistryValueAudited 在触碰注册表之前会调
# Assert-StarRailPhaseAllows -Operation RegistryWrite（跨进程命名互斥锁，见 tests\T18）。
Import-Module (Join-Path $PSScriptRoot 'PhaseLock.psm1')

#region ── 内部工具 ─────────────────────────────────────────────────────────

function Get-StarRailSha16 {
    <#
    .SYNOPSIS
        字节数组的 SHA256 前 16 位十六进制（小写）。审计只记 sha16，绝不记明文。
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)][AllowEmptyCollection()][byte[]] $Bytes
    )
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { $hash = $sha.ComputeHash($Bytes) } finally { $sha.Dispose() }
    $hex = ([System.BitConverter]::ToString($hash) -replace '-', '').ToLowerInvariant()
    return $hex.Substring(0, 16)
}

function ConvertTo-AuditValueBytes {
    <#
    .SYNOPSIS
        按注册表值类型把值转成「字节精确」byte[]（与 StarRailCred 的转换规则一致）。
    #>
    [CmdletBinding()]
    [OutputType([byte[]])]
    param(
        [Parameter(Mandatory)][object] $Kind,
        [Parameter()][AllowNull()][object] $Value
    )
    $k = [string]$Kind
    if ($k -eq 'Binary') {
        if ($null -eq $Value) { return , ([byte[]]@()) }
        $arr = [byte[]]$Value
        if ($arr.Length -eq 0) { return , ([byte[]]@()) }
        return , $arr
    }
    if ($k -eq 'DWord') { return [byte[]][System.BitConverter]::GetBytes([int]$Value) }
    if ($k -eq 'QWord') { return [byte[]][System.BitConverter]::GetBytes([long]$Value) }
    if ($k -eq 'String' -or $k -eq 'ExpandString') { return [byte[]][System.Text.Encoding]::Unicode.GetBytes([string]$Value) }
    if ($k -eq 'MultiString') { return [byte[]][System.Text.Encoding]::Unicode.GetBytes((@($Value) -join "`0")) }
    if ($Value -is [byte[]]) { return [byte[]]$Value }
    return [byte[]]@()
}

function Get-AuditLogFile {
    <#
    .SYNOPSIS
        当天审计日志文件路径 logs\regwrite-YYYYMMDD.jsonl（不存在则建 logs 目录）。
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param()
    $logDir = Join-Path $script:AuditModuleRoot 'logs'
    if (-not (Test-Path -LiteralPath $logDir)) {
        New-Item -ItemType Directory -Path $logDir -Force | Out-Null
    }
    return (Join-Path $logDir ("regwrite-" + (Get-Date).ToString('yyyyMMdd') + ".jsonl"))
}

function ConvertTo-AuditUtc {
    param([Parameter(Mandatory)][AllowNull()][object] $Text)
    if ($null -eq $Text) { return $null }
    if ($Text -is [datetime]) { return $Text.ToUniversalTime() }
    $parsed = [datetime]::MinValue
    $ok = [datetime]::TryParse(
        [string]$Text,
        [System.Globalization.CultureInfo]::InvariantCulture,
        [System.Globalization.DateTimeStyles]::AssumeUniversal -bor [System.Globalization.DateTimeStyles]::AdjustToUniversal,
        [ref] $parsed
    )
    if ($ok) { return $parsed }
    return $null
}

#endregion

#region ── 写入白名单硬门槛 ─────────────────────────────────────────────────

function Assert-StarRailWriteAllowed {
    <#
    .SYNOPSIS
        写入白名单硬门槛：不在白名单的写入请求直接抛错（绝不只是警告）。
    .DESCRIPTION
        见模块头部「写入白名单」。违规即 throw，保证不会有任何越界写入。
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $ValueName,
        [Parameter(Mandatory)][AllowEmptyString()][string] $TargetUid,
        [Parameter()][bool] $CurrentlyExists = $false
    )

    # 设备指纹：只校验绝不写（硬门槛）
    if ($ValueName -match '^MIHOYOSDK_DEVICE_FP_') {
        throw "写入被拒绝（硬门槛）：'$ValueName' 是设备指纹 MIHOYOSDK_DEVICE_FP_*，只允许校验、绝不允许写入。"
    }

    # USD_*：星铁注册表根下不存在，不对其做任何假设、不写
    if ($ValueName -match '^USD_') {
        throw "写入被拒绝（硬门槛）：'$ValueName' 是 USD_*。星铁注册表根下不存在 USD_，不写。"
    }

    # per-UID：User_<uid>_ 只允许补建本账号缺失项
    if ($ValueName -match '^User_(\d+)_') {
        $owner = $Matches[1]
        if ($owner -ne $TargetUid) {
            throw "写入被拒绝（硬门槛）：'$ValueName' 属于 uid=$owner，非本账号 uid=$TargetUid。绝不写别的账号的 User_* 数据块。"
        }
        if ($CurrentlyExists) {
            throw "写入被拒绝（硬门槛）：'$ValueName'（本账号 uid=$TargetUid）当前已存在。只允许补建本账号缺失项，不允许覆盖。"
        }
        return   # 允许：本账号 User_ 补建缺失项
    }

    # 白名单核心：App_LastUserID_* 与 MIHOYOSDK_ADL*
    if ($ValueName -match '^App_LastUserID_') { return }
    if ($ValueName -match '^MIHOYOSDK_ADL') { return }

    # 其它任何值一律拒绝
    throw "写入被拒绝（硬门槛）：'$ValueName' 不在写入白名单（仅 App_LastUserID_* / MIHOYOSDK_ADL* / 本账号 User_* 补建 可写）。"
}

#endregion

#region ── 唯一写入口 + 审计 ─────────────────────────────────────────────────

function Write-StarRailRegistryValueAudited {
    <#
    .SYNOPSIS
        唯一注册表写入口：白名单硬门槛 + 写入前审计 + 执行写入 + 回读 + 写入后审计。
    .DESCRIPTION
        先记写入前（值名/类型/长度/sha16）→ 白名单硬门槛校验 → 执行写入 → 回读 →
        记写入后（长度/sha16）→ 追加审计记录。全程绝不记录凭证明文。
    .OUTPUTS
        PSCustomObject：ReadbackBytes/ReadbackKind/OldLen/OldSha16/NewLen/NewSha16/Action
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][string] $ValueName,
        [Parameter(Mandatory)][ValidateSet('REG_BINARY', 'REG_DWORD', 'REG_QWORD', 'REG_SZ', 'REG_EXPAND_SZ')][string] $Kind,
        [Parameter(Mandatory)][AllowEmptyCollection()][byte[]] $Bytes,
        [Parameter(Mandatory)][AllowEmptyString()][string] $TargetUid,
        [Parameter()][string] $Caller = 'unknown',
        [Parameter()][string] $RegRoot = $script:StarRailRegRoot
    )

    # ── C 阶段互斥锁硬门槛（最先执行，在触碰注册表之前）：小助手运行期间禁止任何写入 ──
    Assert-StarRailPhaseAllows -Operation 'RegistryWrite'

    if (-not (Test-Path -LiteralPath $RegRoot)) {
        throw "找不到星铁注册表根：$RegRoot。"
    }
    $key = Get-Item -LiteralPath $RegRoot

    # ── 写入前状态 ──
    $currentlyExists = (@($key.GetValueNames()) -contains $ValueName)
    $oldBytes = $null; $oldLen = $null; $oldSha16 = $null
    if ($currentlyExists) {
        $oldRaw = $key.GetValue($ValueName, $null)
        $oldKind = $key.GetValueKind($ValueName)
        $oldBytes = ConvertTo-AuditValueBytes -Kind $oldKind -Value $oldRaw
        $oldLen = $oldBytes.Length
        $oldSha16 = Get-StarRailSha16 -Bytes $oldBytes
    }

    # ── 写入白名单硬门槛（违规即抛错，绝不写）──
    Assert-StarRailWriteAllowed -ValueName $ValueName -TargetUid $TargetUid -CurrentlyExists $currentlyExists

    # ── 执行写入（本模块是全工程唯一的 New-ItemProperty 点）──
    switch ($Kind) {
        'REG_BINARY' {
            New-ItemProperty -Path $RegRoot -Name $ValueName -PropertyType Binary -Value $Bytes -Force | Out-Null
        }
        'REG_DWORD' {
            if ($Bytes.Length -ne 4) { throw "REG_DWORD 值 '$ValueName' 的字节长度 $($Bytes.Length)，预期 4，数据异常，中止写入。" }
            $intVal = [System.BitConverter]::ToInt32($Bytes, 0)
            New-ItemProperty -Path $RegRoot -Name $ValueName -PropertyType DWord -Value $intVal -Force | Out-Null
        }
        'REG_QWORD' {
            if ($Bytes.Length -ne 8) { throw "REG_QWORD 值 '$ValueName' 的字节长度 $($Bytes.Length)，预期 8，数据异常，中止写入。" }
            $longVal = [System.BitConverter]::ToInt64($Bytes, 0)
            New-ItemProperty -Path $RegRoot -Name $ValueName -PropertyType QWord -Value $longVal -Force | Out-Null
        }
        'REG_SZ' {
            $text = [System.Text.Encoding]::Unicode.GetString($Bytes).TrimEnd([char]0)
            New-ItemProperty -Path $RegRoot -Name $ValueName -PropertyType String -Value $text -Force | Out-Null
        }
        'REG_EXPAND_SZ' {
            $text = [System.Text.Encoding]::Unicode.GetString($Bytes).TrimEnd([char]0)
            New-ItemProperty -Path $RegRoot -Name $ValueName -PropertyType ExpandString -Value $text -Force | Out-Null
        }
    }

    # ── 回读 ──
    $key2 = Get-Item -LiteralPath $RegRoot
    $readBack = $key2.GetValue($ValueName, $null)
    $readBackKind = $key2.GetValueKind($ValueName)
    $readBackBytes = ConvertTo-AuditValueBytes -Kind $readBackKind -Value $readBack
    $newLen = $readBackBytes.Length
    $newSha16 = Get-StarRailSha16 -Bytes $readBackBytes

    # ── 审计登记（只记长度 + sha16，绝不记明文）──
    $action = if (-not $currentlyExists) { 'Create' } else { 'Overwrite' }
    $entry = [ordered]@{
        TimestampUtc = [datetime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ss.fffZ', [System.Globalization.CultureInfo]::InvariantCulture)
        ValueName    = $ValueName
        Kind         = $Kind
        Action       = $action
        TargetUid    = $TargetUid
        OldLen       = $oldLen
        OldSha16     = $oldSha16
        NewLen       = $newLen
        NewSha16     = $newSha16
        Caller       = $Caller
    }
    Add-Content -LiteralPath (Get-AuditLogFile) -Value ($entry | ConvertTo-Json -Compress) -Encoding utf8NoBOM

    return [pscustomobject]@{
        ValueName     = $ValueName
        Kind          = $Kind
        Action        = $action
        ReadbackBytes = $readBackBytes
        ReadbackKind  = $readBackKind.ToString()
        OldLen        = $oldLen
        OldSha16      = $oldSha16
        NewLen        = $newLen
        NewSha16      = $newSha16
    }
}

#endregion

#region ── 审计查询 / 断言 ──────────────────────────────────────────────────

function Get-StarRailAuditLog {
    <#
    .SYNOPSIS
        给定时间区间，输出期间发生的全部注册表写入清单（读 logs\regwrite-*.jsonl）。
    .PARAMETER From
        区间起点（含），UTC 或本地时间；$null 表示不限。
    .PARAMETER To
        区间终点（含）；$null 表示不限。
    .OUTPUTS
        PSCustomObject[]：TimestampUtc/ValueName/Kind/Action/TargetUid/OldLen/OldSha16/NewLen/NewSha16/Caller
    #>
    [CmdletBinding()]
    [OutputType([object[]])]
    param(
        [Parameter()][AllowNull()][object] $From = $null,
        [Parameter()][AllowNull()][object] $To = $null
    )

    $fromDt = ConvertTo-AuditUtc -Text $From
    $toDt = ConvertTo-AuditUtc -Text $To

    $logDir = Join-Path $script:AuditModuleRoot 'logs'
    if (-not (Test-Path -LiteralPath $logDir)) { return @() }

    $entries = [System.Collections.Generic.List[object]]::new()
    foreach ($file in (Get-ChildItem -LiteralPath $logDir -Filter 'regwrite-*.jsonl' -File -ErrorAction SilentlyContinue)) {
        foreach ($line in (Get-Content -LiteralPath $file.FullName -Encoding utf8)) {
            if ([string]::IsNullOrWhiteSpace($line)) { continue }
            try { $e = $line | ConvertFrom-Json -ErrorAction Stop } catch { continue }
            $ts = ConvertTo-AuditUtc -Text $e.TimestampUtc
            if ($null -eq $ts) { continue }
            if ($null -ne $fromDt -and $ts -lt $fromDt) { continue }
            if ($null -ne $toDt -and $ts -gt $toDt) { continue }
            $entries.Add([pscustomobject]@{
                    TimestampUtc = $ts
                    ValueName    = [string]$e.ValueName
                    Kind         = [string]$e.Kind
                    Action       = [string]$e.Action
                    TargetUid    = [string]$e.TargetUid
                    OldLen       = $e.OldLen
                    OldSha16     = [string]$e.OldSha16
                    NewLen       = $e.NewLen
                    NewSha16     = [string]$e.NewSha16
                    Caller       = [string]$e.Caller
                })
        }
    }
    return @($entries | Sort-Object TimestampUtc)
}

function Test-StarRailAuditClean {
    <#
    .SYNOPSIS
        断言：给定区间内的写入清单必须「无 DEVICE_FP 写入、无别的 UID 的 User_* 写入、无 USD_、全部在白名单」。
    .OUTPUTS
        PSCustomObject：TotalWrites/DeviceFpWrites/OtherUidUserWrites/UsdWrites/NonWhitelistWrites/IsClean/Entries
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter()][AllowNull()][object] $From = $null,
        [Parameter()][AllowNull()][object] $To = $null,
        [Parameter(Mandatory)][ValidatePattern('^\d+$')][string] $TargetUid
    )

    $entries = @(Get-StarRailAuditLog -From $From -To $To)

    $deviceFp = @($entries | Where-Object { $_.ValueName -match '^MIHOYOSDK_DEVICE_FP_' })

    $otherUidUser = @($entries | Where-Object {
            if ($_.ValueName -match '^User_(\d+)_') { return ($Matches[1] -ne $TargetUid) }
            return $false
        })

    $usd = @($entries | Where-Object { $_.ValueName -match '^USD_' })

    $nonWhitelist = @($entries | Where-Object {
            $n = $_.ValueName
            if ($n -match '^App_LastUserID_') { return $false }
            if ($n -match '^MIHOYOSDK_ADL') { return $false }
            if ($n -match '^User_(\d+)_') { return ($Matches[1] -ne $TargetUid) }
            return $true
        })

    return [pscustomobject]@{
        TotalWrites         = $entries.Count
        DeviceFpWrites      = $deviceFp.Count
        OtherUidUserWrites  = $otherUidUser.Count
        UsdWrites           = $usd.Count
        NonWhitelistWrites  = $nonWhitelist.Count
        IsClean             = ($deviceFp.Count -eq 0 -and $otherUidUser.Count -eq 0 -and $usd.Count -eq 0 -and $nonWhitelist.Count -eq 0)
        Entries             = $entries
    }
}

#endregion

Export-ModuleMember -Function @(
    'Write-StarRailRegistryValueAudited'
    'Assert-StarRailWriteAllowed'
    'Get-StarRailAuditLog'
    'Test-StarRailAuditClean'
)
