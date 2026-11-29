@description('The location for the resource(s) to be deployed.')
param location string = resourceGroup().location

param zoneName string

param recordName string

param token string

resource zone 'Microsoft.Network/dnsZones@2018-05-01' existing = {
  name: zoneName
}

resource challenge 'Microsoft.Network/dnsZones/TXT@2018-05-01' = if ((token != '')) {
  name: recordName
  properties: {
    TXTRecords: [
      {
        value: [
          token
        ]
      }
    ]
    TTL: 300
  }
  parent: zone
}