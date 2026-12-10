# Creates a self-signed TLS certificate for development and prints its SHA-256 pin.
# Usage: pwsh tools/dev-cert.ps1 -Password <pfx password> [-DnsNames localhost,myhost]
param(
    [Parameter(Mandatory)][string]$Password,
    [string[]]$DnsNames = @('localhost', $env:COMPUTERNAME),
    [string]$OutFile = (Join-Path $PSScriptRoot '..\secrets\dev-cert.pfx')
)
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force (Split-Path $OutFile) | Out-Null

$cert = New-SelfSignedCertificate -DnsName $DnsNames -CertStoreLocation Cert:\CurrentUser\My `
    -KeyAlgorithm RSA -KeyLength 2048 -NotAfter (Get-Date).AddYears(3) -FriendlyName 'RemoteHub Dev'
try {
    Export-PfxCertificate -Cert $cert -FilePath $OutFile -Password (ConvertTo-SecureString $Password -AsPlainText -Force) | Out-Null
    $pin = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($cert.RawData))
    Write-Output "PFX : $((Resolve-Path $OutFile).Path)"
    Write-Output "PIN : $pin"
}
finally {
    Remove-Item "Cert:\CurrentUser\My\$($cert.Thumbprint)"
}
