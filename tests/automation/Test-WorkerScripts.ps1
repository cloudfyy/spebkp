#requires -Version 7.5
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot)
$scripts = Join-Path $root 'scripts'
$fixture = Join-Path ([IO.Path]::GetTempPath()) "spe-tests-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $fixture | Out-Null
$app = Join-Path $fixture 'SpeBackupFixture.ps1'
$legacyDll = Join-Path $fixture 'SpeBackup.dll'
$config = Join-Path $fixture 'worker.json'
$restore = Join-Path $fixture 'restore.json'
$generatedConfig = Join-Path $fixture 'worker.local.json'
$publicCer = Join-Path $fixture 'test.cer'
$fixtureState = @{ calls = [Collections.Generic.List[object]]::new(); points = @(); mounted = $true }

function /usr/bin/realpath {
    $global:LASTEXITCODE = 0
    $args[-1]
}

function /usr/bin/mountpoint {
    $global:LASTEXITCODE = if ($fixtureState.mounted) { 0 } else { 1 }
}

function Invoke-FakeSpeBackup {
    $fixtureState.calls.Add([pscustomobject]@{
        Arguments = @($args)
        Identity = $env:SPE_MI_CLIENT_ID
        LogContainer = $env:SPE_LOG_CONTAINER
        LogDirectory = $env:SPE_LOG_DIR
        ScratchDirectory = $env:SPE_SCRATCH_DIR
        TransferConcurrency = $env:SPE_TRANSFER_CONCURRENCY
        TransferBudget = $env:SPE_TRANSFER_MAX_BYTES
        BackupCertificate = $env:SPE_BACKUP_CERTIFICATE_PATH
        BackupThumbprint = $env:SPE_BACKUP_CERTIFICATE_THUMBPRINT
        BackupSecret = $env:SPE_BACKUP_SECRET_NAME
        Vault = $env:SPE_VAULT_URL
    })
    $global:LASTEXITCODE = 0
    switch ($args[0]) {
        'backup' { @{ checkpoint = 'a' * 32 } | ConvertTo-Json -Compress }
        'list' { @{ checkpoints = $fixtureState.points } | ConvertTo-Json -Depth 3 -Compress }
        'seal' { '{"sealed":true}' }
        'verify' { '{"verified":true}' }
    }
}

function dotnet { throw 'Worker scripts must invoke the published executable directly.' }

function Assert-Test([bool] $pass, [string] $message) {
    if (-not $pass) { throw $message }
}

try {
    $rsa = [Security.Cryptography.RSA]::Create(2048)
    try {
        $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new(
            'CN=spe-worker-config-test', $rsa, [Security.Cryptography.HashAlgorithmName]::SHA256,
            [Security.Cryptography.RSASignaturePadding]::Pkcs1)
        $certificate = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-1), [DateTimeOffset]::UtcNow.AddDays(1))
        try {
            [IO.File]::WriteAllBytes($publicCer, $certificate.RawData)
            $thumbprint = $certificate.Thumbprint
        } finally { $certificate.Dispose() }
    } finally { $rsa.Dispose() }

    $identity = [guid]::NewGuid().ToString('D')
    $configParams = @{
        DeploymentOutputs = @{
            workers = @{ value = @(
                @{ role = 'restore'; environment = @{ SPE_MI_CLIENT_ID = [guid]::NewGuid().ToString('D') } }
                @{ role = 'backup'; environment = @{
                    SPE_CLOUD = 'china'
                    SPE_BLOB_URL = 'https://storage.' + 'blob.core.chinacloudapi.cn/'
                    SPE_STATE_CONTAINER = 'spe-state'
                    SPE_ARCHIVE_CONTAINER = 'spe-archive'
                    SPE_LOG_CONTAINER = 'spe-logs'
                    SPE_MI_CLIENT_ID = $identity
                    SPE_VAULT_URL = 'https://vault.example.invalid'
                } }
            ) }
        }
        SpeTenantId = [guid]::NewGuid()
        BackupApplicationId = [guid]::NewGuid()
        ContainerId = @('b!source', 'b!second')
        WorkerCertificatePath = '/etc/spe-backup/certificates/spe-backup.example/spe-backup.pem'
        PublicCertificatePath = $publicCer
        OutputPath = $generatedConfig
    }
    $generator = Join-Path $scripts 'New-SpeBackupWorkerConfig.ps1'
    & $generator @configParams | Out-Null
    $savedConfig = Get-Content -Raw -LiteralPath $generatedConfig | ConvertFrom-Json -AsHashtable
    $savedEnvironment = $savedConfig.backup.environment
    Assert-Test ($savedConfig.dataDiskDirectory -ceq '/var/lib/spe-backup' -and !$savedConfig.Contains('restore') -and
        ($savedConfig.backup.containers -join ',') -ceq 'b!source,b!second' -and $savedEnvironment.SPE_MI_CLIENT_ID -ceq $identity -and
        $savedEnvironment.SPE_BACKUP_CLIENT_ID -ceq $configParams.BackupApplicationId.ToString('D') -and
        $savedEnvironment.SPE_TENANT_ID -ceq $configParams.SpeTenantId.ToString('D') -and
        $savedEnvironment.SPE_BACKUP_CERTIFICATE_PATH -ceq $configParams.WorkerCertificatePath -and
        $savedEnvironment.SPE_BACKUP_CERTIFICATE_THUMBPRINT -ceq $thumbprint -and
        !$savedEnvironment.Contains('SPE_VAULT_URL') -and !$savedEnvironment.Contains('SPE_BACKUP_SECRET_NAME')) `
        'Certificate configuration did not select the deployed backup environment and public certificate.'
    $before = Get-Content -Raw -LiteralPath $generatedConfig
    $configParams.ContainerId = @('b!different')
    $refused = $false
    try { & $generator @configParams | Out-Null } catch {
        if ($_.Exception.Message -notmatch 'already exists') { throw }
        $refused = $true
    }
    Assert-Test ($refused -and (Get-Content -Raw -LiteralPath $generatedConfig) -ceq $before) `
        'Generating another setup overwrote an existing private Worker configuration.'

    Set-Content -LiteralPath $app -Value 'Invoke-FakeSpeBackup @args'
    New-Item -ItemType File -Path $legacyDll | Out-Null
    foreach ($launch in @(
        { & (Join-Path $scripts 'Invoke-SpeHybridWorker.ps1') -Operation Probe -ConfigDirectory $fixture -ApplicationPath $legacyDll },
        { & (Join-Path $scripts 'Invoke-SpeBackup.ps1') -Schedule Hourly -ContainerId 'b!source' -ApplicationPath $legacyDll }
    )) {
        $rejected = $false
        try { & $launch | Out-Null } catch {
            if ($_.Exception.Message -notmatch 'published SpeBackup executable') { throw }
            $rejected = $true
        }
        Assert-Test $rejected 'A worker script accepted an old DLL-only publish.'
    }
    $environment = @{
        SPE_CLOUD = 'china'
        SPE_TENANT_ID = 'synthetic-tenant'
        SPE_BLOB_URL = 'https://storage.example.invalid'
        SPE_STATE_CONTAINER = 'state'
        SPE_ARCHIVE_CONTAINER = 'archive'
        SPE_LOG_CONTAINER = 'spe-logs'
        SPE_VAULT_URL = 'https://vault.example.invalid'
    }
    $workerConfig = @{
        dataDiskDirectory = '/mnt/spe data'
        backup = @{
            containers = @('b!source')
            captureContainerProperties = $true
            environment = $environment + @{
                SPE_MI_CLIENT_ID = 'backup-identity'
                SPE_BACKUP_CLIENT_ID = 'backup-app'
                SPE_BACKUP_SECRET_NAME = 'backup-secret-name'
            }
        }
        restore = @{
            environment = $environment + @{
                SPE_MI_CLIENT_ID = 'restore-identity'
                SPE_RESTORE_CLIENT_ID = 'restore-app'
                SPE_RESTORE_SECRET_NAME = 'restore-secret-name'
                SPE_TRANSFER_CONCURRENCY = '2'
                SPE_TRANSFER_MAX_BYTES = '67108864'
            }
        }
    }
    $workerConfig | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $config
    $restoreRequest = @{ source = 'b!source'; target = 'b!target'; at = '2000-01-01T00:00:00Z'; path = 'A folder/Note.txt' }
    $restoreRequest | ConvertTo-Json | Set-Content -LiteralPath $restore

    & (Join-Path $scripts 'Invoke-SpeHybridWorker.ps1') -Operation Restore -ConfigDirectory $fixture -ApplicationPath $app `
        -ExpectedDataDiskDirectory '/mnt/spe data'
    $preview = $fixtureState.calls[0]
    Assert-Test ($preview.Identity -eq 'restore-identity' -and '--apply' -notin $preview.Arguments) 'Restore preview used the wrong identity or enabled writes.'
    Assert-Test ($preview.LogContainer -eq 'spe-logs' -and $preview.LogDirectory -eq '/mnt/spe data/logs' -and
        $preview.ScratchDirectory -eq '/mnt/spe data/scratch') 'Restore did not use the configured data disk.'
    Assert-Test ('A folder/Note.txt' -in $preview.Arguments -and '2000-01-01T00:00:00Z' -in $preview.Arguments) 'Restore input did not survive argument binding.'
    $restoreRequest['resumeRunId'] = 'b' * 32
    $restoreRequest | ConvertTo-Json | Set-Content -LiteralPath $restore
    & (Join-Path $scripts 'Invoke-SpeHybridWorker.ps1') -Operation Restore -Apply -ConfigDirectory $fixture -ApplicationPath $app
    $applied = $fixtureState.calls[1]
    Assert-Test ('--apply' -in $applied.Arguments -and '--resume' -in $applied.Arguments -and ('b' * 32) -in $applied.Arguments `
        -and $applied.TransferConcurrency -eq '2' -and $applied.TransferBudget -eq '67108864') `
        'Confirmed restore did not pass resume and transfer settings.'

    $fixtureState.calls.Clear()
    & (Join-Path $scripts 'Invoke-SpeHybridWorker.ps1') -Operation Daily -ConfigDirectory $fixture -ApplicationPath $app | Out-Null
    Assert-Test ($fixtureState.calls.Count -eq 2 -and $fixtureState.calls[0].Arguments[0] -eq 'backup' -and
        '--daily' -in $fixtureState.calls[0].Arguments -and '--capture-container-properties' -in $fixtureState.calls[0].Arguments -and
        '--capture-access' -notin $fixtureState.calls[0].Arguments -and '--capture-file-metadata' -notin $fixtureState.calls[0].Arguments -and
        '--capture-file-versions' -notin $fixtureState.calls[0].Arguments -and $fixtureState.calls[1].Arguments[0] -eq 'verify') `
        'The daily backup and verification did not respect opt-in metadata and version capture.'

    $workerConfig.backup.captureFileMetadata = $true
    $workerConfig.backup.captureFileVersions = $true
    $workerConfig | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $config
    $fixtureState.calls.Clear()
    & (Join-Path $scripts 'Invoke-SpeHybridWorker.ps1') -Operation Hourly -ConfigDirectory $fixture -ApplicationPath $app | Out-Null
    Assert-Test ($fixtureState.calls.Count -eq 1 -and $fixtureState.calls[0].Arguments[0] -eq 'backup' -and
        '--capture-file-metadata' -in $fixtureState.calls[0].Arguments -and '--capture-file-versions' -in $fixtureState.calls[0].Arguments -and
        '--capture-access' -notin $fixtureState.calls[0].Arguments) `
        'The hourly backup did not dispatch with opt-in file metadata and version capture.'

    $workerConfig.backup.captureFileMetadata = 'true'
    $workerConfig | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $config
    $fixtureState.calls.Clear()
    $invalidCapture = $false
    try {
        & (Join-Path $scripts 'Invoke-SpeHybridWorker.ps1') -Operation Hourly -ConfigDirectory $fixture -ApplicationPath $app | Out-Null
    } catch {
        if ($_.Exception.Message -notmatch 'backup.captureFileMetadata must be a boolean') { throw }
        $invalidCapture = $true
    }
    Assert-Test ($invalidCapture -and $fixtureState.calls.Count -eq 0) 'A string enabled file metadata capture.'
    $workerConfig.backup.captureFileMetadata = $true
    $workerConfig | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $config

    $now = [DateTimeOffset]::UtcNow
    $thisMonth = [DateTimeOffset]::new($now.Year, $now.Month, 1, 0, 0, 0, [TimeSpan]::Zero)
    $fixtureState.points = @(
        @{ id = 'a' * 32; capturedAt = $thisMonth.AddMonths(-2).ToString('o') },
        @{ id = 'b' * 32; capturedAt = $thisMonth.AddMonths(-1).ToString('o') },
        @{ id = 'c' * 32; capturedAt = $thisMonth.AddSeconds(-1).ToString('o') },
        @{ id = 'd' * 32; capturedAt = $thisMonth.ToString('o') }
    )
    $fixtureState.calls.Clear()
    & (Join-Path $scripts 'Invoke-SpeHybridWorker.ps1') -Operation Monthly -ConfigDirectory $fixture -ApplicationPath $app | Out-Null
    Assert-Test ($fixtureState.calls.Count -eq 2 -and $fixtureState.calls[0].Arguments[0] -eq 'list') 'Monthly ran an unexpected command.'
    Assert-Test ($fixtureState.calls[1].Identity -eq 'backup-identity' -and $fixtureState.calls[1].LogContainer -eq 'spe-logs' -and
        $fixtureState.calls[1].Arguments[0] -eq 'seal' -and
        $fixtureState.calls[1].Arguments[-1] -eq ('c' * 32)) 'Monthly did not seal the last checkpoint of the previous UTC month.'
    $fixtureState.points = @($fixtureState.points[0], $fixtureState.points[-1])
    $fixtureState.calls.Clear()
    $caught = $false
    try {
        & (Join-Path $scripts 'Invoke-SpeHybridWorker.ps1') -Operation Monthly -ConfigDirectory $fixture -ApplicationPath $app
    } catch {
        if ($_.Exception.Message -notmatch 'No committed checkpoint exists') { throw }
        $caught = $true
    }
    Assert-Test ($caught -and $fixtureState.calls.Count -eq 1) 'Monthly selected a checkpoint outside the requested month.'

    $workerConfig.backup.environment.Remove('SPE_LOG_CONTAINER')
    $workerConfig.Remove('dataDiskDirectory')
    $workerConfig | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $config
    & (Join-Path $scripts 'Invoke-SpeHybridWorker.ps1') -Operation Probe -ConfigDirectory $fixture -ApplicationPath $app | Out-Null
    Assert-Test ($null -eq $fixtureState.calls[-1].LogContainer -and $fixtureState.calls[-1].LogDirectory -eq '/var/lib/spe-backup/logs' `
        -and $null -eq $fixtureState.calls[-1].TransferConcurrency -and $null -eq $fixtureState.calls[-1].TransferBudget) `
        'A legacy worker configuration did not retain default transfer and logging behavior.'

    $backupEnv = $workerConfig.backup.environment
    $backupEnv.Remove('SPE_BACKUP_SECRET_NAME')
    $backupEnv.Remove('SPE_VAULT_URL')
    $backupEnv.SPE_BACKUP_CERTIFICATE_PATH = '/etc/spe-backup/certificates/spe-backup.example/spe-backup.pem'
    $backupEnv.SPE_BACKUP_CERTIFICATE_THUMBPRINT = 'a' * 40
    $workerConfig | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $config
    & (Join-Path $scripts 'Invoke-SpeHybridWorker.ps1') -Operation Probe -ConfigDirectory $fixture -ApplicationPath $app | Out-Null
    $certProbe = $fixtureState.calls[-1]
    Assert-Test ($certProbe.BackupCertificate -eq $backupEnv.SPE_BACKUP_CERTIFICATE_PATH -and
        $certProbe.BackupThumbprint -eq $backupEnv.SPE_BACKUP_CERTIFICATE_THUMBPRINT -and
        $null -eq $certProbe.BackupSecret -and $null -eq $certProbe.Vault) `
        'The certificate worker configuration did not clear the inherited secret and Vault settings.'

    $backupEnv.SPE_BACKUP_SECRET_NAME = 'backup-secret-name'
    $workerConfig | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $config
    $callCount = $fixtureState.calls.Count
    $caught = $false
    try {
        & (Join-Path $scripts 'Invoke-SpeHybridWorker.ps1') -Operation Probe -ConfigDirectory $fixture -ApplicationPath $app
    } catch {
        if ($_.Exception.Message -notmatch 'Configure exactly one of SPE_BACKUP_CERTIFICATE_PATH and SPE_BACKUP_SECRET_NAME') { throw }
        $caught = $true
    }
    Assert-Test ($caught -and $fixtureState.calls.Count -eq $callCount) 'Conflicting credentials did not stop the job.'

    $backupEnv.Remove('SPE_BACKUP_CERTIFICATE_PATH')
    $backupEnv.Remove('SPE_BACKUP_CERTIFICATE_THUMBPRINT')
    $backupEnv.SPE_VAULT_URL = $environment.SPE_VAULT_URL
    $workerConfig | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $config
    & (Join-Path $scripts 'Invoke-SpeHybridWorker.ps1') -Operation Probe -ConfigDirectory $fixture -ApplicationPath $app | Out-Null
    Assert-Test ($null -eq $fixtureState.calls[-1].BackupCertificate -and $null -eq $fixtureState.calls[-1].BackupThumbprint -and
        $fixtureState.calls[-1].BackupSecret -eq 'backup-secret-name') `
        'The worker did not clear inherited certificate settings in secret mode.'

    $workerConfig.backup.containers = @('b!source', 'b!second')
    $workerConfig | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $config
    $fixtureState.calls.Clear()
    & (Join-Path $scripts 'Invoke-SpeHybridWorker.ps1') -Operation Verify -ConfigDirectory $fixture -ApplicationPath $app | Out-Null
    Assert-Test (($fixtureState.calls | ForEach-Object { $_.Arguments -join ' ' }) -join ';' -ceq
        'verify --container b!source --checkpoint latest;verify --container b!second --checkpoint latest') `
        'Verify did not check each configured container without starting a backup.'

    $fixtureState.mounted = $false
    $unmountedDirectory = & (Join-Path $scripts 'Get-SpeWorkerDataDirectory.ps1') -ConfigurationPath $config -AllowUnmounted
    Assert-Test ($unmountedDirectory -ceq '/var/lib/spe-backup') 'The installer could not resolve the data disk path before mounting.'
    $callCount = $fixtureState.calls.Count
    $caught = $false
    try {
        & (Join-Path $scripts 'Invoke-SpeHybridWorker.ps1') -Operation Probe -ConfigDirectory $fixture -ApplicationPath $app
    } catch {
        if ($_.Exception.Message -notmatch 'data disk directory is not mounted') { throw }
        $caught = $true
    }
    Assert-Test ($caught -and $fixtureState.calls.Count -eq $callCount) 'An unmounted data disk did not stop the job.'
    'PowerShell worker tests passed.'
} finally {
    Remove-Item -LiteralPath $app, $legacyDll, $config, $restore, $generatedConfig, $publicCer -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $fixture
}
