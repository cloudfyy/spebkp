[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $ApplicationPath,
    [Parameter(Mandatory)]
    [string[]] $ContainerId,
    [Parameter(Mandatory)]
    [ValidateSet('Hourly', 'Daily', 'Monthly')]
    [string] $Schedule,
    [switch] $CaptureAccess
)

$ErrorActionPreference = 'Stop'
$app = (Resolve-Path -LiteralPath $ApplicationPath).ProviderPath
if (-not (Test-Path -LiteralPath $app -PathType Leaf)) {
    throw 'ApplicationPath must refer to the published SpeBackup.dll.'
}

foreach ($id in $ContainerId) {
    $backupArgs = @($app, 'backup', '--container', $id)
    if ($Schedule -ne 'Hourly') { $backupArgs += '--daily' }
    if ($CaptureAccess) { $backupArgs += '--capture-access' }

    $json = & dotnet @backupArgs
    if ($LASTEXITCODE -ne 0) { throw "SPE backup failed (exit $LASTEXITCODE)." }
    $result = $json | ConvertFrom-Json
    if ($result.checkpoint -cnotmatch '^[a-f0-9]{32}$') { throw 'Backup did not return a checkpoint ID.' }
    $json

    if ($Schedule -ne 'Hourly') {
        $action = if ($Schedule -eq 'Monthly') { 'seal' } else { 'verify' }
        & dotnet $app $action --container $id --checkpoint $result.checkpoint
        if ($LASTEXITCODE -ne 0) { throw "Checkpoint $action failed (exit $LASTEXITCODE)." }
    }
}
