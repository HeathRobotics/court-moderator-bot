// Court Moderator on Azure: .NET API + moderation worker on Container Apps (scales to zero, one replica),
// Azure SQL Basic (always on: Twilio does not retry a webhook that times out, so the database must not pause),
// Key Vault for secrets, images from the shared acrheathrobotics registry.
// First-time setup: infra/bootstrap.sh. Routine deploys: .github/workflows/deploy.yml. Runbook: docs/deploy.md.

targetScope = 'resourceGroup'

@description('Short name used in resource names.')
param appName string = 'courtmod'

param location string = resourceGroup().location

@description('Region for Azure SQL. East US currently refuses new SQL servers for this subscription (capabilities status "Visible", not "Available"); check Microsoft.Sql/locations/{region}/capabilities before changing.')
param sqlLocation string = 'centralus'

@description('Public hostname Twilio posts to (CNAME in the heathrobotics.io Azure DNS zone).')
param customDomain string = 'moderator.heathrobotics.io'

@description('Resource id of the managed certificate for customDomain. Empty until infra/bind-domain.sh has run; once set, every deploy keeps the binding.')
param managedCertificateId string = ''

@description('Public hostname for the parents\' portal and the public pages (privacy policy, terms, sign-up) given to A2P campaign reviewers.')
param portalDomain string = 'portal.heathrobotics.io'

@description('Resource id of the managed certificate for portalDomain. Empty until infra/bind-domain.sh has run for it.')
param portalCertificateId string = ''

@description('false on the very first run: creates identity, Key Vault and database so secrets can be added before the app (which references them) exists.')
param deployApp bool = true

@description('Image for the API. The pipeline passes the running image so infra updates never roll it back.')
param apiImage string = 'mcr.microsoft.com/k8se/quickstart:latest'

@description('Login server of the shared registry (AcrPull for the app identity is granted by bootstrap.sh).')
param registryServer string = 'acrheathrobotics.azurecr.io'

@description('Entra group that administers the SQL server: contains the app identity and the operator.')
param sqlAdminGroupName string

@description('Object id of sqlAdminGroupName.')
param sqlAdminGroupObjectId string

@description('Minutes without traffic before the API scales to zero.')
@minValue(5)
param idleMinutes int = 30

var suffix = uniqueString(resourceGroup().id)
var names = {
  logs: 'log-${appName}-${suffix}'
  identity: 'id-${appName}-api'
  keyVault: take('kv-${appName}-${suffix}', 24)
  // Region in the name: a failed create can leave the bare name reserved in another region for a while.
  sqlServer: 'sql-${appName}-${suffix}-${sqlLocation}'
  database: 'courtmoderator'
  environment: 'cae-${appName}'
  api: 'ca-${appName}-api'
}

var roles = {
  keyVaultSecretsUser: '4633458b-17de-408a-b874-0445c86b69e6'
}

// Secrets are written by the operator (docs/deploy.md), never by this template or the pipeline.
var secretNames = {
  twilioAccountSid: 'twilio-account-sid'
  twilioAuthToken: 'twilio-auth-token'
  anthropicApiKey: 'anthropic-api-key'
  authOtpKey: 'auth-otp-key'
  adminPhones: 'admin-phones'
}

// ---------------------------------------------------------------- identity & secrets

resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: names.identity
  location: location
}

resource keyVault 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: names.keyVault
  location: location
  properties: {
    tenantId: subscription().tenantId
    sku: { family: 'A', name: 'standard' }
    enableRbacAuthorization: true
    softDeleteRetentionInDays: 7
    publicNetworkAccess: 'Enabled'
  }
}

resource kvSecretsUser 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(keyVault.id, identity.id, roles.keyVaultSecretsUser)
  scope: keyVault
  properties: {
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.keyVaultSecretsUser)
  }
}

// ---------------------------------------------------------------- database (always on, ~$5/month)

resource sqlServer 'Microsoft.Sql/servers@2023-08-01' = {
  name: names.sqlServer
  location: sqlLocation
  properties: {
    minimalTlsVersion: '1.2'
    publicNetworkAccess: 'Enabled'
    // Passwordless: only Entra principals in the admin group can sign in.
    administrators: {
      administratorType: 'ActiveDirectory'
      azureADOnlyAuthentication: true
      principalType: 'Group'
      login: sqlAdminGroupName
      sid: sqlAdminGroupObjectId
      tenantId: subscription().tenantId
    }
  }
}

resource allowAzureServices 'Microsoft.Sql/servers/firewallRules@2023-08-01' = {
  parent: sqlServer
  name: 'AllowAzureServices'
  properties: { startIpAddress: '0.0.0.0', endIpAddress: '0.0.0.0' }
}

resource database 'Microsoft.Sql/servers/databases@2023-08-01' = {
  parent: sqlServer
  name: names.database
  location: sqlLocation
  sku: { name: 'Basic', tier: 'Basic', capacity: 5 }
  properties: {
    maxSizeBytes: 2147483648
    zoneRedundant: false
    requestedBackupStorageRedundancy: 'Local'
  }
}

// ---------------------------------------------------------------- container apps environment

resource logs 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: names.logs
  location: location
  properties: {
    sku: { name: 'PerGB2018' }
    retentionInDays: 30
    workspaceCapping: { dailyQuotaGb: 1 }
  }
}

resource environment 'Microsoft.App/managedEnvironments@2025-07-01' = {
  name: names.environment
  location: location
  properties: {
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: {
        customerId: logs.properties.customerId
        sharedKey: logs.listKeys().primarySharedKey
      }
    }
    workloadProfiles: [{ name: 'Consumption', workloadProfileType: 'Consumption' }]
  }
}

// ---------------------------------------------------------------- API + worker

resource api 'Microsoft.App/containerApps@2025-07-01' = if (deployApp) {
  name: names.api
  location: location
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: { '${identity.id}': {} }
  }
  properties: {
    managedEnvironmentId: environment.id
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: {
        external: true
        targetPort: 8080
        transport: 'auto'
        allowInsecure: false
        customDomains: concat(
          empty(managedCertificateId) ? [] : [
            { name: customDomain, bindingType: 'SniEnabled', certificateId: managedCertificateId }
          ],
          empty(portalCertificateId) ? [] : [
            { name: portalDomain, bindingType: 'SniEnabled', certificateId: portalCertificateId }
          ])
      }
      registries: [{ server: registryServer, identity: identity.id }]
      secrets: [
        { name: secretNames.twilioAccountSid, keyVaultUrl: '${keyVault.properties.vaultUri}secrets/${secretNames.twilioAccountSid}', identity: identity.id }
        { name: secretNames.twilioAuthToken, keyVaultUrl: '${keyVault.properties.vaultUri}secrets/${secretNames.twilioAuthToken}', identity: identity.id }
        { name: secretNames.anthropicApiKey, keyVaultUrl: '${keyVault.properties.vaultUri}secrets/${secretNames.anthropicApiKey}', identity: identity.id }
        { name: secretNames.authOtpKey, keyVaultUrl: '${keyVault.properties.vaultUri}secrets/${secretNames.authOtpKey}', identity: identity.id }
        { name: secretNames.adminPhones, keyVaultUrl: '${keyVault.properties.vaultUri}secrets/${secretNames.adminPhones}', identity: identity.id }
      ]
    }
    template: {
      containers: [
        {
          name: 'api'
          image: apiImage
          resources: { cpu: json('0.25'), memory: '0.5Gi' }
          env: [
            { name: 'ASPNETCORE_ENVIRONMENT', value: 'Production' }
            { name: 'AZURE_CLIENT_ID', value: identity.properties.clientId }
            {
              name: 'ConnectionStrings__Default'
              value: 'Server=tcp:${sqlServer.properties.fullyQualifiedDomainName},1433;Database=${names.database};Authentication=Active Directory Managed Identity;User Id=${identity.properties.clientId};Encrypt=True;Connect Timeout=30'
            }
            { name: 'Database__MigrateOnStartup', value: 'true' }
            { name: 'Twilio__AccountSid', secretRef: secretNames.twilioAccountSid }
            { name: 'Twilio__AuthToken', secretRef: secretNames.twilioAuthToken }
            // Twilio signs the public URL; the app must validate against it, not the internal one.
            { name: 'Twilio__WebhookBaseUrl', value: 'https://${customDomain}' }
            // The one shared number every case texts from; not a secret.
            { name: 'Twilio__PlatformNumber', value: '+12075315825' }
            // Kill switch for auto-answering factual questions; set to false to relay them instead.
            { name: 'AutoAnswers__Enabled', value: 'true' }
            { name: 'Anthropic__ApiKey', secretRef: secretNames.anthropicApiKey }
            { name: 'Auth__OtpKey', secretRef: secretNames.authOtpKey }
            { name: 'Admin__Phones', secretRef: secretNames.adminPhones }
          ]
          probes: [
            {
              type: 'Startup'
              httpGet: { path: '/health', port: 8080 }
              periodSeconds: 1
              failureThreshold: 30
            }
          ]
        }
      ]
      scale: {
        // Scale to zero when idle; an inbound text wakes it. Never more than one replica:
        // the audit-floor append lock is process-wide, so a second replica could fork the hash chain.
        minReplicas: 0
        maxReplicas: 1
        cooldownPeriod: idleMinutes * 60
        rules: [{ name: 'http', http: { metadata: { concurrentRequests: '20' } } }]
      }
    }
  }
  dependsOn: [kvSecretsUser, allowAzureServices, database]
}

output identityPrincipalId string = identity.properties.principalId
output identityName string = identity.name
output keyVaultName string = keyVault.name
output sqlServerName string = sqlServer.name
output sqlServerFqdn string = sqlServer.properties.fullyQualifiedDomainName
output databaseName string = names.database
output environmentName string = environment.name
output domainVerificationId string = environment.properties.customDomainConfiguration.customDomainVerificationId
output apiName string = names.api
output apiFqdn string = deployApp ? api!.properties.configuration.ingress.fqdn : ''
output customDomain string = customDomain
