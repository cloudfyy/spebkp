#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $ConfigurationPath,
    [switch] $AllowUnmounted
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$config = Get-Content -Raw -LiteralPath $ConfigurationPath | ConvertFrom-Json -AsHashtable
if ($config -isnot [Collections.IDictionary]) {
    throw 'Worker configuration must be a JSON object.'
}

$directory = if ($config.Contains('dataDiskDirectory')) { $config.dataDiskDirectory } else { '/var/lib/spe-backup' }
if ($directory -isnot [string] -or $directory -notmatch '^/[^/]+(?:/[^/]+)*/?$' -or
    $directory -match '[\x00-\x1f\x7f\\]|(?:^|/)\.{1,2}(?:/|$)') {
    throw 'dataDiskDirectory must be an absolute Linux data disk mount path without relative segments.'
}
$directory = $directory.TrimEnd('/')
$mode = if ($AllowUnmounted) { '-m' } else { '-e' }
$resolved = & /usr/bin/realpath $mode -- $directory 2>$null
if ($LASTEXITCODE -ne 0 -or $resolved -cne $directory) {
    throw 'The worker data disk directory must exist and cannot traverse a symbolic link.'
}
if (-not $AllowUnmounted) {
    & /usr/bin/mountpoint -q -- $directory
    if ($LASTEXITCODE -ne 0) {
        throw 'The configured worker data disk directory is not mounted. No data will be written to the OS disk.'
    }
}
$directory
