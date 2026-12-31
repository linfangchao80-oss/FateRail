$ErrorActionPreference="Stop"
$source=Get-Content "$PSScriptRoot/../StarRail/core/Run-AllAccounts.ps1" -Raw
$tmpBase=Join-Path ([IO.Path]::GetTempPath()) ("faterail-worker-test-" + [guid]::NewGuid().ToString('N'))
$root=(New-Item -Type Directory -Path "$tmpBase/StarRail" -Force).FullName
try {
[void][IO.Directory]::CreateDirectory("$root/../lib")
Copy-Item "$PSScriptRoot/../lib/LoginGuard.ps1" "$root/../lib"
foreach($folder in "lib","core","out/srcreds"){[void][IO.Directory]::CreateDirectory("$root/$folder")}
foreach($mod in 'StarRailCred','GameExit','AccountRegistry','M7AHandoff','StepRunner'){Set-Content "$root/lib/$mod.psm1" ''}
Copy-Item "$PSScriptRoot/../StarRail/core/Complete-Task.ps1" "$root/core/Complete-Task.ps1"
$mock=@"
function Invoke-StepProcess {
 param(`$FilePath,`$ArgumentList,`$OutFile,`$ErrFile,`$EchoPrefix,`$OnLine,`$StepLabel,`$TimeoutMinutes)
 if(`$index -eq 4 -and `$StepLabel -eq '切号' -and `$env:CASE -eq 'login' -and '-NoRenewCred' -notin `$ArgumentList){throw 'unexpected renewal'}
 `$code=0
 if(`$index -eq 3){
 if(`$StepLabel -eq '进游戏' -and `$env:CASE -eq 'login'){`$code=7}
 if(`$StepLabel -eq '进游戏' -and `$env:CASE -eq 'entry-expired'){ & `$OnLine (`$EchoPrefix+'[2026-12-31 12:00:00] [失败] 未能达到 InWorld（exit=7）：账号登录过期，请重新登录  (exit=7)');`$code=7}
 if(`$StepLabel -eq '交棒' -and `$env:CASE -eq 'expiry'){ & `$OnLine (`$EchoPrefix+'reason : account_login_expired');`$code=1}
 if(`$StepLabel -eq '交棒' -and `$env:CASE -eq 'idle'){ & `$OnLine (`$EchoPrefix+'[静默停止] 无进展');`$code=1}
 if(`$StepLabel -eq '交棒' -and `$env:CASE -eq 'task'){`$code=1}
 if(`$StepLabel -eq '交棒' -and `$env:CASE -eq 'stop'){`$code=6}
 if(`$StepLabel -eq '进游戏' -and `$env:CASE -eq 'mismatch'){`$code=5}
 }
 if(`$index -eq 7 -and `$StepLabel -eq '进游戏' -and `$env:CASE -eq 'last'){`$code=7}
 [pscustomobject]@{TimedOut=`$false;ExitCode=`$code}
}
function Test-StarRailGameExitAllowed { @{Allowed=`$true;Message='mock'} }
function Close-StarRailGame { [pscustomobject]@{Closed=`$true;Forced=`$false;ForcedCount=0;GracefulCount=1;Remaining=@();ElapsedSeconds=0;Message='mock'} }
function Invoke-M7AFinalRenewal { throw 'mock only' }
function Get-Process { return `$null }
"@
$source=$source -replace '(?m)^\$isAdmin = .*$', '$isAdmin = $true'
$source=$source.Replace('# ── 步骤看门狗',$mock+"`n# ── 步骤看门狗")
if(!$source.Contains('function Invoke-StepProcess')){throw 'mock missing'}
$source|Set-Content "$root/core/Run-AllAccounts.ps1" -Encoding utf8NoBOM
$accounts=1..7|ForEach-Object {Set-Content "$root/out/srcreds/$_.lkcred" 'dummy';@{uid="$_";name="test$_";snapshot="$_.lkcred"}}
@{accounts=$accounts}|ConvertTo-Json|Set-Content "$root/accounts.json" -Encoding utf8NoBOM
foreach($case in 'ok','login','task','last','stop','mismatch','unavailable','idle','missing','expiry','entry-expired'){
 $env:CASE=$case
 $extra=@()
 if($case -eq 'unavailable'){$extra=@('-Unavailable','3')}
 if($case -eq 'expiry'){Set-Content "$root/out/srcreds/3.lkcred" 'dummy'}
 if($case -eq 'missing'){Remove-Item -LiteralPath "$root/out/srcreds/3.lkcred"}
 $out=& pwsh -NoProfile -File "$root/core/Run-AllAccounts.ps1" @extra 2>&1
 $code=$LASTEXITCODE
 $count=if($case -in 'stop','mismatch','idle'){3}else{7}
 $expect=if($count -eq 3){1}elseif($case -eq 'ok'){0}else{2}
 $dir=Get-ChildItem "$root/out/full-run" -Directory|Sort-Object Name -Descending|Select-Object -First 1
 if(!(Test-Path "$($dir.FullName)/summary.json")){$out|Select-Object -Last 8;throw $case}
 $rows=Get-Content "$($dir.FullName)/summary.json" -Raw|ConvertFrom-Json
 if($code -ne $expect -or $rows.Count -ne $count -or @($rows|Where-Object Exit -ne 0).Count -ne [int]($case -ne 'ok') -or @($out -match '==== 批跑结束').Count -ne 1){$out|Select-Object -Last 10;throw $case}
 if($case -eq 'login' -and $rows[2].CredentialStatus -eq 'LOGIN_EXPIRED'){throw 'login page false positive'}
 if($case -in 'expiry','entry-expired'){
     if($rows[2].CredentialStatus -ne 'LOGIN_EXPIRED' -or ![IO.Directory]::GetFiles("$root/../out/state/login-events",'3.*.expired').Length){throw 'missing offline event'}
     foreach($eventFile in [IO.Directory]::GetFiles("$root/../out/state/login-events",'3.*.expired')){
         [IO.File]::Delete($eventFile)
     }
 }
 "PASS $case code=$code rows=$count"
 Start-Sleep -Milliseconds 1050
}
# V3.3.9 + V3.4.0：禁用账号跳过测试（混合启用/禁用 + 全禁用）
$env:CASE='ok'
$mixedAccounts = 1..7 | ForEach-Object {
    Set-Content "$root/out/srcreds/$_.lkcred" 'dummy'
    if ($_ -in 3, 5) { @{ uid = "$_"; name = "test$_"; snapshot = "$_.lkcred"; enabled = $false } }
    else { @{ uid = "$_"; name = "test$_"; snapshot = "$_.lkcred" } }
}
@{ schema = 2; accounts = $mixedAccounts } | ConvertTo-Json -Depth 5 | Set-Content "$root/accounts.json" -Encoding utf8NoBOM
$out = & pwsh -NoProfile -File "$root/core/Run-AllAccounts.ps1" 2>&1
$code = $LASTEXITCODE
$dir = Get-ChildItem "$root/out/full-run" -Directory | Sort-Object Name -Descending | Select-Object -First 1
if (!(Test-Path "$($dir.FullName)/summary.json")) { $out | Select-Object -Last 8; throw 'disabled' }
$rows = @(Get-Content "$($dir.FullName)/summary.json" -Raw | ConvertFrom-Json)
if ($code -ne 0 -or $rows.Count -ne 5 -or @($rows | Where-Object { $_.Uid -in '3', '5' }).Count -ne 0 -or
    @($out -match 'uid=3.*账号已禁用').Count -ne 1 -or @($out -match 'uid=5.*账号已禁用').Count -ne 1 -or
    @($out -match '==== 批跑结束').Count -ne 1) {
    $out | Select-Object -Last 12; throw 'disabled'
}
"PASS disabled code=$code rows=$($rows.Count)"
Start-Sleep -Milliseconds 1050

$allDisabled = 1..2 | ForEach-Object { @{ uid = "$_"; name = "test$_"; snapshot = "$_.lkcred"; enabled = $false } }
@{ schema = 2; accounts = $allDisabled } | ConvertTo-Json -Depth 5 | Set-Content "$root/accounts.json" -Encoding utf8NoBOM
$out = & pwsh -NoProfile -File "$root/core/Run-AllAccounts.ps1" 2>&1
$code = $LASTEXITCODE
$dir = Get-ChildItem "$root/out/full-run" -Directory | Sort-Object Name -Descending | Select-Object -First 1
$rows = @(Get-Content "$($dir.FullName)/summary.json" -Raw | ConvertFrom-Json)
if ($code -ne 0 -or $rows.Count -ne 0 -or @($out -match '==== 批跑结束').Count -ne 1) {
    $out | Select-Object -Last 12; throw 'all-disabled'
}
"PASS all-disabled code=$code rows=$($rows.Count)"
} finally {
    if (Test-Path -LiteralPath $tmpBase) { Remove-Item -LiteralPath $tmpBase -Recurse -Force -ErrorAction SilentlyContinue }
}