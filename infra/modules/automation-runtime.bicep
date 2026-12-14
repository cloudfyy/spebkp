@description('Automation account name.')
param accountName string

@description('Automation region.')
param location string

@description('PowerShell version of the dedicated runtime environment.')
param version string

@description('Resource tags.')
param tags object

resource account 'Microsoft.Automation/automationAccounts@2023-11-01' existing = {
  name: accountName
}

resource runtime 'Microsoft.Automation/automationAccounts/runtimeEnvironments@2024-10-23' = {
  parent: account
  name: 'spe-powershell-${replace(version, '.', '-')}'
  location: location
  tags: tags
  properties: {
    runtime: {
      language: 'PowerShell'
      version: version
    }
  }
}

output name string = runtime.name
