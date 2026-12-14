@description('Automation account name.')
param accountName string

@description('Published backup runbook name.')
param runbookName string

@description('Existing Automation schedule name.')
param scheduleName string

@description('Hybrid Worker group for scheduled execution.')
param workerGroupName string

resource account 'Microsoft.Automation/automationAccounts@2023-11-01' existing = {
  name: accountName
}

resource job 'Microsoft.Automation/automationAccounts/jobSchedules@2023-11-01' = {
  parent: account
  name: guid(account.id, scheduleName, runbookName, workerGroupName)
  properties: {
    runbook: { name: runbookName }
    schedule: { name: scheduleName }
    runOn: workerGroupName
  }
}
