// Container Apps environment, the web app and the migration job. The same image as Compose and Kubernetes.
param name string
param suffix string
param location string
param tags object
param containerImage string
param containerRegistryName string
param identityId string
param identityClientId string
param identityPrincipalId string
param logAnalyticsWorkspaceName string
@secure()
param appInsightsConnectionString string
param databaseSecretUri string
param demoPasswordSecretUri string
param blobServiceUri string
param archiveContainer string
param serviceBusNamespace string
param signatureEventsQueue string
param seedDemoData bool

var appName = '${name}-web'
var acrPull = '7f951dda-4ed3-4680-a7ca-43fe172d538d'
var useRegistry = !empty(containerRegistryName)

resource workspace 'Microsoft.OperationalInsights/workspaces@2023-09-01' existing = {
  name: logAnalyticsWorkspaceName
}

resource registry 'Microsoft.ContainerRegistry/registries@2023-07-01' existing = if (useRegistry) {
  name: containerRegistryName
}

resource registryPull 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (useRegistry) {
  scope: registry
  name: guid(resourceGroup().id, containerRegistryName, identityPrincipalId, acrPull)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', acrPull)
    principalId: identityPrincipalId
    principalType: 'ServicePrincipal'
  }
}

resource environment 'Microsoft.App/managedEnvironments@2024-10-02-preview' = {
  name: '${name}-cae-${suffix}'
  location: location
  tags: tags
  properties: {
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: {
        customerId: workspace.properties.customerId
        sharedKey: workspace.listKeys().primarySharedKey
      }
    }
    // The managed OpenTelemetry agent sets OTEL_EXPORTER_OTLP_ENDPOINT in every app and forwards traces and
    // logs to Application Insights. The app code is the same as with the local collector.
    appInsightsConfiguration: {
      connectionString: appInsightsConnectionString
    }
    openTelemetryConfiguration: {
      tracesConfiguration: { destinations: ['appInsights'] }
      logsConfiguration: { destinations: ['appInsights'] }
    }
  }
}

var fqdn = '${appName}.${environment.properties.defaultDomain}'

var secrets = [
  { name: 'database-connection-string', keyVaultUrl: databaseSecretUri, identity: identityId }
  { name: 'demo-password', keyVaultUrl: demoPasswordSecretUri, identity: identityId }
]

var registries = useRegistry ? [{ server: registry!.properties.loginServer, identity: identityId }] : []

var commonEnv = [
  { name: 'ASPNETCORE_ENVIRONMENT', value: 'Production' }
  { name: 'ConnectionStrings__Default', secretRef: 'database-connection-string' }
  { name: 'DemoAuth__Password', secretRef: 'demo-password' }
  // Selects the user-assigned identity for DefaultAzureCredential.
  { name: 'AZURE_CLIENT_ID', value: identityClientId }
  { name: 'Azure__Blob__ServiceUri', value: blobServiceUri }
  { name: 'Azure__Blob__Container', value: archiveContainer }
  { name: 'Azure__ServiceBus__FullyQualifiedNamespace', value: serviceBusNamespace }
  { name: 'Azure__ServiceBus__SignatureEventsQueue', value: signatureEventsQueue }
  { name: 'OTEL_SERVICE_NAME', value: 'logistics-tender-demo' }
]

resource web 'Microsoft.App/containerApps@2024-10-02-preview' = {
  name: appName
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: { '${identityId}': {} }
  }
  dependsOn: [registryPull]
  properties: {
    managedEnvironmentId: environment.id
    configuration: {
      activeRevisionsMode: 'Single'
      secrets: secrets
      registries: registries
      ingress: {
        external: true
        targetPort: 8080
        transport: 'auto'
        allowInsecure: false
        // A Blazor Server circuit lives in one replica. See docs/decisions.md, ADR-8.
        stickySessions: { affinity: 'sticky' }
      }
    }
    template: {
      containers: [
        {
          name: 'web'
          image: containerImage
          resources: {
            cpu: json('0.5')
            memory: '1Gi'
          }
          env: concat(commonEnv, [
            // appsettings.json allows only localhost. The public host name is known before deployment.
            { name: 'AllowedHosts', value: fqdn }
            // HTTPS ends at the Container Apps ingress. Forwarded headers make cookies and redirects use https.
            { name: 'ASPNETCORE_FORWARDEDHEADERS_ENABLED', value: 'true' }
            { name: 'Demo__SmokeEnabled', value: 'false' }
          ])
          probes: [
            {
              type: 'Liveness'
              httpGet: {
                path: '/health/live'
                port: 8080
                httpHeaders: [{ name: 'Host', value: fqdn }]
              }
              periodSeconds: 10
            }
            {
              type: 'Readiness'
              httpGet: {
                path: '/health/ready'
                port: 8080
                httpHeaders: [{ name: 'Host', value: fqdn }]
              }
              periodSeconds: 5
            }
          ]
        }
      ]
      // One replica on purpose, as in Kubernetes.
      scale: {
        minReplicas: 1
        maxReplicas: 1
      }
    }
  }
}

// Run once per release before the web app gets traffic: az containerapp job start -g RG -n JOB
resource migration 'Microsoft.App/jobs@2024-10-02-preview' = {
  name: '${name}-migrate'
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: { '${identityId}': {} }
  }
  dependsOn: [registryPull]
  properties: {
    environmentId: environment.id
    configuration: {
      triggerType: 'Manual'
      replicaTimeout: 600
      replicaRetryLimit: 1
      manualTriggerConfig: {
        parallelism: 1
        replicaCompletionCount: 1
      }
      secrets: secrets
      registries: registries
    }
    template: {
      containers: [
        {
          name: 'migrate'
          image: containerImage
          args: ['migrate']
          resources: {
            cpu: json('0.5')
            memory: '1Gi'
          }
          env: concat(commonEnv, [
            { name: 'Demo__Seed', value: string(seedDemoData) }
          ])
        }
      ]
    }
  }
}

output appUrl string = 'https://${fqdn}'
output migrationJobName string = migration.name
