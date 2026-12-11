# Signs an Agent MSI for auto-update (AG-06): RSA PKCS#1 v1.5 SHA-256 over UTF-8 "<version>|<sha256 hex lower-case>"
# (RemoteHub.Protocol.ReleaseSignature). The version is read from the MSI's ProductVersion, so the signature binds the
# package to the version it really installs: the server refuses an upload whose version label differs.
# Prints the values to upload with POST /api/admin/releases (Console 관리 > 업데이트: version, signature, package).
# Usage: pwsh tools/sign-package.ps1 -Package path\to\RemoteHub.Agent.msi [-KeyFile secrets\update-signing-key.xml]
# The key file holds the private key (RSA XML). The matching public key is ReleaseSignature.PublicKeyXml.
param(
    [Parameter(Mandatory)][string]$Package,
    [string]$KeyFile
)
$ErrorActionPreference = 'Stop'
if (-not $KeyFile) { $KeyFile = Join-Path (Split-Path -Parent $MyInvocation.MyCommand.Path) '..\secrets\update-signing-key.xml' }
$path = (Resolve-Path $Package).Path

function Get-MsiProductVersion([string]$msi) {
    $installer = New-Object -ComObject WindowsInstaller.Installer
    $db = $installer.GetType().InvokeMember('OpenDatabase', 'InvokeMethod', $null, $installer, @($msi, 0))
    $view = $db.GetType().InvokeMember('OpenView', 'InvokeMethod', $null, $db, @("SELECT Value FROM Property WHERE Property='ProductVersion'"))
    $view.GetType().InvokeMember('Execute', 'InvokeMethod', $null, $view, $null) | Out-Null
    $record = $view.GetType().InvokeMember('Fetch', 'InvokeMethod', $null, $view, $null)
    if ($null -eq $record) { throw "ProductVersion not found in $msi" }
    $value = $record.GetType().InvokeMember('StringData', 'GetProperty', $null, $record, 1)
    $view.GetType().InvokeMember('Close', 'InvokeMethod', $null, $view, $null) | Out-Null
    return $value
}

$version = Get-MsiProductVersion $path
$hash = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
$payload = [Text.Encoding]::UTF8.GetBytes("$version|$hash")
$rsa = [Security.Cryptography.RSA]::Create()
try {
    $rsa.FromXmlString([IO.File]::ReadAllText((Resolve-Path $KeyFile).Path))
    $sig = $rsa.SignData($payload, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
}
finally { $rsa.Dispose() }
Write-Output "VERSION   : $version"
Write-Output "SHA256    : $hash"
Write-Output "SIGNATURE : $([Convert]::ToBase64String($sig))"
