#requires -Version 7.5
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot)
$publisher = Join-Path $root 'scripts' 'Publish-SpeRunbooks.ps1'
$fixture = @{
    types = @{ 'spe-backup-daily' = 'Python3' }
    requests = [Collections.Generic.List[object]]::new()
    launches = [Collections.Generic.List[object]]::new()
    exitCode = 0
}

function Assert-Test([bool] $pass, [string] $message) {
    if (-not $pass) { throw $message }
}

function Assert-Failure([scriptblock] $action, [string] $message) {
    try { & $action | Out-Null } catch {
        if ($_.Exception.Message -notlike "*$message*") { throw }
        return
    }
    throw "Expected failure containing: $message"
}

function az {
    switch ("$($args[0]) $($args[1])") {
        'cloud show' { 'AzureChinaCloud' }
        'account show' { 'AzureChinaCloud' }
        'account get-access-token' { 'synthetic-value' }
        default { throw 'Unexpected Azure CLI call.' }
    }
}

function Invoke-RestMethod {
    param([uri] $Uri, [string] $Method, $Authentication, $Token, $MaximumRedirection, $TimeoutSec)
    if ($Method -ne 'Get') { throw 'Expected a read-only preflight.' }
    $name = $Uri.Segments[-1]
    @{ properties = @{ runbookType = $fixture.types[$name] ?? 'PowerShell' } }
}

function Invoke-WebRequest {
    param([uri] $Uri, [string] $Method, [string] $Body, $ContentType, $Authentication, $Token, $MaximumRedirection, $TimeoutSec)
    $fixture.requests.Add(@{ Uri = $Uri; Method = $Method; Body = $Body; ContentType = $ContentType })
    @{ StatusCode = 200 }
}

function Test-Path {
    param([string] $LiteralPath, [string] $PathType)
    $PathType -eq 'Leaf' -and $LiteralPath -in @('/usr/bin/flock', '/usr/bin/pwsh', '/opt/spe-backup/Invoke-SpeHybridWorker.ps1',
        '/opt/spe-backup/Get-SpeWorkerDataDirectory.ps1')
}

function /opt/spe-backup/Get-SpeWorkerDataDirectory.ps1 {
    param([string] $ConfigurationPath)
    Assert-Test ($ConfigurationPath -eq '/etc/spe-backup/worker.json') 'Wrong worker configuration path.'
    '/mnt/spe data'
}

function /usr/bin/flock {
    $fixture.launches.Add(@($args))
    $global:LASTEXITCODE = $fixture.exitCode
}

$accountId = "/subscriptions/$([guid]::NewGuid())/resourceGroups/rg-example/providers/Microsoft.Automation/automationAccounts/aa-example"
Assert-Failure { & $publisher -AutomationAccountId $accountId } 'is not a PowerShell Runbook'
Assert-Test ($fixture.requests.Count -eq 0) 'Publisher wrote content before detecting a wrong Runbook type.'
$fixture.types.Clear()
$fixture.types['spe-backup-daily'] = 'PowerShell72'
& $publisher -AutomationAccountId $accountId | Out-Null
Assert-Test ($fixture.requests.Count -eq 8) 'Expected four drafts and four publishes.'

$launchers = @{}
$names = @('spe-backup-hourly', 'spe-backup-daily', 'spe-backup-monthly', 'spe-restore')
for ($i = 0; $i -lt $names.Count; $i++) {
    $draft = $fixture.requests[2 * $i]
    $publish = $fixture.requests[2 * $i + 1]
    $name = $names[$i]
    Assert-Test ($draft.Uri.Host -eq 'management.chinacloudapi.cn' -and $draft.Uri.AbsolutePath -like "*/$name/draft/content" -and
        $draft.Method -eq 'Put' -and $draft.ContentType -like 'text/plain*' -and
        $publish.Uri.AbsolutePath -like "*/$name/publish" -and $publish.Method -eq 'Post') 'Unexpected Azure publish request.'
    $launchers[$name] = [scriptblock]::Create($draft.Body)
}

& $launchers['spe-backup-hourly']
& $launchers['spe-backup-daily']
& $launchers['spe-backup-monthly']
& $launchers['spe-restore']
& $launchers['spe-restore'] -Mode apply
& $launchers['spe-backup-hourly'] -Mode probe
& $launchers['spe-backup-hourly'] -Mode verify
Assert-Test (($fixture.launches | ForEach-Object {
    $operationIndex = [Array]::IndexOf($_, '-Operation')
    $_[($operationIndex + 1)..($_.Count - 1)] -join ' '
}) -join ',' -ceq 'Hourly,Daily,Monthly,Restore,Restore -Apply,Probe,Verify') 'PowerShell Runbook dispatched unexpected worker commands.'

Assert-Failure { & $launchers['spe-restore'] -Mode '--apply' } 'Unsupported runbook mode'
Assert-Failure { & $launchers['spe-backup-daily'] -Mode verify } 'Unsupported runbook mode'
Assert-Test ($fixture.launches.Count -eq 7) 'An invalid mode launched a worker process.'
$fixture.exitCode = 75
Assert-Failure { & $launchers['spe-backup-hourly'] } 'holds the worker lock'
$lastLaunch = $fixture.launches[-1]
$diskIndex = [Array]::IndexOf($lastLaunch, '-ExpectedDataDiskDirectory')
Assert-Test (($lastLaunch[0..2] -join ' ') -eq '-n -E 75' -and $lastLaunch[3] -eq '/mnt/spe data/scratch/worker.lock' -and
    $diskIndex -ge 0 -and $lastLaunch[$diskIndex + 1] -eq '/mnt/spe data') 'The worker lock and CLI did not receive the same data disk.'
$fixture.exitCode = 1
Assert-Failure { & $launchers['spe-backup-daily'] } 'operation failed (exit 1)'
'PowerShell Runbook publication and launcher tests passed.'
