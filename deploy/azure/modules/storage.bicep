// Blob Storage for the contract archive, the counterpart of Azurite. No account keys: the app signs in with
// its managed identity. Versioning and soft delete protect archive copies against mistakes.
param name string
param suffix string
param location string
param tags object
param principalId string

var archiveContainerName = 'contract-archive'
var storageBlobDataContributor = 'ba92f5b4-2d11-453d-a403-e96b0029c9fe'

// Storage account names allow only 3 to 24 lower-case letters and digits.
var accountName = take(toLower(replace('${name}st${suffix}', '-', '')), 24)

resource account 'Microsoft.Storage/storageAccounts@2023-05-01' = {
  #disable-next-line BCP334 // name and suffix are never empty, so the result has at least 3 characters
  name: accountName
  location: location
  tags: tags
  kind: 'StorageV2'
  sku: { name: 'Standard_LRS' }
  properties: {
    allowSharedKeyAccess: false
    allowBlobPublicAccess: false
    minimumTlsVersion: 'TLS1_2'
    supportsHttpsTrafficOnly: true
    defaultToOAuthAuthentication: true
  }
}

resource blobService 'Microsoft.Storage/storageAccounts/blobServices@2023-05-01' = {
  parent: account
  name: 'default'
  properties: {
    isVersioningEnabled: true
    deleteRetentionPolicy: {
      enabled: true
      days: 30
    }
    containerDeleteRetentionPolicy: {
      enabled: true
      days: 30
    }
  }
}

resource archiveContainer 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = {
  parent: blobService
  name: archiveContainerName
  properties: { publicAccess: 'None' }
}

resource blobContributor 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  // Scoped to the archive container only, not to the whole account.
  scope: archiveContainer
  name: guid(archiveContainer.id, principalId, storageBlobDataContributor)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', storageBlobDataContributor)
    principalId: principalId
    principalType: 'ServicePrincipal'
  }
}

output blobServiceUri string = account.properties.primaryEndpoints.blob
output archiveContainer string = archiveContainer.name
