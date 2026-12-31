# Extract just the process reader. Shorten its idle budget and run a local dummy child.
$ErrorActionPreference='Stop'
$dir=[IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) ('cruise-watch-'+[guid]::NewGuid().ToString('N')))).FullName
$err=$null
$ast=[Management.Automation.Language.Parser]::ParseFile((Resolve-Path "$PSScriptRoot/../StarRail/lib/M7AHandoff.psm1"),[ref]$null,[ref]$err)
if($err){throw $err[0]}
$fn=$ast.Find({param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Invoke-M7ANativeCommand'},$true)
$body=$fn.Extent.Text.Replace('($idleMinutes*60)','0.2').Replace('$config=Join-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent)', '$config=Join-Path $dir')
. ([scriptblock]::Create($body))
$child=Join-Path $dir 'dummy.ps1'
@'
if($args[0] -eq '--control'){
    Add-Content "$PSScriptRoot/stopped" 'done'
    exit 0
}
if($args[0] -eq 'wait'){
    [Console]::Out.Close()
    Start-Sleep -Seconds 8
    exit 0
}
for($i=0;$i -lt 60;$i++){
    if(Test-Path "$PSScriptRoot/stopped"){exit 0}
    Start-Sleep -Milliseconds 100
}
exit 5
'@|Set-Content $child
$old=$env:CRUISE_QUEUE_WATCH
$ticket=$env:CRUISE_OWNER_DIR
try{
    $env:CRUISE_QUEUE_WATCH=$null
    $env:CRUISE_OWNER_DIR=$null
    $p=@{Exe=(Join-Path $PSHOME 'pwsh.exe');PrefixArgs=@('-NoProfile','-File',$child);PollMs=40}
    $out=Invoke-M7ANativeCommand @p -Arguments @('simulate') -ProgressDir $dir
    if($out.ExitCode -ne 0 -or @(Get-Content "$dir/stopped").Count -ne 1){throw 'watchdog failed'}
    'PASS standalone idle sends one stop to dummy'
    $env:CRUISE_QUEUE_WATCH="$($PID):1"
    $body=$body.Replace("(Join-Path `$PSScriptRoot '../../lib/LoginGuard.ps1')","'$PSScriptRoot/../lib/LoginGuard.ps1'")
    . ([scriptblock]::Create($body))
    $newChild=Join-Path $dir 'orphan.ps1'
    (Get-Content -Raw $child).Replace('stopped','takeover') | Set-Content $newChild
    $p.PrefixArgs=@('-NoProfile','-File',$newChild)
    $out=Invoke-M7ANativeCommand @p -Arguments @('simulate') -ProgressDir $dir
    if($out.ExitCode -ne 0 -or @(Get-Content "$dir/takeover").Count -ne 1){throw 'takeover failed'}
    'PASS T10 orphaned worker takes over and stops dummy once'
    $clock=[Diagnostics.Stopwatch]::StartNew()
    $thrown=$false
    try {Invoke-M7ANativeCommand @p -Arguments @('wait') -BoundStopCommand -TimeoutSeconds 1 |Out-Null}
    catch {if($_.Exception.Message -notmatch '停止客户端'){throw};$thrown=$true}
    if(!$thrown -or $clock.Elapsed.TotalSeconds -gt 5){throw 'client deadline failed'}
    'PASS bounded wait for dummy stop client'
}finally{
    $env:CRUISE_QUEUE_WATCH=$old
    $env:CRUISE_OWNER_DIR=$ticket
}
