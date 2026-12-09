// crm-mcp-gateway on Azure, sized for a demo: everything scales to zero or sits on a free tier.
// One resource group. `azd up` deploys it, `azd down --purge` removes it. See docs/azure.md.
targetScope = 'resourceGroup'

param environmentName string
@description('EU region for everything. Sweden Central has the SQL free offer and the EU Data Zone models.')
@allowed(['swedencentral', 'westeurope', 'northeurope', 'francecentral', 'germanywestcentral', 'polandcentral', 'italynorth', 'spaincentral'])
param location string = 'swedencentral'
@description('Object id of the person running azd; may read the Key Vault secrets. Empty skips it.')
param principalId string = ''
@description('Email for the €10 monthly budget alerts. Empty skips the budget.')
param budgetEmail string = ''
@description('Budgets start on the first day of a month.')
param budgetStartDate string = utcNow('yyyy-MM-01')

// The gateway's own Entra app (infra/entra.sh, GATEWAY_ENTRA_*): MCP clients and the pages sign in to it,
// and it calls Dataverse on behalf of the user. No client id: the gateway runs in API-key mode.
param entraTenantId string = ''
param entraClientId string = ''
@secure()
param entraClientSecret string = ''
// Live CRMs, from the names shared by the Calora demos. No URL: the in-memory demo CRM stands in.
// Dataverse needs the gateway's Entra app above; it never uses the shared ai-demos-crm app.
param dataverseUrl string = ''
param dataverseEnvName string = ''
param dataverseTenantId string = ''
param salesforceInstanceUrl string = ''
param salesforceClientId string = ''
@secure()
param salesforceClientSecret string = ''

@description('API key of the demo team lead. Set DEMO_API_KEY to keep it; otherwise each provision issues a new one.')
@secure()
param demoApiKey string = ''
@secure()
param demoApiKeyGenerated string = newGuid()
@description('Image set by azd deploy. Empty on the first provision, when a public placeholder runs.')
param gatewayImage string = ''

// Azure OpenAI, for the eval harness only. gpt-5.4-mini is the current GA "mini" model with a
// Data Zone Standard offer in Sweden Central (retires 2027-09-21). DataZoneStandard keeps
// processing inside the EU Data Zone; GlobalStandard may process in any Azure region, and
// regional Standard isn't offered for this model in Sweden Central.
param openAiModelName string = 'gpt-5.4-mini'
param openAiModelVersion string = '2026-03-17'
param openAiDeploymentSku string = 'DataZoneStandard'
@description('Thousands of tokens per minute.')
param openAiCapacity int = 10

// The demo team-lead API key (all roles) exists when Entra isn't configured, or when DEMO_API_KEY is set explicitly.
var enableDemoUser = empty(entraClientId) || !empty(demoApiKey)
var token = toLower(uniqueString(subscription().id, resourceGroup().id, environmentName))
var tags = { 'azd-env-name': environmentName }
var appName = 'ca-gateway-${token}'
var acrPull = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '7f951dda-4ed3-4680-a7ca-43fe172d538d')
var secretsUser = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '4633458b-17de-408a-b874-0445c86b69e6')

// --- Monitoring ---------------------------------------------------------------------------
resource logs 'Microsoft.OperationalInsights/workspaces@2025-02-01' = {
  name: 'log-${token}'
  location: location
  tags: tags
  properties: {
    sku: { name: 'PerGB2018' }
    retentionInDays: 30
    // 0.1 GB/day. Bicep types the cap as int, so a fraction goes through json().
    workspaceCapping: { dailyQuotaGb: json('0.1') }
  }
}

resource appInsights 'Microsoft.Insights/components@2020-02-02' = {
  name: 'appi-${token}'
  location: location
  tags: tags
  kind: 'web'
  properties: { Application_Type: 'web', WorkspaceResourceId: logs.id }
}

// --- Identity and registry ----------------------------------------------------------------
resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2024-11-30' = { name: 'id-gateway-${token}', location: location, tags: tags }

resource registry 'Microsoft.ContainerRegistry/registries@2025-04-01' = {
  name: 'cr${token}'
  location: location
  tags: tags
  sku: { name: 'Basic' }
  properties: { adminUserEnabled: false }
}

resource registryPull 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: registry
  name: guid(registry.id, identity.id, acrPull)
  properties: { roleDefinitionId: acrPull, principalId: identity.properties.principalId, principalType: 'ServicePrincipal' }
}

// --- Key Vault: a secret exists only for a value that was given ---------------------------
resource vault 'Microsoft.KeyVault/vaults@2026-02-01' = {
  name: 'kv-${token}'
  location: location
  tags: tags
  properties: {
    tenantId: tenant().tenantId
    sku: { family: 'A', name: 'standard' }
    enableRbacAuthorization: true
    softDeleteRetentionInDays: 7
    // No enablePurgeProtection, so `azd down --purge` can delete the vault for good.
  }
}

var secretsToCreate = filter([
  { name: 'demo-api-key', value: !enableDemoUser ? '' : empty(demoApiKey) ? demoApiKeyGenerated : demoApiKey }
  { name: 'entra-client-secret', value: entraClientSecret }
  { name: 'salesforce-client-secret', value: salesforceClientSecret }
], s => !empty(s.value))
var secretNames = map(secretsToCreate, s => s.name)

resource secrets 'Microsoft.KeyVault/vaults/secrets@2026-02-01' = [for s in secretsToCreate: {
  parent: vault
  name: s.name
  properties: { value: s.value }
}]

resource vaultAppRead 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: vault
  name: guid(vault.id, identity.id, secretsUser)
  properties: { roleDefinitionId: secretsUser, principalId: identity.properties.principalId, principalType: 'ServicePrincipal' }
}

resource vaultUserRead 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (!empty(principalId)) {
  scope: vault
  name: guid(vault.id, principalId, secretsUser)
  properties: { roleDefinitionId: secretsUser, principalId: principalId }
}

// --- Azure SQL: Entra-only, the app's identity is the admin, one free-offer database ------
resource sql 'Microsoft.Sql/servers@2025-01-01' = {
  name: 'sql-${token}'
  location: location
  tags: tags
  properties: {
    minimalTlsVersion: '1.2'
    publicNetworkAccess: 'Enabled'
    administrators: {
      administratorType: 'ActiveDirectory'
      azureADOnlyAuthentication: true
      principalType: 'Application'
      login: identity.name
      sid: identity.properties.principalId
      tenantId: tenant().tenantId
    }
  }
}

resource sqlAllowAzure 'Microsoft.Sql/servers/firewallRules@2025-01-01' = {
  parent: sql
  name: 'AllowAllWindowsAzureIps' // 0.0.0.0 means: connections from Azure services
  properties: { startIpAddress: '0.0.0.0', endIpAddress: '0.0.0.0' }
}

resource db 'Microsoft.Sql/servers/databases@2025-01-01' = {
  parent: sql
  name: 'gateway'
  location: location
  tags: tags
  sku: { name: 'GP_S_Gen5', tier: 'GeneralPurpose', family: 'Gen5', capacity: 2 }
  properties: {
    maxSizeBytes: 34359738368 // 32 GB, the free allowance
    requestedBackupStorageRedundancy: 'Local'
    useFreeLimit: true
    freeLimitExhaustionBehavior: 'AutoPause'
  }
}

// --- Container Apps -----------------------------------------------------------------------
resource env 'Microsoft.App/managedEnvironments@2025-01-01' = {
  name: 'cae-${token}'
  location: location
  tags: tags
  properties: {
    workloadProfiles: [{ name: 'Consumption', workloadProfileType: 'Consumption' }]
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: { customerId: logs.properties.customerId, sharedKey: logs.listKeys().primarySharedKey }
    }
  }
}

// A setting backed by a secret is only added when that secret exists.
func secretEnv(names string[], envName string, secret string) object[] =>
  contains(names, secret) ? [{ name: envName, secretRef: secret }] : []

var baseEnv = [
  { name: 'ASPNETCORE_ENVIRONMENT', value: 'Production' }
  { name: 'Gateway__PublicUrl', value: 'https://${appName}.${env.properties.defaultDomain}' }
  { name: 'ConnectionStrings__Gateway', value: 'Server=tcp:${sql.properties.fullyQualifiedDomainName},1433;Database=${db.name};Authentication=Active Directory Managed Identity;User Id=${identity.properties.clientId};Encrypt=True;Connect Timeout=60;' }
  { name: 'APPLICATIONINSIGHTS_CONNECTION_STRING', value: appInsights.properties.ConnectionString }
]
var demoKeyEnv = !enableDemoUser ? [] : [
  { name: 'ApiKeys__Keys__0__Key', secretRef: 'demo-api-key' }
  { name: 'ApiKeys__Keys__0__UserId', value: 'demo.lead' }
  { name: 'ApiKeys__Keys__0__Name', value: 'Demo team lead' }
  { name: 'ApiKeys__Keys__0__Roles__0', value: 'Cases.Read' }
  { name: 'ApiKeys__Keys__0__Roles__1', value: 'Cases.ProposeWrite' }
  { name: 'ApiKeys__Keys__0__Roles__2', value: 'Contacts.Unmask' }
  { name: 'ApiKeys__Keys__0__Roles__3', value: 'Audit.Read' }
]
var entraEnv = empty(entraClientId) ? [] : concat([
  { name: 'AzureAd__Instance', value: environment().authentication.loginEndpoint }
  { name: 'AzureAd__TenantId', value: entraTenantId }
  { name: 'AzureAd__ClientId', value: entraClientId }
  { name: 'AzureAd__Audience', value: entraClientId } // v2 access tokens carry the client id as aud
], secretEnv(secretNames, 'AzureAd__ClientSecret', 'entra-client-secret'))
var dataverseEnv = empty(dataverseUrl) ? [] : concat([
  { name: 'Dataverse__Url', value: dataverseUrl }
  { name: 'Dataverse__EnvironmentName', value: dataverseEnvName } // safety check: refuse any other environment
  { name: 'Dataverse__TenantId', value: empty(dataverseTenantId) ? entraTenantId : dataverseTenantId }
  { name: 'Dataverse__ClientId', value: entraClientId }
], secretEnv(secretNames, 'Dataverse__ClientSecret', 'entra-client-secret'))
var salesforceEnv = empty(salesforceInstanceUrl) ? [] : concat([
  { name: 'Salesforce__InstanceUrl', value: salesforceInstanceUrl }
  { name: 'Salesforce__ClientId', value: salesforceClientId }
], secretEnv(secretNames, 'Salesforce__ClientSecret', 'salesforce-client-secret'))

resource app 'Microsoft.App/containerApps@2025-01-01' = {
  name: appName
  location: location
  tags: union(tags, { 'azd-service-name': 'gateway' })
  identity: { type: 'UserAssigned', userAssignedIdentities: { '${identity.id}': {} } }
  properties: {
    environmentId: env.id
    workloadProfileName: 'Consumption'
    configuration: {
      ingress: { external: true, targetPort: 8300 }
      registries: [{ server: registry.properties.loginServer, identity: identity.id }]
      // Container App secrets are Key Vault references, read with the app's identity.
      secrets: [for name in secretNames: { name: name, keyVaultUrl: '${vault.properties.vaultUri}secrets/${name}', identity: identity.id }]
    }
    template: {
      containers: [{
        name: 'gateway'
        image: empty(gatewayImage) ? 'mcr.microsoft.com/k8se/quickstart:latest' : gatewayImage
        resources: { cpu: json('0.25'), memory: '0.5Gi' }
        env: concat(baseEnv, demoKeyEnv, entraEnv, dataverseEnv, salesforceEnv)
      }]
      scale: { minReplicas: 0, maxReplicas: 1 }
    }
  }
  dependsOn: [registryPull, vaultAppRead, secrets, sqlAllowAzure]
}

// --- Azure OpenAI (eval harness only; the gateway doesn't call it) ------------------------
resource openAi 'Microsoft.CognitiveServices/accounts@2025-06-01' = {
  name: 'oai-${token}'
  location: location
  tags: tags
  kind: 'OpenAI'
  sku: { name: 'S0' }
  properties: { customSubDomainName: 'oai-${token}', publicNetworkAccess: 'Enabled' }
}

resource openAiDeployment 'Microsoft.CognitiveServices/accounts/deployments@2025-06-01' = {
  parent: openAi
  name: openAiModelName
  sku: { name: openAiDeploymentSku, capacity: openAiCapacity }
  properties: { model: { format: 'OpenAI', name: openAiModelName, version: openAiModelVersion } }
}

// --- Budget: 10 a month in the billing currency (EUR here) on this resource group ---------
var alertAt = { enabled: true, operator: 'GreaterThanOrEqualTo', thresholdType: 'Actual', contactEmails: [budgetEmail] }
resource budget 'Microsoft.Consumption/budgets@2026-06-01' = if (!empty(budgetEmail)) {
  name: 'budget-${environmentName}'
  properties: {
    category: 'Cost'
    amount: 10
    timeGrain: 'Monthly'
    timePeriod: { startDate: budgetStartDate }
    notifications: { actual80: union(alertAt, { threshold: 80 }), actual100: union(alertAt, { threshold: 100 }) }
  }
}

// --- Outputs, stored by azd in .azure/<env>/.env. Never a secret value. --------------------
output AZURE_CONTAINER_REGISTRY_ENDPOINT string = registry.properties.loginServer
output AZURE_CONTAINER_REGISTRY_NAME string = registry.name
output AZURE_CONTAINER_APPS_ENVIRONMENT_ID string = env.id
output AZURE_CONTAINER_APPS_ENVIRONMENT_NAME string = env.name
output AZURE_CONTAINER_APPS_ENVIRONMENT_DEFAULT_DOMAIN string = env.properties.defaultDomain
output SERVICE_GATEWAY_NAME string = app.name
output GATEWAY_URL string = 'https://${app.properties.configuration.ingress.fqdn}'
output KEY_VAULT_NAME string = vault.name
output DEMO_API_KEY_NOTE string = 'The demo API key is in Key Vault: az keyvault secret show --vault-name ${vault.name} -n demo-api-key --query value -o tsv'
output AZURE_SQL_SERVER string = sql.properties.fullyQualifiedDomainName
output AZURE_OPENAI_ENDPOINT string = openAi.properties.endpoint
output AZURE_OPENAI_DEPLOYMENT string = openAiDeployment.name
output AZURE_OPENAI_KEY_NOTE string = 'Fetch the key with: az cognitiveservices account keys list -g ${resourceGroup().name} -n ${openAi.name} --query key1 -o tsv'
