# Offline. Only imported functions and synthetic input. No game, UI input or live secrets.
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/../lib/LoginGuard.ps1"
. "$PSScriptRoot/../StarRail/core/Complete-Task.ps1"
function Read-FunctionBody($path,$name){
    $errors=$null
    $tree=[Management.Automation.Language.Parser]::ParseFile((Resolve-Path "$PSScriptRoot/../$path"),[ref]$null,[ref]$errors)
    if($errors.Count){throw $errors[0]}
    $node=$tree.Find({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name},$true)
    return [scriptblock]::Create($node.Extent.Text)
}
. (Read-FunctionBody 'StarRail/lib/M7AHandoff.psm1' 'Test-CruiseRunRecord')
function Check-Case($ok,$title){if(!$ok){throw $title};"PASS $title"}
$root=[IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) ("ac4-"+[guid]::NewGuid().ToString("N")))).FullName
$dir=[IO.Directory]::CreateDirectory("$root/StarRail/out/srcreds").FullName
$line='[2026-12-31 12:00:00] [失败] 未能达到 InWorld（exit=7）：账号登录过期，请重新登录  (exit=7)'
Check-Case ((Get-CruiseEntryReason $line) -ceq 'account_login_expired') 'T01 wrapped entry output'
Check-Case (!(Get-CruiseEntryReason ($line.Replace('账号登录过期，请重新登录','识别为账号密码登录页（像素判定，未OCR）'))) -and
    !(Get-CruiseEntryReason '网络连接失败')) 'T02 login page and network are inconclusive'

$stamp=[datetime]::Now
function Get-Process {param($Name) [pscustomobject]@{Id=25;StartTime=$stamp}}
$entry=@{Success=$true;InWorldConfirmed=$true;UidMatch=$true;TargetUid='123';ActualUid='123';GamePid=25;GameStartTicks=$stamp.ToUniversalTime().Ticks;GameStartTime=$stamp.ToString('yyyy-MM-dd HH:mm:ss')}
$entry|ConvertTo-Json|Set-Content "$root/StarRail/out/enter-game-last-result.json"
$from=[datetime]::UtcNow.AddSeconds(-2)
[IO.File]::SetLastWriteTimeUtc("$root/StarRail/out/enter-game-last-result.json",$from.AddSeconds(-1))
Set-Content "$dir/dummy.log" 'task'
foreach($case in 'T03','T04','T05','control'){
    $code=[int]($case -eq 'T04')
    $rec=@{RunId='run';AccountUid='123';TaskName='main';ExitCode=$code;StartedAt=$from;EndedAt=[datetime]::UtcNow;RunLogPath="$dir/dummy.log"}
    if($case -eq 'T03'){$rec=$null}
    if($case -eq 'T04'){$rec.AccountUid=''}
    if($case -eq 'T05'){$rec.AccountUid='999';$rec.RunLogPath="$dir/missing.log"}
    $valid=Test-CruiseRunRecord $rec main 123 $code $from ([datetime]::UtcNow)
    $h=@{RunToken=[guid]::NewGuid().ToString('N');EntryDigest=(Get-FileHash "$root/StarRail/out/enter-game-last-result.json").Hash;TaskId='main';TargetUid='123';UidActual='123';UidMatch=$true;Reason='';ErrorText='';RegistryWritesDuringHandoff=0;AccountSwitchLineFound=$false;VerdictCode=@('SUCCESS','TASK_FAILED')[$code];RecordVerified=$valid;AccountUidInRecord=$(if($rec){$rec.AccountUid}else{''})}
    $h|ConvertTo-Json|Set-Content "$root/StarRail/out/handoff-last-result.json"
    $status=Complete-StarRailTask -RootPath "$root/StarRail" -Uid 123 -Code $code -TaskId main -StartedUtc $from -VerifyOnly
    Check-Case (($status -eq 'VERIFIED') -eq ($case -eq 'control')) "$case assistant evidence $status"
}
function Assert-Elevated {}
function Get-GenshinWindow {return @{IsForeground=$false}}
function Get-StarRailWindow {return @{IsForeground=$false}}
function Set-GenshinForeground {return $false}
function Set-StarRailForeground {return $false}
# No native class is loaded, so falling through to any input call fails the test.
. (Read-FunctionBody 'lib/GenshinClick.psm1' 'Invoke-GenshinClick')
. (Read-FunctionBody 'StarRail/lib/StarRailClick.psm1' 'Invoke-StarRailClick')
Check-Case ($null -eq (Invoke-GenshinClick -X 1 -Y 1 -WarningAction SilentlyContinue) -and
    $null -eq (Invoke-StarRailClick -X 1 -Y 1 -WarningAction SilentlyContinue)) 'T09 foreground failure blocks both input paths'
$self=[Diagnostics.Process]::GetCurrentProcess()
Check-Case ((Test-CruiseHost "$($self.Id):$($self.StartTime.ToUniversalTime().Ticks)") -and
    !(Test-CruiseHost "$($self.Id):1")) 'T10 host identity and reused pid'
@{accounts=@(@{uid='123';snapshot='old.lkcred'})}|ConvertTo-Json|Set-Content "$root/StarRail/accounts.json"
$name='A_123_20261231-120000.lkcred'
Start-CruiseIndex $dir 123 $name
Set-Content "$dir/$name" 'dummy'
Seal-CruiseIndex $dir 123 $name
$fail=$true
function Update-StarRailAccountToLatestSnapshot($TargetUid,$OutDir,$ExpectedSnapshot,$PreviousSnapshot){
    if($fail){throw 'simulated disk failure'}
    if($ExpectedSnapshot -cne $name -or $PreviousSnapshot -cne 'old.lkcred'){throw 'wrong index'}
    return @{NewSnapshot=$ExpectedSnapshot}
}
try{Complete-CruiseIndex $dir 123 $name; throw 'unexpected commit'} catch{if($_.Exception.Message -ne 'simulated disk failure'){throw}}
if(!(Test-Path "$dir/123.index-txn")){throw 'missing journal'}
$fail=$false
$replay=Complete-CruiseIndex $dir 123
Check-Case ($replay.NewSnapshot -ceq $name -and !(Test-Path "$dir/123.index-txn")) 'T13 index replay after failed write'
# Exercise the production registry lock body, with only disk writes and metadata replaced.
. (Read-FunctionBody 'StarRail/lib/AccountRegistry.psm1' 'Update-StarRailAccountToLatestSnapshot')
function Invoke-StarRailRegistryLock($RegistryPath,$ScriptBlock){ & $ScriptBlock }
function Read-StarRailAccountRegistry($RegistryPath){return @{accounts=@([pscustomobject]@{uid='123';snapshot='old.lkcred';capturedAtUtc='2026-12-30T12:00:00Z'})}}
function Get-StarRailLatestSnapshotForUid($Uid,$OutDir){return @{FileName='unrelated.lkcred'}}
function Save-StarRailAccountRegistry {throw 'unexpected write'}
try {
    Update-StarRailAccountToLatestSnapshot -TargetUid 123 -RegistryPath "$root/StarRail/accounts.json" -OutDir $dir -ExpectedSnapshot $name -PreviousSnapshot old.lkcred
    throw 'should refuse newer unrelated capture'
} catch { if($_.Exception.Message -notlike '最新快照不是本轮*'){throw} }
'PASS T13 unrelated newer file cannot change registry'
$state=[IO.Directory]::CreateDirectory("$root/out/state").FullName
Set-Content "$state/login-holds.json" '{}'
Set-Content "$state/login-holds.json.bak" '{}'
try {Assert-CruiseReady $root 'R:123';throw 'empty state passed'}catch{if($_.Exception.Message -notlike '掉线记录格式错误*'){throw}}
'PASS T14 worker rejects two empty copies'
