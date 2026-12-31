#Requires -Version 7.0
<#
.SYNOPSIS
    账号清单引擎（E 阶段）：把「已捕获的 .lkcred 快照」结构化登记成 accounts.json，
    提供 列出 / 登记更新 / 查新鲜度 / 清单自愈标记 / 未收录快照扫描 五个能力。
.DESCRIPTION
    背景：用户计划把小助手里 7 个账号全部存成快照，捕获流程是「用户手动登录 → 我们跑
    Capture-Account.ps1 → 登记」。账号原本隐含在 out\srcreds\*.lkcred 文件名里，无法
    结构化管理、无法看哪些该重抓 —— 本模块补上这张清单。

    硬约束（与全工程一致）：
      1. 只读快照 + 只写 <工程根>\accounts.json；绝不写注册表、绝不改 / 删任何 .lkcred。
      2. 清单只存元数据（uid/name/server/snapshot/capturedAtUtc/note），绝不存任何凭证
         内容（不存 payloadDpapiBase64、不存值字节）；日志同理（只 len+sha16 级别元数据）。
      3. capturedAtUtc 必须从快照信封读取（Get-StarRailSnapshotInfo），不让用户手填。
      4. accounts.json 写入原子化（先写同目录临时文件再 File.Replace/Move）；文件不存在
         时 Read 优雅返回空清单。
      5. 本模块不碰游戏、不碰 m7a、不写注册表 —— 无任何自动登录能力。

    数据模型（accounts.json，工程根）：
      {
        "schema": 2,
        "m7a": { "exe","installDir","dataDir","displayName" },   // 可选：全局默认实例（兜底）
        "accounts": [
          { "uid": "165806047", "name": "大湿小号", "server": "cn",
            "snapshot": "A_165806047.lkcred", "capturedAtUtc": "2026-12-11T03:34:06.038Z",
            "note": "",
            "m7a": { "exe","installDir","dataDir","displayName" } }   // 可选：账号自己的实例绑定
        ]
      }
      snapshot 只存 out\srcreds\ 下的文件名（不存绝对路径，工程可搬）。
      m7a 绑定对象四字段都是字符串（一账号一实例）：exe 必填（m7a.exe 绝对路径），
      installDir/dataDir/displayName 可空（空则自动推导）；未绑定的账号与无全局默认时
      不写出对应 m7a 键。schema 1 的旧清单读取时自动迁移（先字节级备份
      <文件名>.bak-schema1-<时间戳>.bak 再原子写 schema 2，幂等、绝不覆盖原文件）。
.NOTES
    模块名   : AccountRegistry
    依赖     : StarRailCred（只用 Get-StarRailSnapshotInfo / Read-StarRailCredEnvelope 读信封头，
               以及 CredExpireHours=72 警告阈值 —— 注意那是警告阈值，不是实测过期时间）
    本阶段   : E —— 账号清单接口；不做任何自动登录，不碰游戏，不碰 m7a。
#>

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# 引入快照只读元数据接口（Get-StarRailSnapshotInfo 不解密载荷）
Import-Module (Join-Path $PSScriptRoot 'StarRailCred.psm1')

#region ── 常量 / 内部工具 ─────────────────────────────────────────────────

# 工程根（模块位于 <root>\lib\ 下）
$script:RegistryModuleRoot = Split-Path -Parent $PSScriptRoot

# 清单 schema 版本（schema 1 读取时自动迁移到 2；见 Read-StarRailAccountRegistry）
$script:AccountRegistrySchema = 2

# 清单文件名（工程根）
$script:AccountRegistryFileName = 'accounts.json'

function Get-StarRailCredWarnHours {
    <#
    .SYNOPSIS
        凭证重抓警告阈值（小时）——直接取 StarRailCred 模块里的 CredExpireHours（72），
        不在本模块另行硬编码。注意：这是「警告阈值」，不是实测过期时间
        （用户实测经验 2~3 天失效，与 72 小时吻合）。
    #>
    [CmdletBinding()]
    [OutputType([int])]
    param()

    $mod = Get-Module -Name 'StarRailCred' -ErrorAction SilentlyContinue
    if ($null -ne $mod) {
        try {
            $v = & $mod { $script:CredExpireHours }
            if ($null -ne $v) { return [int]$v }
        }
        catch { }
    }
    return 72   # 兜底：与 StarRailCred 的 CredExpireHours 同值
}

function ConvertFrom-AccountIsoUtc {
    <#
    .SYNOPSIS
        解析 ISO8601 UTC 字符串（兼容 ConvertFrom-Json 自动转 DateTime 的情况）。
        失败返回 $null（不抛），由调用方决定如何标注。
    #>
    [CmdletBinding()]
    [OutputType([datetime])]
    param(
        [Parameter()][AllowNull()][object] $Text
    )

    if ($null -eq $Text) { return $null }
    if ($Text -is [datetime]) { return $Text.ToUniversalTime() }

    $s = [string]$Text
    if ([string]::IsNullOrWhiteSpace($s)) { return $null }

    $parsed = [datetime]::MinValue
    $styles = [System.Globalization.DateTimeStyles]::AssumeUniversal -bor [System.Globalization.DateTimeStyles]::AdjustToUniversal
    $fmts = [string[]]@('yyyy-MM-ddTHH:mm:ss.fffZ', 'yyyy-MM-ddTHH:mm:ssZ', 'yyyy-MM-ddTHH:mm:ss.FFFFFFFZ')
    if ([datetime]::TryParseExact($s, $fmts, [System.Globalization.CultureInfo]::InvariantCulture, $styles, [ref] $parsed)) {
        return $parsed
    }
    if ([datetime]::TryParse($s, [System.Globalization.CultureInfo]::InvariantCulture, $styles, [ref] $parsed)) {
        return $parsed
    }
    return $null
}

function ConvertTo-AccountIsoUtc {
    <#
    .SYNOPSIS
        DateTime → 带 Z 的 ISO8601 UTC 字符串（与快照信封同一格式）。
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)][datetime] $Time
    )

    return $Time.ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ss.fffZ', [System.Globalization.CultureInfo]::InvariantCulture)
}

function ConvertTo-AccountCanonUtc {
    <#
    .SYNOPSIS
        把 capturedAtUtc（字符串或 DateTime）规范化成信封同款 ISO 串；解析失败返回 $null。
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter()][AllowNull()][object] $Text
    )

    $dt = ConvertFrom-AccountIsoUtc -Text $Text
    if ($null -eq $dt) { return $null }
    return ConvertTo-AccountIsoUtc -Time $dt
}

function ConvertTo-AccountEnabled {
    <#
    .SYNOPSIS
        解析账号条目 enabled 布尔字段：缺失或 $null 视为 $true（向后兼容存量 schema 2）。
    #>
    [CmdletBinding()]
    [OutputType([bool])]
    param([Parameter(Mandatory)][object] $Entry)
    if (-not $Entry.PSObject.Properties['enabled'] -or $null -eq $Entry.enabled) { return $true }
    $val = $Entry.enabled
    if ($val -is [bool]) { return $val }
    if ($val -is [string]) {
        $s = $val.Trim().ToLowerInvariant()
        if ($s -in @('false', '0')) { return $false }
        if ($s -in @('true', '1', '')) { return $true }
    }
    return [bool]$val
}

function ConvertTo-AccountEntry {
    <#
    .SYNOPSIS
        把清单里的一条记录规范化成固定六字段对象 + 可选 m7a 绑定（规范化后的四字段对象，
        无绑定时为 $null）。多余字段一律丢弃，绝不保留凭证内容。
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][object] $Entry
    )

    $uid = if ($Entry.PSObject.Properties['uid']) { [string]$Entry.uid } else { '' }
    if ($uid -notmatch '^\d+$') {
        throw "清单记录的 uid 非法（必须是纯数字）：'$uid'"
    }
    $m7a = $null
    if ($Entry.PSObject.Properties['m7a'] -and $null -ne $Entry.m7a) {
        $m7a = ConvertTo-M7ABindingObject -Binding $Entry.m7a -Owner "账号 $uid"
    }
    return [pscustomobject]@{
        uid          = $uid
        name         = if ($Entry.PSObject.Properties['name']) { [string]$Entry.name } else { '' }
        server       = if ($Entry.PSObject.Properties['server']) { [string]$Entry.server } else { 'cn' }
        snapshot     = if ($Entry.PSObject.Properties['snapshot']) { [string]$Entry.snapshot } else { '' }
        # 注意：ConvertFrom-Json 会把 ISO 串自动转成 DateTime（丢 Z）；必须走
        # ConvertTo-AccountCanonUtc 规范化回信封同款 ISO 串（保毫秒），直接 [string] 强转会丢精度。
        capturedAtUtc = if ($Entry.PSObject.Properties['capturedAtUtc'] -and $null -ne $Entry.capturedAtUtc) {
            $canon = ConvertTo-AccountCanonUtc -Text $Entry.capturedAtUtc
            if ($null -ne $canon) { $canon } else { [string]$Entry.capturedAtUtc }
        } else { '' }
        note         = if ($Entry.PSObject.Properties['note']) { [string]$Entry.note } else { '' }
        enabled      = (ConvertTo-AccountEnabled -Entry $Entry)
        m7a          = $m7a
    }
}

function Get-AccountSnapshotFileName {
    <#
    .SYNOPSIS
        从快照路径取纯文件名（清单只存文件名，不存绝对路径，工程可搬）。
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)][string] $Path
    )

    return [System.IO.Path]::GetFileName($Path)
}

#endregion

#region ── m7a 实例绑定：规范化 / 校验 / 实例键 ─────────────────────────────
# 一账号一实例（方案 A：每账号一份独立小助手安装）。绑定对象四个字段都是字符串，
# 只允许这四个键（其他键丢弃）：
#   exe         必填：m7a.exe 的绝对路径（文件名必须是 m7a.exe）
#   installDir  可空：安装目录；给出时必须与 exe 所在目录一致；空则取 exe 所在目录
#   dataDir     可空：独立数据目录（绝对路径）；给出时必须已存在（不允许 m7a 替我们创建）
#   displayName 可空：实例显示名；空则自动推导（installDir 末级目录为 March7thAssistant_full
#               时取其上一级目录名，否则取 installDir 末级目录名）
# 结构性错误（相对路径 / exe 文件名不对 / installDir 不一致 / dataDir 非绝对路径 / 重复绑定）
# 一律拒绝；「路径暂时不存在」允许保存（用户可能先绑定后安装），但 List 标「无效」。

function Get-M7ANormalizedPath {
    <#
    .SYNOPSIS
        路径规范化（Trim + GetFullPath + 去掉末尾分隔符），用于完整路径的不区分大小写比较。
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter()][AllowNull()][AllowEmptyString()][string] $Path
    )
    if ([string]::IsNullOrWhiteSpace($Path)) { return '' }
    $p = $Path.Trim()
    try { $p = [System.IO.Path]::GetFullPath($p) } catch { }
    return $p.TrimEnd('\', '/')
}

function Test-M7APathEqual {
    <#
    .SYNOPSIS
        两个完整路径规范化后不区分大小写比较。
    #>
    [CmdletBinding()]
    [OutputType([bool])]
    param(
        [Parameter()][AllowNull()][AllowEmptyString()][string] $A,
        [Parameter()][AllowNull()][AllowEmptyString()][string] $B
    )
    return ([string]::Equals((Get-M7ANormalizedPath -Path $A), (Get-M7ANormalizedPath -Path $B), [System.StringComparison]::OrdinalIgnoreCase))
}

function Get-M7ABindingRawField {
    # StrictMode 安全取绑定原始字段（兼容 PSCustomObject / Hashtable），返回字符串
    param(
        [Parameter(Mandatory)][object] $Binding,
        [Parameter(Mandatory)][string] $Name
    )
    if ($Binding -is [System.Collections.IDictionary]) {
        if ($Binding.Contains($Name) -and $null -ne $Binding[$Name]) { return [string]$Binding[$Name] }
        return ''
    }
    $p = $Binding.PSObject.Properties[$Name]
    if ($null -eq $p -or $null -eq $p.Value) { return '' }
    return [string]$p.Value
}

function ConvertTo-M7ABindingObject {
    <#
    .SYNOPSIS
        把绑定（原始对象/Hashtable）规范化成固定四字段对象（exe/installDir/dataDir/displayName，
        其余键一律丢弃）。结构性错误直接抛错（中文、可操作、带 Owner 定位）。
    .PARAMETER Owner
        错误定位前缀，例如「账号 100200570（林方超）」或「全局默认」。
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][object] $Binding,
        [Parameter()][string] $Owner = '小助手绑定'
    )

    $exe = (Get-M7ABindingRawField -Binding $Binding -Name 'exe').Trim()
    $installDirRaw = (Get-M7ABindingRawField -Binding $Binding -Name 'installDir').Trim()
    $dataDir = (Get-M7ABindingRawField -Binding $Binding -Name 'dataDir').Trim()
    $displayName = (Get-M7ABindingRawField -Binding $Binding -Name 'displayName').Trim()

    if ([string]::IsNullOrWhiteSpace($exe)) {
        throw "$Owner 的小助手实例绑定缺少必填字段 exe（m7a.exe 的绝对路径）。"
    }
    if (-not [System.IO.Path]::IsPathRooted($exe)) {
        throw "$Owner 的小助手实例绑定 exe 必须是绝对路径（实收 '$exe'）。"
    }
    $exeFull = Get-M7ANormalizedPath -Path $exe
    $exeName = [System.IO.Path]::GetFileName($exeFull)
    if ($exeName -ne 'm7a.exe') {
        throw "$Owner 的小助手实例绑定 exe 文件名必须是 m7a.exe（实收 '$exeName'，路径 '$exe'）。"
    }
    $exeDir = Get-M7ANormalizedPath -Path ([System.IO.Path]::GetDirectoryName($exeFull))

    $installDir = $exeDir
    if (-not [string]::IsNullOrWhiteSpace($installDirRaw)) {
        if (-not [System.IO.Path]::IsPathRooted($installDirRaw)) {
            throw "$Owner 的小助手实例绑定 installDir 必须是绝对路径（实收 '$installDirRaw'）。"
        }
        $installDir = Get-M7ANormalizedPath -Path $installDirRaw
        if (-not (Test-M7APathEqual -A $installDir -B $exeDir)) {
            throw "$Owner 的小助手实例绑定 installDir 与 exe 所在目录不一致：installDir='$installDirRaw'，exe 所在目录='$exeDir'。请删除 installDir（自动取 exe 所在目录）或改为一致。"
        }
    }

    if (-not [string]::IsNullOrWhiteSpace($dataDir)) {
        if (-not [System.IO.Path]::IsPathRooted($dataDir)) {
            throw "$Owner 的小助手实例绑定 dataDir 必须是绝对路径（实收 '$dataDir'）。"
        }
        $dataDir = Get-M7ANormalizedPath -Path $dataDir
    }

    if ([string]::IsNullOrWhiteSpace($displayName)) {
        $leaf = [System.IO.Path]::GetFileName($installDir)
        if ($leaf -ieq 'March7thAssistant_full') {
            $displayName = [System.IO.Path]::GetFileName((Get-M7ANormalizedPath -Path ([System.IO.Path]::GetDirectoryName($installDir))))
        } else {
            $displayName = $leaf
        }
    }

    return [pscustomobject]@{
        exe         = $exeFull
        installDir  = $installDir
        dataDir     = $dataDir
        displayName = $displayName
    }
}

function Get-M7AInstanceKey {
    <#
    .SYNOPSIS
        实例标识键：规范化后的 exe 完整路径小写 + '|' + （dataDir 小写或空）。
        dataDir 不同算不同实例。
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)][object] $Binding
    )
    $exe = Get-M7ANormalizedPath -Path (Get-M7ABindingRawField -Binding $Binding -Name 'exe')
    $dataDir = Get-M7ANormalizedPath -Path (Get-M7ABindingRawField -Binding $Binding -Name 'dataDir')
    return ($exe.ToLowerInvariant() + '|' + $dataDir.ToLowerInvariant())
}

function Test-StarRailM7ABinding {
    <#
    .SYNOPSIS
        单条绑定校验：结构（规范化可接受）+ 路径存在性（exe 文件 / installDir 容器 /
        dataDir 容器，dataDir 不允许让 m7a 替我们创建）。返回 { Ok; Issues: [中文问题…] }，
        问题文案可操作（含 Owner（UID/名称）、期望路径、缺什么）。
    #>
    [CmdletBinding()]
    [OutputType([hashtable])]
    param(
        [Parameter(Mandatory)][object] $Binding,
        [Parameter()][string] $Owner = '小助手绑定'
    )
    $issues = [System.Collections.Generic.List[string]]::new()
    $b = $null
    try {
        $b = ConvertTo-M7ABindingObject -Binding $Binding -Owner $Owner
    } catch {
        $issues.Add($_.Exception.Message)
        return @{ Ok = $false; Issues = @($issues.ToArray()) }
    }
    if (-not (Test-Path -LiteralPath $b.exe -PathType Leaf)) {
        $issues.Add("$Owner 绑定的小助手实例无效：m7a.exe 不存在（期望 $($b.exe)）。请确认该实例已安装，或改绑到正确的 m7a.exe。")
    }
    if (-not (Test-Path -LiteralPath $b.installDir -PathType Container)) {
        $issues.Add("$Owner 绑定的小助手实例无效：安装目录不存在（期望 $($b.installDir)）。")
    }
    if (-not [string]::IsNullOrWhiteSpace($b.dataDir) -and -not (Test-Path -LiteralPath $b.dataDir -PathType Container)) {
        $issues.Add("$Owner 绑定的小助手实例无效：数据目录不存在（期望 $($b.dataDir)）——请先手动创建该目录（本工具不允许 m7a 替我们创建目录）。")
    }
    return @{ Ok = ($issues.Count -eq 0); Issues = @($issues.ToArray()) }
}

function Get-M7AEffectiveBinding {
    <#
    .SYNOPSIS
        账号的生效绑定：自己的 m7a 优先，否则全局默认兜底；都没有返回 $null。
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object] $Entry,
        [Parameter()][AllowNull()][object] $DefaultBinding
    )
    $own = $null
    if ($Entry.PSObject.Properties['m7a']) { $own = $Entry.m7a }
    if ($null -ne $own) { return $own }
    return $DefaultBinding
}

function Test-StarRailM7ABindingSet {
    <#
    .SYNOPSIS
        绑定集合校验：对每条绑定（各账号 + 全局默认）做单条校验，并检查
        「同一个实例键不允许被两个账号解析到」（无论显式绑定还是经全局默认兜底）。
        返回 { Ok; Issues: [中文问题…]; Conflicts: [冲突说明…] }。
        注意：Save 只阻止结构性错误与重复绑定；「路径暂时不存在」允许保存（List 标「无效」）。
    #>
    [CmdletBinding()]
    [OutputType([hashtable])]
    param(
        [Parameter(Mandatory)][object] $Registry
    )
    $issues = [System.Collections.Generic.List[string]]::new()
    $conflicts = [System.Collections.Generic.List[string]]::new()

    $default = $null
    if ($Registry.PSObject.Properties['m7a']) { $default = $Registry.m7a }
    if ($null -ne $default) {
        $c = Test-StarRailM7ABinding -Binding $default -Owner '全局默认'
        foreach ($i in @($c.Issues)) { $issues.Add([string]$i) }
    }

    $map = @{}   # instanceKey → List[uid]
    foreach ($e in @($Registry.accounts)) {
        $owner = "账号 $($e.uid)（$($e.name)）"
        if ($null -ne $e.m7a) {
            $c = Test-StarRailM7ABinding -Binding $e.m7a -Owner $owner
            foreach ($i in @($c.Issues)) { $issues.Add([string]$i) }
        }
        $eff = Get-M7AEffectiveBinding -Entry $e -DefaultBinding $default
        if ($null -eq $eff) { continue }
        $key = Get-M7AInstanceKey -Binding $eff
        if (-not $map.ContainsKey($key)) { $map[$key] = [System.Collections.Generic.List[string]]::new() }
        $map[$key].Add("$($e.uid)（$($e.name)）")
    }
    foreach ($k in @($map.Keys)) {
        $uids = @($map[$k])
        if ($uids.Count -gt 1) {
            $conflicts.Add("同一实例不能绑两个账号，请为每个账号单独绑定：实例 '$k' 被 $($uids.Count) 个账号解析到（$($uids -join '、')）。")
        }
    }

    return @{
        Ok        = ($issues.Count -eq 0 -and $conflicts.Count -eq 0)
        Issues    = @($issues.ToArray())
        Conflicts = @($conflicts.ToArray())
    }
}

#endregion

#region ── 清单读写（原子写） ───────────────────────────────────────────────

function Get-StarRailAccountRegistryPath {
    <#
    .SYNOPSIS
        清单文件路径：<工程根>\accounts.json。
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter()][string] $Root
    )

    if ([string]::IsNullOrWhiteSpace($Root)) { $Root = $script:RegistryModuleRoot }
    return (Join-Path $Root $script:AccountRegistryFileName)
}

function Get-StarRailRegistryMutexName {
    param([Parameter(Mandatory)][string] $RegistryPath)

    $full = [System.IO.Path]::GetFullPath($RegistryPath).ToUpperInvariant()
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($full)
    $hex = [System.Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($bytes))
    return 'GenshinMulti-' + $hex
}

function New-StarRailRegistryMutex {
    param([Parameter(Mandatory)][string] $Name)

    try {
        return [System.Threading.Mutex]::new($false, "Global\$Name")
    }
    catch [System.UnauthorizedAccessException] {
        return [System.Threading.Mutex]::new($false, "Local\$Name")
    }
}

function Invoke-StarRailRegistryLock {
    param(
        [Parameter(Mandatory)][string] $RegistryPath,
        [Parameter(Mandatory)][scriptblock] $ScriptBlock
    )

    $mutexName = Get-StarRailRegistryMutexName -RegistryPath $RegistryPath
    $mutex = New-StarRailRegistryMutex -Name $mutexName
    $acquired = $false
    try {
        try {
            $acquired = $mutex.WaitOne([TimeSpan]::FromSeconds(10))
            if (-not $acquired) {
                throw [System.TimeoutException]::new("等待写入超时：$RegistryPath")
            }
        }
        catch [System.Threading.AbandonedMutexException] {
            $acquired = $true
        }
        try {
            & $ScriptBlock
        }
        finally {
            if ($acquired) { $mutex.ReleaseMutex() }
        }
    }
    finally {
        $mutex.Dispose()
    }
}

function Read-StarRailRegistryText {
    param([Parameter(Mandatory)][string] $RegistryPath)

    $delays = @(25, 45, 70, 100, 120)
    $attempt = 0
    while ($true) {
        $fs = $null
        $reader = $null
        try {
            $fs = [System.IO.FileStream]::new(
                $RegistryPath,
                [System.IO.FileMode]::Open,
                [System.IO.FileAccess]::Read,
                ([System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete)
            )
            $reader = [System.IO.StreamReader]::new($fs, [System.Text.UTF8Encoding]::new($false), $true)
            return $reader.ReadToEnd()
        }
        catch {
            # PowerShell wraps .NET file exceptions in MethodInvocationException.
            $exception = $_.Exception.GetBaseException()
            $retryable = (
                ($exception -is [System.IO.IOException] -and
                    $exception -isnot [System.IO.FileNotFoundException] -and
                    $exception -isnot [System.IO.DirectoryNotFoundException]) -or
                $exception -is [System.UnauthorizedAccessException]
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

function Move-StarRailRegistryFileWithRetry {
    param(
        [Parameter(Mandatory)][string] $TempPath,
        [Parameter(Mandatory)][string] $DestinationPath
    )

    $delays = @(20, 40, 60, 80, 100)
    $attempt = 0
    while ($true) {
        try {
            [System.IO.File]::Move($TempPath, $DestinationPath, $true)
            return
        }
        catch {
            # PowerShell wraps .NET file exceptions in MethodInvocationException.
            $exception = $_.Exception.GetBaseException()
            $retryable = (
                ($exception -is [System.IO.IOException] -and
                    $exception -isnot [System.IO.FileNotFoundException] -and
                    $exception -isnot [System.IO.DirectoryNotFoundException]) -or
                $exception -is [System.UnauthorizedAccessException]
            )
            if (-not $retryable -or $attempt -ge $delays.Count) { throw }
            Start-Sleep -Milliseconds $delays[$attempt]
            $attempt++
        }
    }
}

function Read-StarRailAccountRegistry {
    <#
    .SYNOPSIS
        读取清单。文件不存在（或为空白）时优雅返回空清单，不抛异常。
        JSON 损坏 / schema 不支持时明确抛错（绝不静默覆盖用户数据）。
        schema 1 读取时**自动迁移**为 schema 2：先把原文件字节级备份成同目录
        `<原文件名>.bak-schema1-<yyyyMMdd-HHmmss>.bak`（备份失败则不写入并抛错），
        再原子写入 schema 2；已是 schema 2 时纯读取（幂等，不再产生任何备份或写入）。
    .OUTPUTS
        PSCustomObject：schema / m7a（全局默认绑定对象或 $null）/ accounts
        （每条已规范化为 uid/name/server/snapshot/capturedAtUtc/note/m7a）
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter()][string] $RegistryPath = (Get-StarRailAccountRegistryPath)
    )

    $text = $null
    try {
        $text = Read-StarRailRegistryText -RegistryPath $RegistryPath
    }
    catch [System.IO.FileNotFoundException], [System.IO.DirectoryNotFoundException] {
        return [pscustomobject]@{
            schema   = 2
            m7a      = $null
            accounts = @()
        }
    }

    if ([string]::IsNullOrWhiteSpace($text)) {
        return [pscustomobject]@{
            schema   = 2
            m7a      = $null
            accounts = @()
        }
    }

    try {
        $doc = $text | ConvertFrom-Json -ErrorAction Stop
    }
    catch {
        throw "清单文件不是合法 JSON，可能已损坏（拒绝自动覆盖，请手工修复或删除后重建）：$RegistryPath（$($_.Exception.Message)）"
    }

    $schema = if ($doc.PSObject.Properties['schema']) { [int]$doc.schema } else { 0 }

    # 统一解析：账号六字段 + 可选 m7a；全局默认 m7a
    $entries = [System.Collections.Generic.List[object]]::new()
    if ($doc.PSObject.Properties['accounts'] -and $null -ne $doc.accounts) {
        foreach ($e in @($doc.accounts)) {
            $entries.Add((ConvertTo-AccountEntry -Entry $e))
        }
    }
    $default = $null
    if ($schema -ge 2 -and $doc.PSObject.Properties['m7a'] -and $null -ne $doc.m7a) {
        $default = ConvertTo-M7ABindingObject -Binding $doc.m7a -Owner '全局默认'
    }

    if ($schema -eq 2) {
        return [pscustomobject]@{
            schema   = 2
            m7a      = $default
            accounts = $entries.ToArray()
        }
    }

    if ($schema -eq 1) {
        # ── schema 1 → 2 自动迁移（幂等）：字节级备份 → 原子写 schema 2 ──
        $migrationResult = Invoke-StarRailRegistryLock -RegistryPath $RegistryPath -ScriptBlock {
            $lockedText = $null
            try {
                $lockedText = Read-StarRailRegistryText -RegistryPath $RegistryPath
            }
            catch [System.IO.FileNotFoundException], [System.IO.DirectoryNotFoundException] {
                return [pscustomobject]@{
                    schema   = 2
                    m7a      = $null
                    accounts = @()
                }
            }
            if ([string]::IsNullOrWhiteSpace($lockedText)) {
                return [pscustomobject]@{
                    schema   = 2
                    m7a      = $null
                    accounts = @()
                }
            }

            try {
                $lockedDoc = $lockedText | ConvertFrom-Json -ErrorAction Stop
            }
            catch {
                throw "清单文件不是合法 JSON，可能已损坏（拒绝自动覆盖，请手工修复或删除后重建）：$RegistryPath（$($_.Exception.Message)）"
            }

            $lockedSchema = if ($lockedDoc.PSObject.Properties['schema']) { [int]$lockedDoc.schema } else { 0 }
            $lockedEntries = [System.Collections.Generic.List[object]]::new()
            if ($lockedDoc.PSObject.Properties['accounts'] -and $null -ne $lockedDoc.accounts) {
                foreach ($e in @($lockedDoc.accounts)) {
                    $lockedEntries.Add((ConvertTo-AccountEntry -Entry $e))
                }
            }
            $lockedDefault = $null
            if ($lockedSchema -ge 2 -and $lockedDoc.PSObject.Properties['m7a'] -and $null -ne $lockedDoc.m7a) {
                $lockedDefault = ConvertTo-M7ABindingObject -Binding $lockedDoc.m7a -Owner '全局默认'
            }

            if ($lockedSchema -eq 2) {
                return [pscustomobject]@{
                    schema   = 2
                    m7a      = $lockedDefault
                    accounts = $lockedEntries.ToArray()
                }
            }

            if ($lockedSchema -eq 1) {
                $migrated = [pscustomobject]@{
                    schema   = 2
                    m7a      = $null
                    accounts = $lockedEntries.ToArray()
                }
                $dir = Split-Path -Parent $RegistryPath
                if ([string]::IsNullOrWhiteSpace($dir)) { throw "清单路径不含目录，无法迁移：$RegistryPath" }
                $fileName = [System.IO.Path]::GetFileName($RegistryPath)
                $backupPath = Join-Path $dir ($fileName + '.bak-schema1-' + (Get-Date).ToString('yyyyMMdd-HHmmss') + '.bak')
                try {
                    # 字节级备份（Copy 不改写、不做任何编码转换）
                    [System.IO.File]::Copy($RegistryPath, $backupPath, $false)
                }
                catch {
                    throw "清单 schema 1 → 2 自动迁移失败：原文件字节级备份失败（目标 $backupPath），已中止迁移、原文件未被改动。（$($_.Exception.Message)）"
                }
                try {
                    Save-StarRailAccountRegistry -Registry $migrated -RegistryPath $RegistryPath
                }
                catch {
                    throw "清单 schema 1 → 2 自动迁移失败：迁移后写入失败，原文件未被改动（备份在 $backupPath）。（$($_.Exception.Message)）"
                }
                Write-AccountRegistryLog -Action 'Migrate-Schema1To2' -Detail "file=$RegistryPath backup=$backupPath accounts=$($lockedEntries.Count)"
                return $migrated
            }

            throw "清单 schema 版本不受支持：$lockedSchema（期望 2；schema 1 会自动迁移）。文件：$RegistryPath"
        }
        return $migrationResult
    }

    throw "清单 schema 版本不受支持：$schema（期望 2；schema 1 会自动迁移）。文件：$RegistryPath"
}

function Save-StarRailAccountRegistry {
    <#
    .SYNOPSIS
        原子化写入清单：先写同目录临时文件，再原子替换（File.Move overwrite / MoveFileEx）。
        绝不写半截文件；写失败时原文件保持原样。写出 schema=2：
        有绑定的账号写出 m7a（四字段），未绑定的不写该键；全局默认有则写出顶层 m7a。
        保存前做「绑定集合校验」：结构性错误（相对路径 / exe 名不对 / installDir 不一致 /
        dataDir 非绝对路径）与重复绑定（同一实例键被两个账号解析到）一律抛错、不写文件；
        「路径暂时不存在」允许保存（List 里标「无效」）。
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object] $Registry,
        [Parameter()][string] $RegistryPath = (Get-StarRailAccountRegistryPath)
    )

    # 归一化：账号永远只有六个元数据字段（+ 可选 m7a 四字段绑定），防任何多余字段混入凭证内容
    $entries = [System.Collections.Generic.List[object]]::new()
    foreach ($e in @($Registry.accounts)) { $entries.Add((ConvertTo-AccountEntry -Entry $e)) }
    $default = $null
    if ($Registry.PSObject.Properties['m7a'] -and $null -ne $Registry.m7a) {
        $default = ConvertTo-M7ABindingObject -Binding $Registry.m7a -Owner '全局默认'
    }

    # 绑定集合校验：结构性错误 + 重复绑定 → 抛错拒绝保存
    $check = Test-StarRailM7ABindingSet -Registry ([pscustomobject]@{ m7a = $default; accounts = $entries.ToArray() })
    if (@($check.Conflicts).Count -gt 0) {
        throw ("绑定集合校验失败（同一实例不能绑两个账号），拒绝保存：`n" + (@($check.Conflicts) -join "`n"))
    }
    $structural = @($check.Issues | Where-Object { $_ -notmatch '不存在（期望' })
    if ($structural.Count -gt 0) {
        throw ("绑定集合校验失败（结构性错误），拒绝保存：`n" + ($structural -join "`n"))
    }

    $accountDocs = [System.Collections.Generic.List[object]]::new()
    foreach ($e in $entries) {
        $doc = [ordered]@{
            uid           = $e.uid
            name          = $e.name
            server        = $e.server
            snapshot      = $e.snapshot
            capturedAtUtc = $e.capturedAtUtc
            note          = $e.note
            enabled       = [bool]$e.enabled
        }
        if ($null -ne $e.m7a) {
            $doc['m7a'] = [ordered]@{
                exe         = $e.m7a.exe
                installDir  = $e.m7a.installDir
                dataDir     = $e.m7a.dataDir
                displayName = $e.m7a.displayName
            }
        }
        $accountDocs.Add([pscustomobject]$doc)
    }
    $ordered = [ordered]@{
        schema   = [int]$script:AccountRegistrySchema
    }
    if ($null -ne $default) {
        $ordered['m7a'] = [ordered]@{
            exe         = $default.exe
            installDir  = $default.installDir
            dataDir     = $default.dataDir
            displayName = $default.displayName
        }
    }
    $ordered['accounts'] = @($accountDocs.ToArray())

    $json = [pscustomobject]$ordered | ConvertTo-Json -Depth 10
    Invoke-StarRailRegistryLock -RegistryPath $RegistryPath -ScriptBlock {
        $dir = Split-Path -Parent $RegistryPath
        if ([string]::IsNullOrWhiteSpace($dir)) { throw "清单路径不含目录：$RegistryPath" }
        if (-not (Test-Path -LiteralPath $dir)) {
            New-Item -ItemType Directory -Path $dir -Force | Out-Null
        }

        $tmp = Join-Path $dir ($script:AccountRegistryFileName + '.tmp-' + [guid]::NewGuid().ToString('N'))
        try {
            [System.IO.File]::WriteAllText($tmp, $json + "`n", [System.Text.UTF8Encoding]::new($false))
            # 同目录 → 同卷；Move(overwrite) = MoveFileEx(REPLACE_EXISTING)，替换是原子的。
            # （File.Replace 的 PowerShell $null 备份路径会被编组成空串而抛错，故不用。）
            Move-StarRailRegistryFileWithRetry -TempPath $tmp -DestinationPath $RegistryPath
        }
        finally {
            if (Test-Path -LiteralPath $tmp) {
                Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue
            }
        }
    }
}

function Update-StarRailAccountRegistry {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][scriptblock] $Mutate,
        [Parameter()][string] $RegistryPath = (Get-StarRailAccountRegistryPath)
    )
    Invoke-StarRailRegistryLock -RegistryPath $RegistryPath -ScriptBlock {
        $registry = Read-StarRailAccountRegistry -RegistryPath $RegistryPath
        $updated = & $Mutate $registry
        if ($null -eq $updated) { $updated = $registry }
        Save-StarRailAccountRegistry -Registry $updated -RegistryPath $RegistryPath
        return $updated
    }
}

function Write-AccountRegistryLog {
    <#
    .SYNOPSIS
        追加清单操作日志到 logs\account-registry-YYYYMMDD.log。
        只记录 uid / 文件名 / 时间戳等元数据，绝不写入任何凭证内容。
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $Action,
        [Parameter(Mandatory)][string] $Detail
    )

    try {
        $logDir = Join-Path $script:RegistryModuleRoot 'logs'
        if (-not (Test-Path -LiteralPath $logDir)) {
            New-Item -ItemType Directory -Path $logDir -Force | Out-Null
        }
        $stamp = (Get-Date).ToString('yyyyMMdd')
        $logFile = Join-Path $logDir "account-registry-$stamp.log"
        $now = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
        Add-Content -LiteralPath $logFile -Value "[$now] [$($env:USERNAME)] $Action`t$Detail" -Encoding utf8NoBOM
    }
    catch {
        Write-Warning "清单日志写入失败（不影响主流程）：$($_.Exception.Message)"
    }
}

#endregion

#region ── 能力 2：登记 / 更新 ──────────────────────────────────────────────

function Register-StarRailAccount {
    <#
    .SYNOPSIS
        登记（或更新）一个账号：给定已存在的 .lkcred 快照 → 读它的 uid 与 capturedAtUtc
        → 写入清单。同一 UID 已存在则更新，不重复创建。
    .DESCRIPTION
        校验（不通过一律拒绝，不写清单）：
          1. 快照文件必须存在、可解析（只读信封头，不解密载荷）。
          2. uid 必须是纯数字；capturedAtUtc 必须能从信封读出（新鲜度靠它算）。
          3. -ExpectedUid 给出时，必须与信封 uid 一致（防登错账号）。
          4. 文件名内嵌 UID（形如 <前缀>_<UID>.lkcred）时，必须与信封 uid 一致
             （文件名里的 UID 只是命名约定，不做强行推断；一旦带了就必须对得上）。
          5. _pre-restore-* 安全备份快照不登记进清单（它们不是账号快照）。
        name / note 由用户填（缺省空字符串）；server 缺省 cn。
        同一 UID 已存在时：snapshot / capturedAtUtc 必刷新；name / server / note 仅在
        显式提供时覆盖，否则保留原值。
    .OUTPUTS
        PSCustomObject：Action(Created/Updated) / Entry / RegistryPath
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string] $SnapshotPath,
        [Parameter()][AllowEmptyString()][string] $Name = '',
        [Parameter()][ValidatePattern('^[A-Za-z0-9_.\-]*$')][AllowEmptyString()][string] $Server = 'cn',
        [Parameter()][AllowEmptyString()][string] $Note = '',
        [Parameter()][ValidatePattern('^\d+$')][string] $ExpectedUid,
        [Parameter()][string] $RegistryPath = (Get-StarRailAccountRegistryPath)
    )

    $hasName = $PSBoundParameters.ContainsKey('Name')
    $hasServer = $PSBoundParameters.ContainsKey('Server')
    $hasNote = $PSBoundParameters.ContainsKey('Note')

    # ── 1. 文件存在性 ──
    if (-not (Test-Path -LiteralPath $SnapshotPath)) {
        throw "快照文件不存在，拒绝登记：$SnapshotPath"
    }
    $fileName = Get-AccountSnapshotFileName -Path $SnapshotPath
    if ($fileName -notmatch '\.lkcred$') {
        throw "只接受 .lkcred 快照文件，拒绝登记：$fileName"
    }
    if ($fileName -like '_pre-restore-*') {
        throw "安全备份快照（_pre-restore-*）不登记进清单，拒绝登记：$fileName"
    }

    # ── 2. 只读信封头（不解密载荷，不改快照）──
    $info = Get-StarRailSnapshotInfo -Path $SnapshotPath
    $uid = [string]$info.Uid
    if ($uid -notmatch '^\d+$') {
        throw "快照信封里的 uid 非法（必须是纯数字）：'$uid'（$fileName）"
    }
    $capturedCanon = ConvertTo-AccountCanonUtc -Text $info.CapturedAtUtc
    if ([string]::IsNullOrWhiteSpace($capturedCanon)) {
        throw "快照信封里没有可用的 capturedAtUtc，无法登记（新鲜度依赖它）：$fileName"
    }

    # ── 3. UID 一致性校验：-ExpectedUid vs 信封 uid ──
    if (-not [string]::IsNullOrWhiteSpace($ExpectedUid) -and $ExpectedUid -ne $uid) {
        throw "UID 不一致，拒绝登记：-ExpectedUid=$ExpectedUid 但快照信封 uid=$uid（$fileName）"
    }

    # ── 4. UID 一致性校验：文件名内嵌 UID vs 信封 uid ──
    if ($fileName -match '_(\d+)\.lkcred$') {
        $nameUid = $Matches[1]
        if ($nameUid -ne $uid) {
            throw "UID 不一致，拒绝登记：文件名内嵌 UID=$nameUid 但快照信封 uid=$uid（$fileName）"
        }
    }

    # ── 5. 读清单 → 按 UID upsert ──
    return Invoke-StarRailRegistryLock -RegistryPath $RegistryPath -ScriptBlock {
        $registry = Read-StarRailAccountRegistry -RegistryPath $RegistryPath
        $list = [System.Collections.Generic.List[object]]::new()
        foreach ($e in @($registry.accounts)) { $list.Add($e) }

        $existing = $null
        foreach ($e in $list) { if ($e.uid -eq $uid) { $existing = $e; break } }

        if ($null -ne $existing) {
            # 更新：snapshot / capturedAtUtc 必刷新；name/server/note 显式提供才覆盖；
            # **原有 m7a 实例绑定必须保留**（登记/更新绝不丢绑定）
            $updated = [pscustomobject]@{
                uid           = $uid
                name          = if ($hasName) { $Name } else { $existing.name }
                server        = if ($hasServer) { $Server } else { $existing.server }
                snapshot      = $fileName
                capturedAtUtc = $capturedCanon
                note          = if ($hasNote) { $Note } else { $existing.note }
                enabled       = (ConvertTo-AccountEnabled -Entry $existing)
                m7a           = $existing.m7a
            }
            for ($i = 0; $i -lt $list.Count; $i++) {
                if ($list[$i].uid -eq $uid) { $list[$i] = $updated; break }
            }
            $action = 'Updated'
        }
        else {
            $updated = [pscustomobject]@{
                uid           = $uid
                name          = $Name
                server        = $Server
                snapshot      = $fileName
                capturedAtUtc = $capturedCanon
                note          = $Note
                enabled       = $true
                m7a           = $null   # 新建账号默认不带绑定
            }
            $list.Add($updated)
            $action = 'Created'
        }

        # 保存时保留全局默认绑定（若有）
        $defaultBinding = $null
        if ($registry.PSObject.Properties['m7a']) { $defaultBinding = $registry.m7a }
        Save-StarRailAccountRegistry -Registry ([pscustomobject]@{ accounts = $list.ToArray(); m7a = $defaultBinding }) -RegistryPath $RegistryPath
        Write-AccountRegistryLog -Action "Register-$action" -Detail "uid=$uid snapshot=$fileName capturedAtUtc=$capturedCanon"

        return [pscustomobject]@{
            Action       = $action
            Entry        = $updated
            RegistryPath = $RegistryPath
        }
    }
}

#endregion

#region ── 能力 1/4：列出（含自愈标记） ────────────────────────────────────

function Get-AccountM7aBindingInfo {
    <#
    .SYNOPSIS
        （内部）一条账号的实例绑定展示信息：M7aBinding（已绑定/全局默认/未绑定/无效）、
        M7aDisplayName / M7aExe / M7aInstallDir / M7aDataDir / M7aIssue（无问题为空串）。
    #>
    [CmdletBinding()]
    [OutputType([hashtable])]
    param(
        [Parameter(Mandatory)][object] $Entry,
        [Parameter()][AllowNull()][object] $DefaultBinding,
        [Parameter()][hashtable] $KeyCount = @{}
    )
    $owner = "账号 $($Entry.uid)（$($Entry.name)）"
    $b = Get-M7AEffectiveBinding -Entry $Entry -DefaultBinding $DefaultBinding
    if ($null -eq $b) {
        return @{ State = '未绑定'; DisplayName = ''; Exe = ''; InstallDir = ''; DataDir = ''; Issue = '' }
    }
    $ownBinding = $null
    if ($Entry.PSObject.Properties['m7a']) { $ownBinding = $Entry.m7a }
    $viaDefault = ($null -eq $ownBinding -and $null -ne $DefaultBinding)
    $state = if ($viaDefault) { '全局默认' } else { '已绑定' }
    $issueParts = [System.Collections.Generic.List[string]]::new()
    $check = Test-StarRailM7ABinding -Binding $b -Owner $owner
    if (-not $check.Ok) {
        $state = '无效'
        foreach ($i in @($check.Issues)) { $issueParts.Add([string]$i) }
    }
    $key = Get-M7AInstanceKey -Binding $b
    if ($KeyCount.ContainsKey($key) -and [int]$KeyCount[$key] -gt 1) {
        $issueParts.Add("同一小助手实例（$($b.exe)）被 $($KeyCount[$key]) 个账号解析到：同一实例不能绑两个账号，请为每个账号单独绑定。")
    }
    return @{
        State       = $state
        DisplayName = [string]$b.displayName
        Exe         = [string]$b.exe
        InstallDir  = [string]$b.installDir
        DataDir     = [string]$b.dataDir
        Issue       = ($issueParts -join ' ')
    }
}

function Get-StarRailAccountList {
    <#
    .SYNOPSIS
        列出清单里每个账号的结构化状态：
        uid / name / server / snapshot / capturedAtUtc / 年龄(小时) / 是否超过 72 小时阈值 /
        快照文件是否存在（文件丢失要标出来，绝不自动删记录）；
        每行附带小助手实例绑定状态：M7aBinding（已绑定 / 全局默认 / 未绑定 / 无效）/
        M7aDisplayName / M7aExe / M7aInstallDir / M7aDataDir / M7aIssue（无问题为空串）。
    .DESCRIPTION
        阈值取 StarRailCred 的 CredExpireHours（72）—— 警告阈值，不是实测过期时间。
        清单自愈策略：记录了但快照缺失的账号照样列出并标 SnapshotExists=false / Status='快照缺失'，
        不做任何删除。绑定的「路径暂时不存在」只标「无效」（M7aIssue 写明缺什么），不删绑定。
    .OUTPUTS
        PSCustomObject[]：Uid/Name/Server/Snapshot/CapturedAtUtc/AgeHours/ExceedsThreshold/
                          SnapshotExists/Status/ThresholdHours/M7aBinding/M7aDisplayName/
                          M7aExe/M7aInstallDir/M7aDataDir/M7aIssue
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject[]])]
    param(
        [Parameter()][string] $RegistryPath = (Get-StarRailAccountRegistryPath),
        [Parameter()][string] $OutDir = (Join-Path (Join-Path $script:RegistryModuleRoot 'out') 'srcreds')
    )

    $registry = Read-StarRailAccountRegistry -RegistryPath $RegistryPath
    $threshold = Get-StarRailCredWarnHours
    $now = [datetime]::UtcNow

    # 实例键 → 解析到它的账号数（用于冲突标注）
    $keyCount = @{}
    foreach ($e in @($registry.accounts)) {
        $eff = Get-M7AEffectiveBinding -Entry $e -DefaultBinding $registry.m7a
        if ($null -eq $eff) { continue }
        $k = Get-M7AInstanceKey -Binding $eff
        if (-not $keyCount.ContainsKey($k)) { $keyCount[$k] = 0 }
        $keyCount[$k] = [int]$keyCount[$k] + 1
    }

    $results = [System.Collections.Generic.List[object]]::new()
    foreach ($e in @($registry.accounts)) {
        $snapPath = if (-not [string]::IsNullOrWhiteSpace($e.snapshot)) { Join-Path $OutDir $e.snapshot } else { '' }
        $exists = (-not [string]::IsNullOrWhiteSpace($snapPath)) -and (Test-Path -LiteralPath $snapPath)

        $capturedDt = ConvertFrom-AccountIsoUtc -Text $e.capturedAtUtc
        $ageHours = $null
        if ($null -ne $capturedDt) {
            $ageHours = [math]::Round(($now - $capturedDt).TotalHours, 2)
        }
        $exceeds = ($null -ne $ageHours -and $ageHours -gt $threshold)

        $status = if ([string]::IsNullOrWhiteSpace($e.capturedAtUtc) -or $null -eq $capturedDt) {
            '时间无效'
        }
        elseif (-not $exists) {
            '快照缺失'
        }
        elseif ($exceeds) {
            '建议重抓'
        }
        else {
            '正常'
        }

        $m = Get-AccountM7aBindingInfo -Entry $e -DefaultBinding $registry.m7a -KeyCount $keyCount

        $results.Add([pscustomobject]@{
                Uid             = $e.uid
                Name            = $e.name
                Server          = $e.server
                Snapshot        = $e.snapshot
                CapturedAtUtc   = $e.capturedAtUtc
                AgeHours        = $ageHours
                ExceedsThreshold = $exceeds
                SnapshotExists  = $exists
                Status          = $status
                ThresholdHours  = $threshold
                Enabled         = [bool]$e.enabled
                M7aBinding      = $m.State
                M7aDisplayName  = $m.DisplayName
                M7aExe          = $m.Exe
                M7aInstallDir   = $m.InstallDir
                M7aDataDir      = $m.DataDir
                M7aIssue        = $m.Issue
            })
    }

    return $results.ToArray()
}

#endregion

#region ── 能力 3：查新鲜度 ────────────────────────────────────────────────

function Get-StarRailAccountFreshness {
    <#
    .SYNOPSIS
        扫全部账号，给出「是否建议重抓」与原因清单。
        建议重抓的条件（任一命中）：
          1. 年龄超过 CredExpireHours（72h）警告阈值；
          2. 快照文件缺失；
          3. 清单里的 capturedAtUtc 与快照信封实际不一致（含 uid 不一致）。
    .OUTPUTS
        PSCustomObject[]：Uid/Name/Snapshot/NeedsRecapture/Reasons/AgeHours/SnapshotExists
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject[]])]
    param(
        [Parameter()][string] $RegistryPath = (Get-StarRailAccountRegistryPath),
        [Parameter()][string] $OutDir = (Join-Path (Join-Path $script:RegistryModuleRoot 'out') 'srcreds')
    )

    $registry = Read-StarRailAccountRegistry -RegistryPath $RegistryPath
    $threshold = Get-StarRailCredWarnHours
    $now = [datetime]::UtcNow

    $results = [System.Collections.Generic.List[object]]::new()
    foreach ($e in @($registry.accounts)) {
        $reasons = [System.Collections.Generic.List[string]]::new()
        $snapPath = if (-not [string]::IsNullOrWhiteSpace($e.snapshot)) { Join-Path $OutDir $e.snapshot } else { '' }
        $exists = (-not [string]::IsNullOrWhiteSpace($snapPath)) -and (Test-Path -LiteralPath $snapPath)

        $capturedDt = ConvertFrom-AccountIsoUtc -Text $e.capturedAtUtc
        $ageHours = $null
        if ($null -ne $capturedDt) {
            $ageHours = [math]::Round(($now - $capturedDt).TotalHours, 2)
            if ($ageHours -gt $threshold) {
                $reasons.Add("超过 ${threshold}h 警告阈值（已 $ageHours 小时）")
            }
        }
        else {
            $reasons.Add('清单 capturedAtUtc 无法解析')
        }

        if (-not $exists) {
            $reasons.Add("快照文件缺失（$($e.snapshot)）")
        }
        else {
            # 快照实际元数据 vs 清单（只读信封头）
            try {
                $info = Get-StarRailSnapshotInfo -Path $snapPath
                $snapCanon = ConvertTo-AccountCanonUtc -Text $info.CapturedAtUtc
                $regCanon = ConvertTo-AccountCanonUtc -Text $e.capturedAtUtc
                if ($snapCanon -ne $regCanon) {
                    $reasons.Add("capturedAtUtc 与快照实际不一致（清单=$regCanon 快照=$snapCanon）")
                }
                if (-not [string]::IsNullOrWhiteSpace([string]$info.Uid) -and [string]$info.Uid -ne $e.uid) {
                    $reasons.Add("快照 uid 与清单不一致（清单=$($e.uid) 快照=$($info.Uid)）")
                }
            }
            catch {
                $reasons.Add("快照信封无法读取（$($_.Exception.Message)）")
            }
        }

        $m = Get-AccountM7aBindingInfo -Entry $e -DefaultBinding $registry.m7a
        $results.Add([pscustomobject]@{
                Uid            = $e.uid
                Name           = $e.name
                Snapshot       = $e.snapshot
                AgeHours       = $ageHours
                SnapshotExists = $exists
                NeedsRecapture = ($reasons.Count -gt 0)
                Reasons        = $reasons.ToArray()
                M7aBinding     = $m.State
                M7aDisplayName = $m.DisplayName
            })
    }

    return $results.ToArray()
}

#endregion

#region ── 实例绑定管理（Set / Remove）──────────────────────────────────────

function Set-StarRailAccountM7ABinding {
    <#
    .SYNOPSIS
        给指定账号绑定一个小助手实例（一账号一实例）。账号不存在则报错；
        绑定规范化（ConvertTo-M7ABindingObject）+ 集合校验（重复绑定拒绝）后原子保存。
        覆盖该账号已有的绑定；保存后返回更新后的条目。
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][ValidatePattern('^\d+$')][string] $TargetUid,
        [Parameter(Mandatory)][object] $Binding,
        [Parameter()][string] $RegistryPath = (Get-StarRailAccountRegistryPath)
    )
    return Invoke-StarRailRegistryLock -RegistryPath $RegistryPath -ScriptBlock {
        $registry = Read-StarRailAccountRegistry -RegistryPath $RegistryPath
        $list = [System.Collections.Generic.List[object]]::new()
        foreach ($e in @($registry.accounts)) { $list.Add($e) }
        $idx = -1
        for ($i = 0; $i -lt $list.Count; $i++) { if ($list[$i].uid -eq $TargetUid) { $idx = $i; break } }
        if ($idx -lt 0) {
            throw "账号 $TargetUid 不在账号清单里（清单：$RegistryPath），无法绑定小助手实例。请先登记该账号（Manage-Accounts.ps1 -Action Register）。"
        }
        $entry = $list[$idx]
        $owner = "账号 $TargetUid（$($entry.name)）"
        $normalized = ConvertTo-M7ABindingObject -Binding $Binding -Owner $owner
        $updated = [pscustomobject]@{
            uid           = $entry.uid
            name          = $entry.name
            server        = $entry.server
            snapshot      = $entry.snapshot
            capturedAtUtc = $entry.capturedAtUtc
            note          = $entry.note
            enabled       = (ConvertTo-AccountEnabled -Entry $entry)
            m7a           = $normalized
        }
        $list[$idx] = $updated
        Save-StarRailAccountRegistry -Registry ([pscustomobject]@{ accounts = $list.ToArray(); m7a = $registry.m7a }) -RegistryPath $RegistryPath
        Write-AccountRegistryLog -Action 'BindInstance' -Detail "uid=$TargetUid instance=$($normalized.displayName) exe=$($normalized.exe) dataDir=$($normalized.dataDir)"
        return $updated
    }
}

function Remove-StarRailAccountM7ABinding {
    <#
    .SYNOPSIS
        解除指定账号的小助手实例绑定。账号不存在或本就未绑定则报错；保存后返回更新后的条目。
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][ValidatePattern('^\d+$')][string] $TargetUid,
        [Parameter()][string] $RegistryPath = (Get-StarRailAccountRegistryPath)
    )
    return Invoke-StarRailRegistryLock -RegistryPath $RegistryPath -ScriptBlock {
        $registry = Read-StarRailAccountRegistry -RegistryPath $RegistryPath
        $list = [System.Collections.Generic.List[object]]::new()
        foreach ($e in @($registry.accounts)) { $list.Add($e) }
        $idx = -1
        for ($i = 0; $i -lt $list.Count; $i++) { if ($list[$i].uid -eq $TargetUid) { $idx = $i; break } }
        if ($idx -lt 0) {
            throw "账号 $TargetUid 不在账号清单里（清单：$RegistryPath），无法解除绑定。"
        }
        $entry = $list[$idx]
        if ($null -eq $entry.m7a) {
            throw "账号 $TargetUid（$($entry.name)）本来就没有绑定小助手实例，无需解除。"
        }
        $updated = [pscustomobject]@{
            uid           = $entry.uid
            name          = $entry.name
            server        = $entry.server
            snapshot      = $entry.snapshot
            capturedAtUtc = $entry.capturedAtUtc
            note          = $entry.note
            enabled       = (ConvertTo-AccountEnabled -Entry $entry)
            m7a           = $null
        }
        $list[$idx] = $updated
        Save-StarRailAccountRegistry -Registry ([pscustomobject]@{ accounts = $list.ToArray(); m7a = $registry.m7a }) -RegistryPath $RegistryPath
        Write-AccountRegistryLog -Action 'UnbindInstance' -Detail "uid=$TargetUid"
        return $updated
    }
}

function Set-StarRailDefaultM7ABinding {
    <#
    .SYNOPSIS
        设置全局默认小助手实例（兜底，供未单独绑定的账号解析；同一实例仍不许两个账号解析到）。
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][object] $Binding,
        [Parameter()][string] $RegistryPath = (Get-StarRailAccountRegistryPath)
    )
    return Invoke-StarRailRegistryLock -RegistryPath $RegistryPath -ScriptBlock {
        $registry = Read-StarRailAccountRegistry -RegistryPath $RegistryPath
        $normalized = ConvertTo-M7ABindingObject -Binding $Binding -Owner '全局默认'
        Save-StarRailAccountRegistry -Registry ([pscustomobject]@{ accounts = @($registry.accounts); m7a = $normalized }) -RegistryPath $RegistryPath
        Write-AccountRegistryLog -Action 'SetDefaultInstance' -Detail "instance=$($normalized.displayName) exe=$($normalized.exe) dataDir=$($normalized.dataDir)"
        return $normalized
    }
}

function Remove-StarRailDefaultM7ABinding {
    <#
    .SYNOPSIS
        清除全局默认小助手实例。本就没有默认实例则报错。
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter()][string] $RegistryPath = (Get-StarRailAccountRegistryPath)
    )
    return Invoke-StarRailRegistryLock -RegistryPath $RegistryPath -ScriptBlock {
        $registry = Read-StarRailAccountRegistry -RegistryPath $RegistryPath
        if ($null -eq $registry.m7a) {
            throw '本来就没有设置全局默认小助手实例，无需清除。'
        }
        Save-StarRailAccountRegistry -Registry ([pscustomobject]@{ accounts = @($registry.accounts); m7a = $null }) -RegistryPath $RegistryPath
        Write-AccountRegistryLog -Action 'ClearDefaultInstance' -Detail 'default cleared'
        return [pscustomobject]@{ m7a = $null }
    }
}

#endregion

#region ── 能力 5：未收录快照扫描（只读报告，不自动收录） ──────────────────

function Find-UnregisteredStarRailSnapshot {
    <#
    .SYNOPSIS
        扫描 out\srcreds\ 里「未被清单收录」的 .lkcred，只输出报告，绝不自动收录。
        （文件名里的 UID 只是命名约定；T1_*.lkcred 这类旧快照、_pre-restore-* 备份
        都不该被自动收进清单 —— 是否登记由用户决定。）
    .OUTPUTS
        PSCustomObject[]：Snapshot/Uid/CapturedAtUtc/IsSafetyBackup/Kind/Reason
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject[]])]
    param(
        [Parameter()][string] $RegistryPath = (Get-StarRailAccountRegistryPath),
        [Parameter()][string] $OutDir = (Join-Path (Join-Path $script:RegistryModuleRoot 'out') 'srcreds')
    )

    if (-not (Test-Path -LiteralPath $OutDir)) { return @() }

    $registry = Read-StarRailAccountRegistry -RegistryPath $RegistryPath
    $registered = @{}
    foreach ($e in @($registry.accounts)) {
        if (-not [string]::IsNullOrWhiteSpace($e.snapshot)) { $registered[$e.snapshot] = $true }
    }

    $results = [System.Collections.Generic.List[object]]::new()
    foreach ($file in (Get-ChildItem -LiteralPath $OutDir -Filter '*.lkcred' -File -ErrorAction SilentlyContinue | Sort-Object Name)) {
        if ($registered.ContainsKey($file.Name)) { continue }

        $uid = $null
        $capturedCanon = $null
        $readable = $true
        try {
            $info = Get-StarRailSnapshotInfo -Path $file.FullName
            $uid = [string]$info.Uid
            $capturedCanon = ConvertTo-AccountCanonUtc -Text $info.CapturedAtUtc
        }
        catch {
            $readable = $false
        }

        $isBackup = ($file.Name -like '_pre-restore-*')
        $kind = if ($isBackup) { '安全备份' } elseif (-not $readable) { '不可读' } else { '快照' }
        $reason = if ($isBackup) {
            '安全备份（_pre-restore-*），不该登记进清单'
        }
        elseif (-not $readable) {
            '信封无法解析（可能损坏），请人工确认'
        }
        else {
            '未被清单收录（可能被轮换取代的旧快照），是否登记由用户决定'
        }

        $results.Add([pscustomobject]@{
                Snapshot       = $file.Name
                Uid            = $uid
                CapturedAtUtc  = $capturedCanon
                IsSafetyBackup = $isBackup
                Kind           = $kind
                Reason         = $reason
            })
    }

    return $results.ToArray()
}

#endregion

#region ── 能力 6：最新快照选择 / 清单自动指向最新快照 ──────────────────────

function Get-StarRailLatestSnapshotForUid {
    <#
    .SYNOPSIS
        （只读）在快照目录里找出「信封 uid 等于该 UID」的最新一份 .lkcred。
    .DESCRIPTION
        规则（与 Register-StarRailAccount 的校验口径一致）：
          1. 一律以**信封里的 uid**（Get-StarRailSnapshotInfo，只读信封头、不解密）为准，
             不能只看文件名；信封读不出来的文件跳过；
          2. 文件名内嵌 UID（形如 <前缀>_<数字>.lkcred）与信封 uid 不一致的文件跳过；
          3. `_pre-restore-*` 安全备份不是账号快照，排除；
          4. capturedAtUtc 无法解析的文件无法比较新旧，跳过；
          5. 两份快照 capturedAtUtc 完全相同时，取文件名按字符串排序**较大**的那个（结果确定）；
          6. 没有任何可用快照时返回 $null（不抛）。
        绝不修改 / 删除任何 .lkcred，绝不写注册表。
    .OUTPUTS
        PSCustomObject：FileName/FullPath/Uid/CapturedAtUtc + 信封其它元数据（Name/Game/Scope/ValueCount），或 $null。
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][ValidatePattern('^\d+$')][string] $Uid,
        [Parameter()][string] $OutDir = (Join-Path (Join-Path $script:RegistryModuleRoot 'out') 'srcreds')
    )

    if (-not (Test-Path -LiteralPath $OutDir)) { return $null }

    $best = $null
    $bestTime = [datetime]::MinValue
    foreach ($file in (Get-ChildItem -LiteralPath $OutDir -Filter '*.lkcred' -File -ErrorAction SilentlyContinue)) {
        # 3) 安全备份排除
        if ($file.Name -like '_pre-restore-*') { continue }
        # 1) 以信封 uid 为准；信封读不出来 → 跳过
        $info = $null
        try { $info = Get-StarRailSnapshotInfo -Path $file.FullName } catch { continue }
        $envUid = [string]$info.Uid
        if ($envUid -notmatch '^\d+$') { continue }
        if ($envUid -ne $Uid) { continue }
        # 2) 文件名内嵌 UID 与信封 uid 不一致 → 跳过（与 Register-StarRailAccount 同口径）
        if ($file.Name -match '_(\d+)\.lkcred$') {
            if ([string]$Matches[1] -ne $envUid) { continue }
        }
        # 4) capturedAtUtc 必须可解析才能比较
        $cap = ConvertFrom-AccountIsoUtc -Text $info.CapturedAtUtc
        if ($null -eq $cap) { continue }

        # 5) 更新者胜；完全相同 → 文件名字符串排序较大者胜（确定性）
        $take = $false
        if ($null -eq $best) { $take = $true }
        elseif ($cap -gt $bestTime) { $take = $true }
        elseif ($cap -eq $bestTime -and [string]::CompareOrdinal($file.Name, $best.FileName) -gt 0) { $take = $true }
        if ($take) {
            $bestTime = $cap
            $best = [pscustomobject]@{
                FileName      = $file.Name
                FullPath      = $file.FullName
                Uid           = $envUid
                CapturedAtUtc = ConvertTo-AccountCanonUtc -Text $info.CapturedAtUtc
                Name          = $info.Name
                Game          = $info.Game
                Scope         = $info.Scope
                ValueCount    = $info.ValueCount
            }
        }
    }
    return $best   # 6) 没有可用快照 → $null
}

function Assert-StarRailIndexPayload($Path,$Uid) {
    $raw=Read-StarRailCredEnvelope -Path $Path
    if($raw.uid -cne $Uid -or $raw.scope -notin @('Identity','Full')){throw '快照账号或范围错误'}
    $payload=Get-StarRailPayloadObject -Envelope $raw -ExpectedPath $Path
    $slots=@($payload.values | Where-Object name -match '^MIHOYOSDK_ADL_PROD_CN_')
    if($slots.Count -ne 1 -or $slots[0].kind -ne 'REG_BINARY' -or ![Convert]::FromBase64String($slots[0].bytes).Length){throw '快照缺少登录身份主槽位'}
    $ids=@($payload.values | Where-Object name -match '^App_LastUserID_')
    if($payload.uid -cne $Uid -or $payload.valueCount -ne $raw.valueCount -or
       @($payload.values).Count -ne $raw.valueCount -or $ids.Count -ne 1 -or $ids[0].kind -ne 'REG_DWORD'){throw '快照载荷不完整'}
    foreach($item in $payload.values){[void][Convert]::FromBase64String($item.bytes)}
    $bytes=[Convert]::FromBase64String($ids[0].bytes)
    if($bytes.Length -ne 4 -or [string][BitConverter]::ToUInt32($bytes,0) -cne $Uid){throw '载荷 UID 不符'}
}

function Update-StarRailAccountToLatestSnapshot {
    <#
    .SYNOPSIS
        把清单里该 UID 账号的 snapshot / capturedAtUtc 更新为「该 UID 最新快照」的值。
    .DESCRIPTION
        规则：
          * 账号不存在 / 没有任何可用快照 / 清单文件不存在 → 抛错（不写清单）；
          * **只更新「最新快照确实比清单登记的更新」的情况**：最新快照的 capturedAtUtc
            不晚于清单当前值 → 不做任何写入，返回 Updated=$false（幂等：连调两次第二次不写文件）；
          * 更新时**原样保留**该账号其它全部字段（name/server/note/m7a 绑定）、顶层 m7a
            （全局默认）与其它账号：读清单 → 就地改这一条 → Save-StarRailAccountRegistry 原子写；
          * 清单原子写入成功且二次校验新快照可读、UID 匹配后，自动清理该 UID 过旧的时间戳续期快照
            （A_<uid>_<yyyyMMdd-HHmmss>.lkcred，默认保留最新 5 份；绝不删除清单正在引用的快照、
            手工基线快照或 _pre-restore-* 备份），绝不写注册表。
    .OUTPUTS
        PSCustomObject：Updated/Uid/OldSnapshot/NewSnapshot/OldCapturedAtUtc/NewCapturedAtUtc/
        RegistryPath（+ LatestSnapshot/LatestCapturedAtUtc/PrunedSnapshots；未更新时 New* 等于 Old*）
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][ValidatePattern('^\d+$')][string] $TargetUid,
        [Parameter()][string] $RegistryPath = (Get-StarRailAccountRegistryPath),
        [Parameter()][string] $OutDir = (Join-Path (Join-Path $script:RegistryModuleRoot 'out') 'srcreds'),
        [Parameter()][int] $KeepSnapshotCount = 5,
        [string] $ExpectedSnapshot,
        [string] $PreviousSnapshot,
        [Parameter()][switch] $NoPrune
    )

    return Invoke-StarRailRegistryLock -RegistryPath $RegistryPath -ScriptBlock {
        if (-not (Test-Path -LiteralPath $RegistryPath)) {
            throw "账号清单文件不存在，无法把清单指向最新快照：$RegistryPath"
        }
        $registry = Read-StarRailAccountRegistry -RegistryPath $RegistryPath
        $list = [System.Collections.Generic.List[object]]::new()
        foreach ($e in @($registry.accounts)) { $list.Add($e) }
        $idx = -1
        for ($i = 0; $i -lt $list.Count; $i++) { if ($list[$i].uid -eq $TargetUid) { $idx = $i; break } }
        if ($idx -lt 0) {
            throw "账号 $TargetUid 不在账号清单里（清单：$RegistryPath），无法把清单指向最新快照。"
        }
        $entry = $list[$idx]

        if ($ExpectedSnapshot) {
            if ($entry.snapshot -ceq $ExpectedSnapshot) {
                Assert-StarRailIndexPayload (Join-Path $OutDir $ExpectedSnapshot) $TargetUid
                return [pscustomobject]@{Updated=$false;NewSnapshot=$ExpectedSnapshot;OldSnapshot=$entry.snapshot;OldCapturedAtUtc=$entry.capturedAtUtc;NewCapturedAtUtc=$entry.capturedAtUtc}
            }
            if ($entry.snapshot -cne $PreviousSnapshot) { throw '续期期间登记快照已变化，请人工确认' }
        }
        $latest = Get-StarRailLatestSnapshotForUid -Uid $TargetUid -OutDir $OutDir
        if ($ExpectedSnapshot -and (!$latest -or $latest.FileName -cne $ExpectedSnapshot)) {throw '最新快照不是本轮捕获，保留原索引'}
        if ($null -eq $latest) {
            throw "账号 $TargetUid 在 $OutDir 下没有任何可用快照（信封 uid 匹配、非 _pre-restore-*），无法把清单指向最新快照。"
        }

        Assert-StarRailIndexPayload $latest.FullPath $TargetUid
        $oldSnap = [string]$entry.snapshot
        $oldCapRaw = [string]$entry.capturedAtUtc
        $oldCapCanon = ConvertTo-AccountCanonUtc -Text $entry.capturedAtUtc
        if ([string]::IsNullOrWhiteSpace($oldCapCanon)) { $oldCapCanon = $oldCapRaw }
        $newSnap = [string]$latest.FileName
        $newCapCanon = [string]$latest.CapturedAtUtc

        # 只在「最新快照严格更新」时写入；清单 capturedAtUtc 解析不了时按修复处理（允许更新）
        $oldDt = ConvertFrom-AccountIsoUtc -Text $entry.capturedAtUtc
        $newDt = ConvertFrom-AccountIsoUtc -Text $latest.CapturedAtUtc
        $needUpdate = -not ($null -ne $oldDt -and $null -ne $newDt -and $newDt -le $oldDt)
        if (-not $needUpdate) {
            return [pscustomobject]@{
                Updated            = $false
                Uid                = $TargetUid
                OldSnapshot        = $oldSnap
                NewSnapshot        = $oldSnap
                OldCapturedAtUtc   = $oldCapCanon
                NewCapturedAtUtc   = $oldCapCanon
                RegistryPath       = $RegistryPath
                LatestSnapshot     = $newSnap
                LatestCapturedAtUtc = $newCapCanon
            }
        }

        # 就地改这一条（原样保留 name/server/note/m7a；其它账号与顶层 m7a 原样传给 Save）
        $entry.snapshot = $newSnap
        $entry.capturedAtUtc = $newCapCanon
        $list[$idx] = $entry
        $defaultBinding = $null
        if ($registry.PSObject.Properties['m7a'] -and $null -ne $registry.m7a) { $defaultBinding = $registry.m7a }
        Save-StarRailAccountRegistry -Registry ([pscustomobject]@{ accounts = $list.ToArray(); m7a = $defaultBinding }) -RegistryPath $RegistryPath
        Write-AccountRegistryLog -Action 'UseLatestSnapshot' -Detail "uid=$TargetUid old=$oldSnap($oldCapCanon) new=$newSnap($newCapCanon)"

        $pruned = @()
        if (-not $NoPrune) {
            try {
                $verifiedNew = $false
                if (Test-Path -LiteralPath $latest.FullPath -PathType Leaf) {
                    $fi = Get-Item -LiteralPath $latest.FullPath -ErrorAction Stop
                    if ($fi.Length -gt 0) {
                        $chk = Get-StarRailSnapshotInfo -Path $latest.FullPath
                        if ([string]$chk.Uid -eq $TargetUid) { $verifiedNew = $true }
                    }
                }
                if ($verifiedNew) {
                    $protected = [System.Collections.Generic.List[string]]::new()
                    foreach ($acc in $list) {
                        $sn = [string]$acc.snapshot
                        if (-not [string]::IsNullOrWhiteSpace($sn)) { $protected.Add($sn) }
                    }
                    $pruneRes = Remove-StarRailOldSnapshotsForUid -Uid $TargetUid -OutDir $OutDir -KeepCount $KeepSnapshotCount -ProtectedFileNames $protected.ToArray()
                    $pruned = @($pruneRes.Removed)
                }
            } catch {
                Write-AccountRegistryLog -Action 'PruneOldSnapshotsFailed' -Detail "uid=$TargetUid error=$($_.Exception.Message)"
            }
        }

        return [pscustomobject]@{
            Updated            = $true
            Uid                = $TargetUid
            OldSnapshot        = $oldSnap
            NewSnapshot        = $newSnap
            OldCapturedAtUtc   = $oldCapCanon
            NewCapturedAtUtc   = $newCapCanon
            RegistryPath       = $RegistryPath
            LatestSnapshot     = $newSnap
            LatestCapturedAtUtc = $newCapCanon
            PrunedSnapshots    = $pruned
        }
    }
}

function Remove-StarRailOldSnapshotsForUid {
    <#
    .SYNOPSIS
        清理同一 UID 过旧的时间戳续期 .lkcred 快照（默认保留最新 5 份）。
    .DESCRIPTION
        仅删除符合 ^A_<Uid>_\d{8}-\d{6}\.lkcred$ 命名、信封 UID 匹配且不在 ProtectedFileNames 中的过旧快照；
        绝不删除 _pre-restore-* 安全备份、当前清单引用快照或手工命名基线快照。
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][ValidatePattern('^\d+$')][string] $Uid,
        [Parameter()][string] $OutDir = (Join-Path (Join-Path $script:RegistryModuleRoot 'out') 'srcreds'),
        [Parameter()][int] $KeepCount = 5,
        [Parameter()][string[]] $ProtectedFileNames = @()
    )

    if ($KeepCount -lt 1) { $KeepCount = 1 }
    if (-not (Test-Path -LiteralPath $OutDir)) {
        return [pscustomobject]@{ Uid = $Uid; Kept = 0; Removed = @(); Failed = @() }
    }

    $protectedSet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($p in @($ProtectedFileNames)) {
        if (-not [string]::IsNullOrWhiteSpace($p)) { [void]$protectedSet.Add([System.IO.Path]::GetFileName($p)) }
    }

    $pattern = '^A_' + [regex]::Escape($Uid) + '_\d{8}-\d{6}\.lkcred$'
    $candidates = [System.Collections.Generic.List[object]]::new()
    foreach ($file in (Get-ChildItem -LiteralPath $OutDir -Filter '*.lkcred' -File -ErrorAction SilentlyContinue)) {
        if ($file.Name -like '_pre-restore-*') { continue }
        if ($file.Name -notmatch $pattern) { continue }
        $info = $null
        try { $info = Get-StarRailSnapshotInfo -Path $file.FullName } catch { continue }
        if ([string]$info.Uid -ne $Uid) { continue }
        $cap = ConvertFrom-AccountIsoUtc -Text $info.CapturedAtUtc
        if ($null -eq $cap) { continue }
        $candidates.Add([pscustomobject]@{
            FileName = $file.Name
            FullPath = $file.FullName
            CapTime  = $cap
        })
    }

    $sorted = @($candidates | Sort-Object @{ Expression = 'CapTime'; Descending = $true }, @{ Expression = 'FileName'; Descending = $true })
    $kept = [Math]::Min($KeepCount, $sorted.Count)
    $removed = [System.Collections.Generic.List[string]]::new()
    $failed = [System.Collections.Generic.List[string]]::new()

    for ($i = $KeepCount; $i -lt $sorted.Count; $i++) {
        $item = $sorted[$i]
        if ($protectedSet.Contains($item.FileName)) { continue }
        try {
            Remove-Item -LiteralPath $item.FullPath -Force -ErrorAction Stop
            $removed.Add($item.FileName)
        } catch {
            $failed.Add($item.FileName)
        }
    }

    if ($removed.Count -gt 0 -or $failed.Count -gt 0) {
        Write-AccountRegistryLog -Action 'PruneOldSnapshots' -Detail ("uid=$Uid keep=$KeepCount removed=$($removed.Count)([$($removed -join ',')]) failed=$($failed.Count)")
    }

    return [pscustomobject]@{
        Uid     = $Uid
        Kept    = $kept
        Removed = @($removed.ToArray())
        Failed  = @($failed.ToArray())
    }
}

function Update-StarRailAllAccountsToLatestSnapshot {
    <#
    .SYNOPSIS
        对清单里每个账号调用 Update-StarRailAccountToLatestSnapshot（单账号抛错时捕获进
        该账号结果的 Errors，不中断其它账号）。
    .OUTPUTS
        PSCustomObject[]：每个账号一条（Updated/Uid/OldSnapshot/NewSnapshot/OldCapturedAtUtc/
        NewCapturedAtUtc/RegistryPath + Errors[string[]]，失败条目 Errors 含中文原因）。
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject[]])]
    param(
        [Parameter()][string] $RegistryPath = (Get-StarRailAccountRegistryPath),
        [Parameter()][string] $OutDir = (Join-Path (Join-Path $script:RegistryModuleRoot 'out') 'srcreds')
    )

    if (-not (Test-Path -LiteralPath $RegistryPath)) {
        throw "账号清单文件不存在，无法批量把清单指向最新快照：$RegistryPath"
    }
    $registry = Read-StarRailAccountRegistry -RegistryPath $RegistryPath
    $results = [System.Collections.Generic.List[object]]::new()
    foreach ($e in @($registry.accounts)) {
        $uid = [string]$e.uid
        try {
            $r = Update-StarRailAccountToLatestSnapshot -TargetUid $uid -RegistryPath $RegistryPath -OutDir $OutDir
            $results.Add([pscustomobject]@{
                    Updated             = [bool]$r.Updated
                    Uid                 = $r.Uid
                    OldSnapshot         = $r.OldSnapshot
                    NewSnapshot         = $r.NewSnapshot
                    OldCapturedAtUtc    = $r.OldCapturedAtUtc
                    NewCapturedAtUtc    = $r.NewCapturedAtUtc
                    RegistryPath        = $r.RegistryPath
                    Errors              = @()
                })
        }
        catch {
            # 单个账号失败只记录，不中断其它账号
            $results.Add([pscustomobject]@{
                    Updated             = $false
                    Uid                 = $uid
                    OldSnapshot         = [string]$e.snapshot
                    NewSnapshot         = [string]$e.snapshot
                    OldCapturedAtUtc    = [string]$e.capturedAtUtc
                    NewCapturedAtUtc    = [string]$e.capturedAtUtc
                    RegistryPath        = $RegistryPath
                    Errors              = @([string]$_.Exception.Message)
                })
        }
    }
    return $results.ToArray()
}

#endregion

#region ── 能力 7：备份 / 删除账号 / 启用禁用 ────────────────────────────────

function Backup-StarRailAccountRegistry {
    <#
    .SYNOPSIS
        字节级备份 accounts.json 到同目录 <fileName>.bak-<yyyyMMdd-HHmmss-fffffff>（碰撞时附加序号）。
        文件不存在返回空串 ''。
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter()][string] $RegistryPath = (Get-StarRailAccountRegistryPath)
    )
    if (-not (Test-Path -LiteralPath $RegistryPath -PathType Leaf)) { return '' }
    $dir = Split-Path -Parent $RegistryPath
    if ([string]::IsNullOrWhiteSpace($dir)) { throw "清单路径不含目录，无法备份：$RegistryPath" }
    $fileName = [System.IO.Path]::GetFileName($RegistryPath)
    $stamp = (Get-Date).ToString('yyyyMMdd-HHmmss-fffffff')
    $backupPath = Join-Path $dir ($fileName + '.bak-' + $stamp)
    $seq = 1
    while (Test-Path -LiteralPath $backupPath) {
        $backupPath = Join-Path $dir ($fileName + '.bak-' + $stamp + '-' + $seq)
        $seq++
    }
    [System.IO.File]::Copy($RegistryPath, $backupPath, $false)
    return $backupPath
}

function Remove-StarRailAccount {
    <#
    .SYNOPSIS
        在跨进程互斥锁内安全删除账号条目：读清单 → 写前备份 → 移出目标 → 原子保存；
        可选 -DeleteSnapshot 在通过路径穿越/安全备份/共享引用校验后删除对应 .lkcred。
        快照删除失败/不存在/非法/被共享仅写入 snapshotWarning，绝不阻断或回滚账号删除。
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][ValidatePattern('^\d+$')][string] $TargetUid,
        [Parameter()][switch] $DeleteSnapshot,
        [Parameter()][string] $RegistryPath = (Get-StarRailAccountRegistryPath),
        [Parameter()][string] $OutDir = (Join-Path (Join-Path $script:RegistryModuleRoot 'out') 'srcreds')
    )
    return Invoke-StarRailRegistryLock -RegistryPath $RegistryPath -ScriptBlock {
        $registry = Read-StarRailAccountRegistry -RegistryPath $RegistryPath
        $list = [System.Collections.Generic.List[object]]::new()
        $target = $null
        foreach ($e in @($registry.accounts)) {
            if ($e.uid -eq $TargetUid -and $null -eq $target) { $target = $e }
            else { $list.Add($e) }
        }
        if ($null -eq $target) {
            throw "账号 $TargetUid 不在账号清单里（清单：$RegistryPath），无法删除。"
        }
        $backupPath = Backup-StarRailAccountRegistry -RegistryPath $RegistryPath
        Save-StarRailAccountRegistry -Registry ([pscustomobject]@{ accounts = $list.ToArray(); m7a = $registry.m7a }) -RegistryPath $RegistryPath

        $snap = [string]$target.snapshot
        $snapshotDeleted = $false
        $snapshotWarning = ''
        if ($DeleteSnapshot -and -not [string]::IsNullOrWhiteSpace($snap)) {
            try {
                $fileName = [System.IO.Path]::GetFileName($snap)
                $validName = (
                    $fileName -eq $snap -and
                    $snap -notmatch '[/\\]' -and
                    -not $snap.Contains('..') -and
                    $snap.EndsWith('.lkcred', [System.StringComparison]::OrdinalIgnoreCase) -and
                    -not $snap.StartsWith('_pre-restore-', [System.StringComparison]::OrdinalIgnoreCase)
                )
                if (-not $validName) {
                    $snapshotWarning = "快照文件名非法或为安全备份，已拒绝删除：$snap"
                }
                else {
                    $shared = $false
                    foreach ($rem in $list) {
                        if ([string]::Equals([string]$rem.snapshot, $snap, [System.StringComparison]::OrdinalIgnoreCase)) {
                            $shared = $true
                            break
                        }
                    }
                    if ($shared) {
                        $snapshotWarning = "快照仍被其他账号引用，已保留：$snap"
                    }
                    else {
                        $outDirFull = [System.IO.Path]::GetFullPath($OutDir).TrimEnd('\', '/')
                        $snapPath = [System.IO.Path]::GetFullPath((Join-Path $outDirFull $snap))
                        if (-not $snapPath.StartsWith($outDirFull + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
                            $snapshotWarning = "快照路径越界，已拒绝删除：$snap"
                        }
                        elseif (-not (Test-Path -LiteralPath $snapPath -PathType Leaf)) {
                            $snapshotWarning = "快照文件不存在或已被移除：$snap"
                        }
                        else {
                            Remove-Item -LiteralPath $snapPath -Force -ErrorAction Stop
                            $snapshotDeleted = $true
                        }
                    }
                }
            }
            catch {
                $snapshotWarning = "删除快照失败（账号已从清单移除）：$snap（$($_.Exception.Message)）"
            }
        }
        Write-AccountRegistryLog -Action 'Delete' -Detail "uid=$TargetUid backup=$backupPath deleteSnap=$([bool]$DeleteSnapshot) snap=$snap snapDeleted=$snapshotDeleted warn=$snapshotWarning"
        return [pscustomobject]@{
            uid             = [string]$target.uid
            name            = [string]$target.name
            backupPath      = [string]$backupPath
            snapshot        = $snap
            snapshotDeleted = [bool]$snapshotDeleted
            snapshotWarning = $snapshotWarning
        }
    }
}

function Set-StarRailAccountEnabled {
    <#
    .SYNOPSIS
        在跨进程互斥锁内设置账号 enabled 状态（读 → 写前备份 → 改值 → 原子保存）。
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][ValidatePattern('^\d+$')][string] $TargetUid,
        [Parameter(Mandatory)][bool] $Enabled,
        [Parameter()][string] $RegistryPath = (Get-StarRailAccountRegistryPath)
    )
    return Invoke-StarRailRegistryLock -RegistryPath $RegistryPath -ScriptBlock {
        $registry = Read-StarRailAccountRegistry -RegistryPath $RegistryPath
        $list = [System.Collections.Generic.List[object]]::new()
        foreach ($e in @($registry.accounts)) { $list.Add($e) }
        $idx = -1
        for ($i = 0; $i -lt $list.Count; $i++) { if ($list[$i].uid -eq $TargetUid) { $idx = $i; break } }
        if ($idx -lt 0) {
            throw "账号 $TargetUid 不在账号清单里（清单：$RegistryPath），无法修改启用状态。"
        }
        $entry = $list[$idx]
        $backupPath = Backup-StarRailAccountRegistry -RegistryPath $RegistryPath
        $updated = [pscustomobject]@{
            uid           = $entry.uid
            name          = $entry.name
            server        = $entry.server
            snapshot      = $entry.snapshot
            capturedAtUtc = $entry.capturedAtUtc
            note          = $entry.note
            enabled       = [bool]$Enabled
            m7a           = $entry.m7a
        }
        $list[$idx] = $updated
        Save-StarRailAccountRegistry -Registry ([pscustomobject]@{ accounts = $list.ToArray(); m7a = $registry.m7a }) -RegistryPath $RegistryPath
        Write-AccountRegistryLog -Action 'SetEnabled' -Detail "uid=$TargetUid enabled=$([bool]$Enabled) backup=$backupPath"
        return [pscustomobject]@{
            uid        = [string]$updated.uid
            name       = [string]$updated.name
            enabled    = [bool]$Enabled
            backupPath = [string]$backupPath
        }
    }
}

#endregion

#region ── 导出 ─────────────────────────────────────────────────────────────

Export-ModuleMember -Function @(
    'Get-StarRailCredWarnHours'
    'Get-StarRailAccountRegistryPath'
    'Read-StarRailAccountRegistry'
    'Save-StarRailAccountRegistry'
    'Update-StarRailAccountRegistry'
    'Register-StarRailAccount'
    'Get-StarRailAccountList'
    'Get-StarRailAccountFreshness'
    'Find-UnregisteredStarRailSnapshot'
    # 能力 6：最新快照选择 / 清单自动指向最新快照
    'Assert-StarRailIndexPayload'
    'Get-StarRailLatestSnapshotForUid'
    'Update-StarRailAccountToLatestSnapshot'
    'Update-StarRailAllAccountsToLatestSnapshot'
    'Remove-StarRailOldSnapshotsForUid'
    # m7a 实例绑定（一账号一实例）
    'ConvertTo-M7ABindingObject'
    'Get-M7AInstanceKey'
    'Get-M7ANormalizedPath'
    'Test-M7APathEqual'
    'Test-StarRailM7ABinding'
    'Test-StarRailM7ABindingSet'
    'Set-StarRailAccountM7ABinding'
    'Remove-StarRailAccountM7ABinding'
    'Set-StarRailDefaultM7ABinding'
    'Remove-StarRailDefaultM7ABinding'
    # 能力 7：备份 / 删除 / 启用禁用
    'Backup-StarRailAccountRegistry'
    'Remove-StarRailAccount'
    'Set-StarRailAccountEnabled'
)

#endregion
