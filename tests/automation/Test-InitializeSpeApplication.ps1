#requires -Version 7.5
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot)
$script = Join-Path $root 'scripts' 'Initialize-SpeApplication.ps1'
$tenant = [guid]::NewGuid()
$app = [guid]::NewGuid()
$objectId = [guid]::NewGuid()
$apiApp = '00000003-0000-0000-c000-000000000000'
$apiRole = [guid]::NewGuid()
$owner = [guid]::NewGuid()
$other = [guid]::NewGuid()
$registrationId = [guid]::NewGuid()
$fixture = @{
    cloud = 'AzureChinaCloud'; graph = 'https://microsoftgraph.chinacloudapi.cn'
    login = 'https://login.partner.microsoftonline.cn'; vault = 'https://synthetic' + '.vault.azure.cn'
    az = [Collections.Generic.List[object]]::new(); requests = [Collections.Generic.List[object]]::new()
    existingApp = $false; registrationEtag = 'registration-before'; rejectUpdate = $false; foreignPage = $false
    graphRoleAvailable = $true
    grants = @(
        @{ appId = "$owner"; applicationPermissions = @('full'); delegatedPermissions = @('full') },
        @{ appId = "$other"; applicationPermissions = @('readContent'); delegatedPermissions = @() }
    )
}

function Assert-Test([bool] $Pass, [string] $Message) {
    if (-not $Pass) { throw $Message }
}

function Assert-Failure([scriptblock] $Action, [string] $Message) {
    try { & $Action | Out-Null } catch {
        if ($_.Exception.Message -notlike "*$Message*") { throw }
        return
    }
    throw "Expected a failure containing: $Message"
}

function az {
    $global:LASTEXITCODE = 0
    $fixture.az.Add(@($args))
    switch ("$($args[0]) $($args[1])") {
        'cloud show' { return $fixture.cloud }
        'account show' { return "$tenant" }
        'account get-access-token' { return 'synthetic-service-token' }
    }
    switch ("$($args[0]) $($args[1]) $($args[2])") {
        'ad sp list' { return '[]' }
        'ad sp show' {
            Assert-Test ($args[3] -eq '--id' -and $args[4] -eq $apiApp) 'The lookup did not use the Microsoft Graph application ID.'
            $roles = @(
                @{ id = [guid]::NewGuid(); value = 'FileStorageContainer.Selected'; allowedMemberTypes = @('Application'); isEnabled = $false }
                @{ id = [guid]::NewGuid(); value = 'FileStorageContainer.Selected'; allowedMemberTypes = @('User'); isEnabled = $true }
            )
            if ($fixture.graphRoleAvailable) {
                $roles += @{ id = "$apiRole"; value = 'FileStorageContainer.Selected'; allowedMemberTypes = @('Application'); isEnabled = $true }
            }
            return (ConvertTo-Json -Depth 4 -InputObject @{ appId = $apiApp; appRoles = $roles })
        }
        'ad app list' {
            if ($fixture.existingApp) { return '[{"displayName":"Backup Service"}]' }
            return '[]'
        }
        'ad app create' {
            Assert-Test ('AzureADMyOrg' -in $args) 'The script did not create a single-tenant app.'
            return "$app"
        }
        'ad app permission' {
            Assert-Test ($args[3] -eq 'add' -and "$apiRole=Role" -in $args -and "$apiApp" -in $args) `
                'The script did not request exactly the intended Graph application role.'
            return
        }
        'ad sp create' {
            Assert-Test ("$app" -in $args) 'The service principal was not created for the new app.'
            return
        }
        'ad app show' {
            return (ConvertTo-Json -Depth 5 -InputObject @{
                id = "$objectId"; appId = "$app"; signInAudience = 'AzureADMyOrg'
                requiredResourceAccess = @(@{ resourceAppId = "$apiApp"; resourceAccess = @(@{ id = "$apiRole"; type = 'Role' }) })
            })
        }
        default { throw 'Unexpected Azure CLI operation.' }
    }
}

function Invoke-RestMethod {
    param([uri] $Uri, [string] $Method, [string] $Body, [string] $ContentType, [securestring] $Token,
        [string] $Authentication, $MaximumRedirection, $TimeoutSec, [switch] $SkipHttpErrorCheck,
        [string] $StatusCodeVariable, [switch] $Verbose, [switch] $Debug)
    Assert-Test ($MaximumRedirection -eq 0) 'A service request allowed automatic redirects.'
    $data = if ($ContentType -eq 'application/json') { ConvertFrom-Json -InputObject $Body -AsHashtable } else { $Body }
    $fixture.requests.Add(@{ Method = $Method; Uri = $Uri; Body = $data })
    Set-Variable -Name $StatusCodeVariable -Value 200 -Scope 1
    $origin = $Uri.GetLeftPart([UriPartial]::Authority)

    if ($origin -eq $fixture.login -and $Method -eq 'Post') {
        Assert-Test ($Uri.AbsolutePath -eq "/$tenant/oauth2/v2.0/token" -and $Body -match "client_id=$owner" -and
            $Body.Contains([uri]::EscapeDataString("$($fixture.graph)/.default"))) 'The owner token used the wrong tenant, app or audience.'
        return @{ access_token = 'fake-owner' }
    }
    Assert-Test ($Authentication -eq 'Bearer' -and $Token.Length -gt 0) 'An authenticated data-plane request had no secure token.'
    if ($origin -eq $fixture.vault -and $Method -eq 'Put') {
        Assert-Test ($Uri.AbsolutePath -match '^/secrets/spe-restore-[a-f0-9]{32}$' -and
            $data.value -eq 'synthetic-app-secret' -and $data.attributes.exp -gt [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()) `
            'The credential was not stored under a fresh expiring Key Vault secret name.'
        return @{ id = "$($fixture.vault)$($Uri.AbsolutePath)/revision"; value = $data.value }
    }

    Assert-Test ($origin -eq $fixture.graph) 'A Graph bearer token was sent to an unexpected cloud or origin.'
    if ($Uri.AbsolutePath -eq "/v1.0/applications/$objectId/addPassword" -and $Method -eq 'Post') {
        Assert-Test ($null -ne $data.passwordCredential.endDateTime) 'The app credential has no specified expiry.'
        return @{ secretText = 'synthetic-app-secret' }
    }
    $registrationPath = "/v1.0/storage/fileStorage/containerTypeRegistrations/$registrationId"
    if ($Uri.AbsolutePath -ceq "$registrationPath/applicationPermissionGrants" -and $Method -eq 'Get') {
        if ($Uri.Query) { return @{ value = @($fixture.grants | Select-Object -Skip 1) } }
        $next = if ($fixture.foreignPage) { 'https://other.example.invalid/v1.0/appGrants' } else { "$origin$registrationPath/applicationPermissionGrants?`$skiptoken=next" }
        return @{ value = @($fixture.grants[0]); '@odata.nextLink' = $next }
    }
    Assert-Test ($Uri.AbsolutePath -ceq $registrationPath) 'The script accessed an unexpected registration.'
    if ($Method -eq 'Patch') {
        Assert-Test ($data.etag -eq $fixture.registrationEtag -and -not $data.Contains('settings')) `
            'The grant update did not use the current ETag or attempted to change other settings.'
        if ($fixture.rejectUpdate) {
            Set-Variable -Name $StatusCodeVariable -Value 412 -Scope 1
            return @{ error = 'synthetic-etag-conflict' }
        }
        $fixture.grants = $data.applicationPermissionGrants
        $fixture.registrationEtag = 'registration-after'
    } elseif ($Method -ne 'Get') {
        throw 'Unexpected registration write.'
    }
    return @{ id = "$registrationId"; owningAppId = "$owner"; etag = $fixture.registrationEtag }
}

$backup = @{ TenantId = $tenant; Role = 'Backup'; AppName = 'Backup Service' }
$credential = @{ TenantId = $tenant; Role = 'Restore'; ApplicationId = $app; VaultUrl = $fixture.vault }
$grant = @{ TenantId = $tenant; Role = 'Restore'; ApplicationId = $app; ContainerTypeRegistrationId = $registrationId
    OwningApplicationId = $owner; IncludeContainerProperties = $true; IncludeFileMetadata = $true; IncludeAccess = $true }

$preview = & $script @grant
Assert-Test (-not $preview.Applied -and ($preview.ApplicationPermissions -join ',') -eq 'readContent,writeContent,read,write,enumeratePermissions' -and
    ($preview.DelegatedPermissions -join ',') -eq 'none' -and $fixture.az.Count -eq 0 -and $fixture.requests.Count -eq 0) `
    'A preview contacted the cloud or did not use least-privilege app-only permissions.'
$access = & $script -TenantId $tenant -Role Access -ApplicationId $app -ContainerTypeRegistrationId $registrationId -OwningApplicationId $owner
Assert-Test (-not $access.Applied -and ($access.ApplicationPermissions -join ',') -eq 'read,enumeratePermissions,addPermissions' -and
    ($access.DelegatedPermissions -join ',') -eq 'none' -and $fixture.az.Count -eq 0 -and $fixture.requests.Count -eq 0) `
    'The dedicated access app preview grants permissions beyond additive membership recovery.'

$apps = & $script @backup -Apply
Assert-Test ($apps.Applied -and $apps.SPE_BACKUP_CLIENT_ID -eq "$app" -and $fixture.requests.Count -eq 0 -and
    @($fixture.az | Where-Object { 'admin-consent' -in $_ -or 'credential' -in $_ }).Count -eq 0) `
    'Registration performed consent or credential operations.'
$fixture.graphRoleAvailable = $false
$callsBefore = $fixture.az.Count
Assert-Failure { & $script @backup -Apply } 'enabled FileStorageContainer.Selected application role was not found'
Assert-Test (@($fixture.az | Select-Object -Skip $callsBefore | Where-Object { 'create' -in $_ }).Count -eq 0) `
    'Registration created an app or service principal without the enabled Graph role.'
$fixture.graphRoleAvailable = $true
$fixture.existingApp = $true
Assert-Failure { & $script @backup -Apply } 'already exists'
$fixture.existingApp = $false
$fixture.cloud = 'AzureCloud'
Assert-Failure { & $script @backup -Apply } 'cloud and tenant must match'
$fixture.graph = 'https://graph.microsoft.com'
$globalApp = & $script @backup -Cloud global -Apply
Assert-Test ($globalApp.Cloud -eq 'global' -and $globalApp.SPE_BACKUP_CLIENT_ID -eq "$app") 'Global registration did not use the Global context.'
$fixture.cloud = 'AzureChinaCloud'
$fixture.graph = 'https://microsoftgraph.chinacloudapi.cn'

$saved = & $script @credential -Apply
Assert-Test ($saved.Applied -and $saved.SPE_RESTORE_SECRET_NAME -match '^spe-restore-[a-f0-9]{32}$' -and
    ($saved | ConvertTo-Json) -notmatch 'synthetic-app-secret|synthetic-service-token') `
    'Credential setup did not return only runtime identifiers.'
Assert-Failure { & $script -TenantId $tenant -Role Restore -ApplicationId $app -VaultUrl ($fixture.vault + '/path') } 'HTTPS origin'

$ownerSecret = ConvertTo-SecureString 'synthetic-owner-credential' -AsPlainText -Force
$fixture.rejectUpdate = $true
$patches = @($fixture.requests | Where-Object Method -eq 'Patch').Count
Assert-Failure { & $script @grant -OwningAppSecret $ownerSecret -Apply } 'HTTP 412'
Assert-Test (@($fixture.requests | Where-Object Method -eq 'Patch').Count -eq $patches + 1 -and $fixture.grants.Count -eq 2) `
    'The script retried an ETag conflict or reported an unconfirmed update.'
$fixture.rejectUpdate = $false
$fixture.foreignPage = $true
Assert-Failure { & $script @grant -OwningAppSecret $ownerSecret -Apply } 'invalid or repeated registration grant page link'
$fixture.foreignPage = $false

$updated = & $script @grant -OwningAppSecret $ownerSecret -Apply
$ownerGrant = $fixture.grants | Where-Object appId -eq "$owner"
$otherGrant = $fixture.grants | Where-Object appId -eq "$other"
$newGrant = $fixture.grants | Where-Object appId -eq "$app"
Assert-Test ($updated.Applied -and $fixture.grants.Count -eq 3 -and $ownerGrant.applicationPermissions[0] -eq 'full' -and
    $otherGrant.applicationPermissions[0] -eq 'readContent' -and ($newGrant.applicationPermissions -join ',') -eq
    'readContent,writeContent,read,write,enumeratePermissions' -and ($newGrant.delegatedPermissions -join ',') -eq 'none') `
    'The conditional registration update did not preserve existing grants or added excess privileges.'
$patches = @($fixture.requests | Where-Object Method -eq 'Patch').Count
$existing = & $script @grant -OwningAppSecret $ownerSecret -Apply
Assert-Test ($existing.AlreadyConfigured -and -not $existing.Applied) 'A matching grant was not treated as an unchanged result.'
$grant.IncludeAccess = $false
Assert-Failure { & $script @grant -OwningAppSecret $ownerSecret -Apply } 'already has a different'
Assert-Test (@($fixture.requests | Where-Object Method -eq 'Patch').Count -eq $patches) 'An existing grant was replaced.'
'PowerShell SPE application initialization tests passed.'
