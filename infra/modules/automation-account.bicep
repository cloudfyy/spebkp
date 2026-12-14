@description('Azure Automation account name.')
param name string

@description('Automation region.')
param location string

@description('Disable the Automation public data endpoint and use a private endpoint.')
param privateAccess bool

@description('Resource tags.')
param tags object

resource account 'Microsoft.Automation/automationAccounts@2023-11-01' = {
  name: name
  location: location
  tags: tags
  identity: {
    // The Hybrid Worker must use the VM identities, not an Automation identity.
    type: 'None'
  }
  properties: {
    sku: { name: 'Basic' }
    disableLocalAuth: true
    publicNetworkAccess: !privateAccess
  }
}

output id string = account.id
output name string = account.name
output hybridServiceUrl string = account.properties.automationHybridServiceUrl
