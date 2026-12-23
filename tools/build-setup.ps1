# Builds the server and client setup folders.
# Usage: pwsh tools/build-setup.ps1 -Prereqs D:\prereqs [-Version 1.0.9] [-Out dist]
#        pwsh tools/build-setup.ps1 -WithoutPrereqs      (small build: PCs that already have .NET 4.8 / SQL Server Express)
# -Version is the version of everything built, Agent MSI included (default: Directory.Build.props).
# -Prereqs holds the offline installers downloaded from Microsoft (not in git):
#   ndp48-x86-x64-allos-enu.exe   .NET Framework 4.8 offline installer
#   SQLEXPR*.exe                  SQL Server Express offline package (x64), not the small SSEI downloader
# Result: <Out>\Server\RemoteHubServerSetup.exe and <Out>\Agent\RemoteHubAgentSetup.exe, each with its payload folder.
# Ship the whole folder. The Agent folder also needs setup.json, saved by the server setup.
[CmdletBinding(DefaultParameterSetName = 'Full')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Full')][string]$Prereqs,
    [Parameter(Mandatory, ParameterSetName = 'Small')][switch]$WithoutPrereqs,
    [ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [string]$Out = (Join-Path $PSScriptRoot '..\dist')
)
$ErrorActionPreference = 'Stop'
$src = Resolve-Path (Join-Path $PSScriptRoot '..\src')
$Out = [IO.Path]::GetFullPath($Out, (Get-Location).Path)
$serverOut = Join-Path $Out 'Server'
$agentOut = Join-Path $Out 'Agent'
$versionArgs = @(if ($Version) { "-p:Version=$Version" })

function Invoke-Dotnet {
    & dotnet @args @versionArgs
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($args[0]) failed ($LASTEXITCODE)" }
}

function Copy-MicrosoftInstaller([string]$Pattern, [string]$Target) {
    $files = @(Get-ChildItem -LiteralPath $Prereqs -Filter $Pattern -File)
    if ($files.Count -ne 1) { throw "$Prereqs must contain exactly one $Pattern (found $($files.Count))" }
    $signature = Get-AuthenticodeSignature -LiteralPath $files[0].FullName
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation(,|$)') {
        throw "$($files[0].Name) has no valid Microsoft signature ($($signature.Status))"
    }
    Copy-Item -LiteralPath $files[0].FullName -Destination $Target
}

# SHA-256 of every payload file, embedded in the setup exe, which refuses missing or changed files.
function Publish-Setup([string]$Project, [string]$Folder) {
    $payload = Join-Path $Folder 'payload'
    $manifest = Join-Path $Out "$Project.sha256"
    Get-ChildItem -LiteralPath $payload -Recurse -File | ForEach-Object {
        '{0} {1}' -f (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash, [IO.Path]::GetRelativePath($payload, $_.FullName)
    } | Set-Content -LiteralPath $manifest -Encoding utf8NoBOM
    Invoke-Dotnet publish "$src\$Project" -c Release -o $Folder "-p:PayloadManifest=$manifest" "-p:DebugType=none"
    Remove-Item -LiteralPath $manifest
}

foreach ($dir in $serverOut, $agentOut) {
    if (Test-Path -LiteralPath $dir) { throw "$dir already exists. Delete it or choose another -Out." }
    New-Item -ItemType Directory -Force (Join-Path $dir 'payload') | Out-Null
}

Invoke-Dotnet publish "$src\RemoteHub.Server" -c Release -r win-x64 --self-contained -o "$serverOut\payload\Server"
Remove-Item "$serverOut\payload\Server\appsettings.Development.json"
foreach ($platform in 'x64', 'x86') {
    Invoke-Dotnet build "$src\RemoteHub.Agent.Setup" -c Release "-p:Platform=$platform"
    Copy-Item "$src\RemoteHub.Agent.Setup\bin\$platform\Release\RemoteHubAgent-$platform.msi" "$agentOut\payload"
}
if (-not $WithoutPrereqs) {
    Copy-MicrosoftInstaller 'SQLEXPR*.exe' "$serverOut\payload"
    Copy-MicrosoftInstaller 'ndp48-x86-x64-allos-enu.exe' "$agentOut\payload"
}
Publish-Setup 'RemoteHub.Setup.Server' $serverOut
Copy-Item "$PSScriptRoot\restore-server.ps1", "$PSScriptRoot\monitor-server.ps1" $serverOut
Publish-Setup 'RemoteHub.Setup.Agent' $agentOut
Write-Output "SERVER : $serverOut"
Write-Output "AGENT  : $agentOut (add setup.json from the server setup before shipping)"
