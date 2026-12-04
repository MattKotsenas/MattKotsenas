targetScope = 'subscription'

param resourceGroupName string

param location string

param principalId string

param legacyWebResourceGroupName string = 'Default-Web-WestUS'

param dnsResourceGroupName string = 'dns'

param rootDnsZoneName string = 'kotsenas.com'

param legacyRootVerificationId string = 'F883000E15157DBAA27BE77E3C2BFB8F5B8D3E5BED81331607354AA636C349BE'

param blogDnsZoneName string = 'matt.kotsenas.com'

resource rg 'Microsoft.Resources/resourceGroups@2023-07-01' = {
  name: resourceGroupName
  location: location
}

module legacy_web 'legacy-web/legacy-web.bicep' = {
  name: 'legacy-web'
  scope: rg
  params: {
    location: location
    legacyWebResourceGroupName: legacyWebResourceGroupName
  }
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

module migration_legacy_reader 'migration-legacy-reader/migration-legacy-reader.bicep' = {
  name: 'migration-legacy-reader'
  scope: resourceGroup(legacyWebResourceGroupName)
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

module root_zone 'root-zone/root-zone.bicep' = {
  name: 'root-zone'
  scope: resourceGroup(dnsResourceGroupName)
  params: {
    location: location
    rootDnsZoneName: rootDnsZoneName
    root_apex_verification_record_0: legacy_web.outputs.customDomainVerificationId
    root_apex_verification_record_1: legacyRootVerificationId
    root_www_verification_record_0: legacy_web.outputs.customDomainVerificationId
  }
}

module blog_zone 'blog-zone/blog-zone.bicep' = {
  name: 'blog-zone'
  scope: resourceGroup(dnsResourceGroupName)
  params: {
    location: location
    blogDnsZoneName: blogDnsZoneName
    blog_apex_verification_record_0: legacy_web.outputs.customDomainVerificationId
    blog_www_verification_record_0: legacy_web.outputs.customDomainVerificationId
  }
}