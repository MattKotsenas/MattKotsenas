@description('The location for the resource(s) to be deployed.')
param location string = resourceGroup().location

resource site 'Microsoft.Web/staticSites@2025-03-01' existing = {
  name: 'blog-4d762af4a80641ef91e3588f5ab5fed4'
}