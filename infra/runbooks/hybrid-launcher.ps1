#requires -Version 7.2
[CmdletBinding(PositionalBinding = $false)]
param([string] $Mode = '')

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$operation = '__SPE_RUNBOOK_ACTION__'
if ($operation -cnotin @('Hourly', 'Daily', 'Monthly', 'Restore')) {
    throw 'This launcher has no published runbook action.'
}

$workerOptions = @()
if ($operation -ceq 'Restore' -and $Mode -ceq 'apply') {
    $workerOptions += '-Apply'
} elseif ($operation -ceq 'Hourly' -and $Mode -ceq 'probe') {
    $operation = 'Probe'
} elseif ($operation -ceq 'Hourly' -and $Mode -ceq 'verify') {
    $operation = 'Verify'
} elseif ($Mode -cne '') {
    throw 'Unsupported runbook mode. No SPE operation was started.'
}

$flock = '/usr/bin/flock'
$pwsh = '/usr/bin/pwsh'
$resolveDataDisk = '/opt/spe-backup/Get-SpeWorkerDataDirectory.ps1'
$worker = '/opt/spe-backup/Invoke-SpeHybridWorker.ps1'
foreach ($file in @($flock, $pwsh, $resolveDataDisk, $worker)) {
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) {
        throw 'Run this Runbook on a Linux Hybrid Worker with the SPE tool installed.'
    }
}

$dataDirectory = & $resolveDataDisk -ConfigurationPath '/etc/spe-backup/worker.json'
& $flock -n -E 75 "$dataDirectory/scratch/worker.lock" `
    $pwsh -NoLogo -NoProfile -NonInteractive -File $worker -ExpectedDataDiskDirectory $dataDirectory -Operation $operation @workerOptions
if ($LASTEXITCODE -eq 75) {
    throw 'Another SPE job holds the worker lock. Retry after it completes.'
}
if ($LASTEXITCODE -ne 0) {
    throw "SPE Hybrid Worker operation failed (exit $LASTEXITCODE)."
}
