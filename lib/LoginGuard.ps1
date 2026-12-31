# Shared by the legacy runner and standalone StarRail worker. Never read vault payloads.
function Test-CruiseProof($Report,$Entry,$ExpectedToken,[switch]$VerifyOnly){
    if($Report.RunToken -cnotmatch '^[a-f0-9]{32}$' -or ($ExpectedToken -and $Report.RunToken -cne $ExpectedToken) -or
        (!$VerifyOnly -and $Report.RenewalDisabled) -or ($Report.PSObject.Properties['CredentialStatus'] -and $Report.CredentialStatus)){return $false}
    return $Report.EntryDigest -ceq (Get-FileHash -LiteralPath $Entry -Algorithm SHA256 -ErrorAction Stop).Hash
}
function Claim-CruiseRenewal($RootPath,$Token){
    if($Token -cnotmatch '^[a-f0-9]{32}$'){throw '无效交棒标识'}
    $dir=[IO.Directory]::CreateDirectory((Join-Path $RootPath 'out/renewal-claims'))
    [IO.File]::Open((Join-Path $dir.FullName $Token),'CreateNew','Write','None').Dispose()
}
function Assert-CruiseProcess($Process) {
    if(!$env:CRUISE_OWNER_DIR){throw '无法确认进程归属，请先手动退出游戏'}
    $ticket=Join-Path $env:CRUISE_OWNER_DIR "$($Process.Id).owner"
    if(!(Test-Path -LiteralPath $ticket)){throw '进程归属未知，停止切号'}
    $record=[IO.File]::ReadAllLines($ticket)
    if($record.Count -ne 3 -or $record[0] -ne [string]$Process.Id -or
       $record[1] -ne [string]$Process.StartTime.ToUniversalTime().Ticks -or
       !$Process.Path -or $record[2] -ne $Process.Path){throw '原进程已变化，禁止清理'}
}
function Get-CruiseHold([string]$Project,[string]$Key) {
    $state=Join-Path $Project 'out/state'
    $path=Join-Path $state 'login-holds.json'
    if (Test-Path -LiteralPath "$path.txn" -ErrorAction Stop) { throw '凭证事务待恢复' }
    if ($Key -cmatch '^R:([0-9]+)$') {
        $dir=Join-Path $state 'login-events'
        if ((Test-Path -LiteralPath $dir -ErrorAction Stop) -and [IO.Directory]::GetFiles($dir,"$($Matches[1]).*.expired").Length) { throw '存在待同步掉线事件' }
    }
    if($Key.StartsWith('G:')){
        $dir=Join-Path $state 'login-events'
        $id='G'+[Convert]::ToHexString([Text.Encoding]::UTF8.GetBytes($Key.Substring(2)))
        if([IO.Directory]::Exists($dir) -and [IO.Directory]::GetFiles($dir,"$id.*.expired").Length){throw '存在待同步原神掉线事件'}
    }
    $init=(Test-Path -LiteralPath "$path.initialized" -ErrorAction Stop) -or
        (Test-Path -LiteralPath (Join-Path $Project 'out/login-holds.initialized') -ErrorAction Stop)
    $bak=Test-Path -LiteralPath "$path.bak" -ErrorAction Stop
    if (!(Test-Path -LiteralPath $path -ErrorAction Stop)) {
        if($bak -or $init){ throw '掉线记录缺失' }
        return
    }
    $raw=[IO.File]::ReadAllText($path)
    if(($init -or $bak) -and (!$bak -or $raw -cne [IO.File]::ReadAllText("$path.bak"))){ throw '掉线记录与备份不一致' }
    $rows=$raw | ConvertFrom-Json -AsHashtable -ErrorAction Stop
    if((($init -or $bak) -and $rows.Count -eq 0) -or $rows -isnot [Collections.IDictionary]){throw '掉线记录格式错误'}
    foreach($id in $rows.Keys){
        $r=$rows[$id]
        if($id -cnotmatch '^[GR]:[^\\/\r\n]+$' -or $r -isnot [Collections.IDictionary] -or !$r['DetectedAt'] -or
           ($r['Registered'] -and !$r['Candidate'])){throw '掉线记录项无效'}
        $at=[datetimeoffset]$r['DetectedAt']
        if($r['RestoredAt'] -and ([datetimeoffset]$r['RestoredAt']) -lt $at){throw '恢复时间无效'}
        if($null -ne $r['Candidate']){
            $pattern=if($id.StartsWith('G:')){'^relogin_[a-f0-9]{32}$'}else{'^sr_[a-f0-9]{32}_'+[regex]::Escape($id.Substring(2))+'\.lkcred$'}
            if($r['Candidate'] -cnotmatch $pattern){throw '候选凭证无效'}
        }
    }
    if($rows.Contains($Key) -and !$rows[$Key]['RestoredAt']){return $rows[$Key]}
}
function Assert-CruiseReady([string]$Project,[string]$Key,[string]$Verify='') {
    if($Key.StartsWith('R:')){Assert-CruiseAssistantStopped (Join-Path $Project 'StarRail/out/assistant-watch')}
    $hold=Get-CruiseHold $Project $Key
    if(!$hold){if($Verify){throw '验证状态已变化'};return}
    if($Key.StartsWith('R:') -and $Verify -and
       ((!$hold['Candidate'] -and $Verify -ceq 'original') -or
        ($hold['Registered'] -and $hold['Candidate'] -ceq $Verify))){return}
    throw '账号已暂停，请在桌面掉线账号页验证'
}
function Assert-CruiseGameLog([string]$Path,[datetime]$StartedUtc,[string]$Project,[string]$Key,[switch]$WorldConfirmed){
    $bad=$false
    $valid=$false
    foreach($line in [IO.File]::ReadLines($Path)){
        if($line -cnotmatch '^\[(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3})\].*into OnShowUI.*?(\{.*\})'){continue}
        $time=[datetime]::ParseExact($Matches[1],'yyyy-MM-dd HH:mm:ss.fff',[cultureinfo]::InvariantCulture).ToUniversalTime()
        if($time -lt $StartedUtc.AddMilliseconds(-1) -or $time -gt [datetime]::UtcNow.AddSeconds(2)){continue}
        $event=$Matches[2]|ConvertFrom-Json -AsHashtable -ErrorAction Stop
        if(!$event['event_name']){continue}
        if($event.event_name -ceq 'Main' -or ($WorldConfirmed -and $event.event_name -match '^(MainPage|MainUI|MainHUD|InWorld|WorldMap|MapPage|PlayerProfile|AdventureBook|DailyTask)(\.|$)')){$valid=$true}
        if($event['event_name'] -ceq 'Common.Toast'){
            if(!$event['element_data']){$bad=$true;continue}
            foreach($item in $event['element_data']){
                if(!$item['id'] -or ($item.id -eq 'Common.Toast.Notice' -and !$item['text'])){$bad=$true;continue}
                if($item['id'] -ceq 'Common.Toast.Notice' -and $item['text'].Trim() -cmatch '^登录状态已?失效，请重新登录[。！!]*$'){
                    if($Project -and $Key -cmatch '^G:([^\\/\r\n]{1,32})$'){
                        $dir=[IO.Directory]::CreateDirectory((Join-Path $Project 'out/state/login-events'))
                        $id='G'+[Convert]::ToHexString([Text.Encoding]::UTF8.GetBytes($Key.Substring(2)))
                        [IO.File]::WriteAllText((Join-Path $dir.FullName "$id.$([datetime]::UtcNow.Ticks).expired"),'')
                    }
                    throw '登录已失效，禁止续期'
                }
            }
        }
    }
    if(!$valid -or $bad){throw '缺少本轮有效登录日志，禁止续期'}
}
function Write-CruiseExpiry([string]$Project,[string]$Uid) {
    if($Uid -cnotmatch '^[0-9]{1,20}$'){throw 'UID 无效'}
    $dir=[IO.Directory]::CreateDirectory((Join-Path $Project 'out/state/login-events'))
    $p=Join-Path $dir.FullName "$Uid.$([datetime]::UtcNow.Ticks).expired"
    [IO.File]::WriteAllText($p,'')
}
# One intent per UID. Publish before capture and replay only against the original index.
function Start-CruiseIndex([string]$Dir,[string]$Uid,[string]$Name) {
    if ($Uid -cnotmatch '^[0-9]{1,20}$' -or $Name -cnotmatch "^A_$($Uid)_\d{8}-\d{6}\.lkcred$"){throw '续期标识无效'}
    $root=Split-Path (Split-Path $Dir)
    $rows=@((Get-Content -Raw -LiteralPath (Join-Path $root 'accounts.json') | ConvertFrom-Json).accounts | Where-Object uid -eq $Uid)
    if($rows.Count -ne 1){throw '找不到唯一登记账号'}
    [void][IO.Directory]::CreateDirectory($Dir)
    if(Test-Path -LiteralPath (Join-Path $Dir $Name)){throw '拒绝覆盖已有凭证'}
    $journal=Join-Path $Dir "$Uid.index-txn"
    $tmp="$journal.$([guid]::NewGuid().ToString('N')).tmp"
    [IO.File]::WriteAllText($tmp,(@{Previous=$rows[0].snapshot;Name=$Name;Version=2;Digest='';Id=[guid]::NewGuid().ToString('N')}|ConvertTo-Json -Compress))
    try{[IO.File]::Move($tmp,$journal)}finally{[IO.File]::Delete($tmp)}
}
function Seal-CruiseIndex($Dir,$Uid,$Name){
    $journal=Join-Path $Dir "$Uid.index-txn"
    $tx=[IO.File]::ReadAllText($journal)|ConvertFrom-Json
    if($tx.Name -cne $Name -or $tx.Version -ne 2 -or $tx.Digest){throw '捕获事务已变化'}
    $tx.Digest=(Get-FileHash -LiteralPath (Join-Path $Dir $Name) -Algorithm SHA256 -ErrorAction Stop).Hash
    $tmp="$journal.$([guid]::NewGuid().ToString('N')).tmp"
    try{[IO.File]::WriteAllText($tmp,($tx|ConvertTo-Json -Compress));[IO.File]::Move($tmp,$journal,$true)}
    finally{[IO.File]::Delete($tmp)}
}
function Enter-CruiseIndexLock([string]$Dir,[string]$Uid){
    if($Uid -cnotmatch '^[0-9]{1,20}$'){throw '无效账号'}
    [void][IO.Directory]::CreateDirectory($Dir)
    if(([IO.File]::GetAttributes($Dir) -band [IO.FileAttributes]::ReparsePoint)){throw '快照目录不可为链接'}
    return [IO.File]::Open((Join-Path $Dir "$Uid.index-lock"),'OpenOrCreate','ReadWrite','None')
}
function Complete-CruiseIndex([string]$Dir,[string]$Uid,[string]$Expected='') {
    $lease=Enter-CruiseIndexLock $Dir $Uid
    try { Complete-CruiseIndexLocked $Dir $Uid $Expected } finally {$lease.Dispose()}
}
function Complete-CruiseIndexLocked([string]$Dir,[string]$Uid,[string]$Expected='') {
    if($Uid -cnotmatch '^[0-9]{1,20}$'){throw '续期 UID 无效'}
    $journal=Join-Path $Dir "$Uid.index-txn"
    if(!(Test-Path -LiteralPath $journal -ErrorAction Stop)){
        if($Expected){throw '续期事务丢失'}
        return
    }
    $tx=[IO.File]::ReadAllText($journal)|ConvertFrom-Json
    if($tx.Name -cnotmatch "^A_$($Uid)_\d{8}-\d{6}\.lkcred$" -or ($Expected -and $Expected -cne $tx.Name)){throw '续期事务不匹配'}
    $path=Join-Path $Dir $tx.Name
    if(!(Test-Path -LiteralPath $path -ErrorAction Stop)){
        if($Expected){throw '续期快照丢失'}
        $index=Get-Content -Raw -LiteralPath (Join-Path (Split-Path (Split-Path $Dir)) 'accounts.json') -ErrorAction Stop | ConvertFrom-Json
        $row=@($index.accounts | Where-Object uid -eq $Uid)
        if($row.Count -ne 1 -or $row[0].snapshot -cne $tx.Previous){throw '快照缺失且清单已变化，请人工恢复'}
        if(!$tx.Previous -or [IO.Path]::GetFileName($tx.Previous) -cne $tx.Previous){throw '旧快照名称无效'}
        $old=Join-Path $Dir $tx.Previous
        if(![IO.File]::Exists($old) -or ([IO.File]::GetAttributes($old) -band [IO.FileAttributes]::ReparsePoint)){throw '新旧快照不可用，保留事务'}
        Assert-StarRailIndexPayload $old $Uid
        [IO.File]::Delete($journal)
        return
    }
    if((Get-Item -LiteralPath $path).Attributes -band [IO.FileAttributes]::ReparsePoint){throw '拒绝链接快照'}
    $pin=[IO.File]::Open($path,'Open','Read','Read')
    try {
    if($tx.PSObject.Properties['Version']){
        if($tx.Version -ne 2 -or !$tx.Digest -or $tx.Digest -cne [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($pin))){throw '捕获事务摘要缺失或文件变化'}
    }
    Assert-CruiseReady (Split-Path (Split-Path (Split-Path $Dir))) "R:$Uid"
    $result=Update-StarRailAccountToLatestSnapshot -TargetUid $Uid -OutDir $Dir -ExpectedSnapshot $tx.Name -PreviousSnapshot $tx.Previous
    if($result.NewSnapshot -cne $tx.Name){throw '索引更新未确认'}
    [IO.File]::Delete($journal)
    return $result
    } finally {$pin.Dispose()}
}
function Assert-CruiseAssistantStopped([string]$Dir,[scriptblock]$Probe){
    $marker=Join-Path $Dir 'cruise-unconfirmed.stop'
    if(!(Test-Path -LiteralPath $marker -ErrorAction Stop)){return}
    $stamp=[IO.File]::ReadAllText($marker)
    if($stamp -notmatch '^\d+:\d+$'){throw '上次助手身份不明'}
    $running=if($Probe){& $Probe $stamp}else{Test-CruiseHost $stamp -StrictProbe}
    if($running -isnot [bool] -or $running){throw '上次助手未确认退出'}
    [IO.File]::Delete($marker)
}
function Test-CruiseHost([string]$Stamp,[switch]$StrictProbe) {
    if($Stamp -cnotmatch '^(\d+):(\d+)$'){return $false}
    $hostProcess=$null; $id=[int]$Matches[1]; $ticks=[long]$Matches[2]
    try {
        $hostProcess=[Diagnostics.Process]::GetProcessById($id)
        return !$hostProcess.HasExited -and $hostProcess.StartTime.ToUniversalTime().Ticks -eq $ticks
    } catch [ArgumentException] {return $false}
    catch {if($StrictProbe){throw '上次助手状态不可读'};return $false} finally {if($null -ne $hostProcess){$hostProcess.Dispose()}}
}
function Get-CruiseEntryReason([string]$Text) {
    $message=$Text.Trim() -creplace '^\[\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\]\s*',''
    $message=$message -creplace '^\[失败\]\s*','' -creplace '\s*\(exit=\d+\)$',''
    $message=$message -creplace '^未能达到 InWorld（exit=\d+）[：:]\s*',''
    if($message -ceq 'account_login_expired' -or
       (Test-CruiseExpiry "[进游戏] $message") -or
       (Test-CruiseExpiry "[进游戏] error : $message")){return 'account_login_expired'}
}
function Test-CruiseExpiry([string]$Line){
    return $Line -cmatch '^\s*\[(交棒|进游戏)\]\s*(?:reason\s*[:：]\s*account_login_expired|error\s*[:：]\s*账号登录过期[，,]请重新登录(?:或保存账号密码)?[。！!]?)\s*$'
}
