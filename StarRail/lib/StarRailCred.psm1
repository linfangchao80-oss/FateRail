#Requires -Version 7.0
<#
.SYNOPSIS
    星穹铁道（国服）多账号凭证快照 / 恢复引擎，用于接管三月七小助手（M7A）的账号切换。
.DESCRIPTION
    把 HKCU:\Software\miHoYo\崩坏：星穹铁道 下的登录凭证与账号身份值做成加密快照
    （.lkcred），并在切号时按「写入白名单」逐值回写注册表。零第三方依赖，新版使用 Dual.Vault，兼容旧版 DPAPI。

    核心业务前提：凭证槽位 MIHOYOSDK_ADL_PROD_CN 只有一个，每次登录都会被当前账号
    覆盖。因此快照必须在「每个账号刚登录完」时各做一次，不能事后补。

    与三月七小助手的关系（重要）：
      小助手自己也会在 <数据目录>\accounts\<uid>\login.reg 存一份「登录快照」。
      本工程对小助手的任何文件（含 userdata\config.yaml、accounts\*\login.reg、logs\）
      一律只读、绝不写入——那些会写小助手文件的函数已在移植时整体删除。
      本模块只负责「捕获 / 恢复 / UID 核对」，切号后的执行交给三月七小助手（C 阶段）。

    写入白名单（硬门槛，主脑逐行审）——恢复只写以下三类，其余一律不写：
      - App_LastUserID_*（REG_DWORD，账号 UID 指针）
      - MIHOYOSDK_ADL*（两个登录凭证槽位：MIHOYOSDK_ADL_PROD_CN_* 与 MIHOYOSDK_ADL_0）
      - User_<本账号uid>_*（仅补建本账号当前缺失项，绝不覆盖、绝不碰别的 UID）
    MIHOYOSDK_DEVICE_FP_* 只校验绝不写入；USD_* 在星铁注册表根下不存在，代码不对其做任何假设。
    每次注册表写入都经 lib\Audit.psm1 的写入白名单校验 + 写入审计（绝不记录凭证明文）。

    安全边界：
      - 新版由独立密码与 TPM 保护，旧版由 DPAPI(CurrentUser) 加密，只有同一 Windows 用户在同一台机器上能解开；
      - 恢复前校验设备指纹 MIHOYOSDK_DEVICE_FP_*，跨机快照一律拒绝；
      - 恢复前自动做 _pre-restore-* 安全备份，失败则中止；
      - User_<uid>_* 是 per-UID 多账号并存数据，写入侧只补建本账号缺失项，绝不整体回写。
.PARAMETER 无
.NOTES
    模块名   : StarRailCred
    格式版本 : StarRailCred/v1
    对应版本 : 三月七小助手 v2026.12.2
#>

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# 引入注册表写入审计模块（唯一注册表写入口 + 写入白名单硬门槛）
# 所有对星铁注册表的写入都必须经 Audit 的 Write-StarRailRegistryValueAudited。
Import-Module (Join-Path $PSScriptRoot 'Audit.psm1')

#region ── 常量 ─────────────────────────────────────────────────────────────

# 工程根（模块位于 <root>\lib\ 下），由模块加载路径推导，避免依赖调用方 cwd
$script:StarRailModuleRoot = Split-Path -Parent $PSScriptRoot

# 星穹铁道国服注册表根
$script:StarRailRegRoot = 'HKCU:\Software\miHoYo\崩坏：星穹铁道'

# 快照信封格式版本
$script:VaultRoot = Split-Path -Parent $script:StarRailModuleRoot
$script:VaultFormat = 'StarRailCred/v2'
function Initialize-GameLibrary {
    if (-not ('Dual.Vault.GameVault' -as [type])) {
        Add-Type -Path (Join-Path $script:VaultRoot 'app\Dual.Vault.dll') -ErrorAction Stop
    }
}
$script:CredFormat = 'StarRailCred/v1'

# 游戏 / 自动化进程名（在跑时注册表可能被游戏回写，必须拒绝操作）。
# 注意：Get-Process -Name 用进程名（不带 .exe），故须覆盖小助手目录里全部相关 exe 的进程名：
#   StarRail.exe → StarRail；m7a.exe → m7a；March7th Assistant.exe → March7th Assistant；
#   March7th Launcher.exe → March7th Launcher；March7th Updater.exe → March7th Updater（外加 March7thAssistant 变体）。
$script:GameProcessNames = @('StarRail', 'm7a', 'March7th Assistant', 'March7th Launcher', 'March7thAssistant', 'March7th Updater')

# 凭证有效期：米哈游登录凭证约 3 天失效
$script:CredExpireHours = 72

# Identity 集合：账号身份与凭证相关（正则前缀，值名后通常带 _h<hash> 后缀）
$script:IdentityPatterns = @(
    '^MIHOYOSDK_ADL_PROD_CN_'                 # 登录凭证主槽位，最关键
    '^MIHOYOSDK_ADL_0$'                       # 另一份凭证
    '^__LastUid___'                           # 当前 UID 指针
    '^USD_\d+_'                               # per-UID 数据块（捕获保留，写入侧只补建）
    '^GENERAL_DATA_V2_LastLoginUser'          # 最后登录用户
    '^App_LastUserID_'                        # 最后用户 ID
    '^App_LastServerName'                     # 最后服务器（prod_gf_cn）
    '^App_LastServers'                        # 服务器列表 JSON
    '^MIHOYOSDK_DEVICE_FP_'                   # 设备指纹（仅校验不覆盖）
    '^MIHOYOSDK_LOGOUT_RECORD'                # 登出记录（影响是否弹登录框）
    '^MIHOYOSDK_USER_AGREEMENT_SHOW_FLAG'     # 用户协议弹窗标记
    '^USER_AGREEMENT_STATE_LAST_TIME'         # 协议状态时间戳
    '^MIHOYO_SDK_BOX_CONFIGS_1_'              # SDK 盒子配置（绑账号）
)

# User_<uid>_* 是 per-UID 多账号长期并存的数据块，与 USD_ 同类，写入侧默认只补建
$script:PerUidUserPattern = '^User_(\d+)_'

# 明确排除在 Identity 之外（设备/界面状态，跨账号恢复有害）
$script:IdentityExcludedNote = @(
    'Screenmanager *', 'Unity *', 'unity.*', 'GraphicsSettings_*',
    'ResourceRevision_*', 'SDK_LANG_*', 'SDK_REGION_*', 'MIHOYOSDK_PROTOCOL_*',
    'MIHOYOSDK_GPU_NAME_*', 'MIHOYOSDK_WEBVIEW_*', 'CnLive_*', 'QR_CODE_*',
    'MIHOYO_SDK_PRELOAD_*', 'MIHOYO_SDK_REPORT_DAYS_KEY', 'MIHOYOSDK_ANNOUNCE_URL_*',
    'MIHOYOSDK_CONFIG_MODEL_NAME*', 'HOYO_*', 'OtherSettings_*'
)

#endregion

#region ── 内部工具函数 ─────────────────────────────────────────────────────

function Get-StarRailDefaultRoot {
    <#
    .SYNOPSIS
        返回 starrail-handoff 工程根目录（模块位于 <root>\lib\ 下）。
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param()

    return $script:StarRailModuleRoot
}

function Get-StarRailDefaultOutDir {
    <#
    .SYNOPSIS
        默认快照目录 <root>\out\srcreds。
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param()

    return (Join-Path (Join-Path (Get-StarRailDefaultRoot) 'out') 'srcreds')
}

function Write-StarRailCredLog {
    <#
    .SYNOPSIS
        追加审计日志到 logs\srcred-YYYYMMDD.log。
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
        $logDir = Join-Path (Get-StarRailDefaultRoot) 'logs'
        if (-not (Test-Path -LiteralPath $logDir)) {
            New-Item -ItemType Directory -Path $logDir -Force | Out-Null
        }
        $stamp = (Get-Date).ToString('yyyyMMdd')
        $logFile = Join-Path $logDir "srcred-$stamp.log"
        $now = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
        $line = "[$now] [$($env:USERNAME)] $Action`t$Detail"
        Add-Content -LiteralPath $logFile -Value $line -Encoding utf8NoBOM
    }
    catch {
        Write-Warning "审计日志写入失败（不影响主流程）：$($_.Exception.Message)"
    }
}

function Get-StarRailUtcNow {
    <#
    .SYNOPSIS
        当前 UTC 时间（统一入口，便于测试替换）。
    #>
    [CmdletBinding()]
    [OutputType([datetime])]
    param()

    return [datetime]::UtcNow
}

function ConvertTo-StarRailIsoUtc {
    <#
    .SYNOPSIS
        把 DateTime 转成带 Z 的 ISO8601 UTC 字符串。
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)][datetime] $Time
    )

    return $Time.ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ss.fffZ', [System.Globalization.CultureInfo]::InvariantCulture)
}

function ConvertFrom-StarRailIsoUtc {
    <#
    .SYNOPSIS
        解析 ISO8601 UTC 字符串为 UTC DateTime。
    .DESCRIPTION
        ConvertFrom-Json 有时会把 ISO 字符串自动转成 DateTime（受区域设置影响、丢掉 Z）。
        因此同时接受 DateTime 与字符串两种输入。
    #>
    [CmdletBinding()]
    [OutputType([datetime])]
    param(
        [Parameter(Mandatory)][AllowNull()][object] $Text
    )

    if ($null -eq $Text) { throw '时间字段为空，无法解析。' }
    if ($Text -is [datetime]) { return $Text.ToUniversalTime() }

    $s = [string]$Text
    if ([string]::IsNullOrWhiteSpace($s)) { throw '时间字段为空，无法解析。' }

    $parsed = [datetime]::MinValue
    $ok = [datetime]::TryParseExact(
        $s,
        [string[]]@('yyyy-MM-ddTHH:mm:ss.fffZ', 'yyyy-MM-ddTHH:mm:ssZ', 'yyyy-MM-ddTHH:mm:ss.FFFFFFFZ'),
        [System.Globalization.CultureInfo]::InvariantCulture,
        [System.Globalization.DateTimeStyles]::AssumeUniversal -bor [System.Globalization.DateTimeStyles]::AdjustToUniversal,
        [ref] $parsed
    )
    if ($ok) { return $parsed }

    $ok2 = [datetime]::TryParse(
        $s,
        [System.Globalization.CultureInfo]::InvariantCulture,
        [System.Globalization.DateTimeStyles]::AssumeUniversal -bor [System.Globalization.DateTimeStyles]::AdjustToUniversal,
        [ref] $parsed
    )
    if ($ok2) { return $parsed }

    throw "无法解析时间字段：'$s'"
}

function Test-StarRailIdentityValueName {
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

function Get-StarRailPerUidFromValueName {
    <#
    .SYNOPSIS
        从 per-UID 值名（USD_<uid>_ 或 User_<uid>_）解析出 uid。
    .DESCRIPTION
        这类数据块是 per-UID 且多账号长期并存的，恢复时必须按 uid 判定归属，
        不能整体回写。不匹配返回 $null。
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)][AllowEmptyString()][string] $ValueName
    )

    if ($ValueName -match '^USD_(\d+)_') { return $Matches[1] }
    if ($ValueName -match $script:PerUidUserPattern) { return $Matches[1] }
    return $null
}

function Test-StarRailDeviceFpValueName {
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

function ConvertTo-StarRailValueBytes {
    <#
    .SYNOPSIS
        把某个注册表值按类型转成「字节精确」的 byte[]。
    .DESCRIPTION
        用 if/else 而非 switch 表达式：PowerShell 的 switch 会吞掉函数/空集合输出的
        空数组（空 byte[] 被当作「无输出」），导致长度信息丢失。
        DWORD 用 int 的 32 位位模式取字节，负数与高位为 1 的值也能字节精确往返。
    #>
    [CmdletBinding()]
    [OutputType([byte[]])]
    param(
        [Parameter(Mandatory)][object] $Kind,
        [Parameter()][AllowNull()][object] $Value
    )

    if (([string]$Kind) -eq 'Binary') {
        if ($null -eq $Value) { return , ([byte[]]@()) }
        $arr = [byte[]]$Value
        if ($arr.Length -eq 0) { return , ([byte[]]@()) }
        return , $arr
    }
    if (([string]$Kind) -eq 'DWord') {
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

function ConvertTo-StarRailFriendlyName {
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
        'Binary' { 'REG_BINARY' }
        'DWord' { 'REG_DWORD' }
        'QWord' { 'REG_QWORD' }
        'String' { 'REG_SZ' }
        'ExpandString' { 'REG_EXPAND_SZ' }
        'MultiString' { 'REG_MULTI_SZ' }
        default { [string]$Kind }
    }
    return $friendly
}

function Get-StarRailSha256Hex {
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

function Test-StarRailGameRunning {
    <#
    .SYNOPSIS
        检查星铁/小助手相关进程是否在运行。
    .OUTPUTS
        PSCustomObject：Running(bool) / Processes(string[])
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter()][string[]] $ProcessNames = $script:GameProcessNames
    )

    $found = [System.Collections.Generic.List[string]]::new()
    foreach ($procName in $ProcessNames) {
        $procs = @(Get-Process -Name $procName -ErrorAction SilentlyContinue)
        foreach ($p in $procs) { $found.Add("$($p.ProcessName)($($p.Id))") }
    }
    return [pscustomobject]@{
        Running   = ($found.Count -gt 0)
        Processes = @($found)
    }
}

function Assert-StarRailGameNotRunning {
    <#
    .SYNOPSIS
        进程检查：游戏或小助手在跑时默认拒绝操作（-Force 可强过并警告）。
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $OperationName,
        [switch] $Force,
        [Parameter()][string[]] $ProcessNames = $script:GameProcessNames
    )

    $state = Test-StarRailGameRunning -ProcessNames $ProcessNames
    if (-not $state.Running) { return }

    $list = ($state.Processes -join '、')
    $msg = "检测到相关进程正在运行：$list。游戏运行时会持续回写注册表，$OperationName 的结果不可靠。"
    if (-not $Force) {
        throw ($msg + ' 请先完全退出游戏与小助手再试；确需继续请加 -Force。')
    }
    Write-Warning ($msg + ' 因 -Force 已强制继续，结果可能被游戏回写覆盖。')
    Write-StarRailCredLog -Action 'FORCE-WHILE-RUNNING' -Detail "op=$OperationName procs=$list"
}

function Get-StarRailGameProcessNames {
    <#
    .SYNOPSIS
        返回进程检查的默认进程名集合（覆盖 StarRail / m7a / March7th* 全部相关进程）。
    .OUTPUTS
        string[]
    #>
    [CmdletBinding()]
    [OutputType([string[]])]
    param()

    return $script:GameProcessNames
}

function Get-StarRailRegistrySnapshot {
    <#
    .SYNOPSIS
        读取星铁注册表全部值，返回规范化值数组。
    .DESCRIPTION
        每项统一为 { name, kind(REG_*), bytes(base64), byteLength }：
          - REG_BINARY 取其原始字节；
          - REG_DWORD 用 [BitConverter]::GetBytes([int]) 取其 32 位位模式，保证字节精确；
          - 其余按兜底处理。
        byte[] 一律转 base64 字符串，避免 PowerShell 默认序列化成巨大数字数组。
    .PARAMETER Scope
        Full = 全部值；Identity = 仅账号身份与凭证相关值。
    .PARAMETER ExcludeNames
        额外排除的值名（用于生成小助手槽位文件时剔除其他账号的 per-UID 数据）。
    .OUTPUTS
        object[]，每项 name/kind/bytes/byteLength
    #>
    [CmdletBinding()]
    [OutputType([object[]])]
    param(
        [Parameter()][ValidateSet('Identity', 'Full')][string] $Scope = 'Identity',
        [Parameter()][AllowEmptyCollection()][string[]] $ExcludeNames = @()
    )

    if (-not (Test-Path -LiteralPath $script:StarRailRegRoot)) {
        throw "找不到星铁注册表根：$($script:StarRailRegRoot)。请确认游戏已安装并至少启动过一次（国服）。"
    }

    $exclude = @{}
    foreach ($n in $ExcludeNames) { if ($n) { $exclude[$n] = $true } }

    $key = Get-Item -LiteralPath $script:StarRailRegRoot
    $items = [System.Collections.Generic.List[object]]::new()

    foreach ($name in $key.GetValueNames()) {
        if ([string]::IsNullOrEmpty($name)) { continue }
        if ($exclude.ContainsKey($name)) { continue }

        if ($Scope -eq 'Identity' -and -not (Test-StarRailIdentityValueName -ValueName $name)) {
            continue
        }

        $kind = $key.GetValueKind($name)
        $raw = $key.GetValue($name, $null)
        $bytes = ConvertTo-StarRailValueBytes -Kind $kind -Value $raw

        $items.Add([pscustomobject]@{
                name       = $name
                kind       = ConvertTo-StarRailFriendlyName -Kind $kind
                bytes      = [System.Convert]::ToBase64String($bytes)
                byteLength = $bytes.Length
            })
    }

    return $items.ToArray()
}

function Get-StarRailDeviceFingerprint {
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

    if (-not (Test-Path -LiteralPath $script:StarRailRegRoot)) { return $null }
    $key = Get-Item -LiteralPath $script:StarRailRegRoot
    $name = $key.GetValueNames() | Where-Object { $_ -match '^MIHOYOSDK_DEVICE_FP_' } | Select-Object -First 1
    if ([string]::IsNullOrEmpty($name)) { return $null }
    $raw = $key.GetValue($name, $null)
    if ($null -eq $raw) { return $null }
    if ($raw -is [byte[]]) { return [byte[]]$raw }
    return [byte[]][System.Text.Encoding]::UTF8.GetBytes([string]$raw)
}

function Get-StarRailLiveUid {
    <#
    .SYNOPSIS
        取当前注册表里的最后登录 UID。
    .DESCRIPTION
        星铁没有 __LastUid___，UID 存在 App_LastUserID_<hash> 里（REG_DWORD）。
        返回十进制字符串；取不到返回 $null。
    .OUTPUTS
        string 或 $null
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param()

    if (-not (Test-Path -LiteralPath $script:StarRailRegRoot)) { return $null }
    $key = Get-Item -LiteralPath $script:StarRailRegRoot
    $name = $key.GetValueNames() | Where-Object { $_ -match '^App_LastUserID_' } | Select-Object -First 1
    if ([string]::IsNullOrEmpty($name)) { return $null }

    # 硬约束（主脑逐行审）：星铁 UID 必须按 App_LastUserID_* 的 REG_DWORD 读取。
    # 值名必须匹配 ^App_LastUserID_，且 GetValueKind() 必须是 DWord，否则抛错中止。
    # 绝不静默回退到任何二进制/字符串读法（严禁照抄原神 __LastUid___ 的二进制读法）。
    if ($name -notmatch '^App_LastUserID_') {
        throw "UID 值名 '$name' 不匹配 ^App_LastUserID_，拒绝读取（硬约束）。"
    }
    $kindText = $key.GetValueKind($name).ToString()
    if ($kindText -ne 'DWord') {
        throw "UID 值 '$name' 的注册表类型是 $kindText，预期 DWord（REG_DWORD）。拒绝以非 DWORD 方式读取 UID（硬约束）。"
    }
    $raw = $key.GetValue($name, $null)
    if ($null -eq $raw) { return $null }
    return ([string][int64]$raw)
}

#endregion

#region ── 快照 ─────────────────────────────────────────────────────────────

function New-StarRailCredSnapshot {
    <#
    .SYNOPSIS
        为当前登录账号创建一份加密凭证快照。
    .DESCRIPTION
        读取注册表 → 按 Scope 过滤 → 序列化成信封 JSON → 用独立凭证库加密载荷
        → 落盘 <OutDir>\<Name>.lkcred（UTF-8 无 BOM）→ 记审计日志。

        业务用法：每个账号刚登录成功后立刻各做一次（凭证槽位只有一个，事后无法补）。
    .PARAMETER Name
        快照名，如 A_100200570。只允许字母数字、下划线、点、短横线。
    .PARAMETER OutDir
        输出目录，默认 <工程根>\out\srcreds。
    .PARAMETER Scope
        Identity（默认，账号身份与凭证）/ Full（全部值）。
    .PARAMETER ExpectedUid
        期望快照所属 UID（来自 App_LastUserID_）；不符时在写盘前拒绝。
    .PARAMETER Force
        同名已存在时覆盖；也用于强过「进程在跑」检查（会警告）。
    .OUTPUTS
        PSCustomObject：Name/Path/Uid/ValueCount/PlaintextSize/EncryptedSize/CapturedAt/Scope
    .EXAMPLE
        New-StarRailCredSnapshot -Name A_165806047 -ExpectedUid 165806047
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory, HelpMessage = '快照名，如 A_100200570')]
        [ValidateNotNullOrEmpty()]
        [ValidatePattern('^[A-Za-z0-9_.\-]+$')]
        [string] $Name,

        [Parameter(HelpMessage = '输出目录，默认 <工程根>\out\srcreds')]
        [string] $OutDir = (Get-StarRailDefaultOutDir),

        [Parameter(HelpMessage = 'Identity=仅账号身份与凭证；Full=全部')]
        [ValidateSet('Identity', 'Full')]
        [string] $Scope = 'Identity',

        [Parameter(HelpMessage = '期望快照所属的 UID；捕获值不符时在覆盖旧快照之前拒绝')]
        [ValidatePattern('^\d+$')]
        [string] $ExpectedUid,

        [switch] $Force
    )

    Assert-StarRailGameNotRunning -OperationName '创建凭证快照' -Force:$Force

    if (-not (Test-Path -LiteralPath $OutDir)) {
        New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
    }

    $target = Join-Path $OutDir "$Name.lkcred"
    if ((Test-Path -LiteralPath $target) -and -not $Force) {
        throw "快照 '$Name' 已存在：$target。如需覆盖请加 -Force。"
    }

    $capturedAt = Get-StarRailUtcNow
    $values = Get-StarRailRegistrySnapshot -Scope $Scope
    if ($values.Count -eq 0) {
        throw "在 $($script:StarRailRegRoot) 下没有读到任何匹配 Scope=$Scope 的值，快照中止。"
    }

    # UID 必须来自刚捕获的同一组值，避免分别读取注册表造成 UID 与凭证不属于同一账号。
    # 星铁的 App_LastUserID_<hash> 是 REG_DWORD（小端 int），不是 ASCII 串。
    $uid = $null
    $uidItem = @($values) | Where-Object { $_.name -match '^App_LastUserID_' } | Select-Object -First 1
    if ($null -ne $uidItem) {
        # 硬约束：UID 值必须是 REG_DWORD 且值名匹配 ^App_LastUserID_；否则抛错中止。
        # 绝不回退到任何二进制/字符串读法（严禁照抄原神 __LastUid___ 的二进制读法）。
        if ([string]$uidItem.name -notmatch '^App_LastUserID_') {
            throw "UID 值名 '$($uidItem.name)' 不匹配 ^App_LastUserID_，拒绝解析（硬约束）。"
        }
        if ([string]$uidItem.kind -ne 'REG_DWORD') {
            throw "UID 值 '$($uidItem.name)' 的捕获类型是 $($uidItem.kind)，预期 REG_DWORD。拒绝以非 DWORD 方式解析 UID（硬约束）。"
        }
        $rawBytes = [System.Convert]::FromBase64String([string]$uidItem.bytes)
        if ($rawBytes.Length -ne 4) {
            throw "UID 值 '$($uidItem.name)' 的字节长度是 $($rawBytes.Length)，预期 4（REG_DWORD）。拒绝解析（硬约束）。"
        }
        $uid = [string][System.BitConverter]::ToUInt32($rawBytes, 0)
    }

    if (-not [string]::IsNullOrWhiteSpace($ExpectedUid) -and $uid -ne $ExpectedUid) {
        Write-StarRailCredLog -Action 'SNAPSHOT-UID-MISMATCH' `
            -Detail "name=$Name expectedUid=$ExpectedUid actualUid=$uid；未写入或覆盖快照"
        throw "快照 UID 校验失败：期望 $ExpectedUid，实际 $uid。已拒绝写入，旧快照保持不变。"
    }

    $deviceFp = Get-StarRailDeviceFingerprint
    $deviceFpHex = if ($null -ne $deviceFp) { ([System.BitConverter]::ToString($deviceFp) -replace '-', '').ToLowerInvariant() } else { $null }

    $payloadObject = [pscustomobject]@{
        uid         = $uid
        deviceFpHex = $deviceFpHex
        valueCount  = $values.Count
        values      = $values
    }
    $payloadJson = $payloadObject | ConvertTo-Json -Depth 8 -Compress
    $plainBytes = [System.Text.Encoding]::UTF8.GetBytes($payloadJson)
    $plainSha256 = Get-StarRailSha256Hex -Bytes $plainBytes

    Initialize-GameLibrary
    $encBytes = [Dual.Vault.GameVault]::Encrypt($script:VaultRoot, 'starrail-cn', [string]$uid, $Scope, $plainBytes)

    $envelope = [pscustomobject]@{
        format             = $script:VaultFormat
        name               = $Name
        game               = 'starrail-cn'
        scope              = $Scope
        capturedAtUtc      = ConvertTo-StarRailIsoUtc -Time $capturedAt
        uid                = $uid
        osUser             = $env:USERNAME
        machineName        = $env:COMPUTERNAME
        valueCount         = $values.Count
        plaintextSha256    = $plainSha256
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

    Write-StarRailCredLog -Action 'SNAPSHOT' -Detail "name=$Name scope=$Scope uid=$uid values=$($values.Count) plain=$($plainBytes.Length)B enc=$($encBytes.Length)B -> $target"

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

function Read-StarRailCredEnvelope {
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

function Get-StarRailCredSnapshotList {
    <#
    .SYNOPSIS
        列出快照目录下所有 .lkcred 的元数据。
    .DESCRIPTION
        只读 JSON 信封头，不解密 payload，因此不会失败于 DPAPI。
        过期判定基于 capturedAtUtc 是否超过 72 小时。
    .PARAMETER OutDir
        快照目录，默认 <工程根>\out\srcreds。
    .OUTPUTS
        PSCustomObject[]：Name/Uid/Scope/ValueCount/CapturedAtUtc/CapturedLocal/AgeHours/IsExpired/Path
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject[]])]
    param(
        [Parameter()][string] $OutDir = (Get-StarRailDefaultOutDir)
    )

    if (-not (Test-Path -LiteralPath $OutDir)) { return @() }

    $now = Get-StarRailUtcNow
    $results = [System.Collections.Generic.List[object]]::new()

    foreach ($file in (Get-ChildItem -LiteralPath $OutDir -Filter '*.lkcred' -File -ErrorAction SilentlyContinue | Sort-Object Name)) {
        try {
            $cred = Read-StarRailCredEnvelope -Path $file.FullName
        }
        catch {
            Write-Warning "跳过无法读取的快照 $($file.Name)：$($_.Exception.Message)"
            continue
        }

        $capturedAt = $null
        $ageHours = $null
        if ($cred.PSObject.Properties['capturedAtUtc']) {
            try {
                $capturedAt = ConvertFrom-StarRailIsoUtc -Text $cred.capturedAtUtc
                $ageHours = [math]::Round(($now - $capturedAt).TotalHours, 2)
            }
            catch { }
        }

        $results.Add([pscustomobject]@{
                Name         = if ($cred.PSObject.Properties['name']) { [string]$cred.name } else { $file.BaseName }
                Uid          = if ($cred.PSObject.Properties['uid']) { [string]$cred.uid } else { $null }
                Scope        = if ($cred.PSObject.Properties['scope']) { [string]$cred.scope } else { $null }
                ValueCount   = if ($cred.PSObject.Properties['valueCount']) { [int]$cred.valueCount } else { $null }
                CapturedAtUtc = $capturedAt
                CapturedLocal = if ($capturedAt) { $capturedAt.ToLocalTime() } else { $null }
                AgeHours     = $ageHours
                IsExpired    = ($null -ne $ageHours -and $ageHours -gt $script:CredExpireHours)
                Path         = $file.FullName
            })
    }

    return $results.ToArray()
}

function Get-StarRailPayloadObject {
    <#
    .SYNOPSIS
        DPAPI 解密载荷并做 SHA256 完整性校验。
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][object] $Envelope,
        [Parameter(Mandatory)][string] $ExpectedPath
    )

    if ($Envelope.format -eq $script:VaultFormat) {
        Initialize-GameLibrary
        if ($Envelope.game -cne 'starrail-cn') { throw '凭证游戏不匹配。' }
        $encBytes = [Convert]::FromBase64String([string]$Envelope.vaultPayload)
        [byte[]]$plainBytes = [Dual.Vault.GameVault]::Decrypt($script:VaultRoot,'starrail-cn',[string]$Envelope.uid,[string]$Envelope.scope,$encBytes)
    } elseif ($Envelope.format -eq $script:CredFormat) {
        if (-not $Envelope.PSObject.Properties['payloadDpapiBase64']) {
            throw "快照缺少 payloadDpapiBase64 字段，文件可能损坏：$ExpectedPath"
        }
        if (-not $Envelope.PSObject.Properties['plaintextSha256']) {
            throw "快照缺少 plaintextSha256 字段，无法做完整性校验：$ExpectedPath"
        }

        $encBytes = [System.Convert]::FromBase64String([string]$Envelope.payloadDpapiBase64)

        try {
            $plainBytes = [System.Security.Cryptography.ProtectedData]::Unprotect(
                $encBytes,
                $null,
                [System.Security.Cryptography.DataProtectionScope]::CurrentUser
            )
        }
        catch {
            throw ("快照解密失败：$ExpectedPath。DPAPI 密文绑定创建它的 Windows 用户与机器，" +
                "换用户或换机器后无法解开。原始错误：$($_.Exception.Message)")
        }

    } else { throw '不支持的快照格式。' }
    $actualSha = Get-StarRailSha256Hex -Bytes $plainBytes
    $expectedSha = ([string]$Envelope.plaintextSha256).ToLowerInvariant()
    if ($actualSha -ne $expectedSha) {
        throw "快照完整性校验失败：$ExpectedPath（期望 $expectedSha，实际 $actualSha）。文件可能已被篡改或损坏，拒绝恢复。"
    }

    $json = [System.Text.Encoding]::UTF8.GetString($plainBytes)
    try {
        return ($json | ConvertFrom-Json -ErrorAction Stop)
    }
    catch {
        throw "快照载荷不是合法 JSON：$ExpectedPath（$($_.Exception.Message)）"
    }
}

function Compare-StarRailCredSnapshot {
    <#
    .SYNOPSIS
        比对快照与当前注册表（只对 Identity 集合，避免画质等噪音刷屏）。
    .OUTPUTS
        PSCustomObject[]：ValueName/SnapshotLength/LiveLength/IsSame/Status
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject[]])]
    param(
        [Parameter(Mandatory, ParameterSetName = 'ByName', Position = 0)]
        [string] $Name,

        [Parameter(Mandatory, ParameterSetName = 'ByPath')]
        [string] $Path,

        [Parameter()][string] $OutDir = (Get-StarRailDefaultOutDir)
    )

    $snapPath = if ($PSCmdlet.ParameterSetName -eq 'ByPath') { $Path } else { Join-Path $OutDir "$Name.lkcred" }
    $cred = Read-StarRailCredEnvelope -Path $snapPath
    $payload = Get-StarRailPayloadObject -Envelope $cred -ExpectedPath $snapPath

    $liveMap = @{}
    foreach ($item in (Get-StarRailRegistrySnapshot -Scope 'Full')) { $liveMap[$item.name] = $item }

    $results = [System.Collections.Generic.List[object]]::new()
    $seen = @{}
    foreach ($item in @($payload.values)) {
        $n = [string]$item.name
        if (-not (Test-StarRailIdentityValueName -ValueName $n)) { continue }
        $seen[$n] = $true
        $snapLen = [int]$item.byteLength
        $snapB64 = [string]$item.bytes
        if ($liveMap.ContainsKey($n)) {
            $liveLen = [int]$liveMap[$n].byteLength
            $isSame = ([string]$liveMap[$n].bytes -eq $snapB64)
            $status = if ($isSame) { '相同' } else { '不同' }
        }
        else {
            $liveLen = $null
            $isSame = $false
            $status = '仅快照有'
        }
        $results.Add([pscustomobject]@{
                ValueName      = $n
                SnapshotLength = $snapLen
                LiveLength     = $liveLen
                IsSame         = $isSame
                Status         = $status
            })
    }

    # 「仅当前有」的 Identity 值
    foreach ($n in $liveMap.Keys) {
        if ($seen.ContainsKey($n)) { continue }
        if (-not (Test-StarRailIdentityValueName -ValueName $n)) { continue }
        $results.Add([pscustomobject]@{
                ValueName      = $n
                SnapshotLength = $null
                LiveLength     = [int]$liveMap[$n].byteLength
                IsSame         = $false
                Status         = '仅当前有'
            })
    }

    return $results.ToArray()
}

#endregion

#region ── 安全备份 ─────────────────────────────────────────────────────────

function Get-StarRailSafetyBackupStamp {
    <#
    .SYNOPSIS
        从 _pre-restore-<yyyyMMdd-HHmmss> 文件名里解析 UTC 时间戳。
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

function Remove-OldStarRailSafetyBackups {
    <#
    .SYNOPSIS
        按保留份数清理 _pre-restore-* 安全备份，只留最近 N 份。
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
                $cred = Read-StarRailCredEnvelope -Path $file.FullName
                if ($cred.PSObject.Properties['capturedAtUtc']) {
                    $sortTime = ConvertFrom-StarRailIsoUtc -Text $cred.capturedAtUtc
                }
            }
            catch { }
            if ($null -eq $sortTime) { $sortTime = Get-StarRailSafetyBackupStamp -FileName $file.BaseName }
            if ($null -eq $sortTime) { $sortTime = $file.LastWriteTimeUtc }
            $entries.Add([pscustomobject]@{ File = $file; SortTime = $sortTime })
        }

        $sorted = @($entries | Sort-Object -Property SortTime, @{ Expression = { $_.File.Name } })
        $excess = $sorted.Count - $Keep
        for ($i = 0; $i -lt $excess; $i++) {
            try {
                Remove-Item -LiteralPath $sorted[$i].File.FullName -Force
                $removed.Add($sorted[$i].File.Name)
            }
            catch {
                Write-Warning "删除旧备份失败：$($sorted[$i].File.Name)（$($_.Exception.Message)）"
            }
        }

        if ($removed.Count -gt 0) {
            Write-StarRailCredLog -Action 'SAFETY-BACKUP-PRUNE' `
                -Detail "keep=$Keep dir=$OutDir removed=$($removed.Count) files=$($removed -join ',')"
        }
    }
    catch {
        Write-Warning "清理安全备份失败（不影响主流程）：$($_.Exception.Message)"
    }

    return $removed.ToArray()
}

#endregion

#region ── 恢复 ─────────────────────────────────────────────────────────────

function Restore-StarRailCredSnapshot {
    <#
    .SYNOPSIS
        把快照逐值恢复到当前注册表。
    .DESCRIPTION
        安全链：
          1) 游戏/小助手在跑就拒绝（-Force 可强过并警告）；
          2) 校验 format 版本；
          3) DPAPI 解密 + SHA256 完整性校验（不一致拒绝）；
          4) machineName / osUser 不一致给警告；
          5) 设备指纹不一致 → 拒绝（防跨机/防串号），除非 -AllowDeviceFpChange；
          6) 超过 72 小时给 WARN 但允许，除非 -AllowExpired；
          7) 恢复前自动做 _pre-restore-<时间戳> 全量备份，失败则中止；
          8) 按写入白名单分流后逐值写入，每写一项立即回读校验，不一致即抛错。
        写入白名单（硬门槛，主脑逐行审）——只写以下三类：
          - App_LastUserID_*：账号 UID 指针（REG_DWORD）；
          - MIHOYOSDK_ADL*：两个登录凭证槽位（MIHOYOSDK_ADL_PROD_CN_* 与 MIHOYOSDK_ADL_0）；
          - User_<本账号uid>_*：仅补建本账号当前缺失项，绝不覆盖已存在、绝不碰别的 UID。
        MIHOYOSDK_DEVICE_FP_* 只校验绝不写入；USD_* 与其它任何值一律不写。
        每次注册表写入都经 lib\Audit.psm1 的写入白名单校验 + 写入审计。
    .PARAMETER TargetUid
        目标账号 UID；与快照 UID 不符时在任何写入之前抛错（硬门槛，保证注册表零改动）。
    .OUTPUTS
        PSCustomObject：Written/Changed/Unchanged/Skipped/WhitelistPlanned/SafetyBackup 等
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

        [Parameter(HelpMessage = '目标账号 UID；与快照 UID 不符时在任何写入前拒绝（硬门槛）')]
        [ValidatePattern('^\d+$')]
        [string] $TargetUid,

        [Parameter(HelpMessage = '安全备份保留份数，默认 10；<=0 表示不清理')]
        [int] $KeepSafetyBackups = 10,

        [Parameter(HelpMessage = '快照目录，默认 <工程根>\out\srcreds')]
        [string] $OutDir = (Get-StarRailDefaultOutDir)
    )

    $stopwatch = [System.Diagnostics.Stopwatch]::StartNew()

    # 1) 进程检查：游戏 / 小助手在跑就拒绝（注册表会被游戏回写，恢复结果不可靠）
    Assert-StarRailGameNotRunning -OperationName '恢复凭证快照' -Force:$Force

    # 2) 读信封 + 版本校验
    $snapPath = if ($PSCmdlet.ParameterSetName -eq 'ByPath') { $Path } else { Join-Path $OutDir "$Name.lkcred" }
    $cred = Read-StarRailCredEnvelope -Path $snapPath

    $snapshotName = if ($cred.PSObject.Properties['name']) { [string]$cred.name } else { [System.IO.Path]::GetFileNameWithoutExtension($snapPath) }

    # 3) 解密 + 完整性
    $payload = Get-StarRailPayloadObject -Envelope $cred -ExpectedPath $snapPath

    # 4) 用户 / 机器校验（警告不阻断）
    $snapMachine = if ($cred.PSObject.Properties['machineName']) { [string]$cred.machineName } else { '' }
    $snapUser = if ($cred.PSObject.Properties['osUser']) { [string]$cred.osUser } else { '' }
    if ($snapMachine -and $snapMachine -ne $env:COMPUTERNAME) {
        Write-Warning "快照来自另一台机器（快照: '$snapMachine'，本机: '$($env:COMPUTERNAME)'）。DPAPI 通常无法跨机解密；即便能解，设备指纹校验也会拦截。"
    }
    if ($snapUser -and $snapUser -ne $env:USERNAME) {
        Write-Warning "快照来自另一个 Windows 用户（快照: '$snapUser'，当前: '$($env:USERNAME)'）。DPAPI(CurrentUser) 作用域下该快照通常无法解密。"
    }

    # 5) 设备指纹校验
    $snapFpHex = if ($payload.PSObject.Properties['deviceFpHex']) { [string]$payload.deviceFpHex } else { $null }
    $liveFp = Get-StarRailDeviceFingerprint
    $liveFpHex = if ($null -ne $liveFp) { ([System.BitConverter]::ToString($liveFp) -replace '-', '').ToLowerInvariant() } else { $null }

    if (-not [string]::IsNullOrWhiteSpace($snapFpHex) -and -not [string]::IsNullOrWhiteSpace($liveFpHex) -and $snapFpHex -ne $liveFpHex) {
        $msg = "设备指纹不匹配：快照='$snapFpHex' 当前='$liveFpHex'。这通常意味着快照来自另一台机器/另一个安装，恢复会造成串号风险。"
        if (-not $AllowDeviceFpChange) {
            throw ($msg + ' 已拒绝恢复。确需覆盖请显式加 -AllowDeviceFpChange。')
        }
        Write-Warning ($msg + ' 因 -AllowDeviceFpChange 已强制继续。')
        Write-StarRailCredLog -Action 'RESTORE-DEVICEFP-OVERRIDE' -Detail "name=$snapshotName snapFp=$snapFpHex liveFp=$liveFpHex"
    }
    elseif ([string]::IsNullOrWhiteSpace($liveFpHex)) {
        Write-Warning '当前注册表没有设备指纹值（MIHOYOSDK_DEVICE_FP_*），无法做跨机校验，请谨慎确认快照来源。'
    }

    # 6) 时效校验
    if (-not $cred.PSObject.Properties['capturedAtUtc']) {
        throw "快照缺少 capturedAtUtc 字段，无法判断凭证时效，拒绝恢复：$snapPath"
    }
    $capturedAt = ConvertFrom-StarRailIsoUtc -Text $cred.capturedAtUtc
    $ageHours = ((Get-StarRailUtcNow) - $capturedAt).TotalHours
    if ($ageHours -gt $script:CredExpireHours -and -not $AllowExpired) {
        Write-Warning ("快照已 $([math]::Round($ageHours,1)) 小时（超过 $($script:CredExpireHours) 小时）。" +
            '登录凭证可能已失效，恢复后仍可能需要重新登录。')
    }

    $snapshotScope = if ($cred.PSObject.Properties['scope']) { [string]$cred.scope } else { 'Identity' }
    $effectiveScope = if ($PSBoundParameters.ContainsKey('Scope')) { $Scope } else { $snapshotScope }
    if ([string]::IsNullOrWhiteSpace($effectiveScope)) { $effectiveScope = 'Identity' }

    $snapUid = if ($payload.PSObject.Properties['uid'] -and -not [string]::IsNullOrWhiteSpace([string]$payload.uid)) {
        [string]$payload.uid
    }
    elseif ($cred.PSObject.Properties['uid'] -and -not [string]::IsNullOrWhiteSpace([string]$cred.uid)) {
        [string]$cred.uid
    }
    else { $null }

    if ([string]::IsNullOrWhiteSpace($snapUid)) {
        throw "快照 '$snapshotName' 缺少 UID，无法确定目标账号，拒绝恢复。"
    }

    # 硬门槛（T3）：目标 UID 必须与快照 UID 一致，否则在任何写入之前拒绝（保证注册表零改动）。
    if (-not [string]::IsNullOrWhiteSpace($TargetUid) -and $TargetUid -ne $snapUid) {
        Write-StarRailCredLog -Action 'RESTORE-UID-MISMATCH' `
            -Detail "name=$snapshotName targetUid=$TargetUid snapUid=$snapUid；未写入任何注册表值"
        throw "目标 UID ($TargetUid) 与快照 UID ($snapUid) 不符。已拒绝恢复，注册表未做任何改动。"
    }
    $ownUid = $snapUid

    $liveMap = @{}
    foreach ($item in (Get-StarRailRegistrySnapshot -Scope 'Full')) { $liveMap[$item.name] = $item }

    # 写入白名单（硬门槛，主脑逐行审）——恢复只允许写入以下三类：
    #   1) App_LastUserID_*        （账号 UID 指针，REG_DWORD）
    #   2) MIHOYOSDK_ADL*          （两个登录凭证槽位：MIHOYOSDK_ADL_PROD_CN_* 与 MIHOYOSDK_ADL_0）
    #   3) User_<本账号uid>_*       （仅补建本账号当前缺失项，绝不覆盖已存在、绝不碰别的 UID）
    # 其余一切（含 MIHOYOSDK_DEVICE_FP_* / USD_* / 别的 UID 的 User_* / 其它身份值）一律不写。
    # MIHOYOSDK_DEVICE_FP_* 只校验（第 5 步已比对），绝不写入。
    $writePlan = [System.Collections.Generic.List[object]]::new()
    $skipped = [System.Collections.Generic.List[object]]::new()
    $unchanged = [System.Collections.Generic.List[string]]::new()

    foreach ($item in @($payload.values)) {
        $n = [string]$item.name
        if ([string]::IsNullOrEmpty($n)) { continue }

        # 设备指纹：只校验、绝不写（硬门槛）
        if (Test-StarRailDeviceFpValueName -ValueName $n) {
            $skipped.Add([pscustomobject]@{ Name = $n; Reason = 'MIHOYOSDK_DEVICE_FP_* 只校验、绝不写入（硬门槛）' })
            continue
        }

        # per-UID 数据块（User_<uid>_ / USD_<uid>_）：只补建本账号 User_ 缺失项，绝不覆盖、绝不碰别人的
        $ownerUid = Get-StarRailPerUidFromValueName -ValueName $n
        if ($null -ne $ownerUid) {
            $liveExists = $liveMap.ContainsKey($n)
            $isOwnUser = ($n -match '^User_') -and ($ownerUid -eq $ownUid)
            if ((-not $liveExists) -and $isOwnUser) {
                Write-Verbose "per-UID 补建：$n（本账号 uid=$ownUid 的 User_ 数据块当前缺失，允许写入）"
                $writePlan.Add($item)
                continue
            }
            $reason = if ($n -match '^USD_') {
                "USD_* 在星铁注册表根下不存在、且不在写入白名单，不写（值名：$n）"
            }
            elseif ($liveExists) {
                "per-UID 数据当前已存在，非补建场景，不写（uid=$ownerUid，本账号 uid=$ownUid）"
            }
            else {
                "per-UID 数据属于 uid=$ownerUid，非本账号（uid=$ownUid）或非 User_ 补建场景，不写"
            }
            $skipped.Add([pscustomobject]@{ Name = $n; Reason = $reason })
            continue
        }

        # 白名单核心：App_LastUserID_* 与 MIHOYOSDK_ADL* 允许写
        if (($n -match '^App_LastUserID_') -or ($n -match '^MIHOYOSDK_ADL')) {
            $writePlan.Add($item)
            continue
        }

        # 其它任何值都不在写入白名单内，一律跳过
        $skipped.Add([pscustomobject]@{ Name = $n; Reason = '不在写入白名单（仅 App_LastUserID_* / MIHOYOSDK_ADL* / 本账号 User_* 补建 可写）' })
    }

    if ($writePlan.Count -eq 0) {
        throw "快照 '$snapshotName' 在写入白名单内没有任何可写入的值，恢复中止。"
    }

    # 7) 安全备份
    $backupPath = $null
    $prunedBackups = @()
    if (-not $DryRun -and -not $SkipSafetyBackup) {
        $stamp = (Get-StarRailUtcNow).ToString('yyyyMMdd-HHmmss')
        $backupName = "_pre-restore-$stamp"
        try {
            $backup = New-StarRailCredSnapshot -Name $backupName -OutDir $OutDir -Scope 'Full' -Force
            $backupPath = $backup.Path
        }
        catch {
            throw "恢复中止：创建安全备份失败（$($_.Exception.Message)）。如确认可跳过备份请加 -SkipSafetyBackup。"
        }
        $prunedBackups = @(Remove-OldStarRailSafetyBackups -OutDir $OutDir -Keep $KeepSafetyBackups)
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
            if ($isSame) { $unchanged.Add($vName) } else { $changed++ }
            $written++
            continue
        }

        # 经审计模块写入（唯一注册表写入口，内含写入白名单硬门槛 + 写入审计）
        $writeResult = Write-StarRailRegistryValueAudited -ValueName $vName -Kind $vKindText -Bytes $bytes -TargetUid $ownUid -Caller "Restore:$snapshotName"

        # 逐项立即回读校验：回读必须与快照字节完全一致
        $readBackBytes = $writeResult.ReadbackBytes
        $readBackB64 = [System.Convert]::ToBase64String($readBackBytes)
        if ($readBackB64 -ne $b64) {
            throw ("写入后回读校验失败：值 '$vName'（快照 $($bytes.Length) 字节 / 回读 $($readBackBytes.Length) 字节）。" +
                '注册表可能已被其他进程改写，请立即用 _pre-restore 备份检查恢复。')
        }

        $written++
        if (-not $isSame) { $changed++ } else { $unchanged.Add($vName) }
    }

    $stopwatch.Stop()

    $skippedNames = (@($skipped) | ForEach-Object { $_.Name }) -join ','

    if ($DryRun) {
        Write-StarRailCredLog -Action 'RESTORE-DRYRUN' -Detail "name=$snapshotName scope=$effectiveScope uid=$snapUid whitelistPlanned=$($writePlan.Count) wouldChange=$changed unchanged=$($unchanged.Count) skippedCount=$($skipped.Count) skipped=[$skippedNames]"
    }
    else {
        Write-StarRailCredLog -Action 'RESTORE' -Detail "name=$snapshotName scope=$effectiveScope uid=$snapUid whitelistWritten=$written changed=$changed unchanged=$($unchanged.Count) skippedCount=$($skipped.Count) skipped=[$skippedNames] prunedBackups=$($prunedBackups.Count) ms=$($stopwatch.ElapsedMilliseconds) backup=$backupPath"
    }

    return [pscustomobject]@{
        Name              = $snapshotName
        Path              = $snapPath
        Scope             = $effectiveScope
        Uid               = $snapUid
        DryRun            = [bool]$DryRun
        Candidate         = @($payload.values).Count
        WhitelistPlanned  = $writePlan.Count
        Written           = $written
        Changed           = $changed
        Unchanged         = $unchanged.Count
        UnchangedNames    = @($unchanged)
        Skipped           = @($skipped)
        SkippedCount      = $skipped.Count
        DurationMs        = $stopwatch.ElapsedMilliseconds
        SafetyBackup      = $backupPath
        PrunedBackups     = @($prunedBackups)
        KeepSafetyBackups = $KeepSafetyBackups
        SnapshotAgeHours  = [math]::Round($ageHours, 2)
    }
}

#endregion

#region ── 快照信息 / 独立回读校验 ──────────────────────────────────────────

function New-StarRailFailureUidReport {
    <#
    .SYNOPSIS
        生成「失败时 App_LastUserID 前后变化」的如实回报行（供切号入口的失败分支使用）。
    .DESCRIPTION
        仅在 UID 真正前后一致时才写「前后一致」；不一致时明确写「注册表已发生改动：X -> Y」
        并附最近的 _pre-restore 备份路径（若拿得到）。绝不无条件断言「注册表未被改动」。
    .OUTPUTS
        string[]（逐行回报文本）
    #>
    [CmdletBinding()]
    [OutputType([string[]])]
    param(
        [Parameter()][AllowNull()][AllowEmptyString()][string] $UidBefore,
        [Parameter()][AllowNull()][AllowEmptyString()][string] $UidNow,
        [Parameter()][AllowNull()][AllowEmptyString()][string] $BackupDir
    )

    $lines = [System.Collections.Generic.List[string]]::new()

    if (-not [string]::IsNullOrWhiteSpace($UidBefore) -and -not [string]::IsNullOrWhiteSpace($UidNow) -and $UidBefore -eq $UidNow) {
        # 仅表示 UID 未变；绝不越界断言「注册表未被改动」（其余值是否写过以审计日志为准）
        $lines.Add("App_LastUserID 前后一致：$UidBefore（仅表示 UID 未变化；本次是否写过其它值以审计日志 logs\regwrite-*.jsonl 为准）")
        return $lines.ToArray()
    }

    if (-not [string]::IsNullOrWhiteSpace($UidBefore) -and -not [string]::IsNullOrWhiteSpace($UidNow)) {
        $lines.Add("App_LastUserID 前后不一致，注册表已发生改动：$UidBefore -> $UidNow")
    }
    else {
        $lines.Add("App_LastUserID 前后变化无法完整比较（before=$UidBefore now=$UidNow）；请以审计日志 logs\regwrite-*.jsonl 为准")
    }

    # 尝试给出最近的 _pre-restore 备份路径
    $bak = $null
    if (-not [string]::IsNullOrWhiteSpace($BackupDir) -and (Test-Path -LiteralPath $BackupDir)) {
        $bak = Get-ChildItem -LiteralPath $BackupDir -Filter '_pre-restore-*.lkcred' -File -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTime -Descending | Select-Object -First 1
    }
    if ($null -ne $bak) {
        $lines.Add("  _pre-restore 备份：$($bak.FullName)（可用于回滚核对）")
    }
    else {
        $lines.Add("  （未找到 _pre-restore 备份；如已写入请用审计日志 logs\regwrite-*.jsonl 核对）")
    }

    return $lines.ToArray()
}

function Get-StarRailSnapshotInfo {
    <#
    .SYNOPSIS
        读取 .lkcred 信封头的安全元数据（不含任何凭证明文 / 密文）。
    .DESCRIPTION
        供切号入口做「目标 UID 与快照 UID 是否一致」的前置校验，避免误用别的账号的快照。
        只返回 Name/Game/Uid/Scope/ValueCount/CapturedAtUtc/Path 等非敏感字段。
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][string] $Path
    )

    $cred = Read-StarRailCredEnvelope -Path $Path
    return [pscustomobject]@{
        Name          = if ($cred.PSObject.Properties['name']) { [string]$cred.name } else { [System.IO.Path]::GetFileNameWithoutExtension($Path) }
        Game          = if ($cred.PSObject.Properties['game']) { [string]$cred.game } else { $null }
        Uid           = if ($cred.PSObject.Properties['uid']) { [string]$cred.uid } else { $null }
        Scope         = if ($cred.PSObject.Properties['scope']) { [string]$cred.scope } else { $null }
        ValueCount    = if ($cred.PSObject.Properties['valueCount']) { [int]$cred.valueCount } else { $null }
        CapturedAtUtc = if ($cred.PSObject.Properties['capturedAtUtc']) {
            try { ConvertTo-StarRailIsoUtc -Time (ConvertFrom-StarRailIsoUtc -Text $cred.capturedAtUtc) } catch { [string]$cred.capturedAtUtc }
        } else { $null }
        Path          = $Path
    }
}

function Test-StarRailRestoreReadback {
    <#
    .SYNOPSIS
        独立回读校验：给定快照与目标 UID，逐项读回注册表并比对「应写入的值」是否一致。
    .DESCRIPTION
        与 Restore-StarRailCredSnapshot 的写入循环解耦，可被审计 / 验收独立触发。
        只读注册表、不写任何值。比对集合 = 写入白名单内、且快照中出现的值
        （App_LastUserID_* / MIHOYOSDK_ADL* / User_<目标uid>_*）。
        对每一项输出快照与当前的长度、sha16、是否一致；不含任何凭证明文。
    #>
    [CmdletBinding()]
    [OutputType([object[]])]
    param(
        [Parameter(Mandatory, ParameterSetName = 'ByName', Position = 0)]
        [ValidateNotNullOrEmpty()][string] $Name,

        [Parameter(Mandatory, ParameterSetName = 'ByPath')]
        [ValidateNotNullOrEmpty()][string] $Path,

        [Parameter(Mandatory)][ValidatePattern('^\d+$')][string] $TargetUid,

        [Parameter()][string] $OutDir = (Get-StarRailDefaultOutDir)
    )

    $snapPath = if ($PSCmdlet.ParameterSetName -eq 'ByPath') { $Path } else { Join-Path $OutDir "$Name.lkcred" }
    $cred = Read-StarRailCredEnvelope -Path $snapPath
    $payload = Get-StarRailPayloadObject -Envelope $cred -ExpectedPath $snapPath

    $liveMap = @{}
    foreach ($item in (Get-StarRailRegistrySnapshot -Scope 'Full')) { $liveMap[$item.name] = $item }

    $results = [System.Collections.Generic.List[object]]::new()
    foreach ($item in @($payload.values)) {
        $n = [string]$item.name
        if ([string]::IsNullOrEmpty($n)) { continue }

        # 只校验写入白名单内、且属于本账号的值
        $ownerUid = Get-StarRailPerUidFromValueName -ValueName $n
        $isWhitelisted = ($n -match '^App_LastUserID_') -or ($n -match '^MIHOYOSDK_ADL')
        $isOwnPerUid = ($null -ne $ownerUid) -and ($ownerUid -eq $TargetUid)
        if (-not ($isWhitelisted -or $isOwnPerUid)) { continue }

        $snapBytes = [System.Convert]::FromBase64String([string]$item.bytes)
        $snapSha16 = (Get-StarRailSha256Hex -Bytes $snapBytes).Substring(0, 16)

        if ($liveMap.ContainsKey($n)) {
            $liveBytes = [System.Convert]::FromBase64String([string]$liveMap[$n].bytes)
            $liveSha16 = (Get-StarRailSha256Hex -Bytes $liveBytes).Substring(0, 16)
            $match = ($snapSha16 -eq $liveSha16) -and ($snapBytes.Length -eq $liveBytes.Length)
            $results.Add([pscustomobject]@{
                    ValueName = $n; Kind = [string]$item.kind; SnapshotLength = $snapBytes.Length; LiveLength = $liveBytes.Length
                    SnapshotSha16 = $snapSha16; LiveSha16 = $liveSha16; Match = $match; Status = $(if ($match) { '回读一致' } else { '回读不一致' })
                })
        }
        else {
            $results.Add([pscustomobject]@{
                    ValueName = $n; Kind = [string]$item.kind; SnapshotLength = $snapBytes.Length; LiveLength = $null
                    SnapshotSha16 = $snapSha16; LiveSha16 = $null; Match = $false; Status = '当前注册表缺失'
                })
        }
    }
    return $results.ToArray()
}

#endregion

#region ── 导出 ─────────────────────────────────────────────────────────────

Export-ModuleMember -Function @(
    'New-StarRailCredSnapshot'
    'Restore-StarRailCredSnapshot'
    'Get-StarRailCredSnapshotList'
    'Compare-StarRailCredSnapshot'
    'Get-StarRailRegistrySnapshot'
    'Test-StarRailGameRunning'
    'Assert-StarRailGameNotRunning'
    'Get-StarRailLiveUid'
    'Get-StarRailDeviceFingerprint'
    'Get-StarRailSnapshotInfo'
    'Test-StarRailRestoreReadback'
    'Get-StarRailGameProcessNames'
    'New-StarRailFailureUidReport'
    'Read-StarRailCredEnvelope'
    'Get-StarRailPayloadObject'
)

#endregion
