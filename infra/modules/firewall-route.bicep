@description('Worker subnet route table name.')
param routeTableName string

@description('Private IP assigned to Azure Firewall.')
param firewallIp string

resource routes 'Microsoft.Network/routeTables@2023-11-01' existing = {
  name: routeTableName
}

resource defaultRoute 'Microsoft.Network/routeTables/routes@2023-11-01' = {
  parent: routes
  name: 'default-via-firewall'
  properties: {
    addressPrefix: '0.0.0.0/0'
    nextHopType: 'VirtualAppliance'
    nextHopIpAddress: firewallIp
  }
}
