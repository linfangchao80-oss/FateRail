#Requires -Version 7.0
<#
.SYNOPSIS
    m7a 交棒引擎（C 阶段）：把「第 2 段（交棒三月七小助手）+ 第 3 段（收尾）」做死做稳。
.DESCRIPTION
    核心是三条护栏（一条都不许省）：
      1) 交棒前**自己校验当前登录 UID == 目标 UID**（读注册表 App_LastUserID_*，REG_DWORD），
         不符立刻中止、**绝不调用 m7a**、绝不让小助手自己切号；
      2) 命令**必须**显式带 `--account <目标UID>`，且**硬拦截 `--account all` 与 `--workflow-name`**
         （前者是轮流会让小助手切号，后者是流程会自己再切一次）；
      3) 退出码 2 且 reason 以 `account_` 开头 → 护栏没挡住、小助手试图切号 →
         **立刻中止、绝不重试、报给用户人工检查**。

    其它硬性行为：
      * 启动前读 `m7a.exe --status` 的 `active_run` / `gui_running`（单实例护栏，**不读陈旧的
        runs_dir\active.json**），有值就拒绝开始；
      * 命令永远带 `--after-finish None`（防用户配置里的关机/睡眠/脚本）与 `--non-interactive`
        （防 pause_after_success 卡住）与 `--json`（末行完整运行记录，用它判结果，不猜日志）；
      * 输出按 UTF8 读取并**实时逐行转发**（stdout 与 stderr 同等对待：进度写在 stderr 也即时可见；
        Write-Host，供 UI 日志面板捕获）；
      * 超时（默认 60 分钟可配）**到点只提示、绝不 kill**；停止只走 `m7a.exe --control current stop`；
      * 交棒区间用 `lib\Audit.psm1` 断言**零注册表写入**；并断言运行日志**没有**「切换账号：」铁证行；
      * 跑完**不**关游戏、**不**立刻切下一个账号（第 3 段收尾只回报结果）；
      * **自动续期**（2026-12-11 设计更正：挂在「切下一个账号」入口，**不在 m7a 收尾捕获**）：
        切号入口按「**先续期、后切号**」执行 —— 先抓**当前账号**的新鲜 `.lkcred`
        （out\srcreds，只读注册表、零写入、带 -ExpectedUid 硬校验，游戏在跑时允许 -Force
        因为紧接着就关游戏），然后关游戏，再走 B1 恢复 → B2 进游戏。
        绝不碰小助手的 login.reg / config.yaml；护栏失败路径（account_* / stale_snapshot /
        切号铁证 / 注册表写入 / 退出码 2+account_* / 3 / 4 / 5 / 6）绝不续期；
        m7a 未完全退出（active_run 非空 或 gui_running=true）绝不续期。
        失败原因**按真实类别分开、每种单独成句**（见 Test-M7ACredRenewalEligibility /
        Invoke-M7ACredRenewal / Get-M7ACredCaptureFailureCategory）。

    退出码 → 中文结论映射见 `Get-M7AExitCodeTable`（含退出码 5 的「免 UAC」可操作提示、
    退出码 3 的「用户本人确认免责声明」提示）。
.NOTES
    模块名 : M7AHandoff   （被 core\Handoff.ps1 / tests 引用）
    只读红线：本模块只调用 m7a 的 --status / --list --json / --help / --control current stop
    与「显式交棒的一次任务运行」；绝不写小助手任何文件（config.yaml 一律只读）、绝不写注册表。
#>

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:M7AModuleRoot = Split-Path -Parent $PSScriptRoot

Import-Module (Join-Path $PSScriptRoot 'PhaseLock.psm1')
Import-Module (Join-Path $PSScriptRoot 'Audit.psm1')
Import-Module (Join-Path $PSScriptRoot 'StarRailCred.psm1')
Import-Module (Join-Path $PSScriptRoot 'AccountRegistry.psm1')

#region ── 内部工具 ─────────────────────────────────────────────────────────

function Get-M7ADefaultExePath {
    <#
    .SYNOPSIS
        全局默认实例绑定的 m7a.exe 路径（清单顶层 m7a.exe 字段）；未设置全局默认时返回空串。
        （旧版硬编码安装路径已废除 —— 一账号一实例，exe 一律来自实例绑定。）
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter()][string] $RegistryPath = ''
    )
    try {
        if ([string]::IsNullOrWhiteSpace($RegistryPath)) { $RegistryPath = Get-StarRailAccountRegistryPath }
        $reg = Read-StarRailAccountRegistry -RegistryPath $RegistryPath
        if ($null -ne $reg.m7a -and -not [string]::IsNullOrWhiteSpace([string]$reg.m7a.exe)) {
            return [string]$reg.m7a.exe
        }
    } catch { }
    return ''
}

function Get-M7AJsonProp {
    <#
    .SYNOPSIS
        StrictMode 安全的 JSON 对象取值：缺字段/值为 null 时返回默认值。
    #>
    [CmdletBinding()]
    param(
        [Parameter()][AllowNull()][object] $Object,
        [Parameter(Mandatory)][string] $Name,
        [Parameter()][AllowNull()][object] $Default = $null
    )
    if ($null -eq $Object) { return $Default }
    $p = $Object.PSObject.Properties[$Name]
    if ($null -eq $p) { return $Default }
    if ($null -eq $p.Value) { return $Default }
    return $p.Value
}

function Invoke-M7ANativeCommand {
    <#
    .SYNOPSIS
        以 UTF8 启动一个原生进程（m7a.exe 或测试替身），实时逐行转发输出。
    .DESCRIPTION
        * stdout/stderr 均按 UTF8 解码（不先设 [Console]::OutputEncoding 也不会乱码）；
        * -OnLine / -OnStdErrLine 逐行回调（只做展示，不做状态修改）；
        * 超时触发停止请求，限时等待后保留未确认标记，不强杀正式助手；
        * **输出管道滞留保护（2026-12-12 修复真实卡死）**：子进程（m7a.exe）启动的孙进程
          （游戏 StarRail.exe 等）会继承 stdout/stderr 管道的写端句柄，子进程退出后管道写端
          并不全部关闭，ReadLineAsync 永远等不到 EOF —— 旧实现只在 EOF 时 break，会永久卡死
          （2026-12-12 21:15 批跑卡死 12 分钟的根因）。现在：进程已退出后连续 -ExitGraceSeconds
          秒没有读到任何新行 → 先用短收尾循环把残留行读干净，再 break 返回（绝不无限等）；
          **绝不抛错、绝不卡住**。
        * **stderr 实时逐行转发（2026-12-13 修复「进度只在结束时才出现」）**：m7a 把运行进度
          （切换到：手机菜单 / 开拓力：32/300 / 已领取邮件奖励 …）写在 **stderr**，旧实现用
          ReadToEndAsync 只在**进程结束后**才 -split 批量回调，整个任务跑完之前日志面板/
          run.log 一片空白、看起来像卡死。现在 stderr 与 stdout **同等对待**：独立 pending
          读取器 $pendingErr（StandardError.ReadLineAsync）在同一主循环里按同一 PollMs 节奏
          一起轮询 —— 读到行立刻追加 $stderrLines 并 -OnStdErrLine 回调、马上发起下一次读取；
          读到 $null（EOF）标记 stderr 结束、不再轮询。退出前再做一次 stderr 收尾：Wait(0)
          把立即可读的行读干净，再在 ExitGraceSeconds 有界预算内等 EOF 判定完整性；
          **绝不** ReadToEndAsync().Result 之类无超时阻塞（stderr 同样可能被孙进程持有写端）。
          超时仍只提示、绝不 kill；finally 仍 WaitForExit() 等自然结束。
    .OUTPUTS
        PSCustomObject：ExitCode/StdOut(List[string])/StdErr/ElapsedSeconds/TimeoutNotified/
        TimeoutElapsedSeconds/ExitReason(EOF|ProcessExitedGrace|Timeout|Error)/GraceWaitedSeconds/
        StdErrIncomplete(bool)。StdErr：stderr 读到 EOF（完整）时为全部行用 "`n" 连接的完整
        文本；没读到 EOF（孙进程持有/超时/读取异常）时为 ''（与旧 ReadToEndAsync 超时行为
        一致，绝不拿半截文本冒充完整 stderr；读到的行已实时回调送达）。
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][string] $Exe,
        [Parameter()][AllowEmptyCollection()][string[]] $PrefixArgs = @(),
        [Parameter(Mandatory)][AllowEmptyCollection()][string[]] $Arguments,
        [Parameter()][scriptblock] $OnLine,
        [Parameter()][scriptblock] $OnStdErrLine,
        [Parameter()][scriptblock] $OnTimeout,
        [Parameter()][double] $TimeoutSeconds = 0,
        [Parameter()][double] $ExitGraceSeconds = 5,
        [Parameter()][int] $PollMs = 200,
        [Parameter()][string] $ProgressDir = '',
        [Parameter()][string] $WatchDir = '',
        [switch] $BoundStopCommand
    )

    if (-not (Test-Path -LiteralPath $Exe)) {
        # 裸命令名（如测试替身 pwsh）走 PATH 解析；仍找不到才报错
        $resolved = Get-Command -Name $Exe -ErrorAction SilentlyContinue
        if ($null -ne $resolved -and $resolved.Source) { $Exe = $resolved.Source }
        else { throw "找不到可执行文件：$Exe" }
    }

    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $Exe
    foreach ($a in (@($PrefixArgs) + @($Arguments))) { [void]$psi.ArgumentList.Add([string]$a) }
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
    $psi.StandardErrorEncoding = [System.Text.Encoding]::UTF8
    $psi.CreateNoWindow = $true

    if($ProgressDir){
        if(!$WatchDir){$WatchDir=$ProgressDir}
        $marker=Join-Path $WatchDir 'cruise-unconfirmed.stop'
        if(Test-Path -LiteralPath $marker){
            . (Join-Path $PSScriptRoot '../../lib/LoginGuard.ps1')
            Assert-CruiseAssistantStopped $WatchDir
        }
    }
    $proc = [System.Diagnostics.Process]::Start($psi)
    if($ProgressDir){try { if($env:CRUISE_OWNER_DIR -and $proc.Path -eq $Exe){
        [IO.File]::WriteAllLines((Join-Path $env:CRUISE_OWNER_DIR "$($proc.Id).owner"),[string[]]@($proc.Id,$proc.StartTime.ToUniversalTime().Ticks,$proc.Path))
    } }catch{ Write-Warning '无法确认助手进程归属' }}
    $stdout = [System.Collections.Generic.List[string]]::new()
    $stderrLines = [System.Collections.Generic.List[string]]::new()   # stderr 实时逐行暂存（2026-12-13）
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $timeoutNotified = $false
    $timeoutElapsed = 0.0
    $exitReason = 'Error'          # 退出读取循环的原因：EOF / ProcessExitedGrace / Timeout / Error
    $exitObservedAt = $null        # 「首次观察到 $proc.HasExited」的秒表读数；读到新行会重新计时
    $graceWaited = 0.0             # 观察到进程退出后、放弃等输出管道之前共等了多少秒

    try {
        $pending = $proc.StandardOutput.ReadLineAsync()
        # stderr 与 stdout 同等对待（2026-12-13 实时化修复）：独立 pending 读取器 $pendingErr，
        # 在同一主循环里按同一 PollMs 节奏一起轮询、逐行实时回调（绝不 ReadToEndAsync 批量等）。
        $pendingErr = $proc.StandardError.ReadLineAsync()
        $stderrDone = $false       # stderr 已读到 EOF 或读取异常 → 不再轮询它
        $progressOffset=0L
        $progressFile=''
        $nextCheck = 5
        $runStart = [datetime]::UtcNow.AddSeconds(-1)
        $recentSteps=[Collections.Generic.HashSet[string]]::new()
    $lastAdvance=0
    $idleSent=$false
    $stopDeadline=[double]::PositiveInfinity
    $battle=$false
    $wins=0
    if($ProgressDir -and $env:CRUISE_QUEUE_WATCH){
        . (Join-Path $PSScriptRoot '../../lib/LoginGuard.ps1')
    }
    $idleMinutes=10
    if($ProgressDir){
        $config=Join-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) 'automation.json'
        if(Test-Path -LiteralPath $config){
            try {
                $settings=[IO.File]::ReadAllText($config)|ConvertFrom-Json -AsHashtable
                $limit=[int]$settings['RailIdle']
                if($limit -ge 1 -and $limit -le 360){$idleMinutes=$limit}
            } catch { Write-Warning '静默时限读取异常，采用 10 分钟' }
        }
    }
        $sequence = 0
        $stderrEof = $false        # stderr 是否真正读到 EOF（$null）
        while ($true) {
            # Only emit a counter, never the raw assistant log.
            if ($ProgressDir -and $sw.Elapsed.TotalSeconds -ge $nextCheck) {
                $nextCheck = $sw.Elapsed.TotalSeconds + 5
                try {
                    $recent = Get-ChildItem -LiteralPath $ProgressDir -Filter '*.log' -File -ErrorAction Stop |
                        Where-Object CreationTimeUtc -ge $runStart | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
                    if ($recent) {
                        if($recent.FullName -cne $progressFile -or $recent.Length -lt $progressOffset){$progressOffset=0L;$progressFile=$recent.FullName}
                        $stream=[IO.File]::Open($progressFile,'Open','Read','ReadWrite, Delete')
                        try {
                            $stream.Position=$progressOffset
                            $buffer=[byte[]]::new(65536)
                            $read=$stream.Read($buffer,0,$buffer.Length)
                            $end=[Array]::LastIndexOf($buffer,[byte]10)+1
                            if(!$end -and $read -eq $buffer.Length){$progressOffset+=$read}
                            $progressOffset+=$end
                            $lines=[Text.Encoding]::UTF8.GetString($buffer,0,$end) -split "\n"
                        } finally {$stream.Dispose()}
                        foreach($lineText in $lines){
                            if($lineText -match '重试|失败|错误|异常|等待|超时|retry|error|heartbeat' -or $lineText -notmatch '(开始执行|任务完成|开始任务|完成任务|进入副本|战斗结束|领取奖励|切换队伍|任务开始|开始战斗|完成战斗|执行任务).{0,80}'){continue}
                            $signal=($Matches[0] -replace '(?:耗时|用时|剩余|elapsed|距离|坐标|进度[:：]|\d{1,2}:\d\d:\d\d|\d+(?:\.\d+)?%).*','').Trim()
                    $newWin=$false
                    if($signal){
                        $signal=($signal -replace '第\s*\d+\s*(轮|次|回合)|(?:尝试|计数|序号|retry)\s*[:：#]?\s*\d+','').Trim()
                        if($signal -match '^开始战斗'){$battle=$true}
                        if($battle -and $signal -match '^(完成战斗|战斗结束)'){$battle=$false;$wins++;$newWin=$wins -le 30}
                    }
                    if ($signal -and ($newWin -or ($recentSteps.Count -lt 8192 -and $recentSteps.Add($signal)))) {
                        $lastAdvance=$sw.Elapsed.TotalSeconds
                        $sequence++
                            Write-Host "[任务进展] $sequence"
                        }
                        }
                    }
                } catch { } # Observation must not interrupt stdout/stderr.
            }
            if ($ProgressDir -and $env:CRUISE_QUEUE_WATCH -and !(Test-CruiseHost $env:CRUISE_QUEUE_WATCH)){
                Write-Warning '队列宿主已退出，助手接管静默保护，禁止切号'
                $env:CRUISE_QUEUE_WATCH=$null
            }
            # The worker remains a fallback even when a hung host still owns its PID.
            $hostGrace=if($env:CRUISE_QUEUE_WATCH){30}else{0}
            if($idleSent -and !$proc.HasExited -and $sw.Elapsed.TotalSeconds -ge $stopDeadline){throw '助手未按时退出，禁止切号'}
            if ($ProgressDir -and !$idleSent -and !$proc.HasExited -and
                (($sw.Elapsed.TotalSeconds-$lastAdvance) -ge (($idleMinutes*60)+$hostGrace) -or
                ($TimeoutSeconds -gt 0 -and $sw.Elapsed.TotalSeconds -ge $TimeoutSeconds))){
                $stopDeadline=$sw.Elapsed.TotalSeconds+45
                $idleSent=$true
                Write-Host '[静默停止] 长时间无可识别进展，请检查登录状态、游戏画面或助手'
                try {
                    $null=Invoke-M7ANativeCommand -Exe $Exe -PrefixArgs $PrefixArgs -Arguments @('--control','current','stop') -BoundStopCommand -TimeoutSeconds 20
                } catch { Write-Warning '未确认停止，保留现场' }
            }
            $gotLine = $false
            try {
                if ($pending.Wait($PollMs)) { $gotLine = $true }
            } catch {
                $exitReason = 'Error'
                break   # 读流异常（进程崩溃等）→ 退出循环收尾
            }
            if ($gotLine) {
                $line = $pending.Result
                if ($null -eq $line) {
                    if($ProgressDir -and !$proc.HasExited){Start-Sleep -Milliseconds $PollMs}
                    else { $exitReason = 'EOF'; break }
                } else {
                $stdout.Add($line)
                if ($null -ne $OnLine) { & $OnLine $line }
                $pending = $proc.StandardOutput.ReadLineAsync()
                }
            }
            # ── stderr 实时逐行（2026-12-13）：读到行立刻回调并马上发起下一次 ReadLineAsync() ──
            if (-not $stderrDone) {
                $gotErr = $false
                try {
                    if ($pendingErr.Wait($PollMs)) { $gotErr = $true }
                } catch {
                    $stderrDone = $true   # stderr 读流异常：不再轮询（没读到 EOF → StdErrIncomplete=true）
                }
                if ($gotErr) {
                    $eline = $pendingErr.Result
                    if ($null -eq $eline) {
                        $stderrEof = $true
                        $stderrDone = $true   # EOF：stderr 已结束，不再轮询
                    } else {
                        $stderrLines.Add($eline)
                        if ($null -ne $OnStdErrLine) { & $OnStdErrLine $eline }
                        $pendingErr = $proc.StandardError.ReadLineAsync()
                    }
                }
            }
            # ── 管道滞留保护：进程已退出后连续 ExitGraceSeconds 秒无新行 → 收尾退出 ──
            # （孙进程持有管道写端时永远等不到 EOF；这里的退出原因单独记账，绝不与 EOF 混淆）
            if ($proc.HasExited) {
                if ($null -eq $exitObservedAt) {
                    $exitObservedAt = $sw.Elapsed.TotalSeconds   # 记录「首次观察到已退出」的时刻
                } elseif (($sw.Elapsed.TotalSeconds - $exitObservedAt) -ge $ExitGraceSeconds) {
                    # 收尾：不丢输出 —— ReadLineAsync 还能立即完成（Wait(0) 为真）就把残留行读干净，
                    # 收尾循环最多再花 ExitGraceSeconds 秒；读不到立即可读的行就马上退出。
                    $drainSw = [System.Diagnostics.Stopwatch]::StartNew()
                    while ($true) {
                        $gotNow = $false
                        try {
                            if ($pending.Wait(0)) { $gotNow = $true }
                        } catch { break }
                        if (-not $gotNow) { break }
                        $line2 = $pending.Result
                        if ($null -eq $line2) { break }
                        $stdout.Add($line2)
                        if ($null -ne $OnLine) { & $OnLine $line2 }
                        $pending = $proc.StandardOutput.ReadLineAsync()
                        if ($drainSw.Elapsed.TotalSeconds -ge $ExitGraceSeconds) { break }
                    }
                    # 进程已退出但输出管道没关（被孙进程占用）；若早已超时提示过，如实记 Timeout
                    $exitReason = if ($timeoutNotified) { 'Timeout' } else { 'ProcessExitedGrace' }
                    break
                }
            }
            # 正式任务只请求停止，控制客户端单独限时。
            if (-not $timeoutNotified -and $TimeoutSeconds -gt 0 -and $sw.Elapsed.TotalSeconds -gt $TimeoutSeconds) {
                if ($BoundStopCommand) {
                    # Only the control client is ours. Never terminate the assistant from here.
                    if (!$proc.HasExited) { $proc.Kill($false) }
                    throw '停止客户端超时，请检查小助手状态'
                }
                if(!$ProgressDir){throw '助手查询超过时限'}
                $timeoutNotified = $true
                $timeoutElapsed = $sw.Elapsed.TotalSeconds
                if ($null -ne $OnTimeout) { & $OnTimeout $timeoutElapsed }
            }
        }
    } finally {
        # stdout 提前结束也必须限制控制客户端的等待时间。正式助手沿用自然退出。
        if ($BoundStopCommand) {
            $left = [Math]::Max(0,[int](($TimeoutSeconds - $sw.Elapsed.TotalSeconds)*1000))
            if (!$proc.WaitForExit($left)) {
                $proc.Kill($false)
                throw '停止客户端未按时退出'
            }
        } elseif(!$proc.HasExited -and !$proc.WaitForExit(1500)){
            if($ProgressDir){
                $residual=Join-Path $WatchDir 'cruise-unconfirmed.stop'
                [IO.File]::WriteAllText($residual,"$($proc.Id):$($proc.StartTime.ToUniversalTime().Ticks)")
            }
            throw '未确认助手退出，保留现场并停止批次'
        }
    }
    if ($null -ne $exitObservedAt) {
        $graceWaited = [math]::Round($sw.Elapsed.TotalSeconds - $exitObservedAt, 2)
    }
    $sw.Stop()

    # ── stderr 收尾（2026-12-13）：退出前先把立即可读的行读干净（Wait(0)），再有界判定是否 EOF。
    # 绝不 ReadToEndAsync().Result 之类无超时阻塞 —— stderr 同样可能被孙进程（游戏）持有写端。
    # 注意：实时回调已在上面的主循环/本收尾循环里逐行做过，这里**绝不**再批量回调（防重复打印）。
    $errDrainSw = [System.Diagnostics.Stopwatch]::StartNew()
    while (-not $stderrDone -and $errDrainSw.Elapsed.TotalSeconds -lt $ExitGraceSeconds) {
        $gotErrNow = $false
        try {
            if ($pendingErr.Wait(0)) { $gotErrNow = $true }
        } catch {
            $stderrDone = $true
        }
        if (-not $gotErrNow) {
            # 立即可读的行已读干净。进程已退出（finally 已 WaitForExit），迟迟等不到 EOF 只可能是
            # 孙进程还持有 stderr 管道写端 —— 给与旧 ReadToEndAsync 同等的有界预算（ExitGraceSeconds），
            # 期间读到新行/EOF 就处理；到预算还没 EOF 就如实标 StdErrIncomplete，绝不无限等。
            if ($errDrainSw.Elapsed.TotalSeconds -ge $ExitGraceSeconds) { break }
            try {
                if (-not $pendingErr.Wait(200)) { continue }
            } catch {
                $stderrDone = $true
                break
            }
            $gotErrNow = $true
        }
        if ($gotErrNow) {
            $eline2 = $pendingErr.Result
            if ($null -eq $eline2) {
                $stderrEof = $true
                $stderrDone = $true
                break   # EOF
            }
            $stderrLines.Add($eline2)
            if ($null -ne $OnStdErrLine) { & $OnStdErrLine $eline2 }
            $pendingErr = $proc.StandardError.ReadLineAsync()
        }
    }
    $stderrIncomplete = -not $stderrEof
    # StdErr 字段与旧实现严格保持兼容（已 grep 确认调用方/测试对内容的依赖）：
    #   * 读到 EOF（stderr 完整）→ 全部行用 "`n" 连接的完整文本（旧实现是 ReadToEndAsync 原文，
    #     仅行尾处理不同：旧文 \r\n 带末尾换行、现为 \n 连接且无末尾换行；调用方只把它展示在
    #     错误信息里（--status/--list 失败抛错文案），无一依赖具体行尾）；
    #   * 没读到 EOF（孙进程持有管道/超时/读取异常）→ ''（旧 ReadToEndAsync 超时同样返回空串，
    #     绝不拿半截文本冒充完整 stderr；读到的行都已 -OnStdErrLine 实时逐行回调送达）。
    #     tests\T34 阶段 5 既有断言依赖「不完整 → StdErr=''」，必须保持兼容。
    $stderrText = ''
    if ($stderrEof) { $stderrText = ($stderrLines -join "`n") }

    return [pscustomobject]@{
        ExitCode              = $proc.ExitCode
        StdOut                = $stdout
        StdErr                = $stderrText
        ElapsedSeconds        = [math]::Round($sw.Elapsed.TotalSeconds, 2)
        TimeoutNotified       = ($timeoutNotified -or $idleSent)
        TimeoutElapsedSeconds = [math]::Round($timeoutElapsed, 2)
        ExitReason            = $exitReason
        GraceWaitedSeconds    = $graceWaited
        StdErrIncomplete      = $stderrIncomplete
    }
}

function ConvertFrom-M7AJsonLines {
    <#
    .SYNOPSIS
        把多行输出拼起来解析成 JSON（兼容 --status 的整段美化 JSON 与 --list --json 的单行 JSON）。
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][AllowEmptyCollection()][object] $Lines
    )
    $text = (@($Lines) -join "`n")
    if ([string]::IsNullOrWhiteSpace($text)) { throw 'm7a 输出为空，无法解析 JSON。' }
    return ($text | ConvertFrom-Json)
}

#endregion

#region ── 实例解析（一账号一实例）──────────────────────────────────────────

function Resolve-M7AInvocation {
    <#
    .SYNOPSIS
        解析一次 m7a 调用用的 exe 与前置参数（内部函数，名字可微调）：
          exe：-M7AExe 非空则用它（测试替身用），否则用 Binding.exe；两者都没有则抛出
          可操作的中文错误；
          前置参数：M7APrefixArgs + （Binding.dataDir 非空时 @('--data-dir', <dataDir>)）——
          **--data-dir 必须透传给所有子命令**（--status / --list --json / 任务运行 / --control）。
    .OUTPUTS
        PSCustomObject：Exe/PrefixArgs/DisplayName/InstallDir/DataDir/ViaGlobalDefault
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter()][AllowNull()][object] $Binding,
        [Parameter()][AllowEmptyString()][string] $M7AExe = '',
        [Parameter()][AllowEmptyCollection()][string[]] $M7APrefixArgs = @(),
        [Parameter()][AllowEmptyString()][string] $OwnerText = '当前账号'
    )

    $exe = ''
    if (-not [string]::IsNullOrWhiteSpace($M7AExe)) { $exe = $M7AExe }
    elseif ($null -ne $Binding) { $exe = [string](Get-M7AJsonProp $Binding 'exe' '') }
    if ([string]::IsNullOrWhiteSpace($exe)) {
        throw "未指定小助手实例：$OwnerText 没有绑定实例，也没有设置全局默认实例。请在账号清单里绑定，或用 Manage-Accounts.ps1 -Action BindInstance 绑定。"
    }

    $dataDir = ''; $displayName = ''; $installDir = ''; $viaDefault = $false
    if ($null -ne $Binding) {
        $dataDir = [string](Get-M7AJsonProp $Binding 'dataDir' '')
        $displayName = [string](Get-M7AJsonProp $Binding 'displayName' '')
        $installDir = [string](Get-M7AJsonProp $Binding 'installDir' '')
        $viaDefault = [bool](Get-M7AJsonProp $Binding 'ViaGlobalDefault' $false)
    }

    $prefix = [System.Collections.Generic.List[string]]::new()
    foreach ($a in @($M7APrefixArgs)) { $prefix.Add([string]$a) }
    if (-not [string]::IsNullOrWhiteSpace($dataDir)) {
        $prefix.Add('--data-dir')
        $prefix.Add($dataDir)
    }

    return [pscustomobject]@{
        Exe              = $exe
        PrefixArgs       = @($prefix.ToArray())
        DisplayName      = $displayName
        InstallDir       = $installDir
        DataDir          = $dataDir
        ViaGlobalDefault = $viaDefault
    }
}

function Resolve-M7AAccountBinding {
    <#
    .SYNOPSIS
        （只读）解析某账号的小助手实例：读清单 → 该账号自己的 m7a 优先，没有则全局默认兜底
        （ViaGlobalDefault=$true）→ 单条校验（路径存在等）。任何一步失败都抛出可操作的中文提示
        （含哪个账号（UID+名称）、期望的目录/exe、实际缺什么）。
        若该账号解析到的实例与清单里别的账号解析到的实例相同（无论显式绑定还是全局默认兜底），
        一并拒绝并说明「同一实例不能绑两个账号，请为每个账号单独绑定」。
    .OUTPUTS
        PSCustomObject：exe/installDir/dataDir/displayName + ViaGlobalDefault/OwnerUid/OwnerName
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][ValidatePattern('^\d+$')][string] $TargetUid,
        [Parameter()][string] $RegistryPath = ''
    )
    if ([string]::IsNullOrWhiteSpace($RegistryPath)) { $RegistryPath = Get-StarRailAccountRegistryPath }

    $registry = Read-StarRailAccountRegistry -RegistryPath $RegistryPath
    $entry = $null
    foreach ($e in @($registry.accounts)) { if ($e.uid -eq $TargetUid) { $entry = $e; break } }
    if ($null -eq $entry) {
        throw "账号 $TargetUid 不在账号清单里（清单：$RegistryPath），无法确定小助手实例。请先登记该账号，再用 Manage-Accounts.ps1 -Action BindInstance 绑定实例。"
    }
    $owner = "账号 $TargetUid（$($entry.name)）"

    $own = $null
    if ($entry.PSObject.Properties['m7a']) { $own = $entry.m7a }
    $default = $registry.m7a
    $viaDefault = $false
    if ($null -ne $own) {
        $binding = $own
    } elseif ($null -ne $default) {
        $binding = $default
        $viaDefault = $true
    } else {
        throw "未指定小助手实例：$owner 没有绑定实例，也没有设置全局默认实例。请在账号清单里绑定，或用 Manage-Accounts.ps1 -Action BindInstance 绑定。"
    }

    # 同一实例不许两个账号解析到（无论显式绑定还是全局默认兜底）
    $key = Get-M7AInstanceKey -Binding $binding
    foreach ($e in @($registry.accounts)) {
        if ($e.uid -eq $TargetUid) { continue }
        $eff = $null
        if ($e.PSObject.Properties['m7a'] -and $null -ne $e.m7a) { $eff = $e.m7a }
        elseif ($null -ne $default) { $eff = $default }
        if ($null -eq $eff) { continue }
        if ((Get-M7AInstanceKey -Binding $eff) -eq $key) {
            throw "同一实例不能绑两个账号，请为每个账号单独绑定：$owner 与 账号 $($e.uid)（$($e.name)）解析到同一小助手实例（$($binding.exe)）。"
        }
    }

    $check = Test-StarRailM7ABinding -Binding $binding -Owner $owner
    if (-not $check.Ok) {
        throw (@($check.Issues) -join ' ')
    }

    return [pscustomobject]@{
        exe              = [string]$binding.exe
        installDir       = [string]$binding.installDir
        dataDir          = [string]$binding.dataDir
        displayName      = [string]$binding.displayName
        ViaGlobalDefault = $viaDefault
        OwnerUid         = $TargetUid
        OwnerName        = [string]$entry.name
    }
}

function Resolve-M7ADefaultBinding {
    <#
    .SYNOPSIS
        （只读）解析全局默认小助手实例（未指定 -TargetUid 时用）；没有设置或校验不过都抛
        可操作中文错误。
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter()][string] $RegistryPath = ''
    )
    if ([string]::IsNullOrWhiteSpace($RegistryPath)) { $RegistryPath = Get-StarRailAccountRegistryPath }
    $registry = Read-StarRailAccountRegistry -RegistryPath $RegistryPath
    $default = $registry.m7a
    if ($null -eq $default) {
        throw "没有设置全局默认小助手实例。请用 Manage-Accounts.ps1 -Action SetDefaultInstance 设置，或改用 -TargetUid 指定账号（一账号一实例，推荐逐账号绑定）。"
    }
    $check = Test-StarRailM7ABinding -Binding $default -Owner '全局默认'
    if (-not $check.Ok) { throw (@($check.Issues) -join ' ') }
    return [pscustomobject]@{
        exe              = [string]$default.exe
        installDir       = [string]$default.installDir
        dataDir          = [string]$default.dataDir
        displayName      = [string]$default.displayName
        ViaGlobalDefault = $true
        OwnerUid         = ''
        OwnerName        = '全局默认'
    }
}

function Get-M7ABoundInstanceStatus {
    <#
    .SYNOPSIS
        （只读）对清单里所有**不同的**小助手实例（各账号绑定 + 全局默认，按实例键去重）
        各跑一次 `--status`（只读子命令；失败的实例不抛出，把错误写进结果）。
    .OUTPUTS
        PSCustomObject：default（全局默认实例的状态行或 $null）/ instances（每实例一条：
        Key/DisplayName/Exe/InstallDir/DataDir/Uids/StatusOk/ReportedInstallDir/
        FirstRunCompleted/GuiRunning/ActiveRun/Version/Error）
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter()][string] $RegistryPath = '',
        [Parameter()][AllowEmptyString()][string] $M7AExe = '',
        [Parameter()][AllowEmptyCollection()][string[]] $M7APrefixArgs = @()
    )
    if ([string]::IsNullOrWhiteSpace($RegistryPath)) { $RegistryPath = Get-StarRailAccountRegistryPath }
    $registry = Read-StarRailAccountRegistry -RegistryPath $RegistryPath
    $default = $registry.m7a

    $map = [ordered]@{}   # instanceKey → @{ Binding; Uids }
    foreach ($e in @($registry.accounts)) {
        $eff = $null
        if ($e.PSObject.Properties['m7a'] -and $null -ne $e.m7a) { $eff = $e.m7a }
        elseif ($null -ne $default) { $eff = $default }
        if ($null -eq $eff) { continue }
        $key = Get-M7AInstanceKey -Binding $eff
        if (-not $map.Contains($key)) {
            $map[$key] = @{ Binding = $eff; Uids = [System.Collections.Generic.List[string]]::new() }
        }
        $map[$key].Uids.Add("$($e.uid)")
    }
    if ($null -ne $default) {
        $key = Get-M7AInstanceKey -Binding $default
        if (-not $map.Contains($key)) {
            $map[$key] = @{ Binding = $default; Uids = [System.Collections.Generic.List[string]]::new() }
        }
    }

    $rows = [System.Collections.Generic.List[object]]::new()
    $defaultRow = $null
    $defaultKey = if ($null -ne $default) { Get-M7AInstanceKey -Binding $default } else { '' }
    foreach ($key in @($map.Keys)) {
        $item = $map[$key]
        $b = $item.Binding
        $row = [ordered]@{
            Key                = $key
            DisplayName        = [string]$b.displayName
            Exe                = [string]$b.exe
            InstallDir         = [string]$b.installDir
            DataDir            = [string]$b.dataDir
            Uids               = @($item.Uids)
            StatusOk           = $false
            ReportedInstallDir = ''
            FirstRunCompleted  = $null
            GuiRunning         = $null
            ActiveRun          = $null
            Version            = ''
            Error              = ''
        }
        try {
            $inv = Resolve-M7AInvocation -Binding $b -M7AExe $M7AExe -M7APrefixArgs $M7APrefixArgs
            $status = Get-M7AStatus -M7AExe $inv.Exe -M7APrefixArgs $inv.PrefixArgs
            $row['StatusOk'] = $true
            $row['ReportedInstallDir'] = [string](Get-M7AJsonProp $status 'install_dir' '')
            $row['FirstRunCompleted'] = Get-M7AJsonProp $status 'first_run_completed' $null
            $row['GuiRunning'] = Get-M7AJsonProp $status 'gui_running' $null
            $row['ActiveRun'] = Get-M7AJsonProp $status 'active_run' $null
            $row['Version'] = [string](Get-M7AJsonProp $status 'version' '')
        } catch {
            $row['Error'] = $_.Exception.Message
        }
        $rowObj = [pscustomobject]$row
        $rows.Add($rowObj)
        if ($key -eq $defaultKey) { $defaultRow = $rowObj }
    }

    return [pscustomobject]@{
        default   = $defaultRow
        instances = @($rows.ToArray())
    }
}

#endregion

#region ── 只读查询（--status / --list --json）───────────────────────────────

function Get-M7AStatus {
    <#
    .SYNOPSIS
        读 m7a.exe --status（只读子命令）并解析为对象。单实例护栏的唯一数据来源
        （**不读** runs_dir\active.json —— 实测该文件是陈旧的）。
        调用目标：-M7AExe 非空用它（测试替身），否则用 -Binding 的实例；dataDir 非空自动带 --data-dir。
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter()][AllowEmptyString()][string] $M7AExe = '',
        [Parameter()][AllowEmptyCollection()][string[]] $M7APrefixArgs = @(),
        [Parameter()][AllowNull()][object] $Binding
    )
    $inv = Resolve-M7AInvocation -Binding $Binding -M7AExe $M7AExe -M7APrefixArgs $M7APrefixArgs
    $r = Invoke-M7ANativeCommand -Exe $inv.Exe -PrefixArgs $inv.PrefixArgs -Arguments @('--status') -TimeoutSeconds 60
    if ($r.ExitCode -ne 0) {
        throw "m7a.exe --status 失败（exit=$($r.ExitCode)）：$($r.StdErr)"
    }
    return (ConvertFrom-M7AJsonLines -Lines $r.StdOut)
}

function Get-M7ATaskList {
    <#
    .SYNOPSIS
        读 m7a.exe --list --json（只读子命令）→ 任务 ID/名称列表（本机实测 31 个）。
        调用目标：-M7AExe 非空用它（测试替身），否则用 -Binding 的实例；dataDir 非空自动带 --data-dir。
    .OUTPUTS
        PSCustomObject[]：Id/Name
    #>
    [CmdletBinding()]
    [OutputType([object[]])]
    param(
        [Parameter()][AllowEmptyString()][string] $M7AExe = '',
        [Parameter()][AllowEmptyCollection()][string[]] $M7APrefixArgs = @(),
        [Parameter()][AllowNull()][object] $Binding
    )
    $inv = Resolve-M7AInvocation -Binding $Binding -M7AExe $M7AExe -M7APrefixArgs $M7APrefixArgs
    $r = Invoke-M7ANativeCommand -Exe $inv.Exe -PrefixArgs $inv.PrefixArgs -Arguments @('--list', '--json') -TimeoutSeconds 60
    if ($r.ExitCode -ne 0) {
        throw "m7a.exe --list --json 失败（exit=$($r.ExitCode)）：$($r.StdErr)"
    }
    $parsed = ConvertFrom-M7AJsonLines -Lines $r.StdOut
    $list = [System.Collections.Generic.List[object]]::new()
    foreach ($item in @($parsed)) {
        $list.Add([pscustomobject]@{
                Id   = [string](Get-M7AJsonProp $item 'id' '')
                Name = [string](Get-M7AJsonProp $item 'name' '')
            })
    }
    return @($list)
}

function Test-M7ASingleInstanceAvailable {
    <#
    .SYNOPSIS
        单实例护栏：`--status` 的 `active_run` 与 `gui_running` 任一有值 → 不允许开始。
    .OUTPUTS
        PSCustomObject：Allowed/ActiveRun/GuiRunning/Message
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][object] $Status
    )
    $activeRun = Get-M7AJsonProp $Status 'active_run' $null
    $guiRunning = Get-M7AJsonProp $Status 'gui_running' $false
    $activeRunSet = ($null -ne $activeRun -and -not [string]::IsNullOrWhiteSpace([string]$activeRun))
    $guiSet = ([bool]$guiRunning -eq $true)
    $allowed = -not ($activeRunSet -or $guiSet)

    $msg = if ($allowed) {
        '单实例护栏通过：active_run 为空且 gui_running=false。'
    } else {
        $parts = @()
        if ($activeRunSet) { $parts += "active_run=$activeRun" }
        if ($guiSet) { $parts += 'gui_running=true' }
        "拒绝开始（单实例护栏）：m7a --status 显示 $($parts -join '、')。小助手是单实例，已有任务/界面在跑会返回退出码 4；请先等它结束或手动停止后再交棒。"
    }
    return [pscustomobject]@{
        Allowed    = $allowed
        ActiveRun  = $activeRun
        GuiRunning = $guiRunning
        Message    = $msg
    }
}

function Assert-M7ASingleInstanceAvailable {
    <#
    .SYNOPSIS
        单实例护栏断言版：不允许开始时直接抛错。
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object] $Status
    )
    $check = Test-M7ASingleInstanceAvailable -Status $Status
    if (-not $check.Allowed) { throw $check.Message }
    return $check
}

#endregion

#region ── 命令拼装 + 三条护栏硬拦截 ────────────────────────────────────────

function Get-M7AHandoffArgumentList {
    <#
    .SYNOPSIS
        拼装交棒命令行（硬性）：<任务ID> --account <目标UID> --after-finish None --non-interactive --json。
    .DESCRIPTION
        -TaskId 必须过 `^[A-Za-z0-9][A-Za-z0-9_\-]*$`（堵死 `--workflow-name` 等注入）；
        -TargetUid 必须纯数字（堵死 `--account all`）；拼完再自检一遍 Assert-M7AHandoffArgsSafe。
    .OUTPUTS
        string[]（参数数组，不含 exe 本身）
    #>
    [CmdletBinding()]
    [OutputType([string[]])]
    param(
        [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9][A-Za-z0-9_\-]*$')][string] $TaskId,
        [Parameter(Mandatory)][ValidatePattern('^\d+$')][string] $TargetUid
    )
    $args = @(
        $TaskId,
        '--account', $TargetUid,
        '--after-finish', 'None',
        '--non-interactive',
        '--json'
    )
    Assert-M7AHandoffArgsSafe -Arguments $args
    return , $args
}

function Assert-M7AHandoffArgsSafe {
    <#
    .SYNOPSIS
        三条护栏的「命令行级」硬拦截（违规直接抛错，绝不只是警告）：
          1) 绝对禁止 `--account all`（轮流会让小助手自己切号）；
          2) 绝对禁止 `--workflow-name`（带账号的流程会自己再切一次）；
          3) 缺 `--account <纯数字UID>` 拒绝；另强制 `--after-finish None`、`--non-interactive`、`--json` 齐全。
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][AllowEmptyCollection()][string[]] $Arguments
    )
    $list = @($Arguments)
    if ($list.Count -eq 0) { throw '命令行为空：拒绝（护栏）。' }

    # 护栏 2：任何形式的 --workflow-name 都拒绝
    foreach ($a in $list) {
        if ([string]$a -like '--workflow-name*') {
            throw "硬拦截（护栏 2）：禁止 --workflow-name（带账号的流程会自己再切一次号）。拒绝执行：$($list -join ' ')"
        }
    }

    # 护栏 3：--account 必须恰好一个、值为纯数字 UID；护栏 1：绝不许 all
    $idx = [System.Collections.Generic.List[int]]::new()
    for ($i = 0; $i -lt $list.Count; $i++) { if ([string]$list[$i] -eq '--account') { $idx.Add($i) } }
    if ($idx.Count -eq 0) {
        throw "硬拦截（护栏 3）：缺 --account <目标UID>（必须显式指定账号，这是「小助手只核对不切换」的唯一护栏，不许省略）。拒绝执行：$($list -join ' ')"
    }
    if ($idx.Count -gt 1) {
        throw "硬拦截（护栏 3）：出现 $($idx.Count) 个 --account，命令行不明确。拒绝执行：$($list -join ' ')"
    }
    $valPos = $idx[0] + 1
    if ($valPos -ge $list.Count) { throw '硬拦截（护栏 3）：--account 后面缺值。拒绝执行。' }
    $accountVal = [string]$list[$valPos]
    if ($accountVal -ieq 'all') {
        throw "硬拦截（护栏 1）：绝对禁止 --account all（轮流运行会让小助手自己切号）。拒绝执行：$($list -join ' ')"
    }
    if ($accountVal -notmatch '^\d+$') {
        throw "硬拦截（护栏 3）：--account 的值必须是纯数字 UID（实收 '$accountVal'）。拒绝执行：$($list -join ' ')"
    }

    # 位置参数（任务 ID）不得伪装成选项、不得夹带参数
    $task = [string]$list[0]
    if ($task.StartsWith('-')) { throw "硬拦截：任务 ID 不得以 '-' 开头（拒绝选项注入）。拒绝执行：$($list -join ' ')" }
    if ($task -notmatch '^[A-Za-z0-9][A-Za-z0-9_\-]*$') { throw "硬拦截：任务 ID 含非法字符 '$task'。拒绝执行。" }

    # 永远带齐三件套
    $hasAfterFinish = $false
    for ($i = 0; $i -lt $list.Count - 1; $i++) {
        if ([string]$list[$i] -eq '--after-finish' -and [string]$list[$i + 1] -eq 'None') { $hasAfterFinish = $true }
    }
    if (-not $hasAfterFinish) { throw '硬拦截：缺 --after-finish None（防用户配置里的关机/睡眠/运行脚本收尾）。拒绝执行。' }
    if ($list -notcontains '--non-interactive') { throw '硬拦截：缺 --non-interactive（pause_after_success=true 会卡住等回车）。拒绝执行。' }
    if ($list -notcontains '--json') { throw '硬拦截：缺 --json（必须用末行 JSON 运行记录判结果，不许猜日志）。拒绝执行。' }
}

function Get-M7ACommandPreview {
    <#
    .SYNOPSIS
        完整命令行预览（-DryRun 打印用）。
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)][string] $Exe,
        [Parameter(Mandatory)][AllowEmptyCollection()][string[]] $Arguments,
        [Parameter()][AllowEmptyCollection()][string[]] $PrefixArgs = @()
    )
    $parts = [System.Collections.Generic.List[string]]::new()
    $parts.Add(('"' + $Exe + '"'))
    foreach ($a in (@($PrefixArgs) + @($Arguments))) {
        $s = [string]$a
        if ($s -match '[\s"]') { $s = '"' + $s.Replace('"', '\"') + '"' }
        $parts.Add($s)
    }
    return ($parts -join ' ')
}

#endregion

#region ── 退出码 → 中文结论映射 ────────────────────────────────────────────

function Get-M7AExitCodeTable {
    <#
    .SYNOPSIS
        m7a 退出码 → 中文结论 + 可操作提示的完整映射表（0/1/2/3/4/5/6 + 未知）。
    .OUTPUTS
        PSCustomObject[]：ExitCode/VerdictCode/Verdict/Action/AbortNoRetry/ManualInspection
    #>
    [CmdletBinding()]
    [OutputType([object[]])]
    param()
    return @(
        [pscustomobject]@{ ExitCode = 0; VerdictCode = 'SUCCESS'; Verdict = '成功'; Action = '汇报结果即可。'; AbortNoRetry = $false; ManualInspection = $false }
        [pscustomobject]@{ ExitCode = 1; VerdictCode = 'TASK_FAILED'; Verdict = '任务失败'; Action = '看运行记录的 reason/error 与 runs 日志排查；不自动重试。'; AbortNoRetry = $false; ManualInspection = $false }
        [pscustomobject]@{ ExitCode = 2; VerdictCode = 'PARAM_ERROR'; Verdict = '参数错误或当前不能按账号运行'; Action = '对照 m7a --help 检查参数；reason 以 account_ 开头时走 ACCOUNT_GUARD_TRIPPED 处理。'; AbortNoRetry = $false; ManualInspection = $false }
        [pscustomobject]@{ ExitCode = 3; VerdictCode = 'FIRST_RUN_UNCONFIRMED'; Verdict = '首次使用尚未确认'; Action = '请用户本人打开 March7th Launcher.exe 阅读并确认免责声明（不得代确认、不得改文件绕过）。'; AbortNoRetry = $false; ManualInspection = $false }
        [pscustomobject]@{ ExitCode = 4; VerdictCode = 'ALREADY_RUNNING'; Verdict = '已有任务在跑（单实例），本次未执行'; Action = '等它结束或用「停止」（--control current stop）后再交棒。'; AbortNoRetry = $false; ManualInspection = $false }
        [pscustomobject]@{ ExitCode = 5; VerdictCode = 'NO_ADMIN'; Verdict = '没有获得管理员权限（UAC 被取消或免 UAC 运行未生效）'; Action = '需要在弹窗点「是」，或在小助手「设置 → 高级」开启「免 UAC 运行」（由用户本人开启；本软件不代开、不改该配置）。'; AbortNoRetry = $false; ManualInspection = $false }
        [pscustomobject]@{ ExitCode = 6; VerdictCode = 'STOPPED_BY_USER'; Verdict = '被停止指令中止'; Action = '按用户意图决定是否重新交棒。'; AbortNoRetry = $false; ManualInspection = $false }
    )
}

function Test-M7AAccountRelatedReason {
    <#
    .SYNOPSIS
        reason 是否与「账号/切号」有关。account_mismatch / account_switch_failed /
        account_login_expired 等以 account_ 开头；stale_snapshot（快照过期需重新保存）
        虽不以 account_ 开头，但同属账号原因族（SKILL.md 原因码表同一行），一并纳入。
    #>
    [CmdletBinding()]
    [OutputType([bool])]
    param(
        [Parameter()][AllowNull()][string] $Reason
    )
    if ([string]::IsNullOrWhiteSpace($Reason)) { return $false }
    return (($Reason -like 'account_*') -or ($Reason -eq 'stale_snapshot') -or ($Reason -like 'rotation_*' -and $Reason -like '*account*'))
}

function Get-M7AExitCodeVerdict {
    <#
    .SYNOPSIS
        单个退出码 + reason/error → 中文结论对象。退出码 2 且 reason 为账号原因族（account_* /
        stale_snapshot）→ ACCOUNT_GUARD_TRIPPED（立刻中止、绝不重试、报给用户人工检查）。
    .OUTPUTS
        PSCustomObject：ExitCode/VerdictCode/Verdict/Action/AbortNoRetry/ManualInspection
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][int] $ExitCode,
        [Parameter()][AllowNull()][string] $Reason,
        [Parameter()][AllowNull()][string] $ErrorText
    )

    if ($ExitCode -eq 2 -and (Test-M7AAccountRelatedReason -Reason $Reason)) {
        return [pscustomobject]@{
            ExitCode          = 2
            VerdictCode       = 'ACCOUNT_GUARD_TRIPPED'
            Verdict           = "护栏失效（严重）：小助手以账号原因中止（reason=$Reason），说明护栏没挡住、小助手试图切号/账号不符"
            Action            = '立刻中止且绝不重试；必须报给用户人工检查（检查当前登录 UID、账号快照与 runs 日志里的「切换账号：」铁证行）。'
            AbortNoRetry      = $true
            ManualInspection  = $true
        }
    }

    $row = @(Get-M7AExitCodeTable | Where-Object { $_.ExitCode -eq $ExitCode }) | Select-Object -First 1
    if ($null -eq $row) {
        return [pscustomobject]@{
            ExitCode          = $ExitCode
            VerdictCode       = 'UNKNOWN_EXIT'
            Verdict           = "未知退出码 $ExitCode"
            Action            = "对照 m7a --help 与运行记录人工排查：reason=$(if ($Reason) { $Reason } else { '—' }) error=$(if ($ErrorText) { $ErrorText } else { '—' })"
            AbortNoRetry      = $false
            ManualInspection  = $true
        }
    }
    return [pscustomobject]@{
        ExitCode          = $row.ExitCode
        VerdictCode       = $row.VerdictCode
        Verdict           = $row.Verdict
        Action            = $row.Action
        AbortNoRetry      = $row.AbortNoRetry
        ManualInspection  = $row.ManualInspection
    }
}

#endregion

#region ── 交棒前 UID 强制校验 ──────────────────────────────────────────────

function Assert-M7AHandoffUid {
    <#
    .SYNOPSIS
        交棒前强制校验「当前登录 UID == 目标 UID」（读 App_LastUserID_*，REG_DWORD，只读）。
        不符直接抛错 —— 绝不允许小助手切号（它切号方式是 snapshot：关游戏 → 写回 login.reg → 再启动）。
    .PARAMETER CurrentUid
        可注入（测试用）；缺省从注册表实时读取。
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][ValidatePattern('^\d+$')][string] $TargetUid,
        [Parameter()][AllowNull()][string] $CurrentUid
    )
    if (-not $PSBoundParameters.ContainsKey('CurrentUid') -or $null -eq $CurrentUid) {
        $CurrentUid = Get-StarRailLiveUid
    }
    $match = ("$CurrentUid" -eq $TargetUid)
    if (-not $match) {
        throw "交棒前 UID 校验失败（硬护栏）：当前登录 UID=$CurrentUid，目标 UID=$TargetUid，不一致 → 中止交棒（未调用 m7a）。绝不允许小助手自行切号；请先用 B1 切号并进入游戏后再交棒。"
    }
    return [pscustomobject]@{
        TargetUid  = $TargetUid
        CurrentUid = "$CurrentUid"
        Match      = $true
    }
}

#endregion

#region ── 运行记录 / 运行日志断言 ──────────────────────────────────────────

function Test-M7ARunLogAccountSwitch {
    <#
    .SYNOPSIS
        扫描一次运行的 <run_id>.log，判断小助手是否执行了「切换账号」。
    .DESCRIPTION
        两种账号切换方式，判定依据不同（2026-12-11 真跑取证修正）：
          * 登录快照方式（snapshot，原逻辑保持不变）：「| INFO | 切换账号：<账号名>」是铁证行，
            出现即算切号（本机 20261207-125447-d9ea.log:10 实测存在，xxx 是账号名不是 UID）；
          * 游戏登录记录方式（game）：小助手启动游戏后会自己走一遍登录框进入**当前账号**，日志里
            「游戏内切换账号：登录框 / 欢迎横幅 / 其他画面 / 标题页」是「进入账号」的流程行，不是切号；
            这几行不算切号，是否切号改看运行记录里的账号 UID 与目标 UID 是否一致。
        默认（不传 -SwitchMethod）按登录快照方式的严格规则判定（保守：宁可误报不可漏报）。
    .PARAMETER SwitchMethod
        该实例的国服账号切换方式（m7a --status 的 accounts.switch_methods.cn：game / snapshot）。
    .PARAMETER RecordAccountUid
        运行记录里的账号 UID（--json 末行 / runs_dir\<run_id>.json 的 account.uid）。
    .PARAMETER TargetUid
        本次交棒的目标 UID。
    .OUTPUTS
        PSCustomObject：Path/Found/Count/Lines/VerifyOnlyLineFound/VerifyOnlyLine/SwitchMethod/
                        RecordAccountUid/UidMismatch/InAccountFlowLines（游戏登录记录方式下被放行的流程行）
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][string] $Path,
        [Parameter()][AllowNull()][AllowEmptyString()][string] $SwitchMethod = '',
        [Parameter()][AllowNull()][AllowEmptyString()][string] $RecordAccountUid = '',
        [Parameter()][AllowNull()][AllowEmptyString()][string] $TargetUid = ''
    )
    $found = [System.Collections.Generic.List[string]]::new()
    $inAccount = [System.Collections.Generic.List[string]]::new()
    $verifyOnly = $false
    $verifyLine = ''
    $isGameMethod = ($SwitchMethod -eq 'game')
    if (Test-Path -LiteralPath $Path) {
        foreach ($line in (Get-Content -LiteralPath $Path -Encoding utf8)) {
            if ($line -match '游戏内切换账号[：:]') {
                # 「进入账号」流程行：只在游戏登录记录方式下放行，其余方式一律算切号
                if ($isGameMethod) { $inAccount.Add([string]$line) } else { $found.Add([string]$line) }
            }
            elseif ($line -match '切换账号[：:]') { $found.Add([string]$line) }
            if ($line -match '登录信息已写回，启动游戏后核对 UID') { $verifyOnly = $true; $verifyLine = [string]$line }
        }
    }
    # 游戏登录记录方式下：没有「切换账号：<账号名>」铁证行时，是否切号看运行记录的账号 UID
    $uidMismatch = $false
    if ($isGameMethod -and $found.Count -eq 0 -and -not [string]::IsNullOrWhiteSpace($RecordAccountUid) -and
        -not [string]::IsNullOrWhiteSpace($TargetUid) -and ($RecordAccountUid -ne $TargetUid)) {
        $uidMismatch = $true
    }
    return [pscustomobject]@{
        Path                = $Path
        Found               = ($found.Count -gt 0 -or $uidMismatch)
        Count               = $found.Count
        Lines               = @($found)
        VerifyOnlyLineFound = $verifyOnly
        VerifyOnlyLine      = $verifyLine
        SwitchMethod        = $SwitchMethod
        RecordAccountUid    = $RecordAccountUid
        UidMismatch         = $uidMismatch
        InAccountFlowLines  = @($inAccount)
    }
}

function Assert-M7ARunLogNoAccountSwitch {
    <#
    .SYNOPSIS
        断言小助手没有执行切号（交棒后必查）：
          * 登录快照方式：运行日志里不得出现「切换账号：」铁证行；
          * 游戏登录记录方式：不得出现「切换账号：<账号名>」铁证行，且运行记录的账号 UID 必须等于目标 UID
            （「游戏内切换账号：<画面>」是进入账号的流程行，放行）。
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $Path,
        [Parameter()][AllowNull()][AllowEmptyString()][string] $SwitchMethod = '',
        [Parameter()][AllowNull()][AllowEmptyString()][string] $RecordAccountUid = '',
        [Parameter()][AllowNull()][AllowEmptyString()][string] $TargetUid = ''
    )
    $check = Test-M7ARunLogAccountSwitch -Path $Path -SwitchMethod $SwitchMethod -RecordAccountUid $RecordAccountUid -TargetUid $TargetUid
    if ($check.Found) {
        if ($check.UidMismatch) {
            throw "运行记录的账号 UID=$($check.RecordAccountUid) 与目标 UID=$TargetUid 不一致：小助手切到了别的账号，护栏未完全挡住。文件=$Path。必须报给用户人工检查，绝不自动重试。"
        }
        throw "运行日志出现「切换账号：」铁证行（$($check.Count) 条）：小助手执行了切号，护栏未完全挡住。文件=$Path 行：$($check.Lines -join ' | ')。必须报给用户人工检查，绝不自动重试。"
    }
    return $check
}

function ConvertFrom-M7ARunRecord {
    <#
    .SYNOPSIS
        解析 m7a 的 JSON 运行记录（--json 末行 / runs_dir\<run_id>.json），归一化字段：
        任务名 / 退出码 / 耗时 / reason / error / 运行记录路径（<run_id>.json 与 .log）。
    .OUTPUTS
        PSCustomObject：RunId/TaskName/Status/ExitCode/Reason/ErrorText/StartedAt/EndedAt/
        DurationSeconds/RunJsonPath/RunLogPath/Screenshot/AccountUid/AccountName/Raw
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter()][string] $JsonText,
        [Parameter()][string] $Path,
        [Parameter()][string] $RunsDir
    )
    $raw = $null
    if (-not [string]::IsNullOrWhiteSpace($Path)) {
        $raw = Get-Content -LiteralPath $Path -Raw -Encoding utf8
    } elseif (-not [string]::IsNullOrWhiteSpace($JsonText)) {
        $raw = $JsonText
    } else {
        throw 'ConvertFrom-M7ARunRecord：必须给 -JsonText 或 -Path。'
    }
    $rec = $raw | ConvertFrom-Json

    $runId = [string](Get-M7AJsonProp $rec 'run_id' '')
    $logFile = [string](Get-M7AJsonProp $rec 'log_file' '')
    $runJsonPath = ''
    if (-not [string]::IsNullOrWhiteSpace($logFile) -and $logFile.EndsWith('.log')) {
        $runJsonPath = $logFile.Substring(0, $logFile.Length - 4) + '.json'
    } elseif (-not [string]::IsNullOrWhiteSpace($RunsDir) -and -not [string]::IsNullOrWhiteSpace($runId)) {
        $runJsonPath = Join-Path $RunsDir ($runId + '.json')
    }
    if ([string]::IsNullOrWhiteSpace($logFile) -and -not [string]::IsNullOrWhiteSpace($RunsDir) -and -not [string]::IsNullOrWhiteSpace($runId)) {
        $logFile = Join-Path $RunsDir ($runId + '.log')
    }

    # 耗时：优先用记录内时间戳差，取不到用 $null（调用方有自己掐的秒表）
    $duration = $null
    $startRaw = Get-M7AJsonProp $rec 'started_at' $null
    $endRaw = Get-M7AJsonProp $rec 'ended_at' $null
    if ($null -ne $startRaw -and $null -ne $endRaw) {
        $s = [datetime]::MinValue; $e = [datetime]::MinValue
        if ([datetime]::TryParse([string]$startRaw, [ref]$s) -and [datetime]::TryParse([string]$endRaw, [ref]$e)) {
            $duration = [math]::Round(($e - $s).TotalSeconds, 1)
        }
    }

    $account = Get-M7AJsonProp $rec 'account' $null
    $accountUid = ''; $accountName = ''
    if ($null -ne $account) {
        $accountUid = [string](Get-M7AJsonProp $account 'uid' '')
        $accountName = [string](Get-M7AJsonProp $account 'name' '')
    }

    return [pscustomobject]@{
        RunId          = $runId
        TaskName       = [string](Get-M7AJsonProp $rec 'task' '')
        Status         = [string](Get-M7AJsonProp $rec 'status' '')
        ExitCode       = Get-M7AJsonProp $rec 'exit_code' $null
        Reason         = [string](Get-M7AJsonProp $rec 'reason' '')
        ErrorText      = [string](Get-M7AJsonProp $rec 'error' '')
        StartedAt      = $startRaw
        EndedAt        = $endRaw
        DurationSeconds = $duration
        RunJsonPath    = $runJsonPath
        RunLogPath     = $logFile
        Screenshot     = [string](Get-M7AJsonProp $rec 'screenshot' '')
        AccountUid     = $accountUid
        AccountName    = $accountName
        Raw            = $rec
    }
}

function Test-M7AHandoffAuditInterval {
    <#
    .SYNOPSIS
        审计断言：交棒区间内**零注册表写入**（复用 lib\Audit.psm1 的
        Get-StarRailAuditLog / Test-StarRailAuditClean 做区间断言）。
    .OUTPUTS
        PSCustomObject：Writes/ZeroWrites/IsClean/Entries
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][object] $From,
        [Parameter(Mandatory)][object] $To,
        [Parameter(Mandatory)][ValidatePattern('^\d+$')][string] $TargetUid
    )
    $entries = @(Get-StarRailAuditLog -From $From -To $To)
    $clean = Test-StarRailAuditClean -From $From -To $To -TargetUid $TargetUid
    $zero = ($entries.Count -eq 0)
    return [pscustomobject]@{
        Writes     = $entries.Count
        ZeroWrites = $zero
        IsClean    = ($zero -and [bool]$clean.IsClean)
        Entries    = $entries
    }
}

#endregion

#region ── 停止（唯一允许的控制命令）───────────────────────────────────────

function Stop-M7AHandoff {
    <#
    .SYNOPSIS
        停止正在运行的交棒：`m7a.exe --control current stop`。**绝不直接 kill 进程**。
        对哪个实例发停止由 -Binding（或 -M7AExe 测试替身）决定；dataDir 非空自动带 --data-dir。
    .OUTPUTS
        PSCustomObject：ExitCode/Output
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter()][AllowEmptyString()][string] $M7AExe = '',
        [Parameter()][AllowEmptyCollection()][string[]] $M7APrefixArgs = @(),
        [Parameter()][AllowNull()][object] $Binding
    )
    $inv = Resolve-M7AInvocation -Binding $Binding -M7AExe $M7AExe -M7APrefixArgs $M7APrefixArgs
    $r = Invoke-M7ANativeCommand -Exe $inv.Exe -PrefixArgs $inv.PrefixArgs -Arguments @('--control', 'current', 'stop') -BoundStopCommand -TimeoutSeconds 20 `
        -OnLine ({ param($line) Write-Host ('[m7a] ' + $line) })
    return [pscustomobject]@{
        ExitCode = $r.ExitCode
        Output   = (@($r.StdOut) -join "`n")
        Command  = 'm7a.exe --control current stop'
    }
}

#endregion

#region ── 自动续期 .lkcred（用户需求变更：只续我们自己的快照，绝不碰小助手文件）──

function Test-M7ACredRenewalEligibility {
    <#
    .SYNOPSIS
        自动续期的**纯决策函数**（单元级可测，零副作用）：这次要不要续期 .lkcred。
    .DESCRIPTION
        规则（收敛设计第 5/6 条 + 2026-12-11 设计更正）：
          * 护栏失败路径（ACCOUNT_GUARD_TRIPPED / ACCOUNT_SWITCH_DETECTED /
            REGISTRY_WRITE_DETECTED）→ 绝不续期，人工检查；
          * UID 校验未通过（-ExpectedUid 硬校验不过）→ 绝不续期（拒绝存盘）；
          * 小助手未完全退出（active_run 非空 或 gui_running=true）→ 绝不续期；
          * 退出码 0（SUCCESS）→ 续期（前提 UID 校验通过 + 小助手已完全退出）；
          * 无有效交棒证据时拒绝自动续期；
          * 退出码 1（TASK_FAILED）→ 仍然续期（任务失败≠凭证失效），但 reason 与账号有关
            （account_* / stale_snapshot）→ 不续期；
          * 退出码 2（参数错误）/ 3 / 4 / 5 / 6 / 其它 → 一律不续期。
        **每种原因单独成句、按真实类别分开，绝不把不同原因混成一句**（2026-12-11 修
        CredRenewalReason 文案 bug：旧文案把「游戏在跑的捕获护栏拒绝」误写成
        「ExpectedUid 硬校验不过」，会把排查引向错误方向）。
    .PARAMETER AssistantIdleDetail
        可选：m7a 未退出的具体条件（如 `active_run=daily 非空` / `gui_running=true`），
        会让原因更精确；不传则给同类别通用说明。
    .PARAMETER ExpectedUidText / ActualUidText
        可选：UID 硬校验的期望/实际值，用于「拒绝存盘」原因里的如实细节。
    .OUTPUTS
        PSCustomObject：Renew(bool)/Reason(中文原因，单因成句)/Category(原因类别)
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][string] $VerdictCode,
        [Parameter()][AllowNull()][string] $Reason,
        [Parameter()][int] $ExitCode = 0,
        [Parameter()][bool] $UidMatch = $true,
        [Parameter()][bool] $AssistantIdle = $true,
        [Parameter()][AllowNull()][string] $AssistantIdleDetail,
        [Parameter()][AllowNull()][string] $ExpectedUidText,
        [Parameter()][AllowNull()][string] $ActualUidText
    )

    $uidDetail = if (-not [string]::IsNullOrWhiteSpace($ExpectedUidText) -and -not [string]::IsNullOrWhiteSpace($ActualUidText)) {
        "（期望 $ExpectedUidText，实际 $ActualUidText）"
    } else { '（UID 不符）' }
    $idleDetail = if (-not [string]::IsNullOrWhiteSpace($AssistantIdleDetail)) { "（$AssistantIdleDetail）" } else { '' }

    # 1) 护栏失败路径：绝不续期（每种护栏各自单独成句）
    if ($VerdictCode -eq 'ACCOUNT_GUARD_TRIPPED') {
        return [pscustomobject]@{ Renew = $false; Category = 'GUARD_TRIPPED'; Reason = "护栏失败路径（退出码 $ExitCode + reason=$Reason，小助手以账号原因中止）：不续期，立刻中止并报用户人工检查。" }
    }
    if ($VerdictCode -eq 'ACCOUNT_SWITCH_DETECTED') {
        return [pscustomobject]@{ Renew = $false; Category = 'GUARD_TRIPPED'; Reason = '护栏失败路径（运行日志出现「切换账号：」铁证行，小助手执行了切号）：不续期，报用户人工检查。' }
    }
    if ($VerdictCode -eq 'REGISTRY_WRITE_DETECTED') {
        return [pscustomobject]@{ Renew = $false; Category = 'GUARD_TRIPPED'; Reason = '护栏失败路径（交棒区间检测到注册表写入）：不续期，报用户人工检查。' }
    }
    # 2) -ExpectedUid 硬校验不过（UID 不符）：拒绝存盘
    if (-not $UidMatch) {
        return [pscustomobject]@{ Renew = $false; Category = 'UID_MISMATCH'; Reason = "-ExpectedUid 硬校验不过$uidDetail：拒绝存盘，不续期（绝不存错号）。" }
    }
    # 3) m7a 未完全退出（active_run 非空 或 gui_running=true）：不续期
    if (-not $AssistantIdle) {
        return [pscustomobject]@{ Renew = $false; Category = 'M7A_NOT_IDLE'; Reason = "m7a 未完全退出$idleDetail：不续期。" }
    }
    # 4) 成功 → 续期
    if ($VerdictCode -eq 'SUCCESS') {
        return [pscustomobject]@{ Renew = $true; Category = 'RENEW_OK'; Reason = '退出码 0（成功）且 UID 校验通过、小助手已完全退出 → 续期。' }
    }
    # 缺少交棒证据只允许用户手动捕获，禁止自动离场续期。
    # 5) 任务失败 → 续期（凭证仍应保持新鲜），但失败原因与账号有关则不续期
    if ($VerdictCode -eq 'TASK_FAILED') {
        if (Test-M7AAccountRelatedReason -Reason $Reason) {
            return [pscustomobject]@{ Renew = $false; Category = 'ACCOUNT_REASON'; Reason = "任务失败且原因与账号有关（reason=$Reason）：不续期，人工检查。" }
        }
        return [pscustomobject]@{ Renew = $true; Category = 'RENEW_OK'; Reason = '退出码 1（任务失败，与账号无关）且 UID 校验通过、小助手已完全退出 → 仍续期（任务失败不代表凭证失效）。' }
    }
    # 6) 其余（2 参数错误 / 3 首次未确认 / 4 已有任务 / 5 UAC / 6 被停止 / 未知）→ 一律不续期，各自单独成句
    switch ($ExitCode) {
        2 { return [pscustomobject]@{ Renew = $false; Category = 'EXIT_NO_RENEW'; Reason = '退出码 2（参数错误，任务未真正执行）：不续期。' } }
        3 { return [pscustomobject]@{ Renew = $false; Category = 'EXIT_NO_RENEW'; Reason = '退出码 3（首次使用尚未确认，任务未真正执行）：不续期。' } }
        4 { return [pscustomobject]@{ Renew = $false; Category = 'EXIT_NO_RENEW'; Reason = '退出码 4（已有任务在跑，本次未执行）：不续期。' } }
        5 { return [pscustomobject]@{ Renew = $false; Category = 'EXIT_NO_RENEW'; Reason = '退出码 5（未获管理员权限，任务未执行）：不续期。' } }
        6 { return [pscustomobject]@{ Renew = $false; Category = 'EXIT_NO_RENEW'; Reason = '退出码 6（被停止指令中止）：不续期。' } }
    }
    return [pscustomobject]@{ Renew = $false; Category = 'EXIT_NO_RENEW'; Reason = "交棒结论 $VerdictCode（退出码 $ExitCode）不是「正常交棒跑完」：不续期。" }
}

function Get-M7AAssistantIdleState {
    <#
    .SYNOPSIS
        小助手是否完全退出（只读 m7a --status 的 active_run / gui_running）。
        -Binding          检查该绑定的单个实例；
        -AllBoundInstances 检查清单里所有已绑定实例（任一 active_run 非空 / gui_running=true /
                          取不到状态 → Idle=false，Detail 写明是哪个实例、什么原因）；
        仅 -M7AExe        检查该 exe（测试替身）；
        什么都没传        退回「所有已绑定实例」（不再依赖任何硬编码默认路径）。
    .OUTPUTS
        PSCustomObject：Idle(bool) / Detail(具体条件中文说明，单因成句) / ActiveRun / GuiRunning
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter()][AllowEmptyString()][string] $M7AExe = '',
        [Parameter()][AllowEmptyCollection()][string[]] $M7APrefixArgs = @(),
        [Parameter()][AllowNull()][object] $Binding,
        [Parameter()][switch] $AllBoundInstances,
        [Parameter()][AllowEmptyString()][string] $RegistryPath = ''
    )

    if (-not $AllBoundInstances -and $null -eq $Binding -and [string]::IsNullOrWhiteSpace($M7AExe)) {
        $AllBoundInstances = $true   # 无指定目标 → 检查全部已绑定实例
    }

    if ($AllBoundInstances) {
        try {
            $report = Get-M7ABoundInstanceStatus -RegistryPath $RegistryPath -M7AExe $M7AExe -M7APrefixArgs $M7APrefixArgs
        } catch {
            return [pscustomobject]@{
                Idle       = $false
                Detail     = "无法读取账号清单/实例列表，无法确认小助手已完全退出（$($_.Exception.Message)）"
                ActiveRun  = $null
                GuiRunning = $null
            }
        }
        $idle = $true
        $parts = [System.Collections.Generic.List[string]]::new()
        $anyActive = $null; $anyGui = $false
        foreach ($row in @($report.instances)) {
            $label = "实例 $($row.DisplayName)（$($row.Exe)）"
            if (-not $row.StatusOk) {
                $idle = $false
                $parts.Add("${label}：--status 取不到状态，无法确认已完全退出（$($row.Error)）")
                continue
            }
            $act = $row.ActiveRun
            $actSet = ($null -ne $act -and -not [string]::IsNullOrWhiteSpace([string]$act))
            $guiSet = ([bool]$row.GuiRunning -eq $true)
            if ($actSet) { $anyActive = $act }
            if ($guiSet) { $anyGui = $true }
            if ($actSet -or $guiSet) {
                $idle = $false
                $why = @()
                if ($actSet) { $why += "active_run=$act 非空" }
                if ($guiSet) { $why += 'gui_running=true' }
                $parts.Add("${label}：$($why -join '、')")
            }
        }
        return [pscustomobject]@{
            Idle       = $idle
            Detail     = ($parts -join '；')
            ActiveRun  = $anyActive
            GuiRunning = $anyGui
        }
    }

    try {
        $inv = Resolve-M7AInvocation -Binding $Binding -M7AExe $M7AExe -M7APrefixArgs $M7APrefixArgs
        $status = Get-M7AStatus -M7AExe $inv.Exe -M7APrefixArgs $inv.PrefixArgs
        $single = Test-M7ASingleInstanceAvailable -Status $status
        $parts = @()
        if ($null -ne $single.ActiveRun -and -not [string]::IsNullOrWhiteSpace([string]$single.ActiveRun)) { $parts += "active_run=$($single.ActiveRun) 非空" }
        if ([bool]$single.GuiRunning) { $parts += 'gui_running=true' }
        $prefix = ''
        if (-not [string]::IsNullOrWhiteSpace($inv.DisplayName)) { $prefix = "实例 $($inv.DisplayName)（$($inv.Exe)）：" }
        return [pscustomobject]@{
            Idle      = [bool]$single.Allowed
            Detail    = ($prefix + ($parts -join '、'))
            ActiveRun = $single.ActiveRun
            GuiRunning = $single.GuiRunning
        }
    } catch {
        return [pscustomobject]@{
            Idle       = $false
            Detail     = 'm7a --status 取不到状态，无法确认已完全退出'
            ActiveRun  = $null
            GuiRunning = $null
        }
    }
}

function Get-M7ACredCaptureFailureCategory {
    <#
    .SYNOPSIS
        捕获失败原因**按真实类别分开**（2026-12-11 修文案 bug：绝不笼统前缀、绝不把不同原因混成一句）。
    .DESCRIPTION
        三类，各自单独成句：
          PROCESS_GUARD  游戏/小助手进程在跑 → 捕获护栏拒绝（旧 bug 把这类误报成「ExpectedUid 硬校验不过」）；
          UID_MISMATCH   -ExpectedUid 硬校验不过（UID 不符）→ 拒绝存盘，旧快照保持不变；
          WRITE_FAIL     快照写盘失败。
    .OUTPUTS
        PSCustomObject：Category / Text(中文说明，单因成句)
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][string] $Message,
        [Parameter()][AllowNull()][string] $ExpectedUid,
        [Parameter()][AllowNull()][string] $ActualUid
    )
    if ($Message -match '快照 UID 校验失败') {
        return [pscustomobject]@{ Category = 'UID_MISMATCH'; Text = "-ExpectedUid 硬校验不过（期望 $ExpectedUid，实际 $ActualUid）：拒绝存盘，旧快照保持不变。异常细节：$Message" }
    }
    if ($Message -match '检测到相关进程正在运行') {
        return [pscustomobject]@{ Category = 'PROCESS_GUARD'; Text = "捕获护栏拒绝（游戏/小助手进程在跑，创建凭证快照结果不可靠）：拒绝存盘。异常细节：$Message" }
    }
    return [pscustomobject]@{ Category = 'WRITE_FAIL'; Text = "快照写盘失败（捕获结果未落盘）：$Message" }
}

function Get-M7ASwitchRenewalContext {
    <#
    .SYNOPSIS
        仅允许本次游戏近期未处理的交棒记录进入完整复核。
    .OUTPUTS
        PSCustomObject：Context / VerdictCode / ExitCode / Reason
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][string] $CurrentUid,
        [Parameter()][string] $ResultPath
    )
    if ([string]::IsNullOrWhiteSpace($ResultPath)) { $ResultPath = Join-Path $script:M7AModuleRoot 'out\handoff-last-result.json' }
    $denied=[pscustomobject]@{Context='缺少本轮有效交棒证据';VerdictCode='UNVERIFIED';ExitCode=15;Reason='missing_proof'}
    try {
        $bytes=[IO.File]::ReadAllBytes($ResultPath)
        $digest=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
        $r=[Text.Encoding]::UTF8.GetString($bytes).TrimStart([char]0xfeff) | ConvertFrom-Json -ErrorAction Stop
        $end=([datetimeoffset]$r.EndedAtUtc).UtcDateTime
        $start=([datetimeoffset]$r.StartedAtUtc).UtcDateTime
        if(!$r.RunToken -or $r.RenewalDisabled -or !$r.EntryDigest -or $end -lt [datetime]::UtcNow.AddMinutes(-10) -or $end -gt [datetime]::UtcNow.AddSeconds(2) -or
           $start -gt $end -or $r.TargetUid -cne $CurrentUid -or $r.AccountUidInRecord -cne $CurrentUid -or
           $r.RecordVerified -isnot [bool] -or !$r.RecordVerified -or !$r.TaskId -or $r.TaskName -cne $r.TaskId -or
           $r.ExitCode -notin @(0,1) -or $r.VerdictCode -cne @('SUCCESS','TASK_FAILED')[[int]$r.ExitCode] -or
           ($r.PSObject.Properties['CredentialStatus'] -and $r.CredentialStatus)){return $denied}
        return [pscustomobject]@{Context='已核实交棒';ReportDigest=$digest;Token=$r.RunToken;Task=$r.TaskId;Start=$start;VerdictCode=$r.VerdictCode;ExitCode=[int]$r.ExitCode;Reason=$r.Reason}
    } catch {return $denied}
}

function Invoke-M7ACredRenewal {
    <#
    .SYNOPSIS
        自动续期：把当前注册表重新捕获成我们自己的 .lkcred（out\srcreds）。
        **挂在「切下一个账号」入口（先续期、后切号）**，在 B1 恢复凭证之前执行。
    .DESCRIPTION
        2026-12-11 设计更正逐条落点：
          1) 只续 out\srcreds\*.lkcred，绝不碰小助手 userdata\accounts\*\login.reg / config.yaml；
          2) 触发前**必须**重读 m7a --status，active_run 空 且 gui_running=false 才继续
             （active_run 非空 或 gui_running=true → 不续期，原因精确到具体条件）；
          3) 续期动作 = New-StarRailCredSnapshot（core\Capture-Account.ps1 同一路径），只读注册表、零注册表写入；
          4) 带 -ExpectedUid 硬校验：注册表 App_LastUserID_*（REG_DWORD）≠ 目标 UID → 拒绝存盘并报失败。
             **-Force 绝不绕过这条硬校验**（New-StarRailCredSnapshot 的 UID 校验与 -Force 无关）；
          5) 游戏在跑时捕获**允许带 -Force**（设计：切号入口「抓完就关游戏」，抓到的是登录后的稳定值），
             且**如实记录 gameRunning（true/false）**、捕获时刻、目标 UID、实际 UID、快照路径、valueCount；
          6) 是否续期由 Test-M7ACredRenewalEligibility 纯决策（护栏失败 / 退出码 2+account_* /
             3 / 4 / 5 / 6 / m7a 未退出 / UID 不符 一律不续期）；
          7) 捕获失败原因**按真实类别分开**（Get-M7ACredCaptureFailureCategory）：
             捕获护栏拒绝（进程在跑）/ -ExpectedUid 硬校验不过 / 快照写盘失败，各自单独成句；
          8) 日志（logs\cred-renew-*.log）与结果对象写明捕获时刻/目标 UID/预期 UID/实际 UID/
             快照路径/valueCount/捕获时游戏是否在跑/forceCapture，绝不含凭证明文；
          9) 手动「更新凭证」按钮另有入口（core\Handoff.ps1 -UpdateCred），本函数是补充不是替代；
          10) 不关游戏、不切下一个账号（只写一个 .lkcred 文件）。
    .PARAMETER CaptureImpl
        测试替身（scriptblock，接收 @{Name;ExpectedUid;OutDir;Force} 并返回快照对象）；缺省走真实捕获。
        **单元测试必须传替身，绝不真的捕获。**
    .PARAMETER GameRunningProbe
        测试替身（scriptblock，返回 bool：捕获时游戏是否在跑）；缺省查 StarRail 进程。
    .OUTPUTS
        PSCustomObject：Renewed/Reason/ReasonCategory/CapturedAtUtc/TargetUid/ExpectedUid/ActualUid/
        SnapshotPath/ValueCount/GameRunningAtCapture/StatusIdle
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][ValidatePattern('^\d+$')][string] $TargetUid,
        [Parameter()][ValidatePattern('^\d+$')][string] $ExpectedUid,
        [Parameter(Mandatory)][string] $VerdictCode,
        [Parameter()][AllowNull()][string] $Reason,
        [Parameter()][int] $ExitCode = 0,
        [Parameter()][AllowNull()][string] $CurrentUid,
        [Parameter()][AllowEmptyString()][string] $M7AExe = '',
        [Parameter()][AllowEmptyCollection()][string[]] $M7APrefixArgs = @(),
        [Parameter()][AllowNull()][object] $Binding,
        [Parameter()][switch] $AllBoundInstances,
        [Parameter()][AllowEmptyString()][string] $RegistryPath = '',
        [Parameter()][string] $OutDir,
        [Parameter()][string] $ProofToken,
        [Parameter()][scriptblock] $CaptureImpl,
        [Parameter()][scriptblock] $GameRunningProbe
    )
    if ([string]::IsNullOrWhiteSpace($ExpectedUid)) { $ExpectedUid = $TargetUid }
    if ([string]::IsNullOrWhiteSpace($OutDir)) { $OutDir = Join-Path $script:M7AModuleRoot 'out\srcreds' }

    $base = [ordered]@{
        Renewed              = $false
        Reason               = ''
        ReasonCategory       = ''
        CapturedAtUtc        = ''
        TargetUid            = $TargetUid
        ExpectedUid          = $ExpectedUid
        ActualUid            = ''
        SnapshotPath         = ''
        ValueCount           = $null
        GameRunningAtCapture = $null
        StatusIdle           = $null
    }

    # ── 如实记录「捕获时刻」的游戏状态（设计：游戏在跑时允许 -Force，抓完就关游戏）──
    $gameRunning = $false
    try {
        if ($null -ne $GameRunningProbe) { $gameRunning = [bool](& $GameRunningProbe) }
        else { $gameRunning = [bool](Test-StarRailGameRunning -ProcessNames @('StarRail')).Running }
    } catch { $gameRunning = $false }
    $base['GameRunningAtCapture'] = $gameRunning

    # ── (4) UID 硬校验：不符直接「拒绝存盘」，绝不存错号 ─────────────────
    if (-not $PSBoundParameters.ContainsKey('CurrentUid') -or $null -eq $CurrentUid) {
        try { $CurrentUid = Get-StarRailLiveUid } catch { $CurrentUid = $null }
    }
    $base['ActualUid'] = [string]$CurrentUid
    $uidMatch = ("$CurrentUid" -eq $ExpectedUid)

    # ── (2) 触发时机：必须确认 m7a 完全退出（重读 --status）──────────────
    # 检查目标：-AllBoundInstances → 所有已绑定实例（切号入口用）；-Binding → 该实例；
    # 仅 -M7AExe → 该 exe（测试替身）；都没有 → 退回所有已绑定实例（绝不依赖硬编码默认路径）。
    if ($AllBoundInstances) {
        $idleState = Get-M7AAssistantIdleState -AllBoundInstances -RegistryPath $RegistryPath -M7AExe $M7AExe -M7APrefixArgs $M7APrefixArgs
    } elseif ($null -ne $Binding) {
        $idleState = Get-M7AAssistantIdleState -Binding $Binding -M7AExe $M7AExe -M7APrefixArgs $M7APrefixArgs
    } else {
        $idleState = Get-M7AAssistantIdleState -M7AExe $M7AExe -M7APrefixArgs $M7APrefixArgs
    }
    $base['StatusIdle'] = [bool]$idleState.Idle

    # ── (5/6) 纯决策（每种原因单独成句，绝不混成一句）────────────────────
    $elig = Test-M7ACredRenewalEligibility -VerdictCode $VerdictCode -Reason $Reason -ExitCode $ExitCode `
        -UidMatch $uidMatch -AssistantIdle ([bool]$idleState.Idle) `
        -AssistantIdleDetail $idleState.Detail -ExpectedUidText $ExpectedUid -ActualUidText ([string]$CurrentUid)
    if (-not $elig.Renew) {
        $base['Reason'] = $elig.Reason
        $base['ReasonCategory'] = $elig.Category
        Write-M7ACredRenewalLog -Base $base -Outcome '不续期'
        return [pscustomobject]$base
    }

    # ── (3)(4) 捕获（New-StarRailCredSnapshot = core\Capture-Account.ps1 同一路径；只读注册表）──
    # 游戏在跑 → 带 -Force 过「进程在跑」护栏（紧接着就关游戏，抓到的是稳定值）；
    # **-ExpectedUid 硬校验绝不绕过**（New-StarRailCredSnapshot 的 UID 校验不受 -Force 影响）。
    $capturedAt = [datetime]::UtcNow
    $base['CapturedAtUtc'] = $capturedAt.ToString('yyyy-MM-ddTHH:mm:ss.fffZ', [System.Globalization.CultureInfo]::InvariantCulture)
    $snapName = 'A_' + $ExpectedUid + '_' + (Get-Date).ToString('yyyyMMdd-HHmmss')
    $forceCapture = [bool]$gameRunning
    try {
        if ($null -ne $CaptureImpl) {
            $snap = & $CaptureImpl @{ Name = $snapName; ExpectedUid = $ExpectedUid; OutDir = $OutDir; Force = $forceCapture }
        } else {
            . (Join-Path $PSScriptRoot '../../lib/LoginGuard.ps1')
            if($ProofToken -cnotmatch '^[a-f0-9]{32}$' -or ![IO.File]::Exists((Join-Path $script:M7AModuleRoot "out/renewal-claims/$ProofToken"))){throw '未确认交棒凭证处理权'}
            Assert-CruiseReady (Split-Path $script:M7AModuleRoot) "R:$ExpectedUid"
            $captureLock=Enter-CruiseIndexLock $OutDir $ExpectedUid
            try {
            Start-CruiseIndex $OutDir $ExpectedUid "$snapName.lkcred"
            $snap = New-StarRailCredSnapshot -Name $snapName -ExpectedUid $ExpectedUid -OutDir $OutDir -Scope Identity -Force:$forceCapture
            Seal-CruiseIndex $OutDir $ExpectedUid "$snapName.lkcred"
            } finally {$captureLock.Dispose()}
        }
        $base['SnapshotPath'] = [string](Get-M7AJsonProp $snap 'Path' '')
        $base['ValueCount'] = Get-M7AJsonProp $snap 'ValueCount' $null
        $base['Renewed'] = $true
        $base['ReasonCategory'] = 'RENEWED'
        $base['Reason'] = '已续期（' + $elig.Reason + '）'
        Write-M7ACredRenewalLog -Base $base -Outcome '已续期'
    } catch {
        # 捕获失败原因按真实类别分开（绝不笼统前缀、绝不混成一句）
        $cls = Get-M7ACredCaptureFailureCategory -Message $_.Exception.Message -ExpectedUid $ExpectedUid -ActualUid ([string]$CurrentUid)
        $base['ReasonCategory'] = $cls.Category
        $base['Reason'] = $cls.Text
        Write-M7ACredRenewalLog -Base $base -Outcome '捕获失败'
        return [pscustomobject]$base
    }
    return [pscustomobject]$base
}

function Write-M7ACredRenewalLog {
    <#
    .SYNOPSIS
        续期日志（logs\cred-renew-*.log）：所有路径（已续期/不续期/捕获失败）都如实记录
        capturedAtUtc/targetUid/expectedUid/actualUid/gameRunning/forceCapture/path/valueCount/
        reasonCategory/reason；**绝不含凭证明文**，且标注零注册表写入。
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object] $Base,
        [Parameter(Mandatory)][string] $Outcome
    )
    try {
        $logDirR = Join-Path $script:M7AModuleRoot 'logs'
        if (-not (Test-Path -LiteralPath $logDirR)) { New-Item -ItemType Directory -Path $logDirR -Force | Out-Null }
        $logFileR = Join-Path $logDirR ('cred-renew-' + (Get-Date).ToString('yyyyMMdd') + '.log')
        $gr = if ($null -eq $Base.GameRunningAtCapture) { 'unknown' } elseif ([bool]$Base.GameRunningAtCapture) { 'true' } else { 'false' }
        $vc = if ($null -eq $Base.ValueCount) { '' } else { [string]$Base.ValueCount }
        $lineR = '[' + (Get-Date).ToString('yyyy-MM-dd HH:mm:ss') + '] 续期 ' + $Outcome +
            ' capturedAtUtc=' + $Base.CapturedAtUtc +
            ' targetUid=' + $Base.TargetUid + ' expectedUid=' + $Base.ExpectedUid + ' actualUid=' + $Base.ActualUid +
            ' gameRunning=' + $gr + ' path=' + $Base.SnapshotPath + ' valueCount=' + $vc +
            ' reasonCategory=' + $Base.ReasonCategory + ' reason=' + $Base.Reason +
            '（只读注册表，零注册表写入；无凭证明文）'
        Add-Content -LiteralPath $logFileR -Value $lineR -Encoding utf8NoBOM
    } catch { }
}

#endregion

#region ── 批跑收尾续期（Run-AllAccounts：全部成功 → 先续期、再退出游戏）─────

function Invoke-M7AFinalRenewal {
    <#
    .SYNOPSIS
        批跑收尾续期：全部账号成功跑完后、**退出游戏之前**，给「最后一个账号」补一次自动续期
        （顺序「先续期、再关游戏」，与 Switch-Account 阶段 0a「先续期、后切号」一致）。
    .DESCRIPTION
        前置校验（任一不过 → 不续期并写明原因，绝不存错号）：
          1) -NoFinalRenewal → 直接跳过，绝不调用续期（等价于没有这次收尾续期）；
          2) 读注册表 Get-StarRailLiveUid：当前登录 UID 必须等于最后一个账号 UID；
          3) 读 out\handoff-last-result.json：其 TargetUid 必须等于最后一个账号 UID，
             并用其中的 VerdictCode/Reason/ExitCode 作为续期判定输入（文件缺失 / 读不出 /
             TargetUid 对不上 → 不续期并写明原因）。
        续期**复用 Invoke-M7ACredRenewal**（-TargetUid / -ExpectedUid / -CurrentUid 都用最后一个
        账号的 UID；「小助手完全退出」检查用 -AllBoundInstances = 所有已绑定实例都空闲，与
        Switch-Account 阶段 0a 的传法一致）。续期失败 / 被拒不改变批跑成败与退出码 ——
        返回对象如实回报，由调用方只记日志后照常走退出游戏。
    .PARAMETER RenewImpl
        测试替身（scriptblock，接收单个 hashtable
        @{TargetUid;ExpectedUid;VerdictCode;Reason;ExitCode;CurrentUid;OutDir;AllBoundInstances;RegistryPath;GameRunningProbe}
        并返回与 Invoke-M7ACredRenewal 同形的对象）；缺省走真实 Invoke-M7ACredRenewal。
        **单元测试必须传替身，绝不真的捕获凭证。**
    .PARAMETER GameRunningProbe
        测试替身（透传给 Invoke-M7ACredRenewal 的 -GameRunningProbe：捕获时游戏是否在跑）；缺省查 StarRail 进程。
    .PARAMETER LiveUidProbe
        测试替身（scriptblock，返回当前登录 UID 字符串）；缺省读注册表 Get-StarRailLiveUid。
    .OUTPUTS
        PSCustomObject：Performed/Renewed/Skipped/Reason/ReasonCategory/LastAccountUid/LiveUid/
        TargetUid/ActualUid/SnapshotFileName/SnapshotPath/ValueCount/GameRunningAtCapture/
        CapturedAtUtc/HandoffVerdictCode/HandoffExitCode/HandoffReason
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][ValidatePattern('^\d+$')][string] $LastAccountUid,
        [Parameter()][string] $RegistryPath = '',
        [Parameter()][string] $OutDir,
        [Parameter()][string] $ResultPath,
        [Parameter()][string] $ExpectedToken,
        [Parameter()][switch] $NoFinalRenewal,
        [Parameter()][scriptblock] $RenewImpl,
        [Parameter()][scriptblock] $GameRunningProbe,
        [Parameter()][scriptblock] $LiveUidProbe
    )

    if ([string]::IsNullOrWhiteSpace($OutDir)) { $OutDir = Join-Path $script:M7AModuleRoot 'out\srcreds' }
    if ([string]::IsNullOrWhiteSpace($ResultPath)) { $ResultPath = Join-Path $script:M7AModuleRoot 'out\handoff-last-result.json' }

    $base = [ordered]@{
        Performed            = $false
        Renewed              = $false
        Skipped              = $false
        Reason               = ''
        ReasonCategory       = ''
        LastAccountUid       = $LastAccountUid
        LiveUid              = ''
        TargetUid            = ''
        ActualUid            = ''
        SnapshotFileName     = ''
        SnapshotPath         = ''
        ValueCount           = $null
        GameRunningAtCapture = $null
        CapturedAtUtc        = ''
        HandoffVerdictCode   = ''
        HandoffExitCode      = $null
        HandoffReason        = ''
    }

    # ── 1) -NoFinalRenewal → 跳过（替身/真实续期都不会被调用）──────────────
    if ($NoFinalRenewal) {
        $base['Skipped'] = $true
        $base['ReasonCategory'] = 'SKIPPED'
        $base['Reason'] = '收尾续期已跳过（指定 -NoFinalRenewal），本次不做任何续期动作。'
        return [pscustomobject]$base
    }

    # ── 2) 当前登录 UID 必须等于最后一个账号 UID（读注册表确认，绝不存错号）──
    $liveUid = ''
    try {
        if ($null -ne $LiveUidProbe) { $liveUid = [string](& $LiveUidProbe) }
        else { $liveUid = [string](Get-StarRailLiveUid) }
    }
    catch { $liveUid = '' }
    $base['LiveUid'] = $liveUid
    if ([string]::IsNullOrWhiteSpace($liveUid) -or $liveUid -ne $LastAccountUid) {
        $base['ReasonCategory'] = 'UID_MISMATCH'
        $base['Reason'] = "当前登录 UID 与最后一个账号 UID 不一致（当前=$liveUid，最后一个账号=$LastAccountUid）：不续期，绝不存错号。"
        return [pscustomobject]$base
    }

    # ── 3) 交棒结论（out\handoff-last-result.json）：TargetUid 必须等于最后一个账号 UID ──
    $verdictCode = ''
    $verdictExit = $null
    $verdictReason = ''
    try {
        if (-not (Test-Path -LiteralPath $ResultPath)) {
            $base['ReasonCategory'] = 'HANDOFF_MISSING'
            $base['Reason'] = "交棒结论文件不存在（$ResultPath），无法确认最后一个账号的交棒结论：不续期。"
            return [pscustomobject]$base
        }
        $r = Get-Content -LiteralPath $ResultPath -Raw -Encoding utf8 | ConvertFrom-Json
        if(!$RenewImpl -and (!$ExpectedToken -or $r.RunToken -cne $ExpectedToken -or $r.RenewalDisabled)){throw '交棒实例不匹配'}
        if ($r.RecordVerified -isnot [bool] -or !$r.RecordVerified -or $r.AccountUidInRecord -cne $LastAccountUid) {throw '交棒证据不完整'}
        $tUid = [string](Get-M7AJsonProp $r 'TargetUid' '')
        $verdictCode = [string](Get-M7AJsonProp $r 'VerdictCode' '')
        $verdictExit = Get-M7AJsonProp $r 'ExitCode' $null
        $verdictReason = [string](Get-M7AJsonProp $r 'Reason' '')
        $base['HandoffVerdictCode'] = $verdictCode
        $base['HandoffExitCode'] = $verdictExit
        $base['HandoffReason'] = $verdictReason
        if ($tUid -ne $LastAccountUid) {
            $base['ReasonCategory'] = 'HANDOFF_MISMATCH'
            $base['Reason'] = "交棒结论文件里的 TargetUid 与最后一个账号 UID 不一致（文件 TargetUid=$tUid，最后一个账号=$LastAccountUid）：不续期。"
            return [pscustomobject]$base
        }
        if ([string]::IsNullOrWhiteSpace($verdictCode)) {
            $base['ReasonCategory'] = 'HANDOFF_INVALID'
            $base['Reason'] = "交棒结论文件里没有可用的 VerdictCode（$ResultPath）：不续期。"
            return [pscustomobject]$base
        }
    }
    catch {
        $base['ReasonCategory'] = 'HANDOFF_INVALID'
        $base['Reason'] = '交棒结论文件无法读取（' + $_.Exception.Message + '）：不续期。'
        return [pscustomobject]$base
    }

    # ── 4) 复用 Invoke-M7ACredRenewal（-AllBoundInstances：所有已绑定实例都空闲才续）──
    $exitCodeInt = 0
    if ($null -ne $verdictExit) { try { $exitCodeInt = [int]$verdictExit } catch { $exitCodeInt = 0 } }
    $callArgs = @{
        TargetUid         = $LastAccountUid
        ExpectedUid       = $LastAccountUid
        VerdictCode       = $verdictCode
        Reason            = $verdictReason
        ExitCode          = $exitCodeInt
        CurrentUid        = $LastAccountUid
        OutDir            = $OutDir
        AllBoundInstances = $true
    }
    if (-not [string]::IsNullOrWhiteSpace($RegistryPath)) { $callArgs['RegistryPath'] = $RegistryPath }
    if ($null -ne $GameRunningProbe) { $callArgs['GameRunningProbe'] = $GameRunningProbe }

    try {
        if ($null -ne $RenewImpl) {
            $renew = & $RenewImpl $callArgs
        }
        else {
            $renew = Invoke-M7ACredRenewal @callArgs -ProofToken $ExpectedToken
        }
    }
    catch {
        $base['ReasonCategory'] = 'RENEW_ERROR'
        $base['Reason'] = '收尾续期异常（不影响批跑成败）：' + $_.Exception.Message
        return [pscustomobject]$base
    }

    # ── 5) 结果如实透传 ───────────────────────────────────────────────────
    $base['Performed'] = $true
    $base['Renewed'] = [bool](Get-M7AJsonProp $renew 'Renewed' $false)
    $base['Reason'] = [string](Get-M7AJsonProp $renew 'Reason' '')
    $base['ReasonCategory'] = [string](Get-M7AJsonProp $renew 'ReasonCategory' '')
    $base['TargetUid'] = [string](Get-M7AJsonProp $renew 'TargetUid' $LastAccountUid)
    $base['ActualUid'] = [string](Get-M7AJsonProp $renew 'ActualUid' '')
    $base['SnapshotPath'] = [string](Get-M7AJsonProp $renew 'SnapshotPath' '')
    if (-not [string]::IsNullOrWhiteSpace($base['SnapshotPath'])) {
        try { $base['SnapshotFileName'] = [System.IO.Path]::GetFileName($base['SnapshotPath']) }
        catch { $base['SnapshotFileName'] = [string]$base['SnapshotPath'] }
    }
    $base['ValueCount'] = Get-M7AJsonProp $renew 'ValueCount' $null
    $base['GameRunningAtCapture'] = Get-M7AJsonProp $renew 'GameRunningAtCapture' $null
    $base['CapturedAtUtc'] = [string](Get-M7AJsonProp $renew 'CapturedAtUtc' '')
    return [pscustomobject]$base
}

#endregion

#region ── 交棒主流程（第 2 段 ⑦⑧⑨ + 第 3 段 ⑩⑪）──────────────────────────

function Test-CruiseRunRecord($Record,$Task,$Uid,$Code,[datetime]$From,[datetime]$To) {
    if(!$Record -or !$Record.RunId -or $Record.TaskName -cne $Task -or
       !$Record.AccountUid -or $Record.AccountUid -cne $Uid -or $null -eq $Record.ExitCode -or
       $Record.ExitCode -ne $Code -or !$Record.RunLogPath -or !$Record.StartedAt -or !$Record.EndedAt){return $false}
    try {
        $start=([datetimeoffset]$Record.StartedAt).UtcDateTime
        $end=([datetimeoffset]$Record.EndedAt).UtcDateTime
        $log=Get-Item -LiteralPath $Record.RunLogPath -ErrorAction Stop
        return $start -ge $From.AddSeconds(-1) -and $end -ge $start -and $end -le $To.AddSeconds(2) -and
            $log.Length -gt 0 -and !$log.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -and
            $log.LastWriteTimeUtc -ge $From.AddSeconds(-1) -and $log.LastWriteTimeUtc -le $To.AddSeconds(2)
    } catch { return $false }
}
function Invoke-M7AHandoff {
    <#
    .SYNOPSIS
        交棒主流程：
          ⑦ `m7a.exe <任务ID> --account <目标UID> --after-finish None --non-interactive --json` 启动；
          ⑧ 实时把 m7a 输出转发到日志面板（Write-Host 逐行）；
          ⑨ 退出码 + JSON 运行记录判结果；
          ⑩ 跑完**不**关游戏、**不**立刻切下一个账号（收尾**不捕获**：自动续期改挂「切下一个账号」
            入口，先续期、后切号、抓完即关游戏，见 Invoke-M7ACredRenewal）；
          ⑪ 只回报结果。
    .DESCRIPTION
        前置校验顺序（UID 校验在任何 m7a 任务调用之前，保证「UID 不符 → 没有调用 m7a」）：
          1) 命令拼装 + 三条护栏硬拦截（纯内存）；
          2) 实例护栏（一账号一实例）：解析/校验失败 → VerdictCode=INSTANCE_INVALID，
             绝不调用 m7a、直接保存结果返回；
          3) 交棒前 UID 强制校验（读注册表）；
          4) 阶段互斥（与切号阶段不重叠，PhaseLock）；
          5) 单实例护栏（--status 的 active_run/gui_running）+ first_run_completed；
             + 实例一致性复核（--status 的 install_dir 必须与绑定 installDir 一致）；
          6) 任务 ID 必须在 --list --json 列表里。
        -DryRun：只做上面校验并返回将要执行的完整命令行，**绝不启动 m7a 任务**。
        -Binding / -RegistryPath：指定（或按 TargetUid 解析）本次交棒用的小助手实例；
        结果对象含 InstanceDisplayName/InstanceExe/InstanceInstallDir/InstanceDataDir/
        InstanceViaGlobalDefault；日志行标明实例名（[实例] <显示名> ← <exe>）。
    .PARAMETER NoCredRenewal
        本次不做续期判定回报（收尾本来就不捕获；自动续期在「切下一个账号」入口执行）。
    .PARAMETER RenewalCaptureImpl
        设计更正后收尾不再捕获，本参数仅保留兼容（不再被使用）。
    .OUTPUTS
        PSCustomObject 交棒结果（同时落盘 out\handoff-last-result.json）
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9][A-Za-z0-9_\-]*$')][string] $TaskId,
        [Parameter(Mandatory)][ValidatePattern('^\d+$')][string] $TargetUid,
        [Parameter()][ValidateRange(0.01, 1440)][double] $TimeoutMinutes = 60,
        [Parameter()][switch] $DryRun,
        [Parameter()][switch] $DegradeFromInWorld,
        [Parameter()][AllowEmptyString()][string] $M7AExe = '',
        [Parameter()][AllowEmptyCollection()][string[]] $M7APrefixArgs = @(),
        [Parameter()][AllowNull()][object] $Binding,
        [Parameter()][AllowEmptyString()][string] $RegistryPath = '',
        [Parameter()][string] $ResultPath,
        [Parameter()][switch] $NoCredRenewal,
        [Parameter()][scriptblock] $RenewalCaptureImpl
    )

    if ([string]::IsNullOrWhiteSpace($ResultPath)) {
        $ResultPath = Join-Path $script:M7AModuleRoot 'out\handoff-last-result.json'
    }

    $startedAtUtc = [datetime]::UtcNow
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $entryFile=Join-Path $script:M7AModuleRoot 'out/enter-game-last-result.json'
    $entryHash=if([IO.File]::Exists($entryFile)){(Get-FileHash -LiteralPath $entryFile -Algorithm SHA256).Hash}
    $result = [ordered]@{
        RunToken=[guid]::NewGuid().ToString('N')
        EntryDigest=$entryHash
        RenewalDisabled=[bool]($NoCredRenewal -or $DryRun -or $DegradeFromInWorld)
        TaskId                     = $TaskId
        TaskName                   = ''
        TargetUid                  = $TargetUid
        UidActual                  = ''
        UidMatch                   = $null
        DryRun                     = [bool]$DryRun
        DegradePath                = if ($DegradeFromInWorld) { 'b（InWorld 未达成，交棒给小助手自己进去；UID 校验照常）' } else { '' }
        CommandPreview             = ''
        InstanceDisplayName        = ''
        InstanceExe                = ''
        InstanceInstallDir         = ''
        InstanceDataDir            = ''
        InstanceViaGlobalDefault   = $false
        ExitCode                   = $null
        VerdictCode                = ''
        Verdict                    = ''
        Action                     = ''
        AbortNoRetry               = $false
        ManualInspection           = $false
        Reason                     = ''
        ErrorText                  = ''
        Status                     = ''
        RunId                      = ''
        RunJsonPath                = ''
        RunLogPath                 = ''
        Screenshot                 = ''
        ElapsedSeconds             = 0.0
        RecordDurationSeconds      = $null
        TimeoutMinutes             = $TimeoutMinutes
        TimeoutNotified            = $false
        TimeoutAction              = '到点只提示、绝不 kill；用户可手动「停止」（m7a --control current stop）'
        AccountSwitchLineFound     = $false
        AccountSwitchLine          = ''
        AccountSwitchMethod        = ''
        AccountUidInRecord         = ''
        RecordVerified             = $false
        InAccountFlowLineCount     = 0
        VerifyOnlyLineFound        = $false
        RegistryWritesDuringHandoff = $null
        AuditClean                 = $null
        StartedAtUtc               = $startedAtUtc.ToString('yyyy-MM-ddTHH:mm:ss.fffZ', [System.Globalization.CultureInfo]::InvariantCulture)
        EndedAtUtc                 = ''
        # 自动续期（2026-12-11 设计更正）：改挂「切下一个账号」入口（先续期、后切号）；
        # m7a 收尾**不捕获**（游戏还在跑时抓到的是过渡态），此处只如实回报判定结果。
        CredRenewalAttempted       = $false
        CredRenewed                = $false
        CredRenewalReason          = ''
        CredRenewalSnapshotPath    = ''
        CredRenewalValueCount      = $null
        CredRenewalGameRunning     = $null
        # 第 3 段 ⑩：仍然**不**关游戏、**不**立刻切下一个账号（收尾不捕获、不写 .lkcred）
        PostActions                = [ordered]@{ CloseGame = $false; SwitchNextAccount = $false; AutoRenewCred = $false }
        ResultPath                 = $ResultPath
    }

    function Save-HandoffResult {
        $result['ElapsedSeconds'] = [math]::Round($sw.Elapsed.TotalSeconds, 2)
        $result['EndedAtUtc'] = [datetime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ss.fffZ', [System.Globalization.CultureInfo]::InvariantCulture)
        try {
            $outDirH = Split-Path -Parent $ResultPath
            if (-not (Test-Path -LiteralPath $outDirH)) { New-Item -ItemType Directory -Path $outDirH -Force | Out-Null }
            Set-Content -LiteralPath $ResultPath -Value ([pscustomobject]$result | ConvertTo-Json -Depth 6) -Encoding utf8NoBOM
        } catch { }
        return [pscustomobject]$result
    }

    # ── 1) 命令拼装 + 三条护栏硬拦截（纯内存，不碰 m7a）──────────────────
    $argList = $null
    try {
        $argList = Get-M7AHandoffArgumentList -TaskId $TaskId -TargetUid $TargetUid
        Assert-M7AHandoffArgsSafe -Arguments $argList
    } catch {
        $result['VerdictCode'] = 'ARG_REJECTED'
        $result['Verdict'] = '命令行被护栏硬拦截，拒绝执行'
        $result['Action'] = $_.Exception.Message
        Write-Host ('[护栏] ' + $_.Exception.Message)
        return (Save-HandoffResult)
    }

    # ── 2) 实例护栏（一账号一实例；解析/校验失败绝不调用 m7a）────────────
    # 未显式传 -Binding 且 -RegistryPath（清单）可用时按 -TargetUid 解析绑定；
    # 显式 -Binding 直接校验；都没有且 -M7AExe 也为空 → 拒绝（不猜实例）。
    $instanceBinding = $null
    try {
        if ($PSBoundParameters.ContainsKey('Binding') -and $null -ne $Binding) {
            $checkB = Test-StarRailM7ABinding -Binding $Binding -Owner "账号 $TargetUid"
            if (-not $checkB.Ok) { throw (@($checkB.Issues) -join ' ') }
            $instanceBinding = ConvertTo-M7ABindingObject -Binding $Binding -Owner "账号 $TargetUid"
            $viaDefaultB = [bool](Get-M7AJsonProp $Binding 'ViaGlobalDefault' $false)
        } elseif (-not [string]::IsNullOrWhiteSpace($RegistryPath)) {
            $resolvedB = Resolve-M7AAccountBinding -TargetUid $TargetUid -RegistryPath $RegistryPath
            $instanceBinding = ConvertTo-M7ABindingObject -Binding $resolvedB -Owner "账号 $TargetUid"
            $viaDefaultB = [bool]$resolvedB.ViaGlobalDefault
        } elseif ([string]::IsNullOrWhiteSpace($M7AExe)) {
            throw "未指定小助手实例：账号 $TargetUid 没有绑定实例，也没有设置全局默认实例。请在账号清单里绑定，或用 Manage-Accounts.ps1 -Action BindInstance 绑定。"
        } else {
            $viaDefaultB = $false   # 测试替身/显式 -M7AExe 覆盖：不解析清单，无实例元数据
        }
    } catch {
        $result['VerdictCode'] = 'INSTANCE_INVALID'
        $result['Verdict'] = '小助手实例解析/校验失败，拒绝执行（未调用 m7a）'
        $result['Action'] = $_.Exception.Message
        Write-Host ('[实例] ' + $_.Exception.Message)
        return (Save-HandoffResult)
    }

    $inv = Resolve-M7AInvocation -Binding $instanceBinding -M7AExe $M7AExe -M7APrefixArgs $M7APrefixArgs `
        -OwnerText "账号 $TargetUid"
    $result['InstanceDisplayName'] = $inv.DisplayName
    $result['InstanceExe'] = $inv.Exe
    $result['InstanceInstallDir'] = $inv.InstallDir
    $result['InstanceDataDir'] = $inv.DataDir
    $result['InstanceViaGlobalDefault'] = [bool]$inv.ViaGlobalDefault
    if ($null -ne $instanceBinding) {
        $viaText = if ($viaDefaultB) { '（经全局默认实例解析）' } else { '' }
        Write-Host ("[实例] $($inv.DisplayName)$viaText ← $($inv.Exe)")
        if (-not [string]::IsNullOrWhiteSpace($inv.DataDir)) {
            Write-Host ("[实例] --data-dir $($inv.DataDir)（独立数据目录，透传给所有子命令）")
        }
    }
    $preview = Get-M7ACommandPreview -Exe $inv.Exe -Arguments $argList -PrefixArgs $inv.PrefixArgs
    $result['CommandPreview'] = $preview

    # ── 2) 交棒前 UID 强制校验（读注册表；**未调用 m7a**）────────────────
    try {
        $uidCheck = Assert-M7AHandoffUid -TargetUid $TargetUid
        $result['UidActual'] = $uidCheck.CurrentUid
        $result['UidMatch'] = $true
        Write-Host ("[护栏] 交棒前 UID 校验通过：当前登录 UID=$($uidCheck.CurrentUid) == 目标 UID=$TargetUid")
    } catch {
        $result['VerdictCode'] = 'UID_MISMATCH_ABORT'
        $result['Verdict'] = '交棒前 UID 不符，已中止（未调用 m7a）'
        $result['Action'] = $_.Exception.Message
        $result['UidMatch'] = $false
        try { $result['UidActual'] = [string](Get-StarRailLiveUid) } catch { }
        Write-Host ('[护栏] ' + $_.Exception.Message)
        return (Save-HandoffResult)
    }

    # ── 3) 阶段互斥（与我们的切号阶段永不重叠）──────────────────────────
    try {
        Assert-StarRailPhaseAllows -Operation 'StartHandoff'
    } catch {
        $result['VerdictCode'] = 'PHASE_CONFLICT'
        $result['Verdict'] = '阶段互斥锁拒绝：另一阶段正在进行'
        $result['Action'] = $_.Exception.Message
        Write-Host ('[护栏] ' + $_.Exception.Message)
        return (Save-HandoffResult)
    }

    # ── 4) 单实例护栏（m7a --status 只读；**不读** runs_dir\active.json）──
    $status = $null
    try {
        $status = Get-M7AStatus -M7AExe $inv.Exe -M7APrefixArgs $inv.PrefixArgs
    } catch {
        $result['VerdictCode'] = 'STATUS_QUERY_FAILED'
        $result['Verdict'] = '无法读取 m7a --status，拒绝开始'
        $result['Action'] = $_.Exception.Message
        return (Save-HandoffResult)
    }
    # ── 4b) 实例一致性复核：--status 的 install_dir 必须与绑定的 installDir 一致 ──
    # （有绑定才比对；--status 未报告 install_dir 时跳过。测试替身若同时带绑定也要比对 ——
    #  这是 T29 的实例护栏取证点。）
    if ($null -ne $instanceBinding) {
        $reportedInstallDir = [string](Get-M7AJsonProp $status 'install_dir' '')
        if (-not [string]::IsNullOrWhiteSpace($reportedInstallDir)) {
            $normReported = Get-M7ANormalizedPath -Path $reportedInstallDir
            $normExpected = Get-M7ANormalizedPath -Path $instanceBinding.installDir
            if (-not [string]::Equals($normReported, $normExpected, [System.StringComparison]::OrdinalIgnoreCase)) {
                $result['VerdictCode'] = 'INSTANCE_INVALID'
                $result['Verdict'] = '小助手实例一致性复核失败：--status 返回的 install_dir 与绑定不一致，拒绝执行（未发起任务）'
                $result['Action'] = "m7a --status 返回的 install_dir 与账号 $TargetUid 绑定的实例不一致：期望 '$normExpected'，实际 '$normReported'。请核对绑定（Manage-Accounts.ps1 -Action BindInstance）或确认没有改过小助手安装目录。"
                Write-Host ('[实例] ' + $result['Action'])
                return (Save-HandoffResult)
            }
        }
    }
    $single = Test-M7ASingleInstanceAvailable -Status $status
    Write-Host ('[护栏] ' + $single.Message)
    if (-not $single.Allowed) {
        $result['VerdictCode'] = 'SINGLE_INSTANCE_BLOCKED'
        $result['Verdict'] = '小助手已有任务/界面在跑，拒绝开始（单实例护栏）'
        $result['Action'] = $single.Message
        return (Save-HandoffResult)
    }
    $firstRun = [bool](Get-M7AJsonProp $status 'first_run_completed' $true)
    if (-not $firstRun) {
        $result['VerdictCode'] = 'FIRST_RUN_UNCONFIRMED'
        $result['Verdict'] = '小助手首次使用尚未确认，拒绝开始'
        $result['Action'] = '请用户本人打开 March7th Launcher.exe 阅读并确认免责声明（不得代确认、不得改文件绕过）。'
        return (Save-HandoffResult)
    }
    $runsDir = [string](Get-M7AJsonProp $status 'runs_dir' '')

    # ── 5) 任务 ID 必须在 --list --json 列表里（只读）───────────────────
    try {
        $tasks = Get-M7ATaskList -M7AExe $inv.Exe -M7APrefixArgs $inv.PrefixArgs
        $names = @($tasks | ForEach-Object { $_.Id })
        if ($names.Count -gt 0 -and ($names -notcontains $TaskId)) {
            $result['VerdictCode'] = 'TASK_NOT_FOUND'
            $result['Verdict'] = "任务 ID '$TaskId' 不在 m7a --list 列表里"
            $result['Action'] = '请在任务下拉里重新选择（列表来自 m7a.exe --list --json）。'
            return (Save-HandoffResult)
        }
    } catch {
        Write-Host ('[提示] 读取任务列表失败（继续按给定 TaskId 执行）：' + $_.Exception.Message)
    }

    # ── DryRun：只打印将要执行的命令行，绝不启动 m7a 任务 ────────────────
    if ($DryRun) {
        Write-Host '[DryRun] 校验全部通过。以下为「将要执行」的完整命令行（本次绝不启动 m7a 任务）：'
        Write-Host ('[DryRun] ' + $preview)
        $result['VerdictCode'] = 'DRY_RUN'
        $result['Verdict'] = 'DryRun：只校验 + 打印命令行，未启动任何 m7a 任务'
        $result['Action'] = '真跑时去掉 -DryRun。'
        return (Save-HandoffResult)
    }

    # ── 6) 真跑（本工程任何路径都绝不自动重试）──────────────────────────
    $token = $null
    try {
        $token = Enter-StarRailPhaseLock -Phase 'HandoffRunning' -Owner ("core\Handoff.ps1 task=" + $TaskId)
    } catch {
        $result['VerdictCode'] = 'PHASE_CONFLICT'
        $result['Verdict'] = '阶段互斥锁拒绝：另一阶段正在进行'
        $result['Action'] = $_.Exception.Message
        return (Save-HandoffResult)
    }

    try {
        Write-Host ('[交棒] 启动：' + $preview)
        Write-Host '[交棒] 小助手运行期间会接管键盘鼠标并切到游戏前台；本软件不再弹任何抢焦点的对话框。'

        $t0 = [datetime]::UtcNow
        $watchDir=[IO.Directory]::CreateDirectory((Join-Path $script:M7AModuleRoot 'out/assistant-watch')).FullName
        $progressPath=if([string]::IsNullOrWhiteSpace($runsDir)){$watchDir}else{$runsDir}
        $run = Invoke-M7ANativeCommand -Exe $inv.Exe -PrefixArgs $inv.PrefixArgs -Arguments $argList `
            -ProgressDir $progressPath -WatchDir $watchDir -TimeoutSeconds ($TimeoutMinutes * 60) `
            -ExitGraceSeconds 5 `
            -OnLine ({ param($line) Write-Host ('[m7a] ' + $line) }) `
            -OnStdErrLine ({ param($line) Write-Host ('[m7a][err] ' + $line) }) `
            -OnTimeout ({ param($elapsed) Write-Host ("[提示] 交棒已超过 {0:N1} 分钟超时上限：已请求停止，未确认退出时保留现场。用户可点「停止」走 m7a --control current stop。" -f ($elapsed / 60)) })
        $t1 = [datetime]::UtcNow

        $result['ExitCode'] = $run.ExitCode
        $result['TimeoutNotified'] = $run.TimeoutNotified

        # ── ⑨ 退出码 + JSON 运行记录判结果（不猜日志）──────────────────
        $record = $null
        for ($i = $run.StdOut.Count - 1; $i -ge 0; $i--) {
            $t = ([string]$run.StdOut[$i]).Trim()
            if ($t.StartsWith('{') -and $t.EndsWith('}')) {
                try {
                    $record = ConvertFrom-M7ARunRecord -JsonText $t -RunsDir $runsDir
                    break
                } catch { }
            }
        }
        $reasonText = ''; $errorText = ''
        if ($null -ne $record) {
            $result['AccountUidInRecord'] = $record.AccountUid
            $result['TaskName'] = $record.TaskName
            $result['Status'] = $record.Status
            $result['Reason'] = $record.Reason
            $result['ErrorText'] = $record.ErrorText
            $result['RunId'] = $record.RunId
            $result['RunJsonPath'] = $record.RunJsonPath
            $result['RunLogPath'] = $record.RunLogPath
            $result['Screenshot'] = $record.Screenshot
            $result['RecordDurationSeconds'] = $record.DurationSeconds
            $reasonText = $record.Reason
            $errorText = $record.ErrorText
        } else {
            $result['TaskName'] = $TaskId
            $result['ErrorText'] = '未在输出末行找到 JSON 运行记录（异常，需人工看输出）'
        }

        $verdict = Get-M7AExitCodeVerdict -ExitCode ([int]$run.ExitCode) -Reason $reasonText -ErrorText $errorText
        $result['VerdictCode'] = $verdict.VerdictCode
        $result['Verdict'] = $verdict.Verdict
        $result['Action'] = $verdict.Action
        $result['AbortNoRetry'] = $verdict.AbortNoRetry
        $result['ManualInspection'] = $verdict.ManualInspection

        # ── 业务级卡死保护（2026-12-12 真实卡死修复）：输出读取停滞且没拿到末行 JSON 运行记录 ──
        # 触发条件（缺一不可）：本次读取以 ProcessExitedGrace（进程已退出但输出管道被孙进程/游戏
        # 占用，ExitGraceSeconds 后放弃等待）或 Timeout（超时后输出仍读不到头）结束，**且**
        # 没有拿到末行 JSON 运行记录。只要拿到了运行记录，上面「退出码 + JSON 运行记录」的判定
        # 就是最终结论，本段绝不覆盖。新结论让批跑按「失败即停」正常停下，绝不无限等待。
        if ($null -eq $record -and ($run.ExitReason -eq 'ProcessExitedGrace' -or $run.ExitReason -eq 'Timeout')) {
            $result['VerdictCode'] = 'HANDOFF_OUTPUT_STALLED'
            $result['Verdict'] = '交棒输出读取超时/进程已退出但未拿到运行记录（可能被游戏进程占用输出管道）'
            $result['Action'] = '去该账号实例的 userdata\logs\runs\ 看最新运行记录；确认小助手任务是否其实已完成（若已跑完请人工按成功处理并在日志里记录）；本轮批跑已停止，不会自动继续。' +
                "（如实细节：ExitReason=$($run.ExitReason)，GraceWaitedSeconds=$($run.GraceWaitedSeconds)（进程退出后连续这么多秒无新行已放弃等待输出管道），StdErrIncomplete=$($run.StdErrIncomplete)）"
            $result['AbortNoRetry'] = $true
            $result['ManualInspection'] = $true
            Write-Host ('[卡死保护] ' + $result['Verdict'] + ' → ' + $result['Action'])
        }

        # ── 交棒后铁证断言：运行日志绝不能出现「切换账号：」行 ─────────
        $switchMethod = ''   # 无运行记录/无运行日志时也必须有值（下面断言行要引用；StrictMode 下不许未赋值）
        if ($null -ne $record -and -not [string]::IsNullOrWhiteSpace($record.RunLogPath) -and (Test-Path -LiteralPath $record.RunLogPath)) {
            # 该实例的账号切换方式（游戏登录记录 game / 登录快照 snapshot），决定「切换账号」日志行如何判定
            $switchMethod = ''
            try { $switchMethod = [string](Get-M7AJsonProp (Get-M7AJsonProp $status 'accounts' $null) 'switch_methods' $null).cn } catch { $switchMethod = '' }
            if ($null -eq $switchMethod) { $switchMethod = '' }
            $switchCheck = Test-M7ARunLogAccountSwitch -Path $record.RunLogPath -SwitchMethod $switchMethod `
                -RecordAccountUid $record.AccountUid -TargetUid $TargetUid
            $result['AccountSwitchLineFound'] = $switchCheck.Found
            $result['AccountSwitchMethod'] = $switchMethod
            $result['RecordVerified'] = Test-CruiseRunRecord $record $TaskId $TargetUid $run.ExitCode $t0 $t1
            $result['InAccountFlowLineCount'] = @($switchCheck.InAccountFlowLines).Count
            $result['VerifyOnlyLineFound'] = $switchCheck.VerifyOnlyLineFound
            if ($switchCheck.Found) {
                $result['AccountSwitchLine'] = $(if ($switchCheck.UidMismatch) { "运行记录账号 UID=$($switchCheck.RecordAccountUid)" } else { (@($switchCheck.Lines) -join ' | ') })
                $result['VerdictCode'] = 'ACCOUNT_SWITCH_DETECTED'
                $result['Verdict'] = $(if ($switchCheck.UidMismatch) { '护栏失效（铁证）：运行记录的账号 UID 与目标 UID 不一致，小助手切到了别的账号' } else { '护栏失效（铁证）：运行日志出现「切换账号：」行，小助手执行了切号' })
                $result['Action'] = '立刻中止且绝不重试；必须报给用户人工检查（运行日志：' + $record.RunLogPath + '）。'
                $result['AbortNoRetry'] = $true
                $result['ManualInspection'] = $true
            } elseif ($switchCheck.VerifyOnlyLineFound) {
                Write-Host '[断言] 运行日志含旁证行「登录信息已写回，启动游戏后核对 UID」（只核对、不切换），且无「切换账号：」铁证行 ✓'
            }
        }
        Write-Host ("[断言] 「切换账号：」铁证行检测：Found=$($result['AccountSwitchLineFound'])（必须 False）；账号切换方式=$switchMethod；运行记录账号 UID=$($result['AccountUidInRecord'])；进入账号流程行=$($result['InAccountFlowLineCount']) 条（仅游戏登录记录方式放行）")

        # ── 审计断言：交棒区间内零注册表写入 ─────────────────────────────
        $audit = Test-M7AHandoffAuditInterval -From $t0 -To $t1 -TargetUid $TargetUid
        $result['RegistryWritesDuringHandoff'] = $audit.Writes
        $result['AuditClean'] = $audit.IsClean
        if(!$audit.IsClean -or $run.TimeoutNotified){$result['RecordVerified']=$false}
        if($run.TimeoutNotified -and $result['VerdictCode'] -in @('SUCCESS','TASK_FAILED')){
            $result['VerdictCode']='HANDOFF_OUTPUT_STALLED'
            $result['Verdict']='助手执行超时或无进展，未确认任务完成'
            $result['AbortNoRetry']=$true
            $result['ManualInspection']=$true
        }
        if ($record -and $record.AccountUid -and $record.AccountUid -cne $TargetUid){
            $result['VerdictCode']='ACCOUNT_SWITCH_DETECTED'
            $result['Verdict']='运行记录账号不匹配，禁止继续切号'
            $result['AbortNoRetry']=$true
            $result['ManualInspection']=$true
        }
        Write-Host ("[断言] 交棒区间注册表写入次数=$($audit.Writes)（必须 0）；审计干净=$($audit.IsClean)")
        if (-not $audit.ZeroWrites) {
            $result['VerdictCode'] = 'REGISTRY_WRITE_DETECTED'
            $result['Verdict'] = '护栏失效（严重）：交棒区间内检测到注册表写入'
            $result['Action'] = '立刻报给用户人工检查审计日志 logs\regwrite-*.jsonl；绝不自动重试。'
            $result['AbortNoRetry'] = $true
            $result['ManualInspection'] = $true
        }

        # 这里只判定资格，调用方在交棒结束后同步执行续期。
        if ($NoCredRenewal) {
            $result['CredRenewalReason'] = '未续期：本次指定 NoCredRenewal（用户可选关闭自动续期）。'
            Write-Host ('[续期] ' + $result['CredRenewalReason'])
        } else {
        $result['CredRenewalAttempted'] = $false
        try {
            $idleNow = Get-M7AAssistantIdleState -M7AExe $inv.Exe -M7APrefixArgs $inv.PrefixArgs
            $elig = Test-M7ACredRenewalEligibility -VerdictCode $result['VerdictCode'] -Reason $reasonText -ExitCode ([int]$run.ExitCode) `
                -UidMatch ([bool]$result['UidMatch']) -AssistantIdle ([bool]$idleNow.Idle) `
                -AssistantIdleDetail $idleNow.Detail -ExpectedUidText $TargetUid -ActualUidText ([string]$result['UidActual'])
            $deferNote = if ($elig.Renew) { '（仅判定资格，实际更新以收尾结果为准。）' } else { '' }
            $result['CredRenewalReason'] = $elig.Reason + $deferNote
            $result['CredRenewed'] = $false
            $result['PostActions']['AutoRenewCred'] = $false
            Write-Host ('[续期] ' + $result['CredRenewalReason'])
        } catch {
            $result['CredRenewalReason'] = '续期判定异常（已跳过，不影响交棒结果）：' + $_.Exception.Message
            Write-Host ('[续期] ' + $result['CredRenewalReason'])
        }
        }

        # ── ⑩⑪ 收尾：不关游戏、不切下一个，只回报（续期只写一个 .lkcred）──
        Write-Host ('[结果] ' + $result['Verdict'] + '（exit=' + $run.ExitCode + '）')
        Write-Host ('[结果] 处理建议：' + $result['Action'])
        Write-Host '[收尾] 不关游戏、不立刻切下一个账号；只回报结果（CloseGame/SwitchNextAccount 恒 false）。'
        return (Save-HandoffResult)
    } catch {
        $result['VerdictCode'] = 'INTERNAL_ERROR'
        $result['Verdict'] = '交棒执行异常'
        $result['Action'] = $_.Exception.Message
        return (Save-HandoffResult)
    } finally {
        if ($null -ne $token) { Exit-StarRailPhaseLock }
    }
}

#endregion

Export-ModuleMember -Function @(
    'Get-M7ADefaultExePath'
    'Get-M7AJsonProp'
    'Invoke-M7ANativeCommand'
    'Get-M7AStatus'
    'Get-M7ATaskList'
    'Test-M7ASingleInstanceAvailable'
    'Assert-M7ASingleInstanceAvailable'
    'Get-M7AHandoffArgumentList'
    'Assert-M7AHandoffArgsSafe'
    'Get-M7ACommandPreview'
    'Get-M7AExitCodeTable'
    'Get-M7AExitCodeVerdict'
    'Test-M7AAccountRelatedReason'
    'Assert-M7AHandoffUid'
    'Test-M7ARunLogAccountSwitch'
    'Assert-M7ARunLogNoAccountSwitch'
    'ConvertFrom-M7ARunRecord'
    'Test-M7AHandoffAuditInterval'
    'Stop-M7AHandoff'
    'Test-M7ACredRenewalEligibility'
    'Invoke-M7ACredRenewal'
    'Invoke-M7AFinalRenewal'
    'Get-M7AAssistantIdleState'
    'Get-M7ACredCaptureFailureCategory'
    'Get-M7ASwitchRenewalContext'
    'Invoke-M7AHandoff'
    # 实例绑定（一账号一实例）
    'Resolve-M7AInvocation'
    'Resolve-M7AAccountBinding'
    'Resolve-M7ADefaultBinding'
    'Get-M7ABoundInstanceStatus'
)