# Isolated worker checks. No external process, vault or live game.
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/../lib/LoginGuard.ps1"
. "$PSScriptRoot/../StarRail/core/Complete-Task.ps1"
$caseDir=[IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) ("cruise-fixture-"+[guid]::NewGuid().ToString('N')))).FullName
function Check-CruiseCase($ok,$name){if(!$ok){throw $name}; "PASS $name"}
function Test-Rejected([scriptblock]$call){try {& $call;return $false}catch{return $true}}
$project=$caseDir
$state=[IO.Directory]::CreateDirectory("$caseDir/out/state").FullName
$path="$state/login-holds.json"
$uid='123'
$snapshot='sr_'+('a'*32)+'_123.lkcred'
$hold=@{DetectedAt=[datetimeoffset]::Now.AddDays(-1);RestoredAt=$null;Registered=$true;Candidate=$snapshot}
function Write-TestHold{
    $data=@{'R:123'=$hold}|ConvertTo-Json -Depth 4
    [IO.File]::WriteAllText($path,$data)
    [IO.File]::WriteAllText("$path.bak",$data)
}
Write-TestHold
Check-CruiseCase (Test-Rejected { Assert-CruiseReady $project R:123 }) 'blocked by default'
Assert-CruiseReady $project R:123 $snapshot
Check-CruiseCase $true 'exact snapshot'
Check-CruiseCase (Test-Rejected {Assert-CruiseReady $project R:123 original}) 'candidate blocks original'
Check-CruiseCase (Test-Rejected {Assert-CruiseReady $project R:123 other}) 'wrong snapshot'
[IO.File]::WriteAllText($path,'{}')
Check-CruiseCase (Test-Rejected {Assert-CruiseReady $project R:123}) 'mirror mismatch'
Write-TestHold
Write-CruiseExpiry $project 456
Check-CruiseCase (Test-Rejected {Assert-CruiseReady $project R:456}) 'unconsumed expiry'
Assert-CruiseReady $project R:789
Check-CruiseCase $true 'unaffected account'
Check-CruiseCase (Test-CruiseExpiry '  [进游戏] reason ： account_login_expired') 'enter expiry'
Check-CruiseCase (!(Test-CruiseExpiry '  [交棒] reason : ACCOUNT_LOGIN_EXPIRED')) 'exact casing'
Check-CruiseCase (!(Test-CruiseExpiry '  [交棒] error : 登录页面')) 'no login page guess'

$sr=[IO.Directory]::CreateDirectory("$caseDir/StarRail").FullName
[void][IO.Directory]::CreateDirectory("$sr/out")
$stamp=[datetime]::Now
function Get-Process {param($Name) [pscustomobject]@{Id=25;StartTime=$stamp}}
function Invoke-M7AFinalRenewal {throw 'unexpected renewal'}
$enter=@{Success=$true;InWorldConfirmed=$true;UidMatch=$true;TargetUid=$uid;ActualUid=$uid;GamePid=25;GameStartTicks=$stamp.ToUniversalTime().Ticks;GameStartTime=$stamp.ToString('yyyy-MM-dd HH:mm:ss')}
$enter|ConvertTo-Json|Set-Content "$sr/out/enter-game-last-result.json"
$start=[datetime]::UtcNow
[IO.File]::SetLastWriteTimeUtc("$sr/out/enter-game-last-result.json",$start.AddSeconds(-1))
foreach ($mode in 'success','ordinary','mismatch','stale','switch','expired','registry'){
    $exitCode=[int]($mode -eq 'ordinary')
    $report=@{RunToken=[guid]::NewGuid().ToString('N');EntryDigest=(Get-FileHash "$sr/out/enter-game-last-result.json").Hash;RecordVerified=$true;ErrorText='';TaskId='main';TargetUid=$uid;UidMatch=$true;UidActual=$uid;AccountSwitchLineFound=$false;RegistryWritesDuringHandoff=0;AccountUidInRecord=$uid;VerdictCode=@('SUCCESS','TASK_FAILED')[$exitCode];Reason=''}
    if($mode -eq 'mismatch'){$report.UidActual='456'}
    if($mode -eq 'switch'){$report.AccountSwitchLineFound=$true}
    if($mode -eq 'expired'){$report.Reason='account_login_expired'}
    if($mode -eq 'registry'){$report.RegistryWritesDuringHandoff=1}
    $report|ConvertTo-Json|Set-Content "$sr/out/handoff-last-result.json"
    if($mode -eq 'stale'){[IO.File]::SetLastWriteTimeUtc("$sr/out/handoff-last-result.json",$start.AddSeconds(-10))}
    $result=Complete-StarRailTask -RootPath $sr -Uid $uid -TaskId 'main' -Code $exitCode -StartedUtc $start -VerifyOnly
    Check-CruiseCase (($result -eq 'VERIFIED') -eq ($mode -in 'success','ordinary')) "proof $mode"
}
