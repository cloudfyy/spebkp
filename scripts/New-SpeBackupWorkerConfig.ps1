#requires -Version 7.5
[CmdletBinding()]
param(
    [Parameter(Mandatory)][Collections.IDictionary] $DeploymentOutputs,
    [Parameter(Mandatory)][guid] $SpeTenantId,
    [Parameter(Mandatory)][guid] $BackupApplicationId,
    [Parameter(Mandatory)][string[]] $ContainerId,
    [Parameter(Mandatory)][string] $WorkerCertificatePath,
    [Parameter(Mandatory)][string] $PublicCertificatePath,
    [string] $DataDiskDirectory = '/var/lib/spe-backup',
    [ValidatePattern('\.local\.json$')][string] $OutputPath = 'worker.local.json'
)

$ErrorActionPreference = 'Stop'

function Test-LinuxAbsolutePath([string] $Path) {
    $Path -match '^/[^/]+(?:/[^/]+)*/?$' -and
    $Path -notmatch '[\x00-\x1f\x7f\\]|(?:^|/)\.{1,2}(?:/|$)'
}

$destination = $PSCmdlet.GetUnresolvedProviderPathFromPSPath($OutputPath)
if (Test-Path -LiteralPath $destination) { throw 'The output configuration already exists and was not overwritten.' }
if ($SpeTenantId -eq [guid]::Empty -or $BackupApplicationId -eq [guid]::Empty) {
    throw 'The SPE tenant and backup application IDs must not be empty.'
}
$sources = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($source in $ContainerId) {
    if ($source.Length -gt 256 -or $source -cnotmatch '^b![a-zA-Z0-9_-]+$' -or !$sources.Add($source)) {
        throw 'Supply distinct, valid source SPE container IDs.'
    }
}
if (!(Test-LinuxAbsolutePath $DataDiskDirectory)) { throw 'Provide an absolute Linux data disk mount path.' }
if (!(Test-LinuxAbsolutePath $WorkerCertificatePath) -or !$WorkerCertificatePath.EndsWith('.pem', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Provide the absolute path to the PEM already installed on the Worker.'
}

$backupWorker = @($DeploymentOutputs.workers.value | Where-Object { $_.role -ceq 'backup' })
if ($backupWorker.Count -ne 1 -or $backupWorker[0].environment -isnot [Collections.IDictionary]) {
    throw 'Expected one backup worker environment in the foundation deployment outputs.'
}
$fromDeployment = $backupWorker[0].environment
$environment = [ordered]@{}
foreach ($key in 'SPE_CLOUD', 'SPE_BLOB_URL', 'SPE_STATE_CONTAINER', 'SPE_ARCHIVE_CONTAINER', 'SPE_MI_CLIENT_ID', 'SPE_LOG_CONTAINER') {
    if ($key -eq 'SPE_LOG_CONTAINER' -and !$fromDeployment.Contains($key)) { continue }
    $value = $fromDeployment[$key]
    if ($value -isnot [string] -or [string]::IsNullOrWhiteSpace($value)) { throw "The deployment output must provide $key." }
    $environment[$key] = $value
}
$storageSuffix = switch -CaseSensitive ($environment.SPE_CLOUD) {
    'china' { '.blob.core.chinacloudapi.cn' }
    'global' { '.blob.core.windows.net' }
    default { throw 'The deployed Worker cloud must be china or global.' }
}
[uri]$origin = $null
[guid]$identity = [guid]::Empty
if (![uri]::TryCreate($environment.SPE_BLOB_URL, [UriKind]::Absolute, [ref]$origin) -or
    $origin.Scheme -ne 'https' -or !$origin.IsDefaultPort -or $origin.UserInfo -or
    !$origin.IdnHost.EndsWith($storageSuffix, [StringComparison]::OrdinalIgnoreCase) -or
    $origin.AbsolutePath -cne '/' -or $origin.Query -or $origin.Fragment -or
    ![guid]::TryParseExact($environment.SPE_MI_CLIENT_ID, 'D', [ref]$identity) -or $identity -eq [guid]::Empty) {
    throw 'The deployed Blob origin or backup managed identity is invalid.'
}

$publicFile = Get-Item -LiteralPath $PublicCertificatePath
if ($publicFile -isnot [IO.FileInfo] -or $publicFile.Extension -ine '.cer') { throw 'Provide the public DER .cer, not a PEM or PFX.' }
$certificate = [Security.Cryptography.X509Certificates.X509CertificateLoader]::LoadCertificateFromFile($publicFile.FullName)
try {
    if ($certificate.HasPrivateKey -or $certificate.RawData.Length -ne $publicFile.Length -or
        $certificate.NotBefore -gt (Get-Date) -or $certificate.NotAfter -le (Get-Date)) {
        throw 'The public .cer must contain only one currently valid DER certificate.'
    }
    $environment.SPE_BACKUP_CERTIFICATE_THUMBPRINT = $certificate.Thumbprint
} finally {
    $certificate.Dispose()
}
$environment.SPE_TENANT_ID = $SpeTenantId.ToString('D')
$environment.SPE_BACKUP_CLIENT_ID = $BackupApplicationId.ToString('D')
$environment.SPE_BACKUP_CERTIFICATE_PATH = $WorkerCertificatePath
$config = [ordered]@{
    dataDiskDirectory = $DataDiskDirectory.TrimEnd('/')
    backup = [ordered]@{ environment = $environment; containers = $ContainerId }
}

$temporary = Join-Path ([IO.Path]::GetDirectoryName($destination)) "spe-worker-$([guid]::NewGuid().ToString('N')).tmp"
$options = [IO.FileStreamOptions]::new()
$options.Mode = [IO.FileMode]::CreateNew
$options.Access = [IO.FileAccess]::Write
if (!$IsWindows) { $options.UnixCreateMode = [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite }
$bytes = [Text.UTF8Encoding]::new($false).GetBytes(($config | ConvertTo-Json -Depth 6) + "`n")
$stream = [IO.FileStream]::new($temporary, $options)
try {
    try { $stream.Write($bytes, 0, $bytes.Length) } finally { $stream.Dispose() }
    [IO.File]::Move($temporary, $destination)
} finally {
    if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
}
Write-Output 'Created a private backup-only Worker configuration. Existing files were not overwritten.'
