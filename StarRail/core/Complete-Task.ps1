# 只处理已完成的真实任务。同步返回后，调用方才可关游戏、换号或重试。
function Complete-StarRailTask {
    param([string]$RootPath, [string]$Uid, [string]$TaskId, [int]$Code,
          [datetime]$StartedUtc, [datetime]$EntryUtc = [datetime]::MinValue,[switch]$VerifyOnly,[string]$ExpectedToken,[string]$ReportDigest)
    $ErrorActionPreference = 'Stop'
    $status = 'BLOCKED'
    $report = $null
    $renew = $null
    $pins=@()
    try {
        if ($Code -notin @(0,1)) { return 'NOT_ATTEMPTED' }
        $file = Get-Item -LiteralPath (Join-Path $RootPath 'out\handoff-last-result.json')
        $entry = Get-Item -LiteralPath (Join-Path $RootPath 'out\enter-game-last-result.json')
        foreach($p in @($file,$entry)){
            $pins+=[IO.File]::Open($p.FullName,'Open','Read','Read')
            $p.Refresh()
        }
        if ($file.LastWriteTimeUtc -lt $StartedUtc -or $entry.LastWriteTimeUtc -lt $EntryUtc -or
            $entry.LastWriteTimeUtc -gt $StartedUtc) { return $status }
        if($ExpectedToken -and (!$ReportDigest -or (Get-FileHash -LiteralPath $file.FullName).Hash -cne $ReportDigest)){return $status}
        $h = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json
        if ($h.TaskId -ne $TaskId -or $h.TargetUid -ne $Uid) { return $status }
        if(! (Test-CruiseProof $h $entry.FullName $ExpectedToken -VerifyOnly:$VerifyOnly)){return $status}
        $report = $h
        $e = Get-Content -LiteralPath $entry.FullName -Raw | ConvertFrom-Json
        if (!$e.Success -or !$e.InWorldConfirmed -or !$e.UidMatch -or
            $e.TargetUid -ne $Uid -or $e.ActualUid -ne $Uid -or
            !$h.UidMatch -or
            $h.UidActual -ne $Uid -or $h.AccountSwitchLineFound -or
            $h.RegistryWritesDuringHandoff -ne 0 -or
            $h.AccountUidInRecord -cne $Uid -or $h.RecordVerified -isnot [bool] -or !$h.RecordVerified -or
            $h.Reason -match '^(account_|stale_snapshot)' -or
            (Test-CruiseExpiry "[交棒] error : $($h.ErrorText)") -or
            $h.VerdictCode -ne @('SUCCESS','TASK_FAILED')[$Code]) { return $status }
        $games = @(Get-Process -Name StarRail)
        if ($games.Count -ne 1 -or $games[0].Id -ne $e.GamePid -or
            $games[0].StartTime.ToUniversalTime().Ticks -ne $e.GameStartTicks -or
            $games[0].StartTime.ToString('yyyy-MM-dd HH:mm:ss') -ne $e.GameStartTime) { return $status }

        if ($VerifyOnly) {
            $status='VERIFIED'
            return $status
        }
        Assert-CruiseReady (Split-Path -Parent $RootPath) "R:$Uid"
        $dir = Join-Path $RootPath 'out\srcreds'
        Claim-CruiseRenewal $RootPath $h.RunToken
        $status = 'FAILED'
        $renew = Invoke-M7AFinalRenewal -LastAccountUid $Uid -OutDir $dir -ResultPath $file.FullName -ExpectedToken $h.RunToken
        if ($renew.Renewed) {
            $status = 'INDEX_FAILED'
            $indexResult = Complete-CruiseIndex $dir $Uid $renew.SnapshotFileName
            if ($renew.SnapshotFileName -and $indexResult.NewSnapshot -eq $renew.SnapshotFileName) {
                $status = 'UPDATED'
            }
        } elseif ($renew.ReasonCategory -match 'UID|HANDOFF|ACCOUNT|BUSY|IDLE|RUNNING') {
            $status = 'BLOCKED'
        }
        Write-Host "[收尾续期] $status ($($renew.ReasonCategory))"
    } catch {
        Write-Host "[收尾续期] $status ($($_.Exception.GetType().Name))"
    } finally {
        foreach($pin in $pins){$pin.Dispose()}
        try {
            if ($null -ne $report -and (Get-Item -LiteralPath $file.FullName).LastWriteTimeUtc -eq $file.LastWriteTimeUtc) {
                $report | Add-Member -NotePropertyName CredentialStatus -NotePropertyValue $status -Force
                if ($null -ne $renew) {
                    $report.CredRenewalAttempted = $renew.Performed
                    $report.CredRenewed = $renew.Renewed
                    $report.CredRenewalReason = $renew.Reason
                    $report.CredRenewalSnapshotPath = $renew.SnapshotPath
                    $report.CredRenewalValueCount = $renew.ValueCount
                    $report.CredRenewalGameRunning = $renew.GameRunningAtCapture
                    $report.PostActions.AutoRenewCred = $renew.Renewed
                }
                $report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $file.FullName -Encoding utf8NoBOM
            }
        } catch { Write-Host '[收尾续期] 未能写回交棒报告。' }
    }
    return $status
}