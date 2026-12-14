@description('Worker subnet route table name.')
param name string

@description('Azure region.')
param location string

@description('Resource tags.')
param tags object

resource routes 'Microsoft.Network/routeTables@2023-11-01' = {
  name: name
  location: location
  tags: tags
  properties: {
    disableBgpRoutePropagation: true
  }
}

output id string = routes.id
output name string = routes.name
