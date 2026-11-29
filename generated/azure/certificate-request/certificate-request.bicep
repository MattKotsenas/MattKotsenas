@description('The location for the resource(s) to be deployed.')
param location string = resourceGroup().location

param environmentName string

param certificateName string

param hostname string

param certificateLocation string

param createMode string

resource environment 'Microsoft.App/managedEnvironments@2025-07-01' existing = {
  name: environmentName
}

resource certificate 'Microsoft.App/managedEnvironments/managedCertificates@2025-07-01' = if ((createMode != '')) {
  name: certificateName
  location: certificateLocation
  properties: {
    subjectName: hostname
    domainControlValidation: 'TXT'
  }
  parent: environment
}