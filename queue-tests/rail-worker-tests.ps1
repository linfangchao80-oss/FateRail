$ErrorActionPreference="Stop"
$source=Get-Content "$PSScriptRoot/../StarRail/core/Run-AllAccounts.ps1" -Raw
$root=(New-Item -Type Directory -Path "$PSScriptRoot/../../../work/test-$([guid]::NewGuid().ToString('N'))/StarRail" -Force).FullName
foreach($folder in "lib","core","out/srcreds"){[void][IO.Directory]::CreateDirectory("$root/$folder")}
foreach($mod in 'StarRailCred','GameExit','AccountRegistry','M7AHandoff','StepRunner'){Set-Content "$root/lib/$mod.psm1" ''}
$mock=@"
function Invoke-StepProcess {
 param(`$FilePath,`$ArgumentList,`$OutFile,`$ErrFile,`$EchoPrefix,`$OnLine,`$StepLabel,`$TimeoutMinutes)
 if(`$index -eq 4 -and `$StepLabel -eq '切号' -and `$env:CASE -eq 'login' -and '-NoRenewCred' -notin `$ArgumentList){throw 'unexpected renewal'}
 `$code=0
 if(`$index -eq 3){
 if(`$StepLabel -eq '进游戏' -and `$env:CASE -eq 'login'){`$code=7}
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
$source|Set-Content "$root/core/Run-AllAccounts.ps1"
$accounts=1..7|ForEach-Object {Set-Content "$root/out/srcreds/$_.lkcred" 'dummy';@{uid="$_";name="test$_";snapshot="$_.lkcred"}}
@{accounts=$accounts}|ConvertTo-Json|Set-Content "$root/accounts.json"
foreach($case in 'ok','login','task','last','stop','mismatch','unavailable','missing'){
 $env:CASE=$case
 $extra=@()
 if($case -eq 'unavailable'){$extra=@('-Unavailable','3')}
 if($case -eq 'missing'){Remove-Item -LiteralPath "$root/out/srcreds/3.lkcred"}
 $out=& pwsh -NoProfile -File "$root/core/Run-AllAccounts.ps1" @extra 2>&1
 $code=$LASTEXITCODE
 $count=if($case -in 'stop','mismatch'){3}else{7}
 $expect=if($count -eq 3){1}elseif($case -eq 'ok'){0}else{2}
 $dir=Get-ChildItem "$root/out/full-run" -Directory|Sort-Object Name -Descending|Select-Object -First 1
 if(!(Test-Path "$($dir.FullName)/summary.json")){$out|Select-Object -Last 8;throw $case}
 $rows=Get-Content "$($dir.FullName)/summary.json" -Raw|ConvertFrom-Json
 if($code -ne $expect -or $rows.Count -ne $count -or @($rows|Where-Object Exit -ne 0).Count -ne [int]($case -ne 'ok') -or @($out -match '==== 批跑结束').Count -ne 1){$out|Select-Object -Last 10;throw $case}
 "PASS $case code=$code rows=$count"
 Start-Sleep -Milliseconds 1050
}

