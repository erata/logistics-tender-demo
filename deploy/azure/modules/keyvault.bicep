// Key Vault holds the two secrets. Container Apps reads them with the managed identity, so they never appear in
// the app's configuration or in the deployment history of the container app.
param name string
param suffix string
param location string
param tags object
param principalId string

@secure()
param databaseConnectionString string

@secure()
param demoPassword string

var keyVaultSecretsUser = '4633458b-17de-408a-b874-0445c86b69e6'

resource vault 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: take('${name}-kv-${suffix}', 24)
  location: location
  tags: tags
  properties: {
    tenantId: subscription().tenantId
    sku: {
      family: 'A'
      name: 'standard'
    }
    enableRbacAuthorization: true
    enableSoftDelete: true
    softDeleteRetentionInDays: 7
  }
}

resource databaseSecret 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: vault
  name: 'database-connection-string'
  properties: { value: databaseConnectionString }
}

resource demoPasswordSecret 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: vault
  name: 'demo-password'
  properties: { value: demoPassword }
}

resource secretsUser 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: vault
  name: guid(vault.id, principalId, keyVaultSecretsUser)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', keyVaultSecretsUser)
    principalId: principalId
    principalType: 'ServicePrincipal'
  }
}

// URIs of the secrets, not their values. Container Apps resolves them with the managed identity.
#disable-next-line outputs-should-not-contain-secrets
output databaseSecretUri string = databaseSecret.properties.secretUri
#disable-next-line outputs-should-not-contain-secrets
output demoPasswordSecretUri string = demoPasswordSecret.properties.secretUri
