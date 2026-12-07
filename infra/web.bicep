@description('Globally unique name for the web app (also used as the DNS prefix).')
param webAppName string

@description('Globally unique Key Vault name (3-24 characters).')
param keyVaultName string

param location string = resourceGroup().location

@description('Client ID of the Microsoft Entra app registration used to sign users in.')
param entraClientId string

@secure()
@description('Client secret of the Entra app registration, stored as an app setting for App Service authentication.')
param entraClientSecret string

@allowed([ 'F1', 'B1', 'B2', 'S1' ])
@description('F1 is the free tier (no always-on, shared CPU quota).')
param planSku string = 'F1'

resource plan 'Microsoft.Web/serverfarms@2023-12-01' = {
  name: '${webAppName}-plan'
  location: location
  kind: 'app'
  sku: { name: planSku }
}

resource vault 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: keyVaultName
  location: location
  properties: {
    sku: { family: 'A', name: 'standard' }
    tenantId: subscription().tenantId
    enableRbacAuthorization: true
    enableSoftDelete: true
    publicNetworkAccess: 'Enabled'
  }
}

resource web 'Microsoft.Web/sites@2023-12-01' = {
  name: webAppName
  location: location
  kind: 'app'
  identity: { type: 'SystemAssigned' }
  properties: {
    serverFarmId: plan.id
    httpsOnly: true
    siteConfig: {
      netFrameworkVersion: 'v10.0'
      metadata: [ { name: 'CURRENT_STACK', value: 'dotnet' } ]
      minTlsVersion: '1.2'
      ftpsState: 'Disabled'
      alwaysOn: planSku != 'F1'
      use32BitWorkerProcess: planSku == 'F1'
      // The app keeps quota state and anti-forgery keys in memory, so it must stay on one instance.
      numberOfWorkers: 1
      appSettings: [
        { name: 'FLIGHTWATCH_KEY_VAULT_URI', value: vault.properties.vaultUri }
        { name: 'MICROSOFT_PROVIDER_AUTHENTICATION_SECRET', value: entraClientSecret }
      ]
    }
  }
}

// Key Vault Secrets User
var secretsUserRole = '4633458b-17de-40c2-b2e9-cdf0a8d3bd3f'

resource vaultAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(vault.id, web.id, secretsUserRole)
  scope: vault
  properties: {
    principalId: web.identity.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', secretsUserRole)
  }
}

resource auth 'Microsoft.Web/sites/config@2023-12-01' = {
  parent: web
  name: 'authsettingsV2'
  properties: {
    platform: { enabled: true }
    globalValidation: {
      requireAuthentication: true
      unauthenticatedClientAction: 'RedirectToLoginPage'
      redirectToProvider: 'azureactivedirectory'
    }
    identityProviders: {
      azureActiveDirectory: {
        enabled: true
        registration: {
          openIdIssuer: '${environment().authentication.loginEndpoint}${subscription().tenantId}/v2.0'
          clientId: entraClientId
          clientSecretSettingName: 'MICROSOFT_PROVIDER_AUTHENTICATION_SECRET'
        }
        validation: { allowedAudiences: [ 'api://${entraClientId}' ] }
      }
    }
    login: { tokenStore: { enabled: false } }
  }
}

output webAppUrl string = 'https://${web.properties.defaultHostName}'
output keyVaultUri string = vault.properties.vaultUri
