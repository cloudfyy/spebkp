using './main.bicep'

param cloud = 'china'
param automationAccountId = readEnvironmentVariable('SPE_AUTOMATION_ACCOUNT_ID')
param vnetAddressPrefix = '10.42.0.0/24'
param archiveRetentionDays = 365
param enableBlobRaGrs = false
param workerScratchSizeGiB = 128
// Replace this documentation-only prefix with an approved client IP or range.
param bastionClientCidr = '192.0.2.10/32'
param workerSshPublicKey = readEnvironmentVariable('SPE_WORKER_SSH_PUBLIC_KEY')
