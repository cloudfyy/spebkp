targetScope = 'resourceGroup'

@description('Automation account name from the foundation deployment.')
param automationAccountName string

@description('Hybrid Worker group name from the foundation deployment.')
param hybridWorkerGroupName string = 'spe-linux'

@description('Future ISO 8601 UTC start of the hourly backup.')
param hourlyStartUtc string

@description('Future ISO 8601 UTC start of the daily backup and verification.')
param dailyStartUtc string

@description('Future ISO 8601 UTC start of month closing. Set this to the first day of a month.')
param monthlyStartUtc string

var cadences = [
  { name: 'spe-backup-hourly', frequency: 'Hour', startTime: hourlyStartUtc }
  { name: 'spe-backup-daily', frequency: 'Day', startTime: dailyStartUtc }
  { name: 'spe-backup-monthly', frequency: 'Month', startTime: monthlyStartUtc }
]

module schedules './modules/automation-schedule.bicep' = [for cadence in cadences: {
  name: cadence.name
  params: {
    accountName: automationAccountName
    name: cadence.name
    frequency: cadence.frequency
    startTime: cadence.startTime
  }
}]

module jobs './modules/automation-job-schedule.bicep' = [for (cadence, i) in cadences: {
  name: '${cadence.name}-job'
  params: {
    accountName: automationAccountName
    scheduleName: schedules[i].outputs.name
    runbookName: cadence.name
    workerGroupName: hybridWorkerGroupName
  }
}]
