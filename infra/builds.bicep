param location string
param environmentId string
param identityId string
param identityPrincipalId string
param identityClientId string
param registryServer string
param registryName string
param storageName string
param vaultUri string
param configurationSecretVersion string
param appImage string
param builderImage string
param appName string

resource registry 'Microsoft.ContainerRegistry/registries@2026-09-01-preview' existing = { name: registryName }
resource storage 'Microsoft.Storage/storageAccounts@2026-04-01' existing = { name: storageName }
resource queues 'Microsoft.Storage/storageAccounts/queueServices@2026-04-01' existing = { parent: storage, name: 'default' }
resource buildQueue 'Microsoft.Storage/storageAccounts/queueServices/queues@2026-04-01' = { parent: queues, name: 'appbuilds' }

// The sandbox identity can only pull its image; no model or storage roles are assigned.
resource pullIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2025-05-31-preview' = {
  name: '${appName}-build-pull'
  location: location
}
resource imagePull 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(registry.id, pullIdentity.id, 'pull')
  scope: registry
  properties: {
    principalId: pullIdentity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '7f951dda-4ed3-4680-a7ca-43fe172d538d')
  }
}

resource sandbox 'Microsoft.App/jobs@2026-03-02-preview' = {
  name: '${appName}-sandbox'
  location: location
  identity: { type: 'UserAssigned', userAssignedIdentities: { '${pullIdentity.id}': {} } }
  properties: {
    environmentId: environmentId
    workloadProfileName: 'Consumption'
    configuration: {
      triggerType: 'Manual'
      replicaTimeout: 420
      replicaRetryLimit: 0
      manualTriggerConfig: { parallelism: 1, replicaCompletionCount: 1 }
      registries: [{ server: registryServer, identity: pullIdentity.id }]
      identitySettings: [{ identity: pullIdentity.id, lifecycle: 'None' }]
    }
    template: { containers: [{ name: 'build', image: builderImage, resources: { cpu: 1, memory: '2Gi' } }] }
  }
  dependsOn: [imagePull]
}

resource operatorRole 'Microsoft.Authorization/roleDefinitions@2022-04-01' = {
  name: guid(resourceGroup().id, 'imagechat-build-operator')
  properties: {
    roleName: 'ImageChat build operator ${uniqueString(resourceGroup().id)}'
    description: 'Start and stop only the build sandbox; no secrets or identity management.'
    type: 'CustomRole'
    assignableScopes: [resourceGroup().id]
    permissions: [{ actions: [
      'Microsoft.App/jobs/read'
      'Microsoft.App/jobs/start/action'
      'Microsoft.App/jobs/stop/execution/action'
      'Microsoft.App/jobs/executions/read'
      'Microsoft.App/jobs/execution/read'
    ], notActions: [], dataActions: [], notDataActions: [] }]
  }
}
resource startPermission 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(sandbox.name, identityPrincipalId, operatorRole.name)
  scope: sandbox
  properties: { principalId: identityPrincipalId, principalType: 'ServicePrincipal', roleDefinitionId: operatorRole.id }
}

// Only trusted orchestration has storage/model access; generated files run in the separate job.
resource orchestrator 'Microsoft.App/jobs@2026-03-02-preview' = {
  name: '${appName}-appbuilder'
  location: location
  identity: { type: 'UserAssigned', userAssignedIdentities: { '${identityId}': {} } }
  properties: {
    environmentId: environmentId
    workloadProfileName: 'Consumption'
    configuration: {
      triggerType: 'Event'
      replicaTimeout: 900
      replicaRetryLimit: 0
      registries: [{ server: registryServer, identity: identityId }]
      secrets: [{ name: 'foundryconfig', keyVaultUrl: '${vaultUri}secrets/foundryconfig/${configurationSecretVersion}', identity: identityId }]
      eventTriggerConfig: {
        parallelism: 1
        replicaCompletionCount: 1
        scale: {
          minExecutions: 0
          maxExecutions: 1
          pollingInterval: 30
          rules: [{
            name: 'appbuilds'
            type: 'azure-queue'
            identity: identityId
            metadata: { accountName: storageName, queueName: 'appbuilds', queueLength: '1', queueLengthStrategy: 'visibleonly' } }]
        }
      }
    }
    template: {
      containers: [{
        name: 'orchestrator'
        image: appImage
        args: ['--app-worker']
        resources: { cpu: json('0.5'), memory: '1Gi' }
        env: [
          { name: 'Storage__Provider', value: 'Azure' }
          { name: 'Storage__AccountName', value: storageName }
          { name: 'AZURE_CLIENT_ID', value: identityClientId }
          { name: 'IMAGECHAT_CONFIG_FILE', value: '/run/secrets/foundry.json' }
          { name: 'AppBuild__Enabled', value: 'true' }
          { name: 'AppBuild__SandboxJobId', value: sandbox.id }
          { name: 'AppBuild__SandboxImage', value: builderImage }
        ]
        volumeMounts: [{ volumeName: 'configuration', mountPath: '/run/secrets' }]
      }]
      volumes: [{ name: 'configuration', storageType: 'Secret', secrets: [{ secretRef: 'foundryconfig', path: 'foundry.json' }] }]
    }
  }
  dependsOn: [buildQueue, startPermission]
}

output sandboxId string = sandbox.id