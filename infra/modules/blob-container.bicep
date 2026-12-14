@description('Parent storage account name.')
param storageName string

@description('Private Blob container name.')
param name string

resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' existing = {
  name: storageName
}

resource blobService 'Microsoft.Storage/storageAccounts/blobServices@2023-05-01' existing = {
  parent: storage
  name: 'default'
}

resource container 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = {
  parent: blobService
  name: name
  properties: {
    publicAccess: 'None'
  }
}

output name string = container.name
