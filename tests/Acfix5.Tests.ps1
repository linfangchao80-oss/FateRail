# Isolated fixtures. Only AST-selected functions and dummy PowerShell children.
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/../lib/LoginGuard.ps1"
function Fn($path,$name){
    $errors=$null
    $tree=[Management.Automation.Language.Parser]::ParseFile((Resolve-Path "$PSScriptRoot/../$path"),[ref]$null,[ref]$errors)
    if($errors.Count){throw $errors[0]}
    $node=$tree.Find({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name},$true)
    [scriptblock]::Create($node.Extent.Text)
}
function Check($ok,$name){if(!$ok){throw $name};"PASS $name"}
function Reject([scriptblock]$action,$pattern){
    try{ $null=& $action }catch{if($_.Exception.Message -notmatch $pattern){throw};return $true}
    return $false
}
$root=[IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) ("ac5-"+[guid]::NewGuid().ToString("N")))).FullName
$dir=[IO.Directory]::CreateDirectory("$root/StarRail/out/srcreds").FullName
$click='StarRail/lib/StarRailClick.psm1'
$m7='StarRail/lib/M7AHandoff.psm1'
. (Fn $click 'Test-StarRailFrameOwner')
. (Fn $click 'Test-StarRailExpiryFrame')
$self=[Diagnostics.Process]::GetCurrentProcess()
$ticks=$self.StartTime.ToUniversalTime().Ticks
$before=@{Handle=5;ProcessId=$PID;IsForeground=$false;IsWindowVisible=$true}
$after=$before.Clone();$after.IsForeground=$true
Check (Test-StarRailFrameOwner $before $after $PID $ticks) 'A01 reacquired foreground'
$wrong=$after.Clone();$wrong.Handle=99
Check (!(Test-StarRailFrameOwner $before $wrong $PID $ticks) -and !(Test-StarRailFrameOwner $before $before $PID $ticks)) 'A04 lost or replaced window'
Add-Type -AssemblyName System.Drawing
$img=[Drawing.Bitmap]::new(900,420)
$g=[Drawing.Graphics]::FromImage($img)
$f=[Drawing.Font]::new('Microsoft YaHei',34)
try{
    $g.Clear([Drawing.Color]::White)
    $g.DrawString('账号登录过期，',$f,[Drawing.Brushes]::Black,250,123)
    $g.DrawString('请重新登录',$f,[Drawing.Brushes]::Black,250,193)
    $img.Save("$dir/test.png",[Drawing.Imaging.ImageFormat]::Png)
} finally {$f.Dispose();$g.Dispose();$img.Dispose()}
$bridge=(Resolve-Path "$PSScriptRoot/../StarRail/lib/Read-ExpiryFrame.ps1").Path
$ocr=(Fn $click 'Test-StarRailExpiryFrame').ToString().Replace("(Join-Path %PSScriptRoot 'Read-ExpiryFrame.ps1')".Replace('%','$'),"'$bridge'")
. ([scriptblock]::Create($ocr))
Check (Test-StarRailExpiryFrame "$dir/test.png") 'A02 two-line local OCR'
Set-Content "$dir/bad.png" 'bad'
Check (!(Test-StarRailExpiryFrame "$dir/bad.png") -and !(Test-StarRailExpiryFrame "$dir/missing")) 'A03 missing or invalid OCR input'
. ([scriptblock]::Create($ocr.Replace('WaitForExit(5000)','WaitForExit(0)')))
if(Test-StarRailExpiryFrame "$dir/test.png"){throw 'deadline ignored'}
$time=[datetime]::UtcNow.AddMinutes(-1)
$line='['+(Get-Date).ToString('yyyy-MM-dd HH:mm:ss.fff')+'] into OnShowUI {"event_name":"Common.Toast","element_data":[{"id":"Common.Toast.Notice","text":"登录状态已失效，请重新登录。"}]}'
Set-Content "$dir/output" ($line.Replace('登录状态已失效，请重新登录。','正常'))
Add-Content "$dir/output" ($line.Replace('Common.Toast"','Main"'))
Assert-CruiseGameLog "$dir/output" $time
Add-Content "$dir/output" $line -NoNewline
Check (Reject {Assert-CruiseGameLog "$dir/output" $time} '登录已失效') 'A05 legacy toast blocks renewal'
. (Fn $m7 'Get-M7ASwitchRenewalContext')
$report="$dir/report.json"
function Verdict { (Get-M7ASwitchRenewalContext 123 $report).VerdictCode }
$proof=@{RunToken=[guid]::NewGuid().ToString('N');EntryDigest='test';RenewalDisabled=$false;TargetUid='123';AccountUidInRecord='123';RecordVerified=$true;TaskId='main';TaskName='main';ExitCode=0;VerdictCode='SUCCESS';Reason='';StartedAtUtc=[datetime]::UtcNow.AddMinutes(-1);EndedAtUtc=[datetime]::UtcNow}
function Save-Proof { $proof|ConvertTo-Json|Set-Content $report }
Save-Proof
if((Verdict) -ne 'SUCCESS'){throw 'positive proof rejected'}
$proof.RecordVerified=$false;Save-Proof
Check ((Verdict) -eq 'UNVERIFIED' -and (Get-M7ASwitchRenewalContext 123 "$dir/absent").VerdictCode -eq 'UNVERIFIED') 'A08 no proof on switch'
$proof.RecordVerified=$true;$proof.ExitCode=1;$proof.VerdictCode='TASK_FAILED';$proof.AccountUidInRecord='';Save-Proof
Check ((Verdict) -eq 'UNVERIFIED') 'A09 no assistant UID'
$proof.AccountUidInRecord='123';$proof.StartedAtUtc=[datetime]::UtcNow.AddHours(-2);$proof.EndedAtUtc=[datetime]::UtcNow.AddHours(-1);Save-Proof
Check ((Verdict) -eq 'UNVERIFIED') 'A10 stale handoff'
$registry='StarRail/lib/AccountRegistry.psm1'
foreach($name in 'Read-StarRailCredEnvelope','Get-StarRailPayloadObject','Get-StarRailSha256Hex'){
    . (Fn 'StarRail/lib/StarRailCred.psm1' $name)
}
$script:CredFormat='StarRailCred/v1';$script:VaultFormat='test'
. (Fn $registry 'Assert-StarRailIndexPayload')
. (Fn $registry 'Update-StarRailAccountToLatestSnapshot')
$name='A_123_20261231-120000.lkcred'
$path=Join-Path $dir $name
$index="$root/StarRail/accounts.json"
$record=@{uid='123';snapshot='old.lkcred';capturedAtUtc='2026-12-30T10:00:00Z'}
@{accounts=@($record)}|ConvertTo-Json|Set-Content $index
Start-CruiseIndex $dir 123 $name
$lock=Enter-CruiseIndexLock $dir 123
try {
    $blocked=Reject {Complete-CruiseIndex $dir 123} 'Open|使用|access'
    Check ($blocked -and (Test-Path "$dir/123.index-txn")) 'A16 capture lock prevents deletion'
}finally{$lock.Dispose()}
$plain=[Text.Encoding]::UTF8.GetBytes('{"uid":"123","valueCount":2,"values":[{"name":"MIHOYOSDK_ADL_PROD_CN_test","kind":"REG_BINARY","bytes":"AQ=="},{"name":"App_LastUserID_1","kind":"REG_DWORD","bytes":"ewAAAA=="}]}')
$cipher=[Convert]::ToBase64String([Security.Cryptography.ProtectedData]::Protect($plain,$null,'CurrentUser'))
$envp=@{format=$script:CredFormat;uid='123';scope='Identity';valueCount=2;plaintextSha256=(Get-StarRailSha256Hex $plain);payloadDpapiBase64='AA=='}
$envp|ConvertTo-Json|Set-Content $path
Seal-CruiseIndex $dir 123 $name
Check (Reject {Assert-StarRailIndexPayload $path '123'} '解密失败') 'A14 corrupt DPAPI payload'
function Get-StarRailAccountRegistryPath {return $index}
function Invoke-StarRailRegistryLock($RegistryPath,$ScriptBlock){ & $ScriptBlock }
function Read-StarRailAccountRegistry($RegistryPath){return @{accounts=@($record)}}
$record.snapshot=$name
$bad=Reject {Complete-CruiseIndex $dir 123} '解密失败'
Check ($bad -and (Test-Path "$dir/123.index-txn")) 'A17 invalid already indexed payload'
$record.snapshot='old.lkcred'
# A new capture gets a fresh intent, never reuse a sealed digest.
[IO.File]::Delete("$dir/123.index-txn")
[IO.File]::Delete($path)
Start-CruiseIndex $dir 123 $name
$envp.payloadDpapiBase64=$cipher
$envp|ConvertTo-Json|Set-Content $path
Seal-CruiseIndex $dir 123 $name
function Get-StarRailLatestSnapshotForUid {return @{FileName=$name;FullPath=$path;CapturedAtUtc='2026-12-31T12:00:00Z'}}
function ConvertTo-AccountCanonUtc($Text){$Text}
function ConvertFrom-AccountIsoUtc($Text){[datetime]$Text}
function Save-StarRailAccountRegistry($Registry,$RegistryPath){$Registry|ConvertTo-Json -Depth 6|Set-Content $RegistryPath}
function Write-AccountRegistryLog{}
function Get-StarRailSnapshotInfo {return @{Uid='123'}}
function Remove-StarRailOldSnapshotsForUid {return @{Removed=@()}}
$replayed=Complete-CruiseIndex $dir 123
Check ($replayed.NewSnapshot -ceq $name -and !(Test-Path "$dir/123.index-txn") -and !(Test-Path "$dir/old.lkcred")) 'A15 replay without old file'
function Assert-Elevated {}
foreach($game in 'StarRail','Genshin'){
    $module=if($game -eq 'StarRail'){$click}else{'lib/GenshinClick.psm1'}
    $script:probe=0;$script:SentInput=$false
    function Get-StarRailWindow {$script:probe++;return @{IsForeground=($script:probe -eq 1);Handle=1;OriginX=0;OriginY=0;ProcessId=$PID}}
    function Get-GenshinWindow {Get-StarRailWindow}
    . (Fn $module "Invoke-%gameClick".Replace('%game',$game))
    $null=& ("Invoke-"+$game+"Click") -X 1 -Y 1
    if($script:SentInput -or $script:probe -ne 2){throw 'lost focus'}
}
'PASS A24 focus lost before input for both games'
$reader=(Fn $m7 'Invoke-M7ANativeCommand').ToString().Replace('($idleMinutes*60)','0.1').Replace('{$hostGrace=30}','{$hostGrace=0}').Replace('WATCH){30}','WATCH){0}').Replace('TotalSeconds+45','TotalSeconds+0.4')
$reader=$reader.Replace("(Join-Path %PSScriptRoot '../../lib/LoginGuard.ps1')".Replace('%','$'),"'$PSScriptRoot/../lib/LoginGuard.ps1'")
$reader=$reader.Replace('$config=Join-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent)', '$config=Join-Path $root')
. ([scriptblock]::Create($reader))
$dummy="$root/dummy.ps1"
@'
if($args[0] -eq '--control'){Add-Content "$PSScriptRoot/stop" 'sent';exit 0}
Start-Sleep -Seconds 5
'@|Set-Content $dummy
$env:CRUISE_OWNER_DIR=$null
foreach($case in 'A22','A23'){
    $work=[IO.Directory]::CreateDirectory("$root/$case").FullName
    $env:CRUISE_QUEUE_WATCH=if($case -eq 'A22'){"$($PID):1"}else{"$($PID):$ticks"}
    $clock=[Diagnostics.Stopwatch]::StartNew()
    $stopCount=if(Test-Path "$root/stop"){@(Get-Content "$root/stop").Count}else{0}
    $blocked=Reject {Invoke-M7ANativeCommand -Exe "$PSHOME/pwsh.exe" -PrefixArgs @('-NoProfile','-File',$dummy) -Arguments @('run') -PollMs 25 -ProgressDir $work} '未确认助手退出'
    Check ($blocked -and $clock.Elapsed.TotalSeconds -lt 5 -and @(Get-Content "$root/stop").Count -eq ($stopCount+1) -and (Test-Path "$work/cruise-unconfirmed.stop")) "$case bounded ignored stop"
    if(!(Reject {Invoke-M7ANativeCommand -Exe "$PSHOME/pwsh.exe" -PrefixArgs @('-NoProfile','-File',$dummy) -Arguments @('run') -ProgressDir $work} '上次助手')){throw 'residual not fenced'}
}
