@description('Azure Bastion host name.')
param name string

@description('Azure region.')
param location string

@description('AzureBastionSubnet resource ID.')
param subnetId string

@description('Static Standard public IP for the Bastion HTTPS frontend.')
param publicIpId string

@description('Resource tags.')
param tags object

resource bastion 'Microsoft.Network/bastionHosts@2023-11-01' = {
  name: name
  location: location
  tags: tags
  sku: {
    name: 'Standard'
  }
  properties: {
    enableTunneling: true
    ipConfigurations: [
      {
        name: 'frontend'
        properties: {
          subnet: { id: subnetId }
          publicIPAddress: { id: publicIpId }
        }
      }
    ]
  }
}

output name string = bastion.name
