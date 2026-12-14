@description('Name of a public IP for a managed gateway, never for the worker.')
param name string

@description('Azure region.')
param location string

@description('Resource tags.')
param tags object

resource address 'Microsoft.Network/publicIPAddresses@2023-11-01' = {
  name: name
  location: location
  tags: tags
  sku: {
    name: 'Standard'
    tier: 'Regional'
  }
  properties: {
    publicIPAllocationMethod: 'Static'
    publicIPAddressVersion: 'IPv4'
  }
}

output id string = address.id
