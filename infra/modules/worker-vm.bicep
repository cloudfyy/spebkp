@description('Ubuntu worker VM name.')
param name string

@description('Azure region.')
param location string

@description('Private worker subnet resource ID.')
param subnetId string

@description('Worker SSH administrator name.')
param adminUsername string

@description('Public SSH key used by the worker administrator.')
param sshPublicKey string

@description('Trusted Launch-capable x64 VM SKU in the selected region.')
param size string

@description('Managed scratch disk size in GiB.')
param scratchSizeGiB int

@description('Backup user-assigned managed identity resource ID.')
param backupIdentityId string

@description('Restore user-assigned managed identity resource ID.')
param restoreIdentityId string

@description('Resource tags.')
param tags object

module nic './worker-nic.bicep' = {
  name: 'spe-worker-nic'
  params: {
    name: 'nic-${name}'
    location: location
    subnetId: subnetId
    tags: tags
  }
}

resource vm 'Microsoft.Compute/virtualMachines@2023-09-01' = {
  name: name
  location: location
  tags: tags
  identity: {
    type: 'SystemAssigned, UserAssigned'
    userAssignedIdentities: {
      '${backupIdentityId}': {}
      '${restoreIdentityId}': {}
    }
  }
  properties: {
    hardwareProfile: { vmSize: size }
    osProfile: {
      computerName: name
      adminUsername: adminUsername
      linuxConfiguration: {
        disablePasswordAuthentication: true
        provisionVMAgent: true
        ssh: {
          publicKeys: [
            {
              path: '/home/${adminUsername}/.ssh/authorized_keys'
              keyData: sshPublicKey
            }
          ]
        }
      }
    }
    storageProfile: {
      imageReference: {
        publisher: 'Canonical'
        offer: '0001-com-ubuntu-server-jammy'
        sku: '22_04-lts-gen2'
        version: 'latest'
      }
      osDisk: {
        createOption: 'FromImage'
        managedDisk: { storageAccountType: 'StandardSSD_LRS' }
      }
      dataDisks: [
        {
          name: '${name}-scratch'
          lun: 0
          createOption: 'Empty'
          caching: 'None'
          diskSizeGB: scratchSizeGiB
          managedDisk: { storageAccountType: 'StandardSSD_LRS' }
        }
      ]
    }
    securityProfile: {
      securityType: 'TrustedLaunch'
      uefiSettings: {
        secureBootEnabled: true
        vTpmEnabled: true
      }
    }
    diagnosticsProfile: {
      bootDiagnostics: { enabled: true }
    }
    networkProfile: {
      networkInterfaces: [{ id: nic.outputs.id }]
    }
  }
}

output id string = vm.id
output name string = vm.name
