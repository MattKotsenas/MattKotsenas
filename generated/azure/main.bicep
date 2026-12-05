targetScope = 'subscription'

param resourceGroupName string

param location string

param principalId string

param dnsResourceGroupName string = 'dns'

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

module migration_dns_permissions 'migration-dns-permissions/migration-dns-permissions.bicep' = {
  name: 'migration-dns-permissions'
  scope: resourceGroup(dnsResourceGroupName)
  params: {
    location: location
    deployment_bootstrap_outputs_principalid: deployment_bootstrap.outputs.principalId
  }
}

module static_site_candidate 'static-site-candidate/static-site-candidate.bicep' = {
  name: 'static-site-candidate'
  scope: rg
  params: {
    location: location
  }
}