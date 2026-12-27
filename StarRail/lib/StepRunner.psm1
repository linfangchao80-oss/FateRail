#Requires -Version 7.0
<#
.SYNOPSIS
    批跑子进程步骤执行器（2026-12-12 第二次真实卡死缺陷的根治件）：
    「重定向到文件 + 轮询读文件回显 + 看门狗」，**绝不让父进程去读子进程的 stdout 管道**。
.DESCRIPTION
    背景（2026-12-12 22:02 批跑卡死 2 小时的真实缺陷）：旧实现 `& pwsh ... 2>&1 | Tee-Object ... |
    ForEach-Object` 用管道接子进程输出。m7a 跑任务时启动的游戏 StarRail.exe（--after-finish None
    不关游戏）**继承了这条管道的写端句柄**；m7a 与交棒脚本退出后游戏仍握着写端 → 管道永不 EOF →
    Tee-Object / ForEach-Object 永远等不到结束 → 批跑脚本永久卡住（实测 pid 18068 阻塞 2 小时，
    孙进程游戏 pid 3932 是孤儿仍握管道）。

    本模块的机制（机制实验实证过）：
      1) `Start-Process -RedirectStandardOutput/-RedirectStandardError` 是**文件句柄直传**——
         子进程（以及它启动的任何孙进程）拿到的是文件句柄，不是管道；父进程只等**进程退出**
         （`$proc.HasExited` / `WaitForExit`），与输出句柄是否被孙进程继承**完全无关**；
         退出码 `$proc.ExitCode` 准确保留（实测孙进程存活期间子进程退出即刻可取到 exit=7）。
      2) 父进程**只读输出文件**（FileStream 共享读，从字节偏移续读），每轮询周期把新增行
         经 -OnLine 回显（默认 Write-Host）——接近实时保住 run.log 时间线，且没有任何管道。
      3) 硬性看门狗：超过 -TimeoutMinutes 仍未退出 → **停止等待、如实报告、绝不 kill**
         （保持本工程「超时只提示、不 kill」原则），由调用方按失败即停处理。
      4) 子进程其实已退出、只是输出没写完 → `$proc.HasExited` 为真，按正常结束收尾（绝不误判超时）。
      5) 结束后把 stderr 旁路文件（<步骤>.err.log）内容追加进主日志并逐行回显（与旧 2>&1 合并
         语义等价，仅时序上并到末尾）。
    输出文件命名由调用方决定（批跑沿用 `<n>-<uid>-1-switch.log` 等既有命名，stdout 直接写该文件）。
.NOTES
    绝不读子进程的 stdout/stderr 流（无 BeginOutputReadLine / StandardOutput.ReadToEnd），
    绝不 kill 子进程。2026-12-13 加入。
#>

Set-StrictMode -Version Latest

function Invoke-StepProcess {
    <#
    .SYNOPSIS
        跑一个子进程：stdout 重定向到 -OutFile、stderr 重定向到 -ErrFile，轮询读文件回显，
        等进程退出取退出码；超时只停止等待、绝不 kill。
    .PARAMETER FilePath
        可执行文件（批跑传 'pwsh'）。
    .PARAMETER ArgumentList
        参数数组（含空格的参数由本函数统一补引号，调用方照常传原始值）。
    .PARAMETER OutFile
        主步骤日志文件：子进程 stdout **直接写这个文件**（既有命名，如 `1-<uid>-1-switch.log`）。
    .PARAMETER ErrFile
        stderr 旁路文件（如 `1-<uid>-1-switch.err.log`；不能与 OutFile 相同）。
        结束后内容追加进 OutFile 并逐行回显。
    .PARAMETER EchoPrefix
        每行回显前缀（批跑传 '  [切号] ' / '  [进游戏] ' / '  [交棒] '）。
    .PARAMETER OnLine
        每行回显回调（scriptblock，收一个字符串参数）；缺省 Write-Host。
    .PARAMETER StepLabel
        报告用步骤名（进看门狗消息，如「切号」）。
    .PARAMETER TimeoutMinutes
        看门狗：最长等待分钟数；0 = 不限。到点**只停止等待、绝不 kill**。
    .PARAMETER PollSeconds
        轮询输出文件的周期秒数（默认 2，接近实时回显）。
    .OUTPUTS
        PSCustomObject：ExitCode（未退出拿不到则 $null）/ TimedOut / ElapsedSeconds / ProcessId /
        LineCount（回显行数）/ StdErrLineCount / TimeoutMessage（TimedOut 时的完整报告句）/
        OutFile / ErrFile。
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][string] $FilePath,
        [Parameter(Mandatory)][AllowEmptyCollection()][string[]] $ArgumentList,
        [Parameter(Mandatory)][string] $OutFile,
        [Parameter(Mandatory)][string] $ErrFile,
        [Parameter()][string] $EchoPrefix = '',
        [Parameter()][scriptblock] $OnLine,
        [Parameter()][string] $StepLabel = '步骤',
        [Parameter()][double] $TimeoutMinutes = 0,
        [Parameter()][double] $PollSeconds = 2
    )

    $ErrorActionPreference = 'Stop'
    if ([string]::Equals($OutFile, $ErrFile, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw 'Invoke-StepProcess：OutFile 与 ErrFile 不能是同一个文件（Start-Process 双重定向同一文件会报错）。'
    }

    # ── 参数补引号（Start-Process -ArgumentList 不给含空格参数加引号）────────
    $argString = (@($ArgumentList | ForEach-Object {
                $a = [string]$_
                if ($a -match '[\s"]') { '"' + ($a -replace '(\\*)"','$1$1\"') + '"' } else { $a }
            }) -join ' ')

    # ── 输出文件准备（重定向会新建/覆盖；先清掉旧文件避免读到陈旧内容）──────
    foreach ($f in @($OutFile, $ErrFile)) {
        $dir = Split-Path -Parent $f
        if (-not [string]::IsNullOrWhiteSpace($dir) -and -not (Test-Path -LiteralPath $dir)) {
            $null = New-Item -ItemType Directory -Path $dir -Force
        }
        if (Test-Path -LiteralPath $f) { Remove-Item -LiteralPath $f -Force }
    }

    $echo = if ($null -ne $OnLine) { $OnLine } else { { param($line) Write-Host $line } }

    # ── 启动：stdout/stderr 直接重定向到文件（句柄直传，无管道）─────────────
    $proc = Start-Process -FilePath $FilePath -ArgumentList $argString `
        -RedirectStandardOutput $OutFile -RedirectStandardError $ErrFile -NoNewWindow -PassThru

    # ── 从字节偏移续读输出文件的新行（共享读，绝不碰子进程 stdout 流）────────
    $decoder = [Text.Encoding]::UTF8.GetDecoder()
    $offset = 0L
    $pending = ''
    $lineCount = 0
    function Read-NewStepLines {
        param([string] $Path, [ref] $OffsetRef, [ref] $PendingRef)
        $lines = [System.Collections.Generic.List[string]]::new()
        if (-not (Test-Path -LiteralPath $Path)) { return ,$lines }
        $fs = $null
        try {
            $fs = [System.IO.File]::Open($Path, [System.IO.FileMode]::Open,
                [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
        } catch { return ,$lines }   # 极端共享冲突：下一轮再读，绝不因此卡住
        try {
            if ($fs.Length -lt $OffsetRef.Value) { $decoder.Reset(); $OffsetRef.Value = 0L; $PendingRef.Value = '' }
            if ($fs.Length -eq $OffsetRef.Value) { return ,$lines }
            $null = $fs.Seek($OffsetRef.Value, [System.IO.SeekOrigin]::Begin)
            $bytes = [byte[]]::new([int]($fs.Length - $OffsetRef.Value))
            $read = 0
            while ($read -lt $bytes.Length) {
                $n = $fs.Read($bytes, $read, $bytes.Length - $read)
                if ($n -le 0) { break }
                $read += $n
            }
            $OffsetRef.Value += [long]$read
            # 解码器保留被轮询边界截断的 UTF-8 字节，包括分批写入的 BOM。
            $chars = [char[]]::new($read + 2)
            $count = $decoder.GetChars($bytes, 0, $read, $chars, 0, $false)
            $text = [string]::new($chars, 0, $count)
            if (($OffsetRef.Value - $read) -lt 3 -and $text.StartsWith([string][char]0xFEFF, [StringComparison]::Ordinal)) {
                $text = $text.Substring(1)
            }
            $parts = ($PendingRef.Value + $text) -split "`n"
            $PendingRef.Value = $parts[-1]
            for ($i = 0; $i -lt $parts.Count - 1; $i++) {
                $lines.Add(($parts[$i] -replace "`r$", ''))
            }
        } finally { if ($null -ne $fs) { $fs.Close() } }
        return ,$lines
    }

    # ── 轮询：读新增行回显 → 进程已退出则正常收尾 → 到点看门狗（绝不 kill）───
    $pollMs = [int]([math]::Max(0.1, $PollSeconds) * 1000)
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $timedOut = $false
    while ($true) {
        foreach ($l in (Read-NewStepLines -Path $OutFile -OffsetRef ([ref]$offset) -PendingRef ([ref]$pending))) {
            & $echo ($EchoPrefix + $l)
            $lineCount++
        }
        # 先判「进程已退出」（含「已退出但输出没写完」）→ 正常结束，绝不误判超时
        if ($proc.HasExited) { break }
        if ($TimeoutMinutes -gt 0 -and $sw.Elapsed.TotalMinutes -gt $TimeoutMinutes) {
            if ($proc.HasExited) { break }   # 竞态兜底：恰好退出 → 仍算正常结束，绝不误判超时
            $timedOut = $true    # 只停止等待，绝不 kill（本工程超时原则）
            break
        }
        # 等待进程句柄，退出立即唤醒。超时只停止等待，不终止子进程。
        $waitMs = $pollMs
        if ($TimeoutMinutes -gt 0) {
            $remaining = $TimeoutMinutes * 60000 - $sw.Elapsed.TotalMilliseconds
            $waitMs = [int][math]::Max(1.0, [math]::Min([double]$pollMs, [math]::Ceiling($remaining)))
        }
        if ($proc.WaitForExit($waitMs)) { break }
    }

    # ── 收尾：把残留输出读干净（进程退出后直接续读）──────────
    # 文件直写，退出后立即读取最后一批数据。
    foreach ($l in (Read-NewStepLines -Path $OutFile -OffsetRef ([ref]$offset) -PendingRef ([ref]$pending))) {
        & $echo ($EchoPrefix + $l)
        $lineCount++
    }
    if (-not $timedOut) {
        $tail = [char[]]::new(4)
        $n = $decoder.GetChars([byte[]]::new(0), 0, 0, $tail, 0, $true)
        $pending += [string]::new($tail, 0, $n)
    }
    if (-not [string]::IsNullOrEmpty($pending)) {
        & $echo ($EchoPrefix + $pending)
        $lineCount++
        $pending = ''
    }

    # ── stderr 并入主日志并逐行回显（等价旧 2>&1 合并语义）──────────────────
    $errLines = @()
    if (Test-Path -LiteralPath $ErrFile) {
        try { $errLines = @(Get-Content -LiteralPath $ErrFile -Encoding utf8 | Where-Object { $_ -ne '' }) } catch { $errLines = @() }
    }
    if ($errLines.Count -gt 0) {
        Add-Content -LiteralPath $OutFile -Value $errLines -Encoding utf8NoBOM
        foreach ($l in $errLines) { & $echo ($EchoPrefix + $l) }
    }

    $exitCode = $null
    if (-not $timedOut) {
        try { $exitCode = $proc.ExitCode } catch { $exitCode = $null }
    }

    $timeoutMessage = ''
    if ($timedOut) {
        $minText = if ($TimeoutMinutes -eq [math]::Truncate($TimeoutMinutes)) {
            [string][int]$TimeoutMinutes
        } else {
            ('{0:0.##}' -f $TimeoutMinutes)
        }
        $timeoutMessage = '{0} 超过 {1} 分钟未结束，已停止等待（子进程未杀，PID={2}，请人工确认该进程是否还在跑）' -f `
            $StepLabel, $minText, $proc.Id
    }

    $childId = $proc.Id
    $proc.Dispose()
    return [pscustomobject]@{
        ExitCode        = $exitCode
        TimedOut        = $timedOut
        ElapsedSeconds  = [math]::Round($sw.Elapsed.TotalSeconds, 1)
        ProcessId       = [int]$childId
        LineCount       = $lineCount   # stdout 回显行数（不含结束后并入的 stderr 行）
        StdErrLineCount = $errLines.Count
        TimeoutMessage  = $timeoutMessage
        OutFile         = $OutFile
        ErrFile         = $ErrFile
    }
}

Export-ModuleMember -Function @('Invoke-StepProcess')
