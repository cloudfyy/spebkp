@description('Parent storage account name.')
param storageName string

@description('Mutable Blob state container name.')
param stateContainerName string

@description('Protected Blob archive container name.')
param archiveContainerName string

@description('Private Blob container for command run logs.')
param logContainerName string

@description('Object ID of the backup managed identity.')
param backupPrincipalId string

@description('Object ID of the restore managed identity.')
param restorePrincipalId string

resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' existing = {
  name: storageName
}

resource blobService 'Microsoft.Storage/storageAccounts/blobServices@2023-05-01' existing = {
  parent: storage
  name: 'default'
}

resource state 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' existing = {
  parent: blobService
  name: stateContainerName
}

resource archive 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' existing = {
  parent: blobService
  name: archiveContainerName
}

resource logs 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' existing = {
  parent: blobService
  name: logContainerName
}

var blobRead = 'Microsoft.Storage/storageAccounts/blobServices/containers/blobs/read'
var blobWrite = 'Microsoft.Storage/storageAccounts/blobServices/containers/blobs/write'
var blobDataReader = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '2a2b9908-6ea1-4ae2-8e65-a410df84e7d1')

resource readWrite 'Microsoft.Authorization/roleDefinitions@2022-04-01' = {
  name: guid(resourceGroup().id, 'spe-blob-read-write')
  properties: {
    roleName: 'SPE Backup Blob Read Write ${uniqueString(resourceGroup().id)}'
    description: 'Read and write block blobs without delete, tag, or delegation key privileges.'
    type: 'CustomRole'
    assignableScopes: [resourceGroup().id]
    permissions: [
      {
        actions: ['Microsoft.Storage/storageAccounts/blobServices/containers/read']
        dataActions: [blobRead, blobWrite]
      }
    ]
  }
}

resource backupState 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(state.id, backupPrincipalId, readWrite.id)
  scope: state
  properties: {
    principalId: backupPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: readWrite.id
  }
}

resource backupArchive 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(archive.id, backupPrincipalId, readWrite.id)
  scope: archive
  properties: {
    principalId: backupPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: readWrite.id
  }
}

resource restoreState 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(state.id, restorePrincipalId, readWrite.id)
  scope: state
  properties: {
    principalId: restorePrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: readWrite.id
    conditionVersion: '2.0'
    condition: '''
      (
        (!(ActionMatches{'Microsoft.Storage/storageAccounts/blobServices/containers/blobs/write'}))
        OR
        (@Resource[Microsoft.Storage/storageAccounts/blobServices/containers/blobs:path] StringStartsWith 'restore-audit/')
      )
      '''
  }
}

resource restoreArchive 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(archive.id, restorePrincipalId, blobDataReader)
  scope: archive
  properties: {
    principalId: restorePrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: blobDataReader
  }
}

resource logCreator 'Microsoft.Authorization/roleDefinitions@2022-04-01' = {
  name: guid(resourceGroup().id, 'spe-blob-log-creator')
  properties: {
    roleName: 'SPE Backup Log Creator ${uniqueString(resourceGroup().id)}'
    description: 'Create new log block blobs without reading, overwriting, or deleting data.'
    type: 'CustomRole'
    assignableScopes: [resourceGroup().id]
    permissions: [
      {
        actions: []
        dataActions: ['Microsoft.Storage/storageAccounts/blobServices/containers/blobs/add/action']
      }
    ]
  }
}

resource logWriters 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for principalId in [backupPrincipalId, restorePrincipalId]: {
  name: guid(logs.id, principalId, logCreator.id)
  scope: logs
  properties: {
    principalId: principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: logCreator.id
  }
}]
