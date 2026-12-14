@description('Network interface name.')
param name string

@description('Azure region.')
param location string

@description('Worker subnet resource ID.')
param subnetId string

@description('Resource tags.')
param tags object

resource nic 'Microsoft.Network/networkInterfaces@2023-11-01' = {
  name: name
  location: location
  tags: tags
  properties: {
    ipConfigurations: [
      {
        name: 'private'
        properties: {
          privateIPAllocationMethod: 'Dynamic'
          subnet: { id: subnetId }
        }
      }
    ]
  }
}

output id string = nic.id
