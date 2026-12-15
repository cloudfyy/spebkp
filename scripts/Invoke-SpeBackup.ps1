[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $ApplicationPath,
    [Parameter(Mandatory)]
    [string[]] $ContainerId,
    [Parameter(Mandatory)]
    [ValidateSet('Hourly', 'Daily', 'Monthly')]
    [string] $Schedule,
    [switch] $CaptureAccess,
    [switch] $CaptureContainerProperties,
    [switch] $CaptureFileMetadata,
    [switch] $CaptureFileVersions,
    [switch] $SealPreviousUtcMonth
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if ($SealPreviousUtcMonth -and $Schedule -ne 'Monthly') {
    throw 'SealPreviousUtcMonth requires the Monthly schedule.'
}
if ([IO.Path]::GetExtension($ApplicationPath) -eq '.dll' -or
    -not (Test-Path -LiteralPath $ApplicationPath -PathType Leaf)) {
    throw 'ApplicationPath must refer to the published SpeBackup executable, not its DLL.'
}
$app = (Resolve-Path -LiteralPath $ApplicationPath).ProviderPath

$now = [DateTimeOffset]::UtcNow
$monthStart = [DateTimeOffset]::new($now.Year, $now.Month, 1, 0, 0, 0, [TimeSpan]::Zero)
$previousStart = $monthStart.AddMonths(-1)
foreach ($id in $ContainerId) {
    if ($SealPreviousUtcMonth) {
        $catalog = & $app list --container $id
        if ($LASTEXITCODE -ne 0) { throw "SPE checkpoint listing failed (exit $LASTEXITCODE)." }
        $point = ($catalog | ConvertFrom-Json).checkpoints | Where-Object {
            $time = ([DateTimeOffset] $_.capturedAt).ToUniversalTime()
            $time -ge $previousStart -and $time -lt $monthStart
        } | Select-Object -Last 1
        if ($null -eq $point -or $point.id -cnotmatch '^[a-f0-9]{32}$') {
            throw 'No committed checkpoint exists in the previous UTC month. No archive was sealed.'
        }
        & $app seal --container $id --checkpoint $point.id
        if ($LASTEXITCODE -ne 0) { throw "SPE monthly seal failed (exit $LASTEXITCODE)." }
        continue
    }

    $backupArgs = @('backup', '--container', $id)
    if ($Schedule -ne 'Hourly') { $backupArgs += '--daily' }
    if ($CaptureAccess) { $backupArgs += '--capture-access' }
    if ($CaptureContainerProperties) { $backupArgs += '--capture-container-properties' }
    if ($CaptureFileMetadata) { $backupArgs += '--capture-file-metadata' }
    if ($CaptureFileVersions) { $backupArgs += '--capture-file-versions' }

    $json = & $app @backupArgs
    if ($LASTEXITCODE -ne 0) { throw "SPE backup failed (exit $LASTEXITCODE)." }
    $result = $json | ConvertFrom-Json
    if ($result.checkpoint -cnotmatch '^[a-f0-9]{32}$') { throw 'Backup did not return a checkpoint ID.' }
    $json

    if ($Schedule -ne 'Hourly') {
        $action = if ($Schedule -eq 'Monthly') { 'seal' } else { 'verify' }
        & $app $action --container $id --checkpoint $result.checkpoint
        if ($LASTEXITCODE -ne 0) { throw "Checkpoint $action failed (exit $LASTEXITCODE)." }
    }
}
