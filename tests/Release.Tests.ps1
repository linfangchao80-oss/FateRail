# Isolated fixtures. No game imports, live frames, credentials or external services.
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/../lib/LoginGuard.ps1"
function Read-LocalFunction($file,$name){
    $err=$null
    $ast=[Management.Automation.Language.Parser]::ParseFile((Resolve-Path "$PSScriptRoot/../StarRail/lib/$file.psm1"),[ref]$null,[ref]$err)
    if($err){throw $err[0]}
    $fn=$ast.Find({param($n)$n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name},$true)
    [scriptblock]::Create($fn.Extent.Text)
}
function Check($ok,$name){if(!$ok){throw $name};"PASS $name"}
function Reject([scriptblock]$action,$pattern){
    try{$null=& $action}catch{if($_.Exception.Message -notmatch $pattern){throw};return $true}
    return $false
}
$root=[IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) ("release-"+[guid]::NewGuid().ToString("N")))).FullName
$dir=[IO.Directory]::CreateDirectory("$root/StarRail/out/srcreds").FullName
$stamp=(Get-Date).ToString('yyyy-MM-dd HH:mm:ss.fff')
Set-Content "$root/game" ('['+$stamp+'] into OnShowUI {"event_name":"Common.Toast","element_data":[{"id":"Common.Toast.Notice","text":"登录状态失效，请重新登录"}]}')
Check ((Reject {Assert-CruiseGameLog "$root/game" ([datetime]::UtcNow.AddMinutes(-1)) $root G:123} '登录已失效') -and
    (Reject {Assert-CruiseReady $root G:123} '待同步') -and [IO.File]::Exists("$root/game")) 'B05 legacy event and hold'
foreach($fn in 'Start-StarRailAutoEnter','Test-StarRailClientGeometry','Test-StarRailUidMatch','Test-StarRailFrameOwner','Test-CruiseExpirySample'){
    . (Read-LocalFunction StarRailClick $fn)
}
$script:LastStageMetrics=$null
$window=[pscustomobject]@{IsForeground=$true;IsWindowVisible=$true;ClientWidth=1920;ClientHeight=1080;ProcessId=$PID;Handle=5}
$script:round=0
$opts=@{WindowProbe={$window};UidProbe={'123'};TargetUid='123';WindowReadySeconds=0;IntervalSeconds=0;TimeoutSeconds=5}
$r=Start-StarRailAutoEnter @opts -StageProbe {
    $script:round++
    if($script:round -eq 2){return 'ForegroundLost'}
    if($script:round -gt 5){throw 'no confirmation'}
    [pscustomobject]@{Stage='InWorld';JudgeHit='Map'}
}
Check ($r.Success -and $script:round -eq 4 -and $r.InWorldSamples[1].Streak -eq 1) 'B06 lost focus resets streak'
$ticks=[Diagnostics.Process]::GetCurrentProcess().StartTime.ToUniversalTime().Ticks
function Get-StarRailWindow {$script:window.PSObject.Copy()}
function Get-StarRailLiveUidForClick {'123'}
function Test-StarRailExpiryFrame {$script:window.Handle=6;return $true}
$before=$window.PSObject.Copy()
Check (!(Test-CruiseExpirySample $before 'fixture' $PID $ticks '123') -and $window.Handle -eq 6) 'B07 replacement during OCR'
Add-Type -AssemblyName System.Drawing
foreach($aligned in $true,$false){
    $img=[Drawing.Bitmap]::new(1100,540)
    $g=[Drawing.Graphics]::FromImage($img)
    $font=[Drawing.Font]::new('Microsoft YaHei',34)
    try{
        $g.Clear([Drawing.Color]::White)
        $g.DrawString('账号登录',$font,[Drawing.Brushes]::Black,440,120)
        $g.DrawString('过期，',$font,[Drawing.Brushes]::Black,470,205)
        $x=if($aligned){420}else{100}
        $g.DrawString('请重新登录',$font,[Drawing.Brushes]::Black,$x,290)
        $img.Save("$root/test.png",[Drawing.Imaging.ImageFormat]::Png)
    } finally {$font.Dispose();$g.Dispose();$img.Dispose()}
    & "$env:SystemRoot/System32/WindowsPowerShell/v1.0/powershell.exe" -NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "$PSScriptRoot/../StarRail/lib/Read-ExpiryFrame.ps1" -Path "$root/test.png"
    if($LASTEXITCODE -ne $(if($aligned){7}else{0})){throw "B08 aligned=$aligned exit=$LASTEXITCODE"}
}
'PASS B08 three lines and unrelated regions'
function Test-StarRailExpiryFrame {return $true}
function Get-StarRailLoginStage($SaveFramePath){return 'UnknownDialog'}
$opts.TimeoutSeconds=0
Check (Reject {Start-StarRailAutoEnter @opts -OwnerId $PID -OwnerTicks $ticks -EvidenceDir $dir} 'account_login_expired') 'B09 final sample'
. (Read-LocalFunction M7AHandoff Invoke-M7ANativeCommand)
$env:CRUISE_QUEUE_WATCH=$null
$child="$root/pipe.ps1"
@'
if($args[0] -eq 'sub'){
    $clock=[Diagnostics.Stopwatch]::StartNew()
    try {
        while($clock.Elapsed.TotalSeconds -lt 5){
            if($args[1] -eq 'out'){[Console]::Out.WriteLine('data')}else{[Console]::Error.WriteLine('data')}
            Start-Sleep -Milliseconds 5
        }
    }catch{}
    exit 0
}
$p=[Diagnostics.ProcessStartInfo]::new("$PSHOME/pwsh.exe")
$p.UseShellExecute=$false;$p.CreateNoWindow=$true
foreach($arg in @('-NoProfile','-File',$PSCommandPath,'sub',$args[0])){$p.ArgumentList.Add($arg)}
[void][Diagnostics.Process]::Start($p)
Start-Sleep -Milliseconds 850
'@|Set-Content $child
foreach($channel in 'out','err'){
    $clock=[Diagnostics.Stopwatch]::StartNew()
    $script:received=0
    $r=Invoke-M7ANativeCommand -OnStdErrLine {$script:received++} -Exe "$PSHOME/pwsh.exe" -PrefixArgs @('-NoProfile','-File',$child) -Arguments @($channel) -ExitGraceSeconds .55 -PollMs 15
    if($channel -eq 'out'){Check ($r.StdOut.Count -gt 0 -and $clock.Elapsed.TotalSeconds -lt 5) 'B13 inherited stdout'}
    else{Check ($script:received -gt 0 -and $r.StdErrIncomplete -and $r.StdErr.Length -eq 0 -and $clock.Elapsed.TotalSeconds -lt 5) 'B14 inherited stderr'}
}
$watch=[IO.Directory]::CreateDirectory("$root/StarRail/out/assistant-watch").FullName
$marker="$watch/cruise-unconfirmed.stop"
[IO.File]::WriteAllText($marker,"$($PID):$ticks")
Check ((Reject {Assert-CruiseReady $root R:123} '助手') -and (Test-Path $marker)) 'B15 fence before switching'
Check ((Reject {Assert-CruiseAssistantStopped $watch {throw [UnauthorizedAccessException]::new('denied')}} 'denied') -and (Test-Path $marker)) 'B16 inaccessible stays fenced'
$entry="$root/entry"
Set-Content $entry 'one'
$token=[guid]::NewGuid().ToString('N')
$proof=[pscustomobject]@{RunToken=$token;EntryDigest=(Get-FileHash $entry).Hash;RenewalDisabled=$false}
if(!(Test-CruiseProof $proof $entry $token)){throw 'positive proof'}
$file="$root/StarRail/out/handoff-last-result.json"
$entryPath="$root/StarRail/out/enter-game-last-result.json"
Set-Content $entryPath 'one'
$from=[datetime]::UtcNow.AddSeconds(-1)
[IO.File]::SetLastWriteTimeUtc($entryPath,$from.AddSeconds(-1))
. "$PSScriptRoot/../StarRail/core/Complete-Task.ps1"
. (Read-LocalFunction M7AHandoff Get-M7ASwitchRenewalContext)
$report=@{RunToken=$token;EntryDigest=$proof.EntryDigest;RenewalDisabled=$false;TargetUid='123';AccountUidInRecord='123';RecordVerified=$true;TaskId='main';TaskName='main';ExitCode=0;VerdictCode='SUCCESS';Reason='';StartedAtUtc=$from;EndedAtUtc=[datetime]::UtcNow}
$report|ConvertTo-Json|Set-Content $file
$ctx=Get-M7ASwitchRenewalContext 123 $file
if($ctx.VerdictCode -ne 'SUCCESS'){throw 'missing proof'}
Add-Content $file ' '
$status=Complete-StarRailTask -RootPath "$root/StarRail" -Uid 123 -Code 0 -TaskId main -StartedUtc $from -ExpectedToken $ctx.Token -ReportDigest $ctx.ReportDigest
if($status -ne 'BLOCKED' -or (Select-String -LiteralPath $file 'CredentialStatus')){throw 'changed report accepted'}
Set-Content $entry 'two'
Check (!(Test-CruiseProof $proof $entry $token) -and !(Test-CruiseProof $proof $entry 'different')) 'B20 swapped evidence'
Claim-CruiseRenewal $root $token
Check (Reject {Claim-CruiseRenewal $root $token} '.+') 'B21 one claim even without status writeback'
$proof.EntryDigest=(Get-FileHash $entry).Hash
$proof.RenewalDisabled=$true
Check (!(Test-CruiseProof $proof $entry $token) -and (Test-CruiseProof $proof $entry $token -VerifyOnly)) 'B22 disabled renewal'
. (Read-LocalFunction AccountRegistry Assert-StarRailIndexPayload)
foreach($fn in 'Read-StarRailCredEnvelope','Get-StarRailPayloadObject','Get-StarRailSha256Hex'){. (Read-LocalFunction StarRailCred $fn)}
$script:CredFormat='StarRailCred/v1';$script:VaultFormat='StarRailCred/v2'
$plain=[Text.Encoding]::UTF8.GetBytes('{"uid":"123","valueCount":1,"values":[{"name":"App_LastUserID_1","kind":"REG_DWORD","bytes":"ewAAAA=="}]}')
$envp=@{format=$script:CredFormat;uid='123';scope='Identity';valueCount=1;plaintextSha256=(Get-StarRailSha256Hex $plain);payloadDpapiBase64=[Convert]::ToBase64String([Security.Cryptography.ProtectedData]::Protect($plain,$null,'CurrentUser'))}
$envp|ConvertTo-Json|Set-Content "$root/fixture"
Check (Reject {Assert-StarRailIndexPayload "$root/fixture" 123} '主槽位') 'B23 reject UID-only decoded payload'
@{accounts=@(@{uid='123';snapshot='old.lkcred'})}|ConvertTo-Json|Set-Content "$root/StarRail/accounts.json"
$name='A_123_20261231-120000.lkcred'
Start-CruiseIndex $dir 123 $name
Check ((Reject {Complete-CruiseIndex $dir 123} '新旧快照') -and (Test-Path "$dir/123.index-txn")) 'B28 both snapshots missing'
Set-Content "$dir/$name" 'one'
Seal-CruiseIndex $dir 123 $name
Set-Content "$dir/$name" 'two'
Check ((Reject {Complete-CruiseIndex $dir 123} '摘要') -and (Test-Path "$dir/123.index-txn")) 'B29 changed file between capture and replay'
