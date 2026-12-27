param([string]$Module = (Join-Path $PSScriptRoot '../lib/StepRunner.psm1'))
$ErrorActionPreference='Stop'
Import-Module $Module -Force
$tmp=Join-Path ([IO.Path]::GetTempPath()) ('t37-'+[guid]::NewGuid())
$lines=[Collections.Generic.List[string]]::new()
$child=@'
$pos=0
$o=[Console]::OpenStandardOutput()
$b=[Text.Encoding]::UTF8.GetBytes(([string][char]0xFEFF)+"星穹`r`n🚀末行")
foreach($len in 1,4,7,3,($b.Length-15)){
    $o.Write($b,$pos,$len)
    $pos+=$len
    $o.Flush()
    Start-Sleep -Milliseconds 280
}
'@
try {
    $cfg=@{
        FilePath=(Join-Path $PSHOME 'pwsh.exe')
        OutFile=(Join-Path $tmp 'stdout.log')
        ErrFile=(Join-Path $tmp 'stderr.log')
        OnLine={param($line) $lines.Add($line)}
        TimeoutMinutes=0.3
    }
    function Convert-ChildCommand([string]$Code) {
        '-NoProfile','-NonInteractive','-EncodedCommand',[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($Code))
    }
    $r=Invoke-StepProcess @cfg -PollSeconds 0.1 -ArgumentList (Convert-ChildCommand $child)
    if($r.ExitCode -ne 0 -or $r.LineCount -ne 2 -or ($lines -join '|') -cne '星穹|🚀末行'){throw "UTF8 FAIL $lines"}
    'PASS split UTF8, BOM, CRLF and final partial line'
    $lines.Clear()
    $cfg.OutFile=Join-Path $tmp "short.log"
    $cfg.ErrFile=Join-Path $tmp "short.err.log"
    $r=Invoke-StepProcess @cfg -PollSeconds 5 -ArgumentList (Convert-ChildCommand "Write-Output 'ok'")
    "short step = $($r.ElapsedSeconds)s"
    if($r.ExitCode -ne 0 -or $r.ElapsedSeconds -ge 5 -or ($lines -join '') -ne 'ok'){throw 'exit wakeup failed'}
    'PASS immediate exit'
} finally {
    if(Test-Path -LiteralPath $tmp){Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue}
}

