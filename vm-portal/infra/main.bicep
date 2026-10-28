targetScope = 'resourceGroup'

param location string = 'eastus'
param vmName string = 'frame-vm-portal'
param vmSize string = 'Standard_B2ms'
param adminUsername string = 'azureuser'
param sshPublicKey string
@description('Deployment operator IPv4 address in CIDR form. Never use 0.0.0.0/0.')
param sshSourceCidr string
param vaultName string = 'azkv63py4jpyygbgg'
param secretName string = 'foundryconfig'
param dnsLabel string = 'framevm${uniqueString(resourceGroup().id)}'

var tags = { application: 'frame-vm-portal', hosting: 'native-vm' }

resource network 'Microsoft.Network/virtualNetworks@2025-01-01' = {
  name: '${vmName}-vnet'
  location: location
  tags: tags
  properties: {
    addressSpace: { addressPrefixes: ['10.55.0.0/24'] }
    subnets: [{ name: 'portal', properties: { addressPrefix: '10.55.0.0/24', defaultOutboundAccess: false } }]
  }
}
resource security 'Microsoft.Network/networkSecurityGroups@2025-01-01' = {
  name: '${vmName}-nsg'
  location: location
  tags: tags
  properties: {
    securityRules: [
      { name: 'https', properties: { priority: 100, direction: 'Inbound', access: 'Allow', protocol: 'Tcp', sourceAddressPrefix: 'Internet', sourcePortRange: '*', destinationAddressPrefix: '*', destinationPortRange: '443' } }
      { name: 'http-acme', properties: { priority: 110, direction: 'Inbound', access: 'Allow', protocol: 'Tcp', sourceAddressPrefix: 'Internet', sourcePortRange: '*', destinationAddressPrefix: '*', destinationPortRange: '80' } }
      { name: 'operator-ssh', properties: { priority: 120, direction: 'Inbound', access: 'Allow', protocol: 'Tcp', sourceAddressPrefix: sshSourceCidr, sourcePortRange: '*', destinationAddressPrefix: '*', destinationPortRange: '22' } }
    ]
  }
}
resource publicIp 'Microsoft.Network/publicIPAddresses@2025-01-01' = {
  name: '${vmName}-ip'
  location: location
  tags: tags
  sku: { name: 'Standard' }
  properties: { publicIPAllocationMethod: 'Static', dnsSettings: { domainNameLabel: dnsLabel } }
}
resource nic 'Microsoft.Network/networkInterfaces@2025-01-01' = {
  name: '${vmName}-nic'
  location: location
  tags: tags
  properties: {
    networkSecurityGroup: { id: security.id }
    ipConfigurations: [{ name: 'primary', properties: { privateIPAllocationMethod: 'Dynamic', subnet: { id: network.properties.subnets[0].id }, publicIPAddress: { id: publicIp.id } } }]
  }
}
resource vm 'Microsoft.Compute/virtualMachines@2025-04-01' = {
  name: vmName
  location: location
  tags: tags
  identity: { type: 'SystemAssigned' }
  properties: {
    hardwareProfile: { vmSize: vmSize }
    storageProfile: {
      imageReference: { publisher: 'Canonical', offer: 'ubuntu-24_04-lts', sku: 'server', version: 'latest' }
      osDisk: { name: '${vmName}-os', createOption: 'FromImage', diskSizeGB: 64, managedDisk: { storageAccountType: 'StandardSSD_LRS' }, deleteOption: 'Delete' }
      dataDisks: [{ name: '${vmName}-data', lun: 0, createOption: 'Empty', diskSizeGB: 128, managedDisk: { storageAccountType: 'StandardSSD_LRS' }, deleteOption: 'Detach' }]
    }
    osProfile: {
      computerName: vmName
      adminUsername: adminUsername
      linuxConfiguration: {
        disablePasswordAuthentication: true
        provisionVMAgent: true
        ssh: { publicKeys: [{ path: '/home/${adminUsername}/.ssh/authorized_keys', keyData: sshPublicKey }] }
        patchSettings: { patchMode: 'AutomaticByPlatform', assessmentMode: 'AutomaticByPlatform' }
      }
    }
    securityProfile: { securityType: 'TrustedLaunch', uefiSettings: { secureBootEnabled: true, vTpmEnabled: true } }
    networkProfile: { networkInterfaces: [{ id: nic.id, properties: { primary: true, deleteOption: 'Delete' } }] }
    diagnosticsProfile: { bootDiagnostics: { enabled: true } }
  }
}
resource vault 'Microsoft.KeyVault/vaults@2026-03-01-preview' existing = { name: vaultName }
resource secret 'Microsoft.KeyVault/vaults/secrets@2026-03-01-preview' existing = { parent: vault, name: secretName }
resource secretReader 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(vm.id, secret.id, 'secret-reader')
  scope: secret
  properties: {
    principalId: vm.identity.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '4633458b-17de-408a-b874-0445c86b69e6')
  }
}

output hostname string = publicIp.properties.dnsSettings.fqdn
output ipAddress string = publicIp.properties.ipAddress
output identityPrincipalId string = vm.identity.principalId
output url string = 'https://${publicIp.properties.dnsSettings.fqdn}'