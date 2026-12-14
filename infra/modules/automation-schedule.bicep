@description('Automation account name.')
param accountName string

@description('Backup schedule name.')
param name string

@description('Schedule frequency.')
@allowed(['Hour', 'Day', 'Month'])
param frequency string

@description('Future UTC start time for this schedule.')
param startTime string

resource account 'Microsoft.Automation/automationAccounts@2023-11-01' existing = {
  name: accountName
}

resource schedule 'Microsoft.Automation/automationAccounts/schedules@2023-11-01' = {
  parent: account
  name: name
  properties: union({
    frequency: frequency
    interval: 1
    startTime: startTime
    timeZone: 'UTC'
  }, frequency == 'Month' ? { advancedSchedule: { monthDays: [1] } } : {})
}

output name string = schedule.name
