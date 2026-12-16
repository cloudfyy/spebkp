#requires -Version 7.5
[CmdletBinding(DefaultParameterSetName = 'Register')]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Backup', 'Restore', 'Access')]
    [string] $Role,
    [Parameter(Mandatory)]
    [guid] $TenantId,
    [ValidateSet('china', 'global')]
    [string] $Cloud = 'china',
    [Parameter(Mandatory, ParameterSetName = 'Register')]
    [ValidatePattern('^[\p{L}\p{Nd}][\p{L}\p{Nd} ._-]{0,127}$')]
    [string] $AppName,
    [Parameter(Mandatory, ParameterSetName = 'Credential')]
    [Parameter(Mandatory, ParameterSetName = 'ContainerAccess')]
    [guid] $ApplicationId,
    [Parameter(Mandatory, ParameterSetName = 'Credential')]
    [uri] $VaultUrl,
    [Parameter(ParameterSetName = 'Credential')]
    [ValidateRange(1, 365)]
    [int] $SecretLifetimeDays = 90,
    [Parameter(Mandatory, ParameterSetName = 'ContainerAccess')]
    [guid] $ContainerTypeRegistrationId,
    [Parameter(Mandatory, ParameterSetName = 'ContainerAccess')]
    [guid] $OwningApplicationId,
    [Parameter(ParameterSetName = 'ContainerAccess')]
    [securestring] $OwningAppSecret,
    [Parameter(ParameterSetName = 'ContainerAccess')]
    [switch] $IncludeContainerProperties,
    [Parameter(ParameterSetName = 'ContainerAccess')]
    [switch] $IncludeFileMetadata,
    [Parameter(ParameterSetName = 'ContainerAccess')]
    [switch] $IncludeAccess,
    [switch] $Apply
)

$ErrorActionPreference = 'Stop'
$phase = $PSCmdlet.ParameterSetName
$cloudSettings = if ($Cloud -eq 'china') {
    @{
        cli = 'AzureChinaCloud'; graph = 'https://microsoftgraph.chinacloudapi.cn'
        login = 'https://login.partner.microsoftonline.cn'; vault = 'https://vault.azure.cn'; vaultSuffix = '.vault.azure.cn'
    }
} else {
    @{
        cli = 'AzureCloud'; graph = 'https://graph.microsoft.com'
        login = 'https://login.microsoftonline.com'; vault = 'https://vault.azure.net'; vaultSuffix = '.vault.azure.net'
    }
}
$prefix = "SPE_$($Role.ToUpperInvariant())"
$permissionName = 'FileStorageContainer.Selected'
$applicationPermissions = @('readContent')
if ($Role -eq 'Access') {
    if ($IncludeContainerProperties -or $IncludeFileMetadata -or $IncludeAccess) {
        throw 'Backup or restore options cannot be combined with the dedicated Access role.'
    }
    $applicationPermissions = @('read', 'enumeratePermissions', 'addPermissions')
} else {
    if ($Role -eq 'Restore') { $applicationPermissions += 'writeContent' }
    if ($IncludeContainerProperties -or $IncludeFileMetadata) { $applicationPermissions += 'read' }
    if ($IncludeContainerProperties -and $Role -eq 'Restore') { $applicationPermissions += 'write' }
    if ($IncludeAccess) { $applicationPermissions += 'enumeratePermissions' }
}
$delegatedPermissions = @('none')

if ($TenantId -eq [guid]::Empty -or ($phase -ne 'Register' -and $ApplicationId -eq [guid]::Empty)) {
    throw 'Tenant and application IDs must be nonempty GUIDs.'
}
if ($phase -eq 'ContainerAccess' -and ($ContainerTypeRegistrationId -eq [guid]::Empty -or
    $OwningApplicationId -eq [guid]::Empty -or $ApplicationId -eq $OwningApplicationId)) {
    throw 'Specify an existing registration and a guest application distinct from its owning app.'
}
if ($phase -eq 'Credential' -and (-not $VaultUrl.IsAbsoluteUri -or $VaultUrl.Scheme -ne 'https' -or
    -not $VaultUrl.IsDefaultPort -or $VaultUrl.UserInfo -or $VaultUrl.Query -or $VaultUrl.Fragment -or
    $VaultUrl.AbsolutePath -ne '/' -or -not $VaultUrl.IdnHost.EndsWith($cloudSettings.vaultSuffix, [StringComparison]::Ordinal))) {
    throw 'VaultUrl must be the HTTPS origin of a Key Vault in the selected cloud.'
}

$result = [ordered]@{ Phase = $phase; Role = $Role; Cloud = $Cloud; Applied = $false }
switch ($phase) {
    'Register' { $result.GraphApplicationPermission = $permissionName }
    'Credential' { $result.SecretLifetimeDays = $SecretLifetimeDays }
    'ContainerAccess' {
        $result.ApplicationPermissions = $applicationPermissions
        $result.DelegatedPermissions = $delegatedPermissions
    }
}
if (-not $Apply) {
    [pscustomobject] $result
    return
}

function Invoke-SpeAz {
    param([string] $Operation, [string[]] $Arguments)
    $PSNativeCommandUseErrorActionPreference = $false
    $lines = & az @Arguments --only-show-errors 2>$null
    if ($LASTEXITCODE -ne 0) { throw "Azure CLI could not $Operation (exit $LASTEXITCODE)." }
    $lines -join "`n"
}

function Invoke-SpeRequest {
    param([string] $Operation, [string] $Method, [uri] $Uri, [securestring] $Token,
        [string] $Body, [string] $ContentType = 'application/json')
    $request = @{
        Method = $Method; Uri = $Uri; MaximumRedirection = 0; TimeoutSec = 30
        SkipHttpErrorCheck = $true; StatusCodeVariable = 'status'; Verbose = $false; Debug = $false
    }
    if ($Token) {
        $request.Authentication = 'Bearer'
        $request.Token = $Token
    }
    if ($PSBoundParameters.ContainsKey('Body')) {
        $request.Body = $Body
        $request.ContentType = $ContentType
    }
    try {
        $response = Invoke-RestMethod @request
    } catch [System.Net.Http.HttpRequestException], [Microsoft.PowerShell.Commands.HttpResponseException], [System.TimeoutException], [System.OperationCanceledException] {
        throw "Could not $Operation. The request outcome could not be confirmed."
    }
    if ($status -ne 200) { throw "Could not $Operation (HTTP $status)." }
    return $response
}

function Get-SpeGraphRole {
    # The Graph endpoint hostname is not necessarily a registered service principal name.
    $resourceId = '00000003-0000-0000-c000-000000000000'
    $resource = Invoke-SpeAz 'read Microsoft Graph in the selected tenant; verify directory read access' @(
        'ad', 'sp', 'show', '--id', $resourceId, '--query', '{appId:appId,appRoles:appRoles}', '--output', 'json'
    ) | ConvertFrom-Json -NoEnumerate
    if ($resource -isnot [pscustomobject] -or $resource.appId -ne $resourceId -or $resource.appRoles -isnot [array]) {
        throw 'Azure CLI did not return verifiable Microsoft Graph application role metadata for the selected tenant.'
    }
    $roles = @($resource.appRoles | Where-Object {
        $_.value -ceq $permissionName -and $_.isEnabled -is [bool] -and $_.isEnabled -and 'Application' -cin $_.allowedMemberTypes
    })
    if ($roles.Count -eq 0) {
        throw "An enabled $permissionName application role was not found on Microsoft Graph. Verify availability in the consuming tenant before creating the apps."
    }
    $roleId = if ($roles.Count -eq 1) { $roles[0].id -as [guid] }
    if (-not $roleId -or $roleId -eq [guid]::Empty) {
        throw "Microsoft Graph returned an ambiguous or invalid ID for the $permissionName application role."
    }
    return @{ resourceId = $resourceId; roleId = $roleId }
}

function Get-SpeDedicatedApplication {
    param([guid] $Id, [hashtable] $GraphRole)
    $app = Invoke-SpeAz 'read the application registration' @('ad', 'app', 'show', '--id', "$Id", '--output', 'json') |
        ConvertFrom-Json
    $resources = @($app.requiredResourceAccess)
    $roles = @($resources[0].resourceAccess)
    if ($app.appId -ne "$Id" -or $app.signInAudience -ne 'AzureADMyOrg' -or
        $resources.Count -ne 1 -or $resources[0].resourceAppId -ne "$($GraphRole.resourceId)" -or
        $roles.Count -ne 1 -or $roles[0].type -ne 'Role' -or $roles[0].id -ne "$($GraphRole.roleId)" -or
        -not ($app.id -as [guid])) {
        throw 'Expected a dedicated single-tenant app requesting only FileStorageContainer.Selected as an application role.'
    }
    return $app
}

function Get-SpeAzToken {
    param([string] $Resource)
    $token = Invoke-SpeAz 'obtain the requested service token' @('account', 'get-access-token', '--tenant', "$TenantId",
        '--resource', $Resource, '--query', 'accessToken', '--output', 'tsv')
    if ([string]::IsNullOrWhiteSpace($token)) { throw 'Azure CLI did not return a token.' }
    ConvertTo-SecureString $token.Trim() -AsPlainText -Force
}

function Get-SpeRegistrationGrants {
    param([uri] $GrantsUrl, [securestring] $Token)
    $page = $GrantsUrl
    $seen = [Collections.Generic.HashSet[uri]]::new()
    $ids = [Collections.Generic.HashSet[guid]]::new()
    do {
        if ($page.GetLeftPart([UriPartial]::Authority) -ne $cloudSettings.graph -or $page.AbsolutePath -cne $GrantsUrl.AbsolutePath -or
            $page.UserInfo -or $page.Fragment -or -not $seen.Add($page)) {
            throw 'Graph returned an invalid or repeated registration grant page link.'
        }
        $response = Invoke-SpeRequest -Operation 'list the existing app grants' -Method Get -Uri $page -Token $Token
        if ($response.value -isnot [array]) { throw 'Graph returned an incomplete registration grant collection.' }
        foreach ($grant in $response.value) {
            $id = $grant.appId -as [guid]
            if (-not $id -or $id -eq [guid]::Empty -or -not $ids.Add($id) -or
                $grant.applicationPermissions -isnot [array] -or $grant.delegatedPermissions -isnot [array] -or
                @($grant.applicationPermissions + $grant.delegatedPermissions | Where-Object { $_ -isnot [string] -or -not $_ }).Count -ne 0) {
                throw 'Graph returned an incomplete or duplicate app grant.'
            }
            @{ appId = "$id"; applicationPermissions = $grant.applicationPermissions; delegatedPermissions = $grant.delegatedPermissions }
        }
        $next = $null
        if ($response.'@odata.nextLink' -and -not [uri]::TryCreate($response.'@odata.nextLink', [UriKind]::Absolute, [ref] $next)) {
            throw 'Graph returned an invalid registration grant page link.'
        }
        $page = $next
    } while ($page)
}

function Test-SpeGrant {
    param([hashtable] $Expected, [hashtable] $Actual)
    if (-not $Actual -or $Actual.appId -ne $Expected.appId) { return $false }
    foreach ($kind in @('applicationPermissions', 'delegatedPermissions')) {
        if ($Actual[$kind].Count -ne $Expected[$kind].Count -or
            ($Expected[$kind].Count -gt 0 -and (Compare-Object $Expected[$kind] $Actual[$kind] -CaseSensitive))) {
            return $false
        }
    }
    return $true
}

if ($phase -ne 'ContainerAccess') {
    $activeCloud = Invoke-SpeAz 'read the active cloud' @('cloud', 'show', '--query', 'name', '--output', 'tsv')
    $activeTenant = Invoke-SpeAz 'read the active tenant' @('account', 'show', '--query', 'tenantId', '--output', 'tsv')
    if ($activeCloud -ne $cloudSettings.cli -or $activeTenant -ne "$TenantId") {
        throw 'The Azure CLI cloud and tenant must match the requested SPE app context.'
    }
    $graphRole = Get-SpeGraphRole
}

switch ($phase) {
    'Register' {
        $existing = @(Invoke-SpeAz 'check for an existing app name' @('ad', 'app', 'list', '--display-name', $AppName, '--output', 'json') |
            ConvertFrom-Json | Where-Object { $_.displayName -eq $AppName })
        if ($existing.Count -ne 0) { throw 'An app with this name already exists. Review it instead of creating a duplicate.' }
        $clientIdText = Invoke-SpeAz 'create the app registration; check Entra before retrying' @('ad', 'app', 'create',
            '--display-name', $AppName, '--sign-in-audience', 'AzureADMyOrg', '--query', 'appId', '--output', 'tsv')
        $clientId = $clientIdText -as [guid]
        if (-not $clientId -or $clientId -eq [guid]::Empty) { throw 'App creation could not be confirmed. Check Entra before retrying.' }
        Invoke-SpeAz 'request the Graph application permission on the new app' @('ad', 'app', 'permission', 'add', '--id', "$clientId",
            '--api', "$($graphRole.resourceId)", '--api-permissions', "$($graphRole.roleId)=Role", '--output', 'none') | Out-Null
        Invoke-SpeAz 'create the service principal for the new app' @('ad', 'sp', 'create', '--id', "$clientId", '--output', 'none') | Out-Null
        Get-SpeDedicatedApplication $clientId $graphRole | Out-Null
        $result["${prefix}_CLIENT_ID"] = "$clientId"
    }
    'Credential' {
        $app = Get-SpeDedicatedApplication $ApplicationId $graphRole
        $vaultToken = Get-SpeAzToken $cloudSettings.vault
        $graphToken = Get-SpeAzToken $cloudSettings.graph
        $secretName = "spe-$($Role.ToLowerInvariant())-$([guid]::NewGuid().ToString('N'))"
        $expires = [DateTimeOffset]::UtcNow.AddDays($SecretLifetimeDays)
        $passwordBody = @{ passwordCredential = @{ displayName = $secretName; endDateTime = $expires.ToString('O') } } |
            ConvertTo-Json -Compress
        $password = Invoke-SpeRequest -Operation 'create the app credential; review Entra before retrying' -Method Post `
            -Uri "$($cloudSettings.graph)/v1.0/applications/$($app.id)/addPassword" -Token $graphToken -Body $passwordBody
        if ([string]::IsNullOrWhiteSpace($password.secretText)) {
            throw "Credential '$secretName' was not confirmed. Inspect the new Entra credential before retrying."
        }
        $vaultOrigin = $VaultUrl.GetLeftPart([UriPartial]::Authority)
        $secretBase = "$vaultOrigin/secrets/$secretName"
        $secretBody = @{ value = $password.secretText; attributes = @{ exp = $expires.ToUnixTimeSeconds() } } | ConvertTo-Json -Compress
        $stored = Invoke-SpeRequest -Operation "store credential '$secretName'; inspect Entra and Key Vault before retrying" -Method Put `
            -Uri "${secretBase}?api-version=7.4" -Token $vaultToken -Body $secretBody
        if ($stored.id -isnot [string] -or -not $stored.id.StartsWith("$secretBase/", [StringComparison]::Ordinal) -or
            $stored.id.Length -le $secretBase.Length + 1) {
            throw "Key Vault storage for '$secretName' was not confirmed. Inspect the vault and new Entra credential."
        }
        $result["${prefix}_CLIENT_ID"] = "$ApplicationId"
        $result["${prefix}_SECRET_NAME"] = $secretName
        $result.ExpiresAtUtc = $expires
    }
    'ContainerAccess' {
        if (-not $OwningAppSecret -or $OwningAppSecret.Length -eq 0) {
            throw 'Apply requires the owning SPE app credential as a SecureString.'
        }
        $tokenBody = @{
            grant_type = 'client_credentials'; client_id = "$OwningApplicationId"; scope = "$($cloudSettings.graph)/.default"
            client_secret = [System.Net.NetworkCredential]::new('', $OwningAppSecret).Password
        }
        $form = ($tokenBody.GetEnumerator() | ForEach-Object { "$($_.Key)=$([uri]::EscapeDataString($_.Value))" }) -join '&'
        $issued = Invoke-SpeRequest -Operation 'authenticate the owning SPE app' -Method Post `
            -Uri "$($cloudSettings.login)/$TenantId/oauth2/v2.0/token" -Body $form -ContentType 'application/x-www-form-urlencoded'
        if ([string]::IsNullOrWhiteSpace($issued.access_token)) { throw 'The owning SPE app token was not returned.' }
        $ownerToken = ConvertTo-SecureString $issued.access_token -AsPlainText -Force
        $registrationUrl = "$($cloudSettings.graph)/v1.0/storage/fileStorage/containerTypeRegistrations/$ContainerTypeRegistrationId"
        $registration = Invoke-SpeRequest -Operation 'read the existing SPE registration' -Method Get -Uri $registrationUrl -Token $ownerToken
        if ($registration.id -ne "$ContainerTypeRegistrationId" -or $registration.owningAppId -ne "$OwningApplicationId" -or
            [string]::IsNullOrWhiteSpace($registration.etag)) {
            throw 'The existing registration must match the requested ID, owner and an ETag.'
        }
        $grantsUrl = [uri] "$registrationUrl/applicationPermissionGrants"
        $grants = @(Get-SpeRegistrationGrants $grantsUrl $ownerToken)
        $desired = @{ appId = "$ApplicationId"; applicationPermissions = $applicationPermissions; delegatedPermissions = $delegatedPermissions }
        $existingGrant = $grants | Where-Object { $_.appId -eq "$ApplicationId" }
        if ($existingGrant) {
            if (-not (Test-SpeGrant $desired $existingGrant)) {
                throw 'The app already has a different container-type grant. Review it manually; no grant was replaced.'
            }
            $result.AlreadyConfigured = $true
        } else {
            $grants += $desired
            $body = @{ etag = $registration.etag; applicationPermissionGrants = $grants } | ConvertTo-Json -Depth 6 -Compress
            $updated = Invoke-SpeRequest -Operation 'update the registration; review the current grants before any retry' -Method Patch `
                -Uri $registrationUrl -Token $ownerToken -Body $body
            if ($updated.id -ne "$ContainerTypeRegistrationId" -or $updated.owningAppId -ne "$OwningApplicationId" -or
                [string]::IsNullOrWhiteSpace($updated.etag)) {
                throw 'The registration update could not be confirmed. Review the current grants before retrying.'
            }
            $verified = @{}
            foreach ($grant in @(Get-SpeRegistrationGrants $grantsUrl $ownerToken)) { $verified.Add($grant.appId, $grant) }
            if ($verified.Count -ne $grants.Count) {
                throw 'Registration grant readback was incomplete. Review existing access before retrying.'
            }
            foreach ($grant in $grants) {
                if (-not (Test-SpeGrant $grant $verified[$grant.appId])) {
                    throw 'Registration grant readback did not match the requested update. Review existing access before retrying.'
                }
            }
            $result.Applied = $true
        }
        [pscustomobject] $result
        return
    }
}

$result.Applied = $true
[pscustomobject] $result
