# Offline only. Parse the batch script and run just the output classifier and guard expression.
$ErrorActionPreference = 'Stop'
$errors=$null
$DryRun=$true
. (Join-Path $PSScriptRoot '../lib/LoginGuard.ps1')
function Write-Run([string] $line) {}
$path = Join-Path $PSScriptRoot '../StarRail/core/Run-AllAccounts.ps1'
$ast = [System.Management.Automation.Language.Parser]::ParseFile($path,[ref]$null,[ref]$errors)
if ($errors.Count) { throw $errors[0] }
$callback = $ast.Find({param($n) $n -is [System.Management.Automation.Language.ScriptBlockExpressionAst] -and
    $n.Extent.Text.Contains('$script:explicitExpiry = $true')},$true).ScriptBlock.GetScriptBlock()
$guard = $ast.Find({param($n) $n -is [System.Management.Automation.Language.AssignmentStatementAst] -and
    $n.Left.Extent.Text -eq '$expiredGuard'},$true)
if (!$guard) { throw 'missing guard' }
$check = [scriptblock]::Create($guard.Right.Extent.Text)
foreach ($case in @(
    @('reason        : account_login_expired',10,'ACCOUNT_GUARD_TRIPPED',$true,$true),
    @('reason : account_mismatch',10,'ACCOUNT_GUARD_TRIPPED',$false,$false),
    @('error : 账号登录过期，请重新登录或保存账号密码',10,'ACCOUNT_GUARD_TRIPPED',$true,$false),
    @('reason : account_login_expired',11,'ACCOUNT_SWITCH_DETECTED',$true,$false),
    @('reason : account_login_expired',10,'',$true,$false),
    @('reason : network_error',1,'TASK_FAILED',$false,$false)
)) {
    $line,$hoExit,$verdict,$hold,$allow = $case
    $script:loginExpired = $script:explicitExpiry = $false
    & $callback "  [交棒] $line"
    if ($script:loginExpired -ne $hold -or (& $check) -ne $allow) { throw "failed $line / $verdict" }
    "PASS $line / $hoExit / $verdict"
}
