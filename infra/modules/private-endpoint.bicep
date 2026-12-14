@description('Private endpoint name.')
param name string

@description('Azure region.')
param location string

@description('Private endpoint subnet resource ID.')
param subnetId string

@description('Target Blob Storage or Key Vault resource ID.')
param targetId string

@description('Private Link subresource.')
@allowed([
  'blob'
  'blob_secondary'
  'vault'
  'DSCAndHybridWorker'
])
param groupId string

@description('Private DNS zone resource ID for the target service.')
param dnsZoneId string

@description('Resource tags.')
param tags object

resource endpoint 'Microsoft.Network/privateEndpoints@2023-11-01' = {
  name: name
  location: location
  tags: tags
  properties: {
    subnet: {
      id: subnetId
    }
    privateLinkServiceConnections: [
      {
        name: groupId
        properties: {
          privateLinkServiceId: targetId
          groupIds: [groupId]
        }
      }
    ]
  }
}

resource zoneGroup 'Microsoft.Network/privateEndpoints/privateDnsZoneGroups@2023-11-01' = {
  parent: endpoint
  name: 'default'
  properties: {
    privateDnsZoneConfigs: [
      {
        name: groupId
        properties: {
          privateDnsZoneId: dnsZoneId
        }
      }
    ]
  }
}
