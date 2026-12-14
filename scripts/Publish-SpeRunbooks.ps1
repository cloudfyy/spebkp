#requires -Version 7.5
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^/subscriptions/([0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12})/resourceGroups/[-\w.()]+/providers/Microsoft\.Automation/automationAccounts/[a-zA-Z0-9-]+$')]
    [string] $AutomationAccountId,
    [ValidateSet('china', 'global')]
    [string] $Cloud = 'china'
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$subscription = $AutomationAccountId.Split('/')[2]
$target = if ($Cloud -eq 'china') {
    @{ name = 'AzureChinaCloud'; arm = 'https://management.chinacloudapi.cn' }
} else {
    @{ name = 'AzureCloud'; arm = 'https://management.azure.com' }
}
$activeCloud = & az cloud show --query name --output tsv
if ($activeCloud -ne $target.name) { throw 'The Azure CLI cloud does not match the requested deployment cloud.' }

$issuer = & az account show --subscription $subscription --query environmentName --output tsv
if ($issuer -ne $target.name) { throw 'The subscription is not signed in to the requested Azure cloud.' }
$token = (& az account get-access-token --subscription $subscription --query accessToken --output tsv) |
    ConvertTo-SecureString -AsPlainText -Force
$armRequest = @{
    Authentication = 'Bearer'
    Token = $token
    MaximumRedirection = 0
    TimeoutSec = 30
}

$api = '2024-10-23'
$source = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot '..' 'infra' 'runbooks' 'hybrid-launcher.ps1')
if (-not $source.Contains('__SPE_RUNBOOK_ACTION__')) { throw 'Runbook launcher is missing its action marker.' }
$runbooks = [ordered]@{
    'spe-backup-hourly'  = 'Hourly'
    'spe-backup-daily'   = 'Daily'
    'spe-backup-monthly' = 'Monthly'
    'spe-restore'       = 'Restore'
}

function Invoke-AutomationOperation {
    param([string] $Method, [uri] $Uri, [string] $Body)
    $request = $armRequest.Clone()
    $request.Uri = $Uri
    $request.Method = $Method
    if ($PSBoundParameters.ContainsKey('Body')) {
        $request.Body = $Body
        $request.ContentType = 'text/plain; charset=utf-8'
    }
    $response = Invoke-WebRequest @request
    if ($response.StatusCode -ne 202) { return }

    $asyncUrl = [string] ($response.Headers['Azure-AsyncOperation'] | Select-Object -First 1)
    $locationUrl = [string] ($response.Headers['Location'] | Select-Object -First 1)
    $next = if ($asyncUrl) { $asyncUrl } else { $locationUrl }
    if (-not $next) { throw 'Automation did not return an operation status URL.' }
    $poll = [uri]::new([uri] $target.arm, $next)
    if ($poll.GetLeftPart([UriPartial]::Authority) -ne $target.arm -or $poll.UserInfo) {
        throw 'Automation returned an operation URL outside the selected ARM cloud.'
    }
    $request.Uri = $poll
    $request.Method = 'Get'
    $request.Remove('Body')
    $request.Remove('ContentType')
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Seconds 3
        $status = Invoke-WebRequest @request
        $operation = if ($status.Content -and $status.Headers['Content-Type'] -match 'json') {
            $status.Content | ConvertFrom-Json -AsHashtable
        }
        if ($operation.status -eq 'Succeeded') { return }
        if ($operation.error -or $operation.status -in @('Failed', 'Canceled', 'Cancelled')) {
            throw 'The asynchronous Automation operation failed.'
        }
        if (-not $asyncUrl -and $status.StatusCode -in @(200, 201, 204) -and -not $operation.status) { return }
    }
    throw 'Automation publication did not complete before the polling deadline.'
}

foreach ($name in $runbooks.Keys) {
    $runbookUri = "$($target.arm)$AutomationAccountId/runbooks/${name}?api-version=$api"
    $definition = Invoke-RestMethod @armRequest -Method Get -Uri $runbookUri
    if ($definition.properties.runbookType -notin @('PowerShell', 'PowerShell72')) {
        throw "Runbook '$name' is not a PowerShell Runbook. Deploy the PowerShell resources before publishing."
    }
}

foreach ($entry in $runbooks.GetEnumerator()) {
    $uri = "$($target.arm)$AutomationAccountId/runbooks/$($entry.Key)"
    $content = $source.Replace('__SPE_RUNBOOK_ACTION__', $entry.Value)
    Invoke-AutomationOperation -Method Put -Uri "$uri/draft/content?api-version=$api" -Body $content
    Invoke-AutomationOperation -Method Post -Uri "$uri/publish?api-version=$api"
    Write-Output "Published $($entry.Key)."
}
