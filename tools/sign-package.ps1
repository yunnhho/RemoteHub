# Signs an Agent MSI for auto-update (AG-06): RSA PKCS#1 v1.5 over SHA-256 of the file bytes.
# Prints the values to upload with POST /api/admin/releases (sha256 is informational; the server computes it too).
# Usage: pwsh tools/sign-package.ps1 -Package path\to\RemoteHub.Agent.msi [-KeyFile secrets\update-signing-key.xml]
# The key file holds the private key (RSA XML). The matching public key is Updater.PublicKeyXml in RemoteHub.Agent.Service.
param(
    [Parameter(Mandatory)][string]$Package,
    [string]$KeyFile
)
$ErrorActionPreference = 'Stop'
if (-not $KeyFile) { $KeyFile = Join-Path (Split-Path -Parent $MyInvocation.MyCommand.Path) '..\secrets\update-signing-key.xml' }
$bytes = [IO.File]::ReadAllBytes((Resolve-Path $Package).Path)
$rsa = [Security.Cryptography.RSA]::Create()
try {
    $rsa.FromXmlString([IO.File]::ReadAllText((Resolve-Path $KeyFile).Path))
    $sig = $rsa.SignData($bytes, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
}
finally { $rsa.Dispose() }
$sha = [Security.Cryptography.SHA256]::Create()
try { $hash = -join ($sha.ComputeHash($bytes) | ForEach-Object { $_.ToString('x2') }) } finally { $sha.Dispose() }
Write-Output "SHA256    : $hash"
Write-Output "SIGNATURE : $([Convert]::ToBase64String($sig))"
