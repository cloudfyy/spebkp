@description('Automation account hosting the Hybrid Worker group.')
param automationAccountName string

@description('Hybrid Worker group name.')
param groupName string

@description('Ubuntu Azure VM name.')
param vmName string

@description('Azure VM region.')
param vmLocation string

@description('Automation account Hybrid Worker service URL.')
param hybridServiceUrl string

resource account 'Microsoft.Automation/automationAccounts@2023-11-01' existing = {
  name: automationAccountName
}

resource vm 'Microsoft.Compute/virtualMachines@2023-09-01' existing = {
  name: vmName
}

resource group 'Microsoft.Automation/automationAccounts/hybridRunbookWorkerGroups@2023-11-01' = {
  parent: account
  name: groupName
  properties: {}
}

resource worker 'Microsoft.Automation/automationAccounts/hybridRunbookWorkerGroups/hybridRunbookWorkers@2023-11-01' = {
  parent: group
  name: guid(group.id, vm.id)
  properties: {
    vmResourceId: vm.id
  }
}

module extension './hybrid-worker-extension.bicep' = {
  name: 'spe-linux-worker-extension'
  params: {
    vmName: vmName
    location: vmLocation
    hybridServiceUrl: hybridServiceUrl
  }
  dependsOn: [worker]
}

output groupName string = group.name
