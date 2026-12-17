@description('Virtual network name.')
param name string

@description('Azure region.')
param location string

@description('Private IPv4 range for the virtual network, /24 or larger.')
param addressPrefix string

@description('Apply the subnet NSG to private endpoint traffic.')
param enforcePrivateEndpointNsg bool

@description('Approved public source range for Bastion HTTPS.')
param bastionClientCidr string

@description('Worker route table used for default outbound traffic.')
param workerRouteTableId string

@description('Resource tags.')
param tags object

var workerPrefix = cidrSubnet(addressPrefix, 26, 0)
var endpointPrefix = cidrSubnet(addressPrefix, 26, 1)
var bastionPrefix = cidrSubnet(addressPrefix, 26, 2)
var firewallPrefix = cidrSubnet(addressPrefix, 26, 3)

module security './network-security.bicep' = {
  name: 'spe-network-security'
  params: {
    vnetName: name
    location: location
    workerPrefix: workerPrefix
    endpointPrefix: endpointPrefix
    bastionPrefix: bastionPrefix
    bastionClientCidr: bastionClientCidr
    tags: tags
  }
}

resource vnet 'Microsoft.Network/virtualNetworks@2023-11-01' = {
  name: name
  location: location
  tags: tags
  properties: {
    addressSpace: {
      addressPrefixes: [addressPrefix]
    }
    subnets: [
      {
        name: 'snet-workers'
        properties: {
          addressPrefix: workerPrefix
          defaultOutboundAccess: false
          networkSecurityGroup: {
            id: security.outputs.workerNsgId
          }
          routeTable: {
            id: workerRouteTableId
          }
        }
      }
      {
        name: 'snet-private-endpoints'
        properties: {
          addressPrefix: endpointPrefix
          defaultOutboundAccess: false
          privateEndpointNetworkPolicies: enforcePrivateEndpointNsg ? 'NetworkSecurityGroupEnabled' : 'Disabled'
          networkSecurityGroup: {
            id: security.outputs.endpointNsgId
          }
        }
      }
      {
        name: 'AzureBastionSubnet'
        properties: {
          addressPrefix: bastionPrefix
          networkSecurityGroup: {
            id: security.outputs.bastionNsgId
          }
        }
      }
      {
        name: 'AzureFirewallSubnet'
        properties: {
          addressPrefix: firewallPrefix
        }
      }
    ]
  }
}

output vnetId string = vnet.id
output privateEndpointSubnetId string = '${vnet.id}/subnets/snet-private-endpoints'
output workerSubnetId string = '${vnet.id}/subnets/snet-workers'
output workerPrefix string = workerPrefix
output bastionSubnetId string = '${vnet.id}/subnets/AzureBastionSubnet'
output firewallSubnetId string = '${vnet.id}/subnets/AzureFirewallSubnet'
