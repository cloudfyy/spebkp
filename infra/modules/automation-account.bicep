@description('Full ARM resource ID of the existing Automation account.')
param automationAccountId string

@description('Required Automation account region.')
param location string

@description('Whether the existing Automation account must have public network access disabled.')
param privateAccess bool

var nameFromId = last(split(automationAccountId, '/'))
var expectedId = '${resourceGroup().id}/providers/Microsoft.Automation/automationAccounts/${nameFromId}'
var validId = automationAccountId =~ expectedId && !empty(nameFromId)
var accountName = validId ? nameFromId : fail('automationAccountId must be the full ARM ID of an Automation account in the deployment resource group.')

resource account 'Microsoft.Automation/automationAccounts@2023-11-01' existing = {
  name: accountName
}

var workerUrl = account.properties.?automationHybridServiceUrl
var accountIssues = concat(
  account.location =~ location ? [] : ['The existing Automation account must be in the deployment region.'],
  (account.?identity.?type ?? 'None') == 'None' ? [] : ['The existing Automation account must not have a managed identity.'],
  account.properties.?disableLocalAuth == true ? [] : ['Disable local authentication on the existing Automation account.'],
  account.properties.?publicNetworkAccess == !privateAccess ? [] : [
    'Set publicNetworkAccess on the existing Automation account to ${!privateAccess} for the selected automationPrivateLink mode.'
  ],
  empty(workerUrl) ? ['The existing Automation account did not return a Hybrid Worker service URL.'] : []
)

output id string = account.id
output name string = account.name
output hybridServiceUrl string = empty(accountIssues) ? workerUrl! : fail(join(accountIssues, ' '))
