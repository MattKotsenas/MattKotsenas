targetScope = 'subscription'

param resourceGroupName string

param location string

param principalId string

resource rg 'Microsoft.Resources/resourceGroups@2023-07-01' = {
  name: resourceGroupName
  location: location
}

module deployment_bootstrap 'deployment-bootstrap/deployment-bootstrap.bicep' = {
  name: 'deployment-bootstrap'
  scope: rg
  params: {
    location: location
  }
}

module static_site 'static-site/static-site.bicep' = {
  name: 'static-site'
  scope: rg
  params: {
    location: location
  }
}