# Signs an Agent MSI for auto-update (AG-06): RSA PKCS#1 v1.5 SHA-256 over UTF-8 "<version>|<sha256 hex lower-case>"
# (RemoteHub.Protocol.ReleaseSignature). The version is read from the MSI's ProductVersion, so the signature binds the
# package to the version it really installs: the server refuses an upload whose version label differs.
# Refuses an MSI whose service exe has another version: the Agent would report that one and every PC would count as failed.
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

function Get-MsiValue([string]$msi, [string]$query) {
    $installer = New-Object -ComObject WindowsInstaller.Installer
    $db = $installer.GetType().InvokeMember('OpenDatabase', 'InvokeMethod', $null, $installer, @($msi, 0))
    $view = $db.GetType().InvokeMember('OpenView', 'InvokeMethod', $null, $db, @($query))
    $view.GetType().InvokeMember('Execute', 'InvokeMethod', $null, $view, $null) | Out-Null
    $record = $view.GetType().InvokeMember('Fetch', 'InvokeMethod', $null, $view, $null)
    if ($null -eq $record) { throw "$msi has no result for: $query" }
    $value = $record.GetType().InvokeMember('StringData', 'GetProperty', $null, $record, 1)
    $view.GetType().InvokeMember('Close', 'InvokeMethod', $null, $view, $null) | Out-Null
    return $value
}

$version = Get-MsiValue $path "SELECT Value FROM Property WHERE Property='ProductVersion'"
$exeVersion = Get-MsiValue $path "SELECT Version FROM File WHERE File='ServiceExe'"
if (([version]$exeVersion).ToString(3) -ne ([version]$version).ToString(3)) {
    throw "Not signed: the MSI is version $version but the Agent inside is $exeVersion. Build it again with -p:Version=$version."
}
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
