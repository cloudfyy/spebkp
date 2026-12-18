#requires -Version 7.5
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Hourly', 'Daily', 'Monthly', 'Probe', 'Verify', 'Restore')]
    [string] $Operation,
    [switch] $Apply,
    [string] $ConfigDirectory = '/etc/spe-backup',
    [string] $ExpectedDataDiskDirectory,
    [string] $ApplicationPath = (Join-Path $PSScriptRoot 'app' 'SpeBackup')
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if ($Apply -and $Operation -ne 'Restore') { throw 'Apply is only for a restore.' }

if ([IO.Path]::GetExtension($ApplicationPath) -eq '.dll' -or
    -not (Test-Path -LiteralPath $ApplicationPath -PathType Leaf)) {
    throw 'ApplicationPath must refer to the published SpeBackup executable, not its DLL.'
}
$app = (Resolve-Path -LiteralPath $ApplicationPath).ProviderPath
$configurationPath = Join-Path $ConfigDirectory 'worker.json'
$dataDirectory = & (Join-Path $PSScriptRoot 'Get-SpeWorkerDataDirectory.ps1') -ConfigurationPath $configurationPath
if ($PSBoundParameters.ContainsKey('ExpectedDataDiskDirectory') -and $dataDirectory -cne $ExpectedDataDiskDirectory) {
    throw 'The worker data disk directory changed after the Runbook acquired its lock.'
}
$config = Get-Content -Raw -LiteralPath $configurationPath |
    ConvertFrom-Json -AsHashtable -DateKind String
$role = if ($Operation -eq 'Restore') { 'restore' } else { 'backup' }
$settings = $config[$role]
if ($null -eq $settings -or $null -eq $settings.environment) { throw "Missing $role worker configuration." }

$prefix = "SPE_$($role.ToUpperInvariant())"
$certificateKey = "${prefix}_CERTIFICATE_PATH"
$thumbprintKey = "${prefix}_CERTIFICATE_THUMBPRINT"
$secretKey = "${prefix}_SECRET_NAME"
$useCertificate = $settings.environment.Contains($certificateKey)
if ($useCertificate -eq $settings.environment.Contains($secretKey)) {
    throw "Configure exactly one of $certificateKey and $secretKey."
}
if (-not $useCertificate -and $settings.environment.Contains($thumbprintKey)) {
    throw "$thumbprintKey requires $certificateKey."
}
$keys = @('SPE_CLOUD', 'SPE_TENANT_ID', 'SPE_BLOB_URL', 'SPE_STATE_CONTAINER',
    'SPE_ARCHIVE_CONTAINER', 'SPE_MI_CLIENT_ID', "${prefix}_CLIENT_ID")
$optionalKeys = @('SPE_LOG_CONTAINER', 'SPE_TRANSFER_CONCURRENCY', 'SPE_TRANSFER_MAX_BYTES', $thumbprintKey)
if ($useCertificate) {
    $keys += $certificateKey
    $optionalKeys += 'SPE_VAULT_URL', $secretKey
} else {
    $keys += 'SPE_VAULT_URL', $secretKey
    $optionalKeys += $certificateKey
}
foreach ($key in $optionalKeys) {
    if ($settings.environment.Contains($key)) {
        $keys += $key
    } elseif (Test-Path -LiteralPath "Env:$key") {
        Remove-Item -LiteralPath "Env:$key"
    }
}
foreach ($key in $keys) {
    $value = $settings.environment[$key]
    if ($value -isnot [string] -or [string]::IsNullOrWhiteSpace($value)) { throw "Missing required runtime setting $key." }
    [Environment]::SetEnvironmentVariable($key, $value, 'Process')
}
$env:SPE_SCRATCH_DIR = "$dataDirectory/scratch"
$env:SPE_LOG_DIR = "$dataDirectory/logs"

if ($Operation -eq 'Restore') {
    $request = Get-Content -Raw -LiteralPath (Join-Path $ConfigDirectory 'restore.json') |
        ConvertFrom-Json -AsHashtable -DateKind String
    $selection = @('checkpoint', 'month', 'at') | Where-Object { $request.Contains($_) }
    if (@($selection).Count -ne 1 -or $request.source -cnotmatch '^b![a-zA-Z0-9_-]+$' -or
        $request.target -cnotmatch '^b![a-zA-Z0-9_-]+$') {
        throw 'Restore requires a source, a target, and exactly one checkpoint, month, or UTC timestamp.'
    }
    $cliArgs = @('restore', '--container', $request.source, '--target-container', $request.target, "--$selection", $request[$selection])
    foreach ($option in @('path', 'into', 'conflict')) {
        if ($request.Contains($option)) { $cliArgs += "--$option", $request[$option] }
    }
    if ($Apply) {
        $cliArgs += '--apply'
        if ($request.Contains('resumeRunId')) {
            if ($request.resumeRunId -isnot [string] -or $request.resumeRunId -cnotmatch '^[0-9a-f]{32}$') {
                throw 'resumeRunId must be the ID of an existing restore run.'
            }
            $cliArgs += '--resume', $request.resumeRunId
        }
    } elseif ($request.Contains('resumeRunId')) {
        throw 'A restore request containing resumeRunId requires Apply.'
    }
    & $app @cliArgs
    if ($LASTEXITCODE -ne 0) { throw "SPE restore failed (exit $LASTEXITCODE)." }
    return
}

$containers = @($settings.containers)
if ($containers.Count -eq 0 -or @($containers | Where-Object { $_ -cnotmatch '^b![a-zA-Z0-9_-]+$' }).Count -ne 0) {
    throw 'Configure at least one valid backup container ID on the worker.'
}
if ($Operation -eq 'Probe') {
    & $app list --container $containers[0]
    if ($LASTEXITCODE -ne 0) { throw "Worker Blob probe failed (exit $LASTEXITCODE)." }
    return
}
if ($Operation -eq 'Verify') {
    foreach ($container in $containers) {
        & $app verify --container $container --checkpoint latest
        if ($LASTEXITCODE -ne 0) { throw "Worker archive verification failed (exit $LASTEXITCODE)." }
    }
    return
}

foreach ($key in @('captureFileMetadata', 'captureFileVersions')) {
    if ($settings.Contains($key) -and $settings[$key] -isnot [bool]) {
        throw "backup.$key must be a boolean."
    }
}
& (Join-Path $PSScriptRoot 'Invoke-SpeBackup.ps1') -ApplicationPath $app -ContainerId $containers `
    -Schedule $Operation -CaptureAccess:($settings.captureAccess -eq $true) `
    -CaptureContainerProperties:($settings.captureContainerProperties -eq $true) `
    -CaptureFileMetadata:($settings.captureFileMetadata -eq $true) `
    -CaptureFileVersions:($settings.captureFileVersions -eq $true) -SealPreviousUtcMonth:($Operation -eq 'Monthly')
