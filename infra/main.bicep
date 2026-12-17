targetScope = 'resourceGroup'

@description('Azure cloud to deploy in. This must match the ARM cloud of the subscription.')
@allowed([
  'china'
  'global'
])
param cloud string = 'china'

@description('Region in the selected cloud. Defaults to the resource group location.')
param location string = resourceGroup().location

@description('Non-overlapping private IPv4 CIDR of /24 or larger. Four /26 subnets are allocated from it.')
param vnetAddressPrefix string

@description('Apply the subnet NSG to private endpoint traffic. Set false only as an approved exception in an isolated VNet.')
param enforcePrivateEndpointNsg bool = true

@description('Approved public IP or CIDR allowed to connect to Azure Bastion over HTTPS.')
param bastionClientCidr string

@description('Public SSH key for the Ubuntu worker administrator. Do not supply a private key.')
param workerSshPublicKey string

@description('Local admin username on the Ubuntu worker.')
param workerAdminUsername string = 'speadmin'

@description('Trusted Launch-capable Linux x64 VM SKU available in the selected region.')
param workerVmSize string = 'Standard_D2s_v5'

@description('Hybrid Worker managed data disk size in GiB (LUN 0). Size for the largest temporary file plus retained local logs.')
@minValue(32)
@maxValue(32767)
param workerScratchSizeGiB int = 128

@description('Additional approved HTTPS FQDNs for the worker, for example an enterprise package mirror.')
param workerExtraHttpsFqdns string[] = []

@description('Full ARM resource ID of an existing Automation account in the deployment resource group and region.')
@minLength(1)
param automationAccountId string

@description('Use private Automation Hybrid Worker connectivity if supported in the target region. Global defaults to private; China defaults to HTTPS through Azure Firewall.')
param automationPrivateLink bool = cloud == 'global'

@description('PowerShell runtime available in the target Automation region. Use 7.6 where available; 7.2 is a retired compatibility option.')
@allowed(['7.6', '7.4', '7.2'])
param automationPowerShellVersion string = '7.6'

@description('Archive protection period in days, measured from each blob creation. The policy is created unlocked.')
@minValue(1)
@maxValue(146000)
param archiveRetentionDays int

@description('Create or update the unlocked archive policy. Set false for incremental redeployments after the policy has been locked.')
param configureArchivePolicy bool = true

@description('Blob storage redundancy when enableBlobRaGrs is false. Check availability and data residency for the selected region.')
@allowed([
  'Standard_LRS'
  'Standard_ZRS'
  'Standard_GRS'
  'Standard_GZRS'
])
param storageSku string = 'Standard_LRS'

@description('Use Standard_RAGRS instead of storageSku and provision private read access to the secondary Blob endpoint.')
param enableBlobRaGrs bool = false

@description('Optional ARM resource ID of an approved Log Analytics workspace for Blob, Key Vault, and Automation job logs.')
param logAnalyticsWorkspaceId string = ''

@description('Non-sensitive Azure resource tags.')
param tags object = {
  workload: 'spe-backup'
}

// Each ARM environment exposes only its valid user-facing profile.
var cloudProfiles = {
  AzureChinaCloud: {
    china: {
      location: location
      vaultZone: 'privatelink.vaultcore.azure.cn'
      automationZone: 'privatelink.azure-automation.cn'
      automationFqdn: '*.azure-automation.cn'
      speFqdns: [
        'login.chinacloudapi.cn'
        'login.partner.microsoftonline.cn'
        'microsoftgraph.chinacloudapi.cn'
        '*.sharepoint.cn'
      ]
    }
  }
  AzureCloud: {
    global: {
      location: location
      vaultZone: 'privatelink.vaultcore.azure.net'
      automationZone: 'privatelink.azure-automation.net'
      automationFqdn: '*.azure-automation.net'
      speFqdns: [
        'graph.microsoft.com'
        '*.sharepoint.com'
        '*.1drv.com'
      ]
    }
  }
}
var profile = cloudProfiles[environment().name][cloud]
var suffix = uniqueString(resourceGroup().id)
var roles = ['backup', 'restore']
var workerIdentityNames = {
  backup: 'id-spe-backup-${suffix}'
  restore: 'id-spe-restore-${suffix}'
}

module workerRouteTable './modules/worker-routes.bicep' = {
  name: 'spe-worker-routes'
  params: {
    name: 'rt-spe-worker-${suffix}'
    location: profile.location
    tags: tags
  }
}

module network './modules/network.bicep' = {
  name: 'spe-network'
  params: {
    name: 'vnet-spe-${suffix}'
    location: profile.location
    addressPrefix: vnetAddressPrefix
    enforcePrivateEndpointNsg: enforcePrivateEndpointNsg
    bastionClientCidr: bastionClientCidr
    workerRouteTableId: workerRouteTable.outputs.id
    tags: tags
  }
}

module publicIps './modules/public-ip.bicep' = [for purpose in ['bastion', 'firewall']: {
  name: 'spe-${purpose}-ip'
  params: {
    name: 'pip-spe-${purpose}-${suffix}'
    location: profile.location
    tags: tags
  }
}]

module bastion './modules/bastion.bicep' = {
  name: 'spe-bastion'
  params: {
    name: 'bas-spe-${suffix}'
    location: profile.location
    subnetId: network.outputs.bastionSubnetId
    publicIpId: publicIps[0].outputs.id
    tags: tags
  }
}

module firewall './modules/firewall.bicep' = {
  name: 'spe-firewall'
  params: {
    name: 'afw-spe-${suffix}'
    location: profile.location
    subnetId: network.outputs.firewallSubnetId
    workerCidr: network.outputs.workerPrefix
    publicIpId: publicIps[1].outputs.id
    allowedFqdns: union(
      [parseUri(environment().authentication.loginEndpoint).host],
      profile.speFqdns,
      automationPrivateLink ? [] : [profile.automationFqdn],
      workerExtraHttpsFqdns
    )
    tags: tags
  }
}

module firewallRoute './modules/firewall-route.bicep' = {
  name: 'spe-firewall-route'
  params: {
    routeTableName: workerRouteTable.outputs.name
    firewallIp: firewall.outputs.privateIp
  }
}

module storage './modules/storage.bicep' = {
  name: 'spe-storage'
  params: {
    name: 'stspe${suffix}'
    location: profile.location
    sku: enableBlobRaGrs ? 'Standard_RAGRS' : storageSku
    tags: tags
  }
}

module containers './modules/blob-container.bicep' = [for name in ['spe-state', 'spe-archive', 'spe-logs']: {
  name: name
  params: {
    storageName: storage.outputs.name
    name: name
  }
}]

module archivePolicy './modules/blob-immutability.bicep' = if (configureArchivePolicy) {
  name: 'spe-archive-policy'
  params: {
    storageName: storage.outputs.name
    containerName: containers[1].outputs.name
    retentionDays: archiveRetentionDays
  }
}

module identities './modules/managed-identity.bicep' = [for role in roles: {
  name: 'spe-${role}-identity'
  params: {
    name: workerIdentityNames[role]
    location: profile.location
    tags: tags
  }
}]

module vaults './modules/key-vault.bicep' = [for role in roles: {
  name: 'spe-${role}-vault'
  params: {
    name: 'kv-spe-${role}-${take(suffix, 8)}'
    location: profile.location
    tags: tags
  }
}]

module vaultAccess './modules/vault-access.bicep' = [for (role, i) in roles: {
  name: 'spe-${role}-vault-access'
  params: {
    vaultName: vaults[i].outputs.name
    principalId: identities[i].outputs.principalId
  }
}]

module blobDns './modules/private-dns.bicep' = {
  name: 'spe-blob-dns'
  params: {
    name: 'privatelink.blob.${environment().suffixes.storage}'
    vnetId: network.outputs.vnetId
    tags: tags
  }
}

module vaultDns './modules/private-dns.bicep' = {
  name: 'spe-vault-dns'
  params: {
    name: profile.vaultZone
    vnetId: network.outputs.vnetId
    tags: tags
  }
}

module blobEndpoint './modules/private-endpoint.bicep' = {
  name: 'spe-blob-endpoint'
  params: {
    name: 'pep-spe-blob-${suffix}'
    location: profile.location
    subnetId: network.outputs.privateEndpointSubnetId
    targetId: storage.outputs.id
    groupId: 'blob'
    dnsZoneId: blobDns.outputs.id
    tags: tags
  }
}

module blobSecondaryEndpoint './modules/private-endpoint.bicep' = if (enableBlobRaGrs) {
  name: 'spe-blob-secondary-endpoint'
  params: {
    name: 'pep-spe-blob-secondary-${suffix}'
    location: profile.location
    subnetId: network.outputs.privateEndpointSubnetId
    targetId: storage.outputs.id
    groupId: 'blob_secondary'
    dnsZoneId: blobDns.outputs.id
    tags: tags
  }
}

module vaultEndpoints './modules/private-endpoint.bicep' = [for (role, i) in roles: {
  name: 'spe-${role}-vault-endpoint'
  params: {
    name: 'pep-spe-${role}-vault-${suffix}'
    location: profile.location
    subnetId: network.outputs.privateEndpointSubnetId
    targetId: vaults[i].outputs.id
    groupId: 'vault'
    dnsZoneId: vaultDns.outputs.id
    tags: tags
  }
}]

module blobAccess './modules/blob-access.bicep' = {
  name: 'spe-blob-access'
  params: {
    storageName: storage.outputs.name
    stateContainerName: containers[0].outputs.name
    archiveContainerName: containers[1].outputs.name
    logContainerName: containers[2].outputs.name
    backupPrincipalId: identities[0].outputs.principalId
    restorePrincipalId: identities[1].outputs.principalId
  }
}

module automation './modules/automation-account.bicep' = {
  name: 'spe-automation'
  params: {
    automationAccountId: automationAccountId
    location: profile.location
    privateAccess: automationPrivateLink
  }
}

module automationDns './modules/private-dns.bicep' = if (automationPrivateLink) {
  name: 'spe-automation-dns'
  params: {
    name: profile.automationZone
    vnetId: network.outputs.vnetId
    tags: tags
  }
}

module automationEndpoint './modules/private-endpoint.bicep' = if (automationPrivateLink) {
  name: 'spe-automation-endpoint'
  params: {
    name: 'pep-spe-automation-${suffix}'
    location: profile.location
    subnetId: network.outputs.privateEndpointSubnetId
    targetId: automation.outputs.id
    groupId: 'DSCAndHybridWorker'
    dnsZoneId: automationDns!.outputs.id
    tags: tags
  }
}

module ubuntu './modules/worker-vm.bicep' = {
  name: 'spe-worker-vm'
  params: {
    name: 'vm-spe-${suffix}'
    location: profile.location
    subnetId: network.outputs.workerSubnetId
    adminUsername: workerAdminUsername
    sshPublicKey: workerSshPublicKey
    size: workerVmSize
    scratchSizeGiB: workerScratchSizeGiB
    // ARM what-if must be able to resolve the VM's identity map keys without module outputs.
    backupIdentityId: resourceId('Microsoft.ManagedIdentity/userAssignedIdentities', workerIdentityNames.backup)
    restoreIdentityId: resourceId('Microsoft.ManagedIdentity/userAssignedIdentities', workerIdentityNames.restore)
    tags: tags
  }
  dependsOn: [identities]
}

module hybridWorker './modules/hybrid-worker.bicep' = {
  name: 'spe-hybrid-worker'
  params: {
    automationAccountName: automation.outputs.name
    groupName: 'spe-linux'
    vmName: ubuntu.outputs.name
    vmLocation: profile.location
    hybridServiceUrl: automation.outputs.hybridServiceUrl
  }
  dependsOn: [
    automationEndpoint
    firewallRoute
  ]
}

module runbooks './modules/automation-runbooks.bicep' = {
  name: 'spe-runbooks'
  params: {
    accountName: automation.outputs.name
    location: profile.location
    powerShellVersion: automationPowerShellVersion
    tags: tags
  }
}

module diagnostics './modules/diagnostics.bicep' = if (!empty(logAnalyticsWorkspaceId)) {
  name: 'spe-diagnostics'
  params: {
    workspaceId: logAnalyticsWorkspaceId
    storageName: storage.outputs.name
    vaultNames: [for i in range(0, length(roles)): vaults[i].outputs.name]
    automationAccountName: automation.outputs.name
  }
}

output workerSubnetId string = network.outputs.workerSubnetId
output storageAccountName string = storage.outputs.name
output hybridAutomation object = {
  accountId: automation.outputs.id
  accountName: automation.outputs.name
  groupName: hybridWorker.outputs.groupName
  vmId: ubuntu.outputs.id
  vmName: ubuntu.outputs.name
  bastionName: bastion.outputs.name
  runbooks: runbooks.outputs.names
  powerShellVersion: automationPowerShellVersion
}
output workers array = [for (role, i) in roles: {
  role: role
  identityResourceId: identities[i].outputs.id
  keyVaultName: vaults[i].outputs.name
  environment: {
    SPE_CLOUD: cloud
    SPE_BLOB_URL: storage.outputs.blobUrl
    SPE_STATE_CONTAINER: containers[0].outputs.name
    SPE_ARCHIVE_CONTAINER: containers[1].outputs.name
    SPE_LOG_CONTAINER: containers[2].outputs.name
    SPE_MI_CLIENT_ID: identities[i].outputs.clientId
    SPE_VAULT_URL: vaults[i].outputs.uri
  }
}]
