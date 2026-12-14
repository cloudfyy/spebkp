@description('Automation account name.')
param accountName string

@description('Automation region.')
param location string

@description('PowerShell runtime version selected for the Hybrid Worker.')
param powerShellVersion string

@description('Resource tags.')
param tags object

var names = [
  'spe-backup-hourly'
  'spe-backup-daily'
  'spe-backup-monthly'
  'spe-restore'
]

resource account 'Microsoft.Automation/automationAccounts@2023-11-01' existing = {
  name: accountName
}

module runtime './automation-runtime.bicep' = if (powerShellVersion != '7.2') {
  name: 'spe-runbook-runtime'
  params: {
    accountName: accountName
    location: location
    version: powerShellVersion
    tags: tags
  }
}

resource runbooks 'Microsoft.Automation/automationAccounts/runbooks@2024-10-23' = [for name in names: {
  parent: account
  name: name
  location: location
  tags: tags
  properties: union({
    runbookType: powerShellVersion == '7.2' ? 'PowerShell72' : 'PowerShell'
    logVerbose: false
    logProgress: false
  }, powerShellVersion == '7.2' ? {} : { runtimeEnvironment: runtime!.outputs.name })
}]

output names string[] = names
