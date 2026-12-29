// Azure deployment of the demo: the same image and the same code as locally, with Azure services instead of
// the emulators. Nothing in this repository runs it automatically. See docs/azure.md.
//
//   Container Apps environment ── web (1 replica, sticky sessions) ── migration job
//        │ managed OpenTelemetry agent ──► Application Insights ◄── Log Analytics
//        │ user-assigned managed identity, no keys in configuration:
//        ├─► PostgreSQL Flexible Server   (connection string from Key Vault)
//        ├─► Storage account, container "contract-archive"   (Storage Blob Data Contributor)
//        └─► Service Bus queue "signature-events"            (Data Sender and Data Receiver)
targetScope = 'resourceGroup'

@description('Short lower-case name used as prefix for all resources.')
@minLength(3)
@maxLength(12)
param name string = 'ltdemo'

param location string = resourceGroup().location

@description('Full image reference, for example myregistry.azurecr.io/logistics-tender-demo:1.0.0')
param containerImage string

@description('Name of an existing Azure Container Registry in this resource group. Empty for a public image.')
param containerRegistryName string = ''

@description('Administrator password of PostgreSQL. Stored only in Key Vault.')
@secure()
@minLength(16)
param postgresAdminPassword string

@description('Shared password of the fictional demo accounts. Stored only in Key Vault.')
@secure()
@minLength(12)
param demoPassword string

@description('Seed the fictional demo data during the migration job.')
param seedDemoData bool = true

var suffix = uniqueString(resourceGroup().id, name)
var tags = { application: 'logistics-tender-demo', environment: 'demo' }

resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: '${name}-id-${suffix}'
  location: location
  tags: tags
}

module monitoring 'modules/monitoring.bicep' = {
  name: 'monitoring'
  params: { name: name, suffix: suffix, location: location, tags: tags }
}

module postgres 'modules/postgres.bicep' = {
  name: 'postgres'
  params: {
    name: name
    suffix: suffix
    location: location
    tags: tags
    adminPassword: postgresAdminPassword
  }
}

module storage 'modules/storage.bicep' = {
  name: 'storage'
  params: { name: name, suffix: suffix, location: location, tags: tags, principalId: identity.properties.principalId }
}

module serviceBus 'modules/servicebus.bicep' = {
  name: 'servicebus'
  params: { name: name, suffix: suffix, location: location, tags: tags, principalId: identity.properties.principalId }
}

module keyVault 'modules/keyvault.bicep' = {
  name: 'keyvault'
  params: {
    name: name
    suffix: suffix
    location: location
    tags: tags
    principalId: identity.properties.principalId
    databaseConnectionString: 'Host=${postgres.outputs.fqdn};Port=5432;Database=${postgres.outputs.databaseName};Username=${postgres.outputs.adminUser};Password=${postgresAdminPassword};SSL Mode=Require'
    demoPassword: demoPassword
  }
}

module apps 'modules/containerapps.bicep' = {
  name: 'containerapps'
  params: {
    name: name
    suffix: suffix
    location: location
    tags: tags
    containerImage: containerImage
    containerRegistryName: containerRegistryName
    identityId: identity.id
    identityClientId: identity.properties.clientId
    identityPrincipalId: identity.properties.principalId
    logAnalyticsWorkspaceName: monitoring.outputs.workspaceName
    appInsightsConnectionString: monitoring.outputs.appInsightsConnectionString
    databaseSecretUri: keyVault.outputs.databaseSecretUri
    demoPasswordSecretUri: keyVault.outputs.demoPasswordSecretUri
    blobServiceUri: storage.outputs.blobServiceUri
    archiveContainer: storage.outputs.archiveContainer
    serviceBusNamespace: serviceBus.outputs.fullyQualifiedNamespace
    signatureEventsQueue: serviceBus.outputs.queueName
    seedDemoData: seedDemoData
  }
}

output appUrl string = apps.outputs.appUrl
output migrationJobName string = apps.outputs.migrationJobName
