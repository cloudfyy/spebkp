@description('Virtual network name used to form NSG names.')
param vnetName string

@description('Azure region.')
param location string

@description('Worker subnet CIDR.')
param workerPrefix string

@description('Private endpoint subnet CIDR.')
param endpointPrefix string

@description('Bastion subnet CIDR.')
param bastionPrefix string

@description('Approved public source range for Bastion HTTPS.')
param bastionClientCidr string

@description('Resource tags.')
param tags object

resource workerNsg 'Microsoft.Network/networkSecurityGroups@2023-11-01' = {
  name: 'nsg-${vnetName}-workers'
  location: location
  tags: tags
  properties: {
    securityRules: [
      {
        name: 'allow-bastion-ssh'
        properties: {
          priority: 100
          direction: 'Inbound'
          access: 'Allow'
          protocol: 'Tcp'
          sourceAddressPrefix: bastionPrefix
          sourcePortRange: '*'
          destinationAddressPrefix: workerPrefix
          destinationPortRange: '22'
        }
      }
      {
        name: 'deny-inbound'
        properties: {
          priority: 110
          direction: 'Inbound'
          access: 'Deny'
          protocol: '*'
          sourceAddressPrefix: '*'
          sourcePortRange: '*'
          destinationAddressPrefix: workerPrefix
          destinationPortRange: '*'
        }
      }
    ]
  }
}

resource endpointNsg 'Microsoft.Network/networkSecurityGroups@2023-11-01' = {
  name: 'nsg-${vnetName}-endpoints'
  location: location
  tags: tags
  properties: {
    securityRules: [
      {
        name: 'allow-worker-https'
        properties: {
          priority: 100
          direction: 'Inbound'
          access: 'Allow'
          protocol: 'Tcp'
          sourceAddressPrefix: workerPrefix
          sourcePortRange: '*'
          destinationAddressPrefix: endpointPrefix
          destinationPortRange: '443'
        }
      }
      {
        name: 'deny-other-inbound'
        properties: {
          priority: 110
          direction: 'Inbound'
          access: 'Deny'
          protocol: '*'
          sourceAddressPrefix: '*'
          sourcePortRange: '*'
          destinationAddressPrefix: endpointPrefix
          destinationPortRange: '*'
        }
      }
    ]
  }
}

var bastionRules = [
  { name: 'client-https', direction: 'Inbound', source: bastionClientCidr, destination: '*', ports: ['443'] }
  { name: 'gateway-manager', direction: 'Inbound', source: 'GatewayManager', destination: '*', ports: ['443'] }
  { name: 'load-balancer', direction: 'Inbound', source: 'AzureLoadBalancer', destination: '*', ports: ['443'] }
  { name: 'internal-in', direction: 'Inbound', source: 'VirtualNetwork', destination: 'VirtualNetwork', ports: ['8080', '5701'] }
  { name: 'worker-ssh', direction: 'Outbound', source: '*', destination: workerPrefix, ports: ['22', '3389'] }
  { name: 'azure-metering', direction: 'Outbound', source: '*', destination: 'AzureCloud', ports: ['443'] }
  { name: 'internal-out', direction: 'Outbound', source: 'VirtualNetwork', destination: 'VirtualNetwork', ports: ['8080', '5701'] }
  { name: 'certificate-validation', direction: 'Outbound', source: '*', destination: 'Internet', ports: ['80'] }
]
var bastionAllows = [for (rule, i) in bastionRules: {
  name: rule.name
  properties: {
    priority: 100 + i * 10
    direction: rule.direction
    access: 'Allow'
    protocol: 'Tcp'
    sourceAddressPrefix: rule.source
    sourcePortRange: '*'
    destinationAddressPrefix: rule.destination
    destinationPortRanges: rule.ports
  }
}]
var bastionDenials = [for direction in ['Inbound', 'Outbound']: {
  name: 'deny-other-${direction}'
  properties: {
    priority: 200
    direction: direction
    access: 'Deny'
    protocol: '*'
    sourceAddressPrefix: '*'
    sourcePortRange: '*'
    destinationAddressPrefix: '*'
    destinationPortRange: '*'
  }
}]

resource bastionNsg 'Microsoft.Network/networkSecurityGroups@2023-11-01' = {
  name: 'nsg-${vnetName}-bastion'
  location: location
  tags: tags
  properties: {
    securityRules: concat(bastionAllows, bastionDenials)
  }
}

output workerNsgId string = workerNsg.id
output endpointNsgId string = endpointNsg.id
output bastionNsgId string = bastionNsg.id
