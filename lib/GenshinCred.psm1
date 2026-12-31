#Requires -Version 7.0
<#
.SYNOPSIS
    原神（国服）多账号凭证快照 / 恢复引擎。
.DESCRIPTION
    把 HKCU:\Software\miHoYo\原神 下的登录凭证与账号身份值做成加密快照（.lkcred），
    并在需要时逐值回写注册表。零第三方依赖，新版使用 Dual.Vault，兼容旧版 DPAPI。

    核心业务前提：凭证槽位 MIHOYOSDK_ADL_PROD_CN 只有一个，每次登录都会被当前账号
    覆盖。因此快照必须在「每个账号刚登录完」时各做一次，不能事后补。

    安全边界：
      - 新版由独立密码与 TPM 保护，旧版由 DPAPI(CurrentUser) 加密，只有同一 Windows 用户在同一台机器上能解开；
      - 恢复前校验设备指纹 MIHOYOSDK_DEVICE_FP_*，跨机快照一律拒绝；
      - 恢复前自动做 _pre-restore-* 全量安全备份，失败则中止；
      - USD_<uid>_* 是 per-UID 多账号并存数据，写入侧默认只补建本账号的，不整体回写。
.PARAMETER 无
.NOTES
    模块名   : GenshinCred
    格式版本 : GenshinCred/v1
    作者     : 协作脑（Workbody 双脑协作）
#>

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

#region ── 常量 ─────────────────────────────────────────────────────────────

# 工程根（模块位于 <root>\lib\ 下），由模块加载路径推导，避免依赖调用方 cwd
$script:GenshinModuleRoot = Split-Path -Parent $PSScriptRoot

# 原神国服注册表根
$script:GenshinRegRoot = 'HKCU:\Software\miHoYo\原神'

# 快照信封格式版本
$script:VaultRoot = $script:GenshinModuleRoot
$script:VaultFormat = 'GenshinCred/v2'
function Initialize-GameLibrary {
    if (-not ('Dual.Vault.GameVault' -as [type])) {
        Add-Type -Path (Join-Path $script:VaultRoot 'app\Dual.Vault.dll') -ErrorAction Stop
    }
}
$script:CredFormat = 'GenshinCred/v1'

# 游戏 / 自动化进程名（在跑时注册表可能被游戏回写，必须拒绝操作）
$script:GameProcessNames = @('YuanShen', 'GenshinImpact', 'BetterGI')

# 凭证有效期：官方 App 约 3 天失效（游戏每 3 天强制重新登录）
$script:CredExpireHours = 72

# 关键值名（后缀哈希因机器/安装而异，一律用模式匹配，不硬编码）
$script:KeyValueNames = @{
    CredentialProdCn = 'MIHOYOSDK_ADL_PROD_CN'   # 登录凭证主槽位
    CredentialAdl0   = 'MIHOYOSDK_ADL_0'         # 另一份凭证
    LastUid          = '__LastUid___'            # 当前 UID 指针
    DeviceFp         = 'MIHOYOSDK_DEVICE_FP_'    # 设备指纹（绝不跨机）
    LastLoginUser    = 'GENERAL_DATA_V2_LastLoginUser'
    LastUserId       = 'App_LastUserID_'
}

# Identity 集合：账号身份与凭证相关
#   注意：这些是「正则前缀」，值名后面通常还带 _h<hash> 后缀
$script:IdentityPatterns = @(
    '^MIHOYOSDK_ADL_PROD_CN_'                    # 登录凭证，最关键
    '^MIHOYOSDK_ADL_0$'                          # 另一份凭证
    '^__LastUid___'                              # 当前 UID 指针
    '^USD_\d+_'                                  # per-UID 数据块
    '^GENERAL_DATA_V2_LastLoginUser'             # 最后登录用户
    '^App_LastUserID_'                           # 最后用户 ID
    '^MIHOYOSDK_DEVICE_FP_'                      # 设备指纹（仅校验不覆盖）
    '^MIHOYOSDK_LOGOUT_RECORD'                   # 登出记录（影响是否弹登录框）
    '^MIHOYOSDK_USER_AGREEMENT_SHOW_FLAG'        # 用户协议弹窗标记
    '^MIHOYO_SDK_BOX_CONFIGS_1_'                 # SDK 盒子配置（绑账号）
)

# 明确排除在 Identity 之外（属设备/界面状态，跨账号恢复有害）
#   仅用于文档与 Compare 时的说明，不参与过滤逻辑
$script:IdentityExcludedNote = @(
    'Screenmanager *', 'Unity *', 'unity.*', 'GENERAL_DATA_h*',
    'ResourceRevision_*', 'SDK_LANG_*', 'SDK_REGION_*', 'MIHOYOSDK_PROTOCOL_*',
    'MIHOYOSDK_GPU_NAME_*', 'MIHOYO_SDK_FATIGUE_REMINDER_*'
)

#endregion

#region ── 内部工具函数 ─────────────────────────────────────────────────────

function Get-GenshinDefaultRoot {
    <#
    .SYNOPSIS
        返回 genshin-multi 工程根目录（模块位于 <root>\lib\ 下）。
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param()

    return $script:GenshinModuleRoot
}

function Get-GenshinDefaultOutDir {
    <#
    .SYNOPSIS
        默认快照目录 <root>\out\creds。
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param()

    return (Join-Path (Join-Path (Get-GenshinDefaultRoot) 'out') 'creds')
}

function Write-GenshinCredLog {
    <#
    .SYNOPSIS
        追加审计日志到 logs\cred-YYYYMMDD.log。
    .DESCRIPTION
        只记录操作类型、名称、UID、值个数等元数据，绝不写入任何凭证内容。
        日志失败不影响主流程（仅警告）。
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $Action,
        [Parameter(Mandatory)][string] $Detail
    )

    try {
        $logDir = Join-Path (Get-GenshinDefaultRoot) 'logs'
        if (-not (Test-Path -LiteralPath $logDir)) {
            New-Item -ItemType Directory -Path $logDir -Force | Out-Null
        }
        $stamp = (Get-Date).ToString('yyyyMMdd')
        $logFile = Join-Path $logDir "cred-$stamp.log"
        $now = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
        $line = "[$now] [$($env:USERNAME)] $Action`t$Detail"
        Add-Content -LiteralPath $logFile -Value $line -Encoding utf8NoBOM
    }
    catch {
        Write-Warning "审计日志写入失败（不影响主流程）：$($_.Exception.Message)"
    }
}

function Get-GenshinUtcNow {
    <#
    .SYNOPSIS
        取当前 UTC 时间（统一时间基准）。
    #>
    [CmdletBinding()]
    [OutputType([datetime])]
    param()

    return [datetime]::UtcNow
}

function ConvertTo-GenshinIsoUtc {
    <#
    .SYNOPSIS
        把 DateTime 转成 ISO-8601 且带 Z 后缀的字符串。
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)][datetime] $Time
    )

    $utc = if ($Time.Kind -eq [System.DateTimeKind]::Utc) { $Time } else { $Time.ToUniversalTime() }
    return $utc.ToString('yyyy-MM-ddTHH:mm:ss.fffZ', [System.Globalization.CultureInfo]::InvariantCulture)
}

function ConvertFrom-GenshinIsoUtc {
    <#
    .SYNOPSIS
        把 ISO-8601 时间串（或已被 ConvertFrom-Json 转成 DateTime 的值）解析成 UTC DateTime。
    .DESCRIPTION
        注意：PowerShell 7 的 ConvertFrom-Json 会把 ISO-8601 字符串自动转成 DateTime，
        此时再 [string] 转换会变成「受当前区域影响的本地格式」（如 zh-CN 的 11/29/2026），
        跨区域解析会产生歧义。因此这里优先接受 DateTime 实例，直接取其 UTC 值。
    #>
    [CmdletBinding()]
    [OutputType([datetime])]
    param(
        [Parameter(Mandatory)][AllowNull()][object] $Text
    )

    if ($null -eq $Text) {
        throw '快照缺少 capturedAtUtc 时间字段，无法判断凭证时效。'
    }

    # ConvertFrom-Json 已转成 DateTime 的情况
    if ($Text -is [datetime]) {
        return ([datetime]$Text).ToUniversalTime()
    }
    if ($Text -is [datetimeoffset]) {
        return ([datetimeoffset]$Text).UtcDateTime
    }

    $s = ([string]$Text).Trim()
    if ([string]::IsNullOrWhiteSpace($s)) {
        throw '快照的 capturedAtUtc 字段为空，无法判断凭证时效。'
    }

    # 严格按 ISO-8601 解析（不受当前区域影响）
    $formats = [string[]]@(
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
        "yyyy-MM-dd'T'HH:mm:ss'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz",
        "yyyy-MM-dd'T'HH:mm:sszzz",
        'o'
    )
    $parsed = [datetime]::MinValue
    $ok = [datetime]::TryParseExact(
        $s,
        $formats,
        [System.Globalization.CultureInfo]::InvariantCulture,
        [System.Globalization.DateTimeStyles]::AdjustToUniversal -bor [System.Globalization.DateTimeStyles]::AssumeUniversal,
        [ref] $parsed
    )
    if (-not $ok) {
        throw "快照中的时间字段不是合法的 ISO-8601（UTC）：'$s'"
    }
    return $parsed.ToUniversalTime()
}

function Test-GenshinIdentityValueName {
    <#
    .SYNOPSIS
        判断某个注册表值名是否属于 Identity（账号身份与凭证）集合。
    #>
    [CmdletBinding()]
    [OutputType([bool])]
    param(
        [Parameter(Mandatory)][AllowEmptyString()][string] $ValueName
    )

    foreach ($pattern in $script:IdentityPatterns) {
        if ($ValueName -match $pattern) { return $true }
    }
    return $false
}

function Get-GenshinUsdUidFromValueName {
    <#
    .SYNOPSIS
        从 USD_<uid>_h<num> 形式的注册表值名里解析出 uid。
    .DESCRIPTION
        USD_ 数据块是 per-UID 且多账号长期并存的，恢复时必须按 uid 判定归属，
        不能整体回写。不匹配返回 $null。
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)][AllowEmptyString()][string] $ValueName
    )

    if ($ValueName -match '^USD_(\d+)_') { return $Matches[1] }
    return $null
}

function Test-GenshinDeviceFpValueName {
    <#
    .SYNOPSIS
        判断值名是否属于设备指纹 MIHOYOSDK_DEVICE_FP_*。
    #>
    [CmdletBinding()]
    [OutputType([bool])]
    param(
        [Parameter(Mandatory)][AllowEmptyString()][string] $ValueName
    )

    return ($ValueName -match '^MIHOYOSDK_DEVICE_FP_')
}

function Get-GenshinSafetyBackupStamp {
    <#
    .SYNOPSIS
        从 _pre-restore-<yyyyMMdd-HHmmss> 文件名里解析 UTC 时间戳。
    .DESCRIPTION
        文件名里的时间戳与 capturedAtUtc 同源（都取自 Get-GenshinUtcNow）。
        解析不出返回 $null（调用方退回信封时间或文件写入时间）。
    #>
    [CmdletBinding()]
    [OutputType([datetime])]
    param(
        [Parameter(Mandatory)][string] $FileName
    )

    if ($FileName -match '^(?<stamp>\d{8}-\d{6})') {
        $parsed = [datetime]::MinValue
        $ok = [datetime]::TryParseExact(
            $Matches['stamp'],
            [string[]]@('yyyyMMdd-HHmmss'),
            [System.Globalization.CultureInfo]::InvariantCulture,
            [System.Globalization.DateTimeStyles]::AssumeUniversal -bor [System.Globalization.DateTimeStyles]::AdjustToUniversal,
            [ref] $parsed
        )
        if ($ok) { return $parsed.ToUniversalTime() }
    }
    return $null
}

function Remove-OldGenshinSafetyBackups {
    <#
    .SYNOPSIS
        按保留份数清理 _pre-restore-* 安全备份，只留最近 N 份。
    .DESCRIPTION
        排序键：优先信封里的 capturedAtUtc（最准），取不到退回文件名时间戳，
        再退回文件 LastWriteTimeUtc；仍相同时按文件名升序。
        只删除文件，不动任何注册表；删除动作写审计日志（只记文件名，不记内容）。
        失败不抛错（备份清理不应让主流程失败），仅警告。
    .PARAMETER OutDir
        快照目录。
    .PARAMETER Keep
        保留份数。<= 0 表示不清理（保留全部）。
    .OUTPUTS
        string[]：实际删除的文件名
    #>
    [CmdletBinding()]
    [OutputType([string[]])]
    param(
        [Parameter(Mandatory)][string] $OutDir,
        [Parameter(Mandatory)][int] $Keep
    )

    $removed = [System.Collections.Generic.List[string]]::new()

    if ($Keep -le 0) {
        Write-Verbose 'KeepSafetyBackups <= 0：按设置不清理安全备份（保留全部）。'
        return @()
    }
    if (-not (Test-Path -LiteralPath $OutDir)) { return @() }

    try {
        $files = @(Get-ChildItem -LiteralPath $OutDir -Filter '_pre-restore-*.lkcred' -File -ErrorAction SilentlyContinue)
        if ($files.Count -le $Keep) { return @() }

        $entries = [System.Collections.Generic.List[object]]::new()
        foreach ($file in $files) {
            $sortTime = $null
            try {
                $cred = Read-GenshinCredEnvelope -Path $file.FullName
                if ($cred.PSObject.Properties['capturedAtUtc']) {
                    $sortTime = ConvertFrom-GenshinIsoUtc -Text $cred.capturedAtUtc
                }
            }
            catch {
                Write-Verbose "安全备份 $($file.Name) 信封不可解析，改用文件名/写入时间排序：$($_.Exception.Message)"
            }
            if ($null -eq $sortTime) { $sortTime = Get-GenshinSafetyBackupStamp -FileName $file.Name }
            if ($null -eq $sortTime) { $sortTime = $file.LastWriteTimeUtc }

            $entries.Add([pscustomobject]@{
                File     = $file
                SortTime = $sortTime
                Name     = $file.Name
            })
        }

        # 从旧到新（SortTime 升序；同时间按文件名升序，保证确定性）
        $ordered = @($entries | Sort-Object -Property @{ Expression = { $_.SortTime } }, @{ Expression = { $_.Name } })

        $toDelete = @($ordered | Select-Object -First ($ordered.Count - $Keep))
        foreach ($e in $toDelete) {
            $full = $e.File.FullName
            if (-not (Test-Path -LiteralPath $full)) { continue }
            Remove-Item -LiteralPath $full -Force -Confirm:$false
            $removed.Add($e.Name)
            Write-Verbose "已按保留策略删除旧安全备份：$($e.Name)"
        }

        if ($removed.Count -gt 0) {
            Write-GenshinCredLog -Action 'SAFETY-BACKUP-PRUNE' `
                -Detail "keep=$Keep dir=$OutDir removed=$($removed.Count) files=$(@($removed) -join ',')"
        }
    }
    catch {
        Write-Warning "清理旧安全备份失败（不影响本次恢复）：$($_.Exception.Message)"
    }

    return @($removed)
}

function Get-GenshinUidFromBytes {
    <#
    .SYNOPSIS
        从 __LastUid___ 的原始字节解出 UID（去掉尾部 0x00 的 ASCII）。
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)][AllowNull()][AllowEmptyCollection()][byte[]] $Bytes
    )

    if ($null -eq $Bytes -or $Bytes.Length -eq 0) { return $null }

    # 截到第一个 0x00 为止
    $end = $Bytes.Length
    for ($i = 0; $i -lt $Bytes.Length; $i++) {
        if ($Bytes[$i] -eq 0) { $end = $i; break }
    }
    if ($end -eq 0) { return $null }

    $text = [System.Text.Encoding]::ASCII.GetString($Bytes, 0, $end).Trim()
    if ([string]::IsNullOrWhiteSpace($text)) { return $null }
    return $text
}

function Get-GenshinSha256Hex {
    <#
    .SYNOPSIS
        计算字节数组的 SHA256 十六进制串（小写）。
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)][AllowEmptyCollection()][byte[]] $Bytes
    )

    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $hash = $sha.ComputeHash($Bytes)
    }
    finally {
        $sha.Dispose()
    }
    return ([System.BitConverter]::ToString($hash) -replace '-', '').ToLowerInvariant()
}

function ConvertTo-GenshinFriendlyName {
    <#
    .SYNOPSIS
        把 RegistryValueKind 转成人类可读的 REG_* 名称（与 regedit 显示一致）。
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)][object] $Kind
    )

    $friendly = switch ($Kind) {
        'Binary'       { 'REG_BINARY' }
        'DWord'        { 'REG_DWORD' }
        'QWord'        { 'REG_QWORD' }
        'String'       { 'REG_SZ' }
        'ExpandString' { 'REG_EXPAND_SZ' }
        'MultiString'  { 'REG_MULTI_SZ' }
        'None'         { 'REG_NONE' }
        default        { 'REG_' + ([string]$Kind).ToUpperInvariant() }
    }
    return $friendly
}

function Assert-GenshinGameNotRunning {
    <#
    .SYNOPSIS
        确认原神 / BetterGI 未在运行；在运行且未 -Force 时抛错。
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $OperationName,
        [switch] $Force
    )

    $status = Test-GenshinGameRunning
    if (-not $status.Running) { return }

    $list = ($status.Processes | ForEach-Object { "$($_.ProcessName)(PID $($_.Id))" }) -join ', '
    if ($Force) {
        Write-Warning "检测到游戏/自动化进程正在运行：$list"
        Write-Warning "$OperationName 被 -Force 强制继续；注册表可能被运行中的游戏回写覆盖，风险自负。"
        Write-GenshinCredLog -Action "$OperationName-FORCED" -Detail "进程在跑但被 -Force 强过：$list"
        return
    }
    throw "$OperationName 被拒绝：检测到进程正在运行（$list）。请先完全退出游戏与 BetterGI 再重试；确需强制请加 -Force。"
}

#endregion

#region ── 辅助函数（公开） ─────────────────────────────────────────────────

function Get-GenshinUsdFingerprint {
    <#
    .SYNOPSIS
        取某个 UID 的 USD_<uid>_* 数据块的 SHA256 指纹（只读，不解码内容）。
    .DESCRIPTION
        USD_<uid>_* 是游戏客户端为每个账号维护的本地数据块，**只有该账号真正登录
        并进入世界后才会被改写**。因此「恢复凭证前」与「进入世界后」两次指纹不同，
        可作为「目标账号确实登录了」的独立证据—— unlike __LastUid___，它不受
        Restore 写入的影响（Restore 默认不回写 USD_）。
        读不到（该 UID 无 USD 块）返回 $null。
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)][ValidatePattern('^\d+$')][string] $Uid
    )

    if (-not (Test-Path -LiteralPath $script:GenshinRegRoot)) { return $null }
    $key = Get-Item -LiteralPath $script:GenshinRegRoot
    $name = $key.GetValueNames() | Where-Object { $_ -like "USD_${Uid}_*" } | Select-Object -First 1
    if ([string]::IsNullOrEmpty($name)) { return $null }
    $raw = $key.GetValue($name)
    if ($null -eq $raw) { return $null }
    if ($raw -isnot [byte[]]) { $raw = [System.Text.Encoding]::UTF8.GetBytes([string]$raw) }
    return (Get-GenshinSha256Hex -Bytes $raw)
}

function Test-GenshinGameRunning {
    <#
    .SYNOPSIS
        检测原神 / BetterGI 是否在运行。
    .DESCRIPTION
        检查进程名 YuanShen / GenshinImpact / BetterGI。
    .OUTPUTS
        PSCustomObject：Running(bool)、Processes(数组：Id/ProcessName/StartTime)
    .EXAMPLE
        Test-GenshinGameRunning
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param()

    $found = @(Get-Process -Name $script:GameProcessNames -ErrorAction SilentlyContinue)
    return [pscustomobject]@{
        Running   = ($found.Count -gt 0)
        Processes = $found
    }
}

function Get-GenshinLiveUid {
    <#
    .SYNOPSIS
        解出当前注册表里记录的 UID。
    .DESCRIPTION
        读 __LastUid___* 值（REG_BINARY，ASCII + 尾部 0x00）。读不到返回 $null。
    .OUTPUTS
        string 或 $null
    .EXAMPLE
        Get-GenshinLiveUid
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param()

    if (-not (Test-Path -LiteralPath $script:GenshinRegRoot)) { return $null }

    $key = Get-Item -LiteralPath $script:GenshinRegRoot
    $name = $key.GetValueNames() | Where-Object { $_ -match '^__LastUid___' } | Select-Object -First 1
    if ([string]::IsNullOrEmpty($name)) { return $null }

    $raw = $key.GetValue($name)
    if ($null -eq $raw) { return $null }

    if ($raw -is [byte[]]) { return (Get-GenshinUidFromBytes -Bytes $raw) }
    if ($raw -is [string]) { return $raw.Trim() }
    return ([string]$raw)
}

function ConvertTo-GenshinValueBytes {
    <#
    .SYNOPSIS
        把某个注册表值按类型转成「字节精确」的 byte[]。
    .DESCRIPTION
        用 if/else 而非 switch 表达式：PowerShell 的 switch 会吞掉函数/空集合输出的
        空数组（空 byte[] 被当作「无输出」），导致长度信息丢失。
        DWORD 用 int 的 32 位位模式取字节，负数（如 -100）与高位为 1 的值也能字节精确往返。
    #>
    [CmdletBinding()]
    [OutputType([byte[]])]
    param(
        [Parameter(Mandatory)][object] $Kind,
        [Parameter()][AllowNull()][object] $Value
    )

    if (([string]$Kind) -eq 'Binary') {
        # rumi 2026-11-29 修复：空 byte[] 用 `return [byte[]]@()` 会被 PowerShell
        # 当成「无输出」吞掉，函数返回 $null，调用方再取 .Length 就抛
        # 「在此对象上找不到属性 Length」。
        # 用一元逗号包一层，强制把它当作单个对象输出。
        if ($null -eq $Value) { return , ([byte[]]@()) }
        $arr = [byte[]]$Value
        if ($arr.Length -eq 0) { return , ([byte[]]@()) }
        return , $arr
    }
    if (([string]$Kind) -eq 'DWord') {
        # 用 int 取 32 位位模式：注册表 DWORD 允许负数（如 -100 / -49530578），强转 uint32 会抛错
        return [byte[]][System.BitConverter]::GetBytes([int]$Value)
    }
    if (([string]$Kind) -eq 'QWord') {
        return [byte[]][System.BitConverter]::GetBytes([long]$Value)
    }
    if (([string]$Kind) -eq 'String') {
        return [byte[]][System.Text.Encoding]::Unicode.GetBytes([string]$Value)
    }
    if (([string]$Kind) -eq 'ExpandString') {
        return [byte[]][System.Text.Encoding]::Unicode.GetBytes([string]$Value)
    }
    if (([string]$Kind) -eq 'MultiString') {
        return [byte[]][System.Text.Encoding]::Unicode.GetBytes((@($Value) -join "`0"))
    }
    if ($Value -is [byte[]]) { return [byte[]]$Value }
    return [byte[]]@()
}

function Get-GenshinRegistrySnapshot {
    <#
    .SYNOPSIS
        读取原神注册表全部值，返回规范化值数组。
    .DESCRIPTION
        每项统一为 { name, kind(REG_*), bytes(base64), byteLength }：
          - REG_BINARY 取其原始字节；
          - REG_DWORD 用 [BitConverter]::GetBytes([int]) 取其 32 位位模式，保证字节精确；
          - 其余按 BCD 处理（极少见，做兜底）。
        byte[] 一律转 base64 字符串，避免 PowerShell 默认序列化成巨大数字数组。
    .PARAMETER Scope
        Full = 全部值；Identity = 仅账号身份与凭证相关值。
    .OUTPUTS
        object[]，每项 name/kind/bytes/byteLength
    .EXAMPLE
        Get-GenshinRegistrySnapshot -Scope Identity
    #>
    [CmdletBinding()]
    [OutputType([object[]])]
    param(
        [Parameter()][ValidateSet('Identity', 'Full')][string] $Scope = 'Identity'
    )

    if (-not (Test-Path -LiteralPath $script:GenshinRegRoot)) {
        throw "找不到原神注册表根：$($script:GenshinRegRoot)。请确认游戏已安装并至少启动过一次（国服）。"
    }

    $key = Get-Item -LiteralPath $script:GenshinRegRoot
    $items = [System.Collections.Generic.List[object]]::new()

    foreach ($name in $key.GetValueNames()) {
        # 默认值（名称为空串）跳过
        if ([string]::IsNullOrEmpty($name)) { continue }

        if ($Scope -eq 'Identity' -and -not (Test-GenshinIdentityValueName -ValueName $name)) {
            continue
        }

        $kind = $key.GetValueKind($name)
        $raw = $key.GetValue($name, $null)

        $bytes = ConvertTo-GenshinValueBytes -Kind $kind -Value $raw

        $items.Add([pscustomobject]@{
            name       = $name
            kind       = ConvertTo-GenshinFriendlyName -Kind $kind
            bytes      = [System.Convert]::ToBase64String($bytes)
            byteLength = $bytes.Length
        })
    }

    return $items.ToArray()
}

function Get-GenshinDeviceFingerprint {
    <#
    .SYNOPSIS
        取当前注册表里的设备指纹（MIHOYOSDK_DEVICE_FP_*）的字节数组。
    .DESCRIPTION
        用于跨机 / 串号保护：恢复前与快照中的指纹比对。
        返回 $null 表示当前注册表没有该值。
    .OUTPUTS
        byte[] 或 $null
    #>
    [CmdletBinding()]
    [OutputType([byte[]])]
    param()

    if (-not (Test-Path -LiteralPath $script:GenshinRegRoot)) { return $null }
    $key = Get-Item -LiteralPath $script:GenshinRegRoot
    $name = $key.GetValueNames() | Where-Object { $_ -match '^MIHOYOSDK_DEVICE_FP_' } | Select-Object -First 1
    if ([string]::IsNullOrEmpty($name)) { return $null }
    $raw = $key.GetValue($name, $null)
    if ($null -eq $raw) { return $null }
    if ($raw -is [byte[]]) { return [byte[]]$raw }
    return [byte[]][System.Text.Encoding]::UTF8.GetBytes([string]$raw)
}

#endregion

#region ── 快照 ─────────────────────────────────────────────────────────────

function New-GenshinCredSnapshot {
    <#
    .SYNOPSIS
        为当前登录账号创建一份加密凭证快照。
    .DESCRIPTION
        读取注册表 → 按 Scope 过滤 → 序列化成信封 JSON → 用独立凭证库加密载荷
        → 落盘 <OutDir>\<Name>.lkcred（UTF-8 无 BOM）→ 记审计日志。

        业务用法：每个账号刚登录成功后立刻各做一次（凭证槽位只有一个，事后无法补）。
    .PARAMETER Name
        快照名，如 A_103654271。只允许字母数字、下划线、点、短横线。
    .PARAMETER OutDir
        输出目录，默认 <工程根>\out\creds。
    .PARAMETER Scope
        Identity（默认，账号身份与凭证）/ Full（全部值）。
    .PARAMETER Force
        同名已存在时覆盖；也用于强过「游戏在跑」检查（会打警告）。
    .OUTPUTS
        PSCustomObject：Name/Path/Uid/ValueCount/PlaintextSize/EncryptedSize/CapturedAt/Scope
    .EXAMPLE
        New-GenshinCredSnapshot -Name A_103654271
    .EXAMPLE
        New-GenshinCredSnapshot -Name baseline_full -Scope Full -Force
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory, HelpMessage = '快照名，如 A_103654271')]
        [ValidateNotNullOrEmpty()]
        [ValidatePattern('^[A-Za-z0-9_.-]+$')]
        [string] $Name,

        [Parameter(HelpMessage = '输出目录，默认 <工程根>\out\creds')]
        [string] $OutDir = (Get-GenshinDefaultOutDir),

        [Parameter(HelpMessage = 'Identity=仅账号身份与凭证；Full=全部')]
        [ValidateSet('Identity', 'Full')]
        [string] $Scope = 'Identity',

        [Parameter(HelpMessage = '期望快照所属的 UID；捕获值不符时在覆盖旧快照之前拒绝')]
        [ValidatePattern('^\d+$')]
        [string] $ExpectedUid,

        [switch] $Force
    )

    Assert-GenshinGameNotRunning -OperationName '创建凭证快照' -Force:$Force

    if (-not (Test-Path -LiteralPath $OutDir)) {
        New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
    }

    $target = Join-Path $OutDir "$Name.lkcred"
    if ((Test-Path -LiteralPath $target) -and -not $Force) {
        throw "快照 '$Name' 已存在：$target。如需覆盖请加 -Force。"
    }

    $capturedAt = Get-GenshinUtcNow
    $values = Get-GenshinRegistrySnapshot -Scope $Scope
    if ($values.Count -eq 0) {
        throw "在 $($script:GenshinRegRoot) 下没有读到任何匹配 Scope=$Scope 的值，快照中止。"
    }

    # UID 必须来自刚捕获的同一组值，避免分别读取注册表造成 UID 与凭证不属于同一账号。
    $uidItem = @($values) | Where-Object { $_.name -match '^__LastUid___' } | Select-Object -First 1
    $uid = if ($null -ne $uidItem) {
        Get-GenshinUidFromBytes -Bytes ([System.Convert]::FromBase64String([string]$uidItem.bytes))
    } else { $null }

    if (-not [string]::IsNullOrWhiteSpace($ExpectedUid) -and $uid -ne $ExpectedUid) {
        Write-GenshinCredLog -Action 'SNAPSHOT-UID-MISMATCH' `
            -Detail "name=$Name expectedUid=$ExpectedUid actualUid=$uid；未写入或覆盖快照"
        throw "快照 UID 校验失败：期望 $ExpectedUid，实际 $uid。已拒绝写入，旧快照保持不变。"
    }

    $deviceFp = Get-GenshinDeviceFingerprint
    $deviceFpHex = if ($null -ne $deviceFp) { ([System.BitConverter]::ToString($deviceFp) -replace '-', '').ToLowerInvariant() } else { $null }

    # 明文载荷：值数组 JSON（UTF-8 字节）
    $payloadObject = [pscustomobject]@{
        uid          = $uid
        deviceFpHex  = $deviceFpHex
        valueCount   = $values.Count
        values       = $values
    }
    $payloadJson = $payloadObject | ConvertTo-Json -Depth 8 -Compress
    $plainBytes = [System.Text.Encoding]::UTF8.GetBytes($payloadJson)
    $plainSha256 = Get-GenshinSha256Hex -Bytes $plainBytes

    # 凭证库加密
    Initialize-GameLibrary
    $encBytes = [Dual.Vault.GameVault]::Encrypt($script:VaultRoot, 'genshin-cn', [string]$uid, $Scope, $plainBytes)

    $envelope = [pscustomobject]@{
        format            = $script:VaultFormat
        name              = $Name
        game              = 'genshin-cn'
        scope             = $Scope
        capturedAtUtc     = ConvertTo-GenshinIsoUtc -Time $capturedAt
        uid               = $uid
        osUser            = $env:USERNAME
        machineName       = $env:COMPUTERNAME
        valueCount        = $values.Count
        plaintextSha256   = $plainSha256
        vaultPayload       = [System.Convert]::ToBase64String($encBytes)
    }

    $json = $envelope | ConvertTo-Json -Depth 5
    $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
    $temp = "$target.$([guid]::NewGuid().ToString('N')).tmp"
    try {
        [IO.File]::WriteAllText($temp, $json, $utf8NoBom)
        if ([IO.File]::Exists($target)) {
            $old = Get-Content -LiteralPath $target -Raw -Encoding utf8 | ConvertFrom-Json -ErrorAction Stop
            $copy = if ($old.format -eq $script:CredFormat) { "$target.legacy-$([guid]::NewGuid().ToString('N')).bak" } else { $null }
            if ($copy) { [IO.File]::Replace($temp,$target,$copy) }
            else { [IO.File]::Move($temp,$target,$true) }
        } else { [IO.File]::Move($temp,$target) }
    } finally { if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) } }

    Write-GenshinCredLog -Action 'SNAPSHOT' -Detail "name=$Name scope=$Scope uid=$uid values=$($values.Count) plain=$($plainBytes.Length)B enc=$($encBytes.Length)B -> $target"

    Write-Verbose "快照已写入：$target"

    return [pscustomobject]@{
        Name          = $Name
        Path          = $target
        Scope         = $Scope
        Uid           = $uid
        ValueCount    = $values.Count
        PlaintextSize = $plainBytes.Length
        EncryptedSize = $encBytes.Length
        CapturedAt    = $capturedAt
        Sha256        = $plainSha256
    }
}

#endregion

#region ── 读取信封 / 列表 ──────────────────────────────────────────────────

function Read-GenshinCredEnvelope {
    <#
    .SYNOPSIS
        读取 .lkcred 文件并解析信封头（不解密载荷）。
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][string] $Path
    )

    if (-not (Test-Path -LiteralPath $Path)) {
        throw "快照文件不存在：$Path"
    }

    $text = Get-Content -LiteralPath $Path -Raw -Encoding utf8
    if ([string]::IsNullOrWhiteSpace($text)) {
        throw "快照文件为空或不可读：$Path"
    }

    try {
        $cred = $text | ConvertFrom-Json -ErrorAction Stop
    }
    catch {
        throw "快照文件不是合法 JSON，可能已损坏：$Path（$($_.Exception.Message)）"
    }

    $format = if ($cred.PSObject.Properties['format']) { [string]$cred.format } else { '' }
    if ($format -notin @($script:CredFormat,$script:VaultFormat)) {
        throw "快照格式不受支持：'$format'（期望 '$($script:CredFormat)'）。文件：$Path"
    }

    return $cred
}

function Get-GenshinCredSnapshotList {
    <#
    .SYNOPSIS
        列出快照目录下所有 .lkcred 的元数据。
    .DESCRIPTION
        只读 JSON 信封头，不解密 payload，因此不会失败于 DPAPI。
        过期判定基于 capturedAtUtc 是否超过 72 小时。
    .PARAMETER OutDir
        快照目录，默认 <工程根>\out\creds。
    .OUTPUTS
        PSCustomObject[]：Name/Uid/Scope/ValueCount/CapturedAtUtc/AgeHours/IsExpired/Path
    .EXAMPLE
        Get-GenshinCredSnapshotList
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject[]])]
    param(
        [Parameter(HelpMessage = '快照目录，默认 <工程根>\out\creds')]
        [string] $OutDir = (Get-GenshinDefaultOutDir)
    )

    if (-not (Test-Path -LiteralPath $OutDir)) { return @() }

    $files = @(Get-ChildItem -LiteralPath $OutDir -Filter '*.lkcred' -File -ErrorAction SilentlyContinue)
    if ($files.Count -eq 0) { return @() }

    $now = Get-GenshinUtcNow
    $result = [System.Collections.Generic.List[object]]::new()

    foreach ($file in $files) {
        try {
            $cred = Read-GenshinCredEnvelope -Path $file.FullName
            $captured = ConvertFrom-GenshinIsoUtc -Text $cred.capturedAtUtc
            $age = ($now - $captured).TotalHours

            $valueCount = if ($cred.PSObject.Properties['valueCount']) { [int]$cred.valueCount } else { 0 }
            $uid = if ($cred.PSObject.Properties['uid']) { [string]$cred.uid } else { $null }
            $scope = if ($cred.PSObject.Properties['scope']) { [string]$cred.scope } else { $null }

            $result.Add([pscustomobject]@{
                Name         = if ($cred.PSObject.Properties['name']) { [string]$cred.name } else { $file.BaseName }
                Uid          = $uid
                Scope        = $scope
                ValueCount   = $valueCount
                CapturedAtUtc = $captured
                CapturedLocal = $captured.ToLocalTime()
                AgeHours     = [math]::Round($age, 2)
                IsExpired    = ($age -gt $script:CredExpireHours)
                Path         = $file.FullName
            })
        }
        catch {
            # 单个文件损坏不影响整体列表，给出可见警告
            Write-Warning "跳过无法解析的快照 $($file.Name)：$($_.Exception.Message)"
        }
    }

    # 最新的排在最前面
    return @($result | Sort-Object -Property CapturedAtUtc -Descending)
}

#endregion

#region ── 比对 ─────────────────────────────────────────────────────────────

function Compare-GenshinCredSnapshot {
    <#
    .SYNOPSIS
        比对快照与当前注册表的差异。
    .DESCRIPTION
        只比对 Identity 集合（避免被画质/分辨率等噪音刷屏）。
        输出每行：值名 / 快照长度 / 当前长度 / 内容是否相同。
    .PARAMETER Name
        快照名（去 out\creds 下找）。
    .PARAMETER Path
        快照完整路径（与 -Name 二选一）。
    .PARAMETER Against
        目前只支持 Live（与当前注册表比）。
    .OUTPUTS
        PSCustomObject[]：ValueName/SnapshotLength/LiveLength/IsSame/Status
    .EXAMPLE
        Compare-GenshinCredSnapshot -Name A_103654271
    #>
    [CmdletBinding(DefaultParameterSetName = 'ByName')]
    [OutputType([pscustomobject[]])]
    param(
        [Parameter(Mandatory, ParameterSetName = 'ByName', Position = 0)]
        [ValidateNotNullOrEmpty()]
        [string] $Name,

        [Parameter(Mandatory, ParameterSetName = 'ByPath')]
        [ValidateNotNullOrEmpty()]
        [string] $Path,

        [Parameter()]
        [ValidateSet('Live')]
        [string] $Against = 'Live',

        [Parameter(HelpMessage = '快照目录，默认 <工程根>\out\creds')]
        [string] $OutDir = (Get-GenshinDefaultOutDir)
    )

    $snapPath = if ($PSCmdlet.ParameterSetName -eq 'ByPath') { $Path } else { Join-Path $OutDir "$Name.lkcred" }
    $cred = Read-GenshinCredEnvelope -Path $snapPath

    $payload = Get-GenshinPayloadObject -Envelope $cred -ExpectedPath $snapPath

    # 当前注册表按值名建索引
    $live = @{}
    foreach ($item in (Get-GenshinRegistrySnapshot -Scope 'Full')) {
        $live[$item.name] = $item
    }

    $rows = [System.Collections.Generic.List[object]]::new()

    foreach ($item in @($payload.values)) {
        $vName = [string]$item.name
        if (-not (Test-GenshinIdentityValueName -ValueName $vName)) { continue }

        $snapLen = [int]$item.byteLength
        $snapB64 = [string]$item.bytes

        if (-not $live.ContainsKey($vName)) {
            $rows.Add([pscustomobject]@{
                ValueName      = $vName
                SnapshotLength = $snapLen
                LiveLength     = $null
                IsSame         = $false
                Status         = '仅快照有（当前注册表缺失）'
            })
            continue
        }

        $liveItem = $live[$vName]
        $same = ($snapB64 -eq [string]$liveItem.bytes)
        $rows.Add([pscustomobject]@{
            ValueName      = $vName
            SnapshotLength = $snapLen
            LiveLength     = [int]$liveItem.byteLength
            IsSame         = $same
            Status         = if ($same) { '相同' } else { '不同' }
        })
    }

    # 当前注册表有、快照没有的 Identity 值
    foreach ($vName in ($live.Keys | Sort-Object)) {
        if (-not (Test-GenshinIdentityValueName -ValueName $vName)) { continue }
        $inSnap = @($payload.values | Where-Object { [string]$_.name -eq $vName }).Count -gt 0
        if ($inSnap) { continue }
        $rows.Add([pscustomobject]@{
            ValueName      = $vName
            SnapshotLength = $null
            LiveLength     = [int]$live[$vName].byteLength
            IsSame         = $false
            Status         = '仅当前有（快照缺失）'
        })
    }

    return @($rows | Sort-Object -Property ValueName)
}

function Get-GenshinPayloadObject {
    <#
    .SYNOPSIS
        解密并校验快照载荷，返回载荷对象（含 values 数组）。
    .DESCRIPTION
        校验链：DPAPI 解密 → SHA256 与 plaintextSha256 比对 → 不一致直接抛错拒绝。
    .PARAMETER Envelope
        Read-GenshinCredEnvelope 的返回对象。
    .PARAMETER ExpectedPath
        出错信息里显示的路径。
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][object] $Envelope,
        [Parameter(Mandatory)][string] $ExpectedPath
    )

    if ($Envelope.format -eq $script:VaultFormat) {
        Initialize-GameLibrary
        if ($Envelope.game -cne 'genshin-cn') { throw '凭证游戏不匹配。' }
        $encBytes = [Convert]::FromBase64String([string]$Envelope.vaultPayload)
        [byte[]]$plainBytes = [Dual.Vault.GameVault]::Decrypt($script:VaultRoot,'genshin-cn',[string]$Envelope.uid,[string]$Envelope.scope,$encBytes)
    } elseif ($Envelope.format -eq $script:CredFormat) {
        $encB64 = [string]$Envelope.payloadDpapiBase64
        if ([string]::IsNullOrWhiteSpace($encB64)) {
            throw "快照缺少 payloadDpapiBase64 字段：$ExpectedPath"
        }

        try {
            $encBytes = [System.Convert]::FromBase64String($encB64)
        }
        catch {
            throw "快照载荷不是合法 base64，文件可能损坏：$ExpectedPath"
        }

        try {
            $plainBytes = [System.Security.Cryptography.ProtectedData]::Unprotect(
                $encBytes,
                $null,
                [System.Security.Cryptography.DataProtectionScope]::CurrentUser
            )
        }
        catch {
            throw ("DPAPI 解密失败：$($_.Exception.Message)`n" +
                "常见原因：快照是在别的 Windows 用户 / 别的机器上创建的（DPAPI 绑定用户+机器）。文件：$ExpectedPath")
        }

    } else { throw '不支持的快照格式。' }
    $plainSha = Get-GenshinSha256Hex -Bytes $plainBytes
    $expectedSha = [string]$Envelope.plaintextSha256
    if ([string]::IsNullOrWhiteSpace($expectedSha)) {
        throw "快照缺少 plaintextSha256，无法做完整性校验，拒绝使用：$ExpectedPath"
    }
    if ($plainSha -ne $expectedSha) {
        throw "完整性校验失败：明文 SHA256=$plainSha 与快照记录=$expectedSha 不一致，拒绝使用（文件可能被篡改或损坏）：$ExpectedPath"
    }

    $json = [System.Text.Encoding]::UTF8.GetString($plainBytes)
    try {
        $obj = $json | ConvertFrom-Json -ErrorAction Stop
    }
    catch {
        throw "载荷解密成功但不是合法 JSON，文件可能损坏：$ExpectedPath"
    }

    if (-not $obj.PSObject.Properties['values']) {
        throw "载荷缺少 values 数组，文件可能损坏：$ExpectedPath"
    }

    return $obj
}

#endregion

#region ── 恢复 ─────────────────────────────────────────────────────────────

function Restore-GenshinCredSnapshot {
    <#
    .SYNOPSIS
        把快照逐值恢复到当前注册表。
    .DESCRIPTION
        安全链：
          1) 游戏/BetterGI 在跑就拒绝（-Force 可强过并警告）；
          2) 校验 format 版本；
          3) DPAPI 解密 + SHA256 完整性校验（不一致拒绝）；
          4) machineName / osUser 不一致给警告（跨机 DPAPI 本就会失败）；
          5) 设备指纹 MIHOYOSDK_DEVICE_FP_* 不一致 → 拒绝（防跨机/防串号），
             除非显式 -AllowDeviceFpChange；
          6) 超过 72 小时给 WARN 但允许（凭证可能已过期，交给上层决定），
             除非 -AllowExpired 抑制警告；
          7) 恢复前自动做 _pre-restore-<时间戳> 全量备份，失败则中止；
             成功后按 -KeepSafetyBackups（默认 10，<=0 不清理）只保留最近 N 份；
          8) 按写入策略分流后逐值 New-ItemProperty -Force 写入，每写一项立即回读校验，
             任何一项不一致即抛错。
        写入策略（默认，只影响「写入侧」，不影响快照捕获）：
          - USD_<uid>_*：只补建「本快照自己的 uid 且当前注册表缺失」的项，
            其余一律跳过并记入 Skipped；加 -IncludeUsd 才整体回写；
          - MIHOYOSDK_DEVICE_FP_*：前置校验已保证一致，内容相同 → 只校验不覆盖，
            记入 Skipped；内容不同 → 无 -AllowDeviceFpChange 时本就抛错。
    .PARAMETER Name
        快照名（去 OutDir 下找）。
    .PARAMETER Path
        快照完整路径（与 -Name 二选一）。
    .PARAMETER Scope
        覆盖快照自带 scope：Identity 只恢复身份值；Full 恢复全部（默认沿用快照 scope）。
    .PARAMETER DryRun
        只打印将写入哪些值、哪些会变化，不写注册表。
    .PARAMETER Force
        强过「游戏在跑」检查（会警告）。
    .PARAMETER SkipSafetyBackup
        跳过恢复前的自动安全备份（不推荐）。
    .PARAMETER AllowDeviceFpChange
        允许设备指纹不一致时继续（仅限确实在做设备迁移时使用）。
    .PARAMETER AllowExpired
        快照超过 72 小时时不打警告（不改变行为，仅静默）。
    .PARAMETER IncludeUsd
        允许回写 USD_<uid>_* 全部 per-UID 数据块（默认关闭）。
        默认行为：只补建「快照自己 uid」且当前注册表缺失的 USD_，
        其余账号的 USD_ 一律跳过 —— 因为 USD_ 是多账号长期并存的数据，
        整体回写会把别人后来更新的版本回退成旧版本（跨账号数据损失）。
    .PARAMETER KeepSafetyBackups
        安全备份保留份数，默认 10。每次成功创建 _pre-restore-* 后，
        按 capturedAtUtc（缺失时退回文件名时间戳）从旧到新排序，只保留最近 N 份。
        N <= 0 表示不清理（保留全部）。
    .PARAMETER OutDir
        快照目录，默认 <工程根>\out\creds。
    .OUTPUTS
        PSCustomObject：Written/Changed/Unchanged/UnchangedNames/Skipped(Name+Reason 数组)/
                        SkippedCount/Candidate/DurationMs/SafetyBackup/PrunedBackups/DryRun
        计数不变量：Candidate = Written + SkippedCount；Written = Changed + Unchanged。
        Skipped 只装「按策略没写」的项（USD_ 默认策略 + 设备指纹一致）；
        内容与当前注册表相同但确实写回过的项记在 Unchanged/UnchangedNames。
    .EXAMPLE
        Restore-GenshinCredSnapshot -Name A_103654271 -DryRun
    .EXAMPLE
        Restore-GenshinCredSnapshot -Name A_103654271
    #>
    [CmdletBinding(DefaultParameterSetName = 'ByName', SupportsShouldProcess)]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory, ParameterSetName = 'ByName', Position = 0)]
        [ValidateNotNullOrEmpty()]
        [string] $Name,

        [Parameter(Mandatory, ParameterSetName = 'ByPath')]
        [ValidateNotNullOrEmpty()]
        [string] $Path,

        [Parameter(HelpMessage = 'Identity 只恢复身份值；Full 恢复全部。默认沿用快照 scope')]
        [ValidateSet('Identity', 'Full')]
        [string] $Scope,

        [switch] $DryRun,

        [switch] $Force,

        [switch] $SkipSafetyBackup,

        [switch] $AllowDeviceFpChange,

        [switch] $AllowExpired,

        [Parameter(HelpMessage = '允许回写全部 USD_<uid>_* 数据块（默认只补建快照自身 uid 且缺失的）')]
        [switch] $IncludeUsd,

        [Parameter(HelpMessage = '安全备份保留份数，默认 10；<=0 表示不清理')]
        [ValidateRange(-2147483648, 2147483647)]
        [int] $KeepSafetyBackups = 10,

        [Parameter(HelpMessage = '快照目录，默认 <工程根>\out\creds')]
        [string] $OutDir = (Get-GenshinDefaultOutDir)
    )

    $stopwatch = [System.Diagnostics.Stopwatch]::StartNew()

    # 1) 进程检查
    Assert-GenshinGameNotRunning -OperationName '恢复凭证快照' -Force:$Force

    # 2) 读信封 + 版本校验（Read-GenshinCredEnvelope 内部校验 format）
    $snapPath = if ($PSCmdlet.ParameterSetName -eq 'ByPath') { $Path } else { Join-Path $OutDir "$Name.lkcred" }
    $cred = Read-GenshinCredEnvelope -Path $snapPath

    $snapshotName = if ($cred.PSObject.Properties['name']) { [string]$cred.name } else { [System.IO.Path]::GetFileNameWithoutExtension($snapPath) }

    # 3) 解密 + 完整性
    $payload = Get-GenshinPayloadObject -Envelope $cred -ExpectedPath $snapPath

    # 4) 用户 / 机器校验（警告不阻断）
    $snapMachine = if ($cred.PSObject.Properties['machineName']) { [string]$cred.machineName } else { '' }
    $snapUser = if ($cred.PSObject.Properties['osUser']) { [string]$cred.osUser } else { '' }
    if ($snapMachine -and $snapMachine -ne $env:COMPUTERNAME) {
        Write-Warning "快照来自另一台机器（快照: '$snapMachine'，本机: '$($env:COMPUTERNAME)'）。DPAPI 通常无法跨机解密；即便能解，设备指纹校验也会拦截。"
    }
    if ($snapUser -and $snapUser -ne $env:USERNAME) {
        Write-Warning "快照来自另一个 Windows 用户（快照: '$snapUser'，当前: '$($env:USERNAME)'）。DPAPI(CurrentUser) 作用域下该快照通常无法解密。"
    }

    # 5) 设备指纹校验（跨机 / 串号关键保护）
    $snapFpHex = if ($payload.PSObject.Properties['deviceFpHex']) { [string]$payload.deviceFpHex } else { $null }
    $liveFp = Get-GenshinDeviceFingerprint
    $liveFpHex = if ($null -ne $liveFp) { ([System.BitConverter]::ToString($liveFp) -replace '-', '').ToLowerInvariant() } else { $null }

    if (-not [string]::IsNullOrWhiteSpace($snapFpHex) -and -not [string]::IsNullOrWhiteSpace($liveFpHex) -and $snapFpHex -ne $liveFpHex) {
        $msg = "设备指纹不匹配：快照='$snapFpHex' 当前='$liveFpHex'。这通常意味着快照来自另一台机器/另一个安装，恢复会造成串号风险。"
        if (-not $AllowDeviceFpChange) {
            throw ($msg + ' 已拒绝恢复。确需覆盖请显式加 -AllowDeviceFpChange。')
        }
        Write-Warning ($msg + ' 因 -AllowDeviceFpChange 已强制继续。')
        Write-GenshinCredLog -Action 'RESTORE-DEVICEFP-OVERRIDE' -Detail "name=$snapshotName snapFp=$snapFpHex liveFp=$liveFpHex"
    }
    elseif ([string]::IsNullOrWhiteSpace($liveFpHex)) {
        Write-Warning '当前注册表没有设备指纹值（MIHOYOSDK_DEVICE_FP_*），无法做跨机校验，请谨慎确认快照来源。'
    }

    # 6) 时效校验（StrictMode 下先确认字段存在，避免抛出难懂的 PropertyNotFound）
    if (-not $cred.PSObject.Properties['capturedAtUtc']) {
        throw "快照缺少 capturedAtUtc 字段，无法判断凭证时效，拒绝恢复：$snapPath"
    }
    $capturedAt = ConvertFrom-GenshinIsoUtc -Text $cred.capturedAtUtc
    $ageHours = ((Get-GenshinUtcNow) - $capturedAt).TotalHours
    if ($ageHours -gt $script:CredExpireHours -and -not $AllowExpired) {
        Write-Warning ("快照已 $([math]::Round($ageHours,1)) 小时（超过 $($script:CredExpireHours) 小时）。" +
            '登录凭证可能已失效，恢复后仍可能需要重新登录；是否继续由上层决定。')
    }

    # 决定这次要写哪些值
    $snapshotScope = if ($cred.PSObject.Properties['scope']) { [string]$cred.scope } else { 'Identity' }
    $effectiveScope = if ($PSBoundParameters.ContainsKey('Scope')) { $Scope } else { $snapshotScope }
    if ([string]::IsNullOrWhiteSpace($effectiveScope)) { $effectiveScope = 'Identity' }

    $toWrite = @(@($payload.values) | Where-Object {
            $n = [string]$_.name
            if ([string]::IsNullOrEmpty($n)) { return $false }
            if ($effectiveScope -eq 'Identity') { return (Test-GenshinIdentityValueName -ValueName $n) }
            return $true
        })

    if ($toWrite.Count -eq 0) {
        throw "快照 '$snapshotName' 在 Scope=$effectiveScope 下没有任何可写入的值。"
    }

    # 当前值索引（用于 DryRun 差异 / USD_ 归属判定 / 设备指纹字节比对）
    $liveMap = @{}
    foreach ($item in (Get-GenshinRegistrySnapshot -Scope 'Full')) { $liveMap[$item.name] = $item }

    # 快照自身 uid（用于 USD_ 归属判定与「补建」场景）
    $snapUid = if ($payload.PSObject.Properties['uid'] -and -not [string]::IsNullOrWhiteSpace([string]$payload.uid)) {
        [string]$payload.uid
    }
    elseif ($cred.PSObject.Properties['uid'] -and -not [string]::IsNullOrWhiteSpace([string]$cred.uid)) {
        [string]$cred.uid
    }
    else { $null }

    # ── 写入决策：分流成「要写」与「跳过」两类 ──────────────────────────────
    #   USD_<uid>_*：per-UID 且多账号长期并存，默认只补建「本快照自己的 uid 且当前缺失」的，
    #               其余账号一律跳过（避免把别人后来更新的版本回退成旧版本）。
    #   设备指纹：前置校验已保证一致，语义上「只校验不覆盖」，内容相同就不写。
    $writePlan = [System.Collections.Generic.List[object]]::new()
    $skipped = [System.Collections.Generic.List[object]]::new()
    # 写入但因内容与当前注册表相同而无实际变化的项（与「策略跳过」分开统计，
    # 保证不变量：Written + Skipped = Candidate，Written = Changed + Unchanged）
    $unchanged = [System.Collections.Generic.List[string]]::new()

    foreach ($item in $toWrite) {
        $n = [string]$item.name
        $b64 = [string]$item.bytes

        # (a) USD_ per-UID 数据块
        $usdUid = Get-GenshinUsdUidFromValueName -ValueName $n
        if ($null -ne $usdUid) {
            if ($IncludeUsd) {
                $writePlan.Add($item)
                continue
            }
            $liveExists = $liveMap.ContainsKey($n)
            if ((-not $liveExists) -and ($null -ne $snapUid) -and ($usdUid -eq $snapUid)) {
                Write-Verbose "USD_ 补建：$n（本快照 uid=$usdUid 的 per-UID 数据块当前缺失，写入）"
                $writePlan.Add($item)
                continue
            }
            $reason = if ($liveExists) {
                "USD_ 属 per-UID 多账号并存数据，默认不回写（当前注册表已有该值；uid=$usdUid，本快照 uid=$snapUid）。确需回写请加 -IncludeUsd"
            }
            else {
                "USD_ 所属 uid=$usdUid 与本快照 uid=$snapUid 不同，非补建场景，默认不回写。确需回写请加 -IncludeUsd"
            }
            $skipped.Add([pscustomobject]@{ Name = $n; Reason = $reason })
            Write-Verbose "跳过 $n：$reason"
            continue
        }

        # (b) 设备指纹：内容一致则只校验、不覆盖
        if (Test-GenshinDeviceFpValueName -ValueName $n) {
            $liveExists = $liveMap.ContainsKey($n)
            if ($liveExists -and ([string]$liveMap[$n].bytes -eq $b64)) {
                $reason = '设备指纹一致，无需写入'
                $skipped.Add([pscustomobject]@{ Name = $n; Reason = $reason })
                Write-Verbose "跳过 $n：$reason"
                continue
            }
        }

        $writePlan.Add($item)
    }

    # 7) 安全备份
    $backupPath = $null
    $prunedBackups = @()
    if (-not $DryRun -and -not $SkipSafetyBackup) {
        $stamp = (Get-GenshinUtcNow).ToString('yyyyMMdd-HHmmss')
        $backupName = "_pre-restore-$stamp"
        try {
            $backup = New-GenshinCredSnapshot -Name $backupName -OutDir $OutDir -Scope 'Full' -Force
            $backupPath = $backup.Path
            Write-Verbose "已创建安全备份：$backupPath"
        }
        catch {
            throw "恢复中止：创建安全备份失败（$($_.Exception.Message)）。如确认可跳过备份请加 -SkipSafetyBackup。"
        }

        # 7b) 按保留份数清理更旧的安全备份
        $prunedBackups = @(Remove-OldGenshinSafetyBackups -OutDir $OutDir -Keep $KeepSafetyBackups)
        if ($prunedBackups.Count -gt 0) {
            Write-Verbose "已清理 $($prunedBackups.Count) 份旧安全备份（保留最近 $KeepSafetyBackups 份）。"
        }
    }
    elseif ($DryRun) {
        Write-Verbose 'DryRun：跳过安全备份（也不会清理旧备份）。'
    }
    else {
        Write-Warning '已按要求跳过恢复前安全备份（-SkipSafetyBackup）。'
    }

    # 8) 写入 + 逐项回读校验
    $written = 0
    $changed = 0
    $planned = $writePlan.Count

    foreach ($item in $writePlan) {
        $vName = [string]$item.name
        $vKindText = [string]$item.kind
        $b64 = [string]$item.bytes
        $bytes = [System.Convert]::FromBase64String($b64)

        $exists = $liveMap.ContainsKey($vName)
        $oldLen = if ($exists) { [int]$liveMap[$vName].byteLength } else { $null }
        $oldB64 = if ($exists) { [string]$liveMap[$vName].bytes } else { $null }
        $isSame = $exists -and ($oldB64 -eq $b64)

        if ($DryRun) {
            $mark = if (-not $exists) { '新增' } elseif ($isSame) { '不变' } else { '更改' }
            Write-Host ("  [{0}] {1}  {2} : {3} -> {4} 字节" -f $mark, $vKindText, $vName,
                $(if ($null -eq $oldLen) { '无' } else { $oldLen }), $bytes.Length)
            if ($isSame) {
                $unchanged.Add($vName)
            }
            else { $changed++ }
            $written++
            continue
        }

        switch ($vKindText) {
            'REG_BINARY' {
                New-ItemProperty -Path $script:GenshinRegRoot -Name $vName -PropertyType Binary -Value $bytes -Force | Out-Null
            }
            'REG_DWORD' {
                if ($bytes.Length -ne 4) { throw "REG_DWORD 值 '$vName' 的快照字节长度为 $($bytes.Length)，预期 4，数据异常，中止恢复。" }
                $intVal = [System.BitConverter]::ToInt32($bytes, 0)
                New-ItemProperty -Path $script:GenshinRegRoot -Name $vName -PropertyType DWord -Value $intVal -Force | Out-Null
            }
            'REG_QWORD' {
                if ($bytes.Length -ne 8) { throw "REG_QWORD 值 '$vName' 的快照字节长度为 $($bytes.Length)，预期 8，数据异常，中止恢复。" }
                $longVal = [System.BitConverter]::ToInt64($bytes, 0)
                New-ItemProperty -Path $script:GenshinRegRoot -Name $vName -PropertyType QWord -Value $longVal -Force | Out-Null
            }
            'REG_SZ' {
                $text = [System.Text.Encoding]::Unicode.GetString($bytes)
                New-ItemProperty -Path $script:GenshinRegRoot -Name $vName -PropertyType String -Value $text -Force | Out-Null
            }
            'REG_EXPAND_SZ' {
                $text = [System.Text.Encoding]::Unicode.GetString($bytes)
                New-ItemProperty -Path $script:GenshinRegRoot -Name $vName -PropertyType ExpandString -Value $text -Force | Out-Null
            }
            default {
                throw "暂不支持写回的值类型 '$vKindText'（值名：$vName）。请勿强行恢复，以免损坏注册表。"
            }
        }

        # 回读校验：字节完全一致
        $key = Get-Item -LiteralPath $script:GenshinRegRoot
        $readBack = $key.GetValue($vName, $null)
        $readBackKind = $key.GetValueKind($vName)

        $readBackBytes = ConvertTo-GenshinValueBytes -Kind $readBackKind -Value $readBack

        $readBackB64 = [System.Convert]::ToBase64String($readBackBytes)
        if ($readBackB64 -ne $b64) {
            throw ("写入后回读校验失败：值 '$vName'（快照 $($bytes.Length) 字节 / 回读 $($readBackBytes.Length) 字节）。" +
                '注册表可能已被其他进程改写，请立即用 _pre-restore 备份检查恢复。')
        }

        $written++
        if (-not $isSame) { $changed++ } else { $unchanged.Add($vName) }
    }

    $stopwatch.Stop()

    # 日志/控制台用的跳过摘要（只列值名，绝不记录内容）
    $skippedNames = (@($skipped) | ForEach-Object { $_.Name }) -join ','

    if ($DryRun) {
        Write-GenshinCredLog -Action 'RESTORE-DRYRUN' -Detail "name=$snapshotName scope=$effectiveScope uid=$snapUid includeUsd=$([bool]$IncludeUsd) candidate=$($toWrite.Count) planned=$written wouldChange=$changed unchanged=$($unchanged.Count) skippedCount=$($skipped.Count) skipped=[$skippedNames] backup=$backupPath"
        Write-Verbose ("DryRun 汇总：候选 $($toWrite.Count) 项 = 计划写入 $written 项（其中会变化 $changed 项 / 内容未变 $($unchanged.Count) 项）+ 按策略跳过 $($skipped.Count) 项（USD_ 与设备指纹）")
    }
    else {
        Write-GenshinCredLog -Action 'RESTORE' -Detail "name=$snapshotName scope=$effectiveScope uid=$snapUid includeUsd=$([bool]$IncludeUsd) candidate=$($toWrite.Count) written=$written changed=$changed unchanged=$($unchanged.Count) skippedCount=$($skipped.Count) skipped=[$skippedNames] prunedBackups=$($prunedBackups.Count) ms=$($stopwatch.ElapsedMilliseconds) backup=$backupPath"
    }

    return [pscustomobject]@{
        Name          = $snapshotName
        Path          = $snapPath
        Scope         = $effectiveScope
        Uid           = $snapUid
        DryRun        = [bool]$DryRun
        IncludeUsd    = [bool]$IncludeUsd
        Candidate     = $toWrite.Count
        Written       = $written
        Changed       = $changed
        Unchanged     = $unchanged.Count
        UnchangedNames = @($unchanged)
        Skipped       = @($skipped)
        SkippedCount  = $skipped.Count
        DurationMs    = $stopwatch.ElapsedMilliseconds
        SafetyBackup  = $backupPath
        PrunedBackups = @($prunedBackups)
        KeepSafetyBackups = $KeepSafetyBackups
        SnapshotAgeHours = [math]::Round($ageHours, 2)
    }
}

#endregion

#region ── 导出 ─────────────────────────────────────────────────────────────

Export-ModuleMember -Function @(
    'New-GenshinCredSnapshot'
    'Restore-GenshinCredSnapshot'
    'Get-GenshinCredSnapshotList'
    'Compare-GenshinCredSnapshot'
    'Get-GenshinRegistrySnapshot'
    'Get-GenshinUsdFingerprint'
    'Test-GenshinGameRunning'
    'Get-GenshinLiveUid'
    'Get-GenshinDeviceFingerprint'
)

#endregion
