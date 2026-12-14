@description('Azure Firewall name.')
param name string

@description('Azure region.')
param location string

@description('AzureFirewallSubnet resource ID.')
param subnetId string

@description('Worker subnet source range.')
param workerCidr string

@description('Static Standard public IP for Azure Firewall egress.')
param publicIpId string

@description('Approved HTTPS target FQDNs for the worker.')
param allowedFqdns string[]

@description('Resource tags.')
param tags object

resource firewall 'Microsoft.Network/azureFirewalls@2023-11-01' = {
  name: name
  location: location
  tags: tags
  properties: {
    sku: {
      name: 'AZFW_VNet'
      tier: 'Standard'
    }
    threatIntelMode: 'Deny'
    ipConfigurations: [
      {
        name: 'egress'
        properties: {
          subnet: { id: subnetId }
          publicIPAddress: { id: publicIpId }
        }
      }
    ]
    applicationRuleCollections: [
      {
        name: 'spe-worker-https'
        properties: {
          priority: 100
          action: { type: 'Allow' }
          rules: [
            {
              name: 'approved-https'
              sourceAddresses: [workerCidr]
              protocols: [{ protocolType: 'Https', port: 443 }]
              targetFqdns: allowedFqdns
            }
          ]
        }
      }
    ]
  }
}

output privateIp string = firewall.properties.ipConfigurations[0].properties.privateIPAddress
