// Example parameters. Passwords come from environment variables, never from this file:
//   export POSTGRES_ADMIN_PASSWORD=... DEMO_PASSWORD=...
//   az deployment group create -g RESOURCE_GROUP -f deploy/azure/main.bicep -p deploy/azure/main.bicepparam
using 'main.bicep'

param name = 'ltdemo'
param containerImage = 'REGISTRY.azurecr.io/logistics-tender-demo:TAG'
param containerRegistryName = 'REGISTRY'
param postgresAdminPassword = readEnvironmentVariable('POSTGRES_ADMIN_PASSWORD')
param demoPassword = readEnvironmentVariable('DEMO_PASSWORD')
param seedDemoData = true
