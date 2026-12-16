# Dev test bed (docs/TESTING.md): builds, starts the dev server and the Console in their own windows,
# then runs tools/DevSim here (test account, 3 customers, 20 fake PCs, this PC's real Agent). Ctrl+C stops DevSim.
# The server it starts allows 1000 logins/enrollments a minute (20 fake PCs enroll at once); default is 10.
# Usage: pwsh tools/devsim.ps1 [-NoBuild] [-Reset] [-NoAgent] [-NoConsole]
param([switch]$NoBuild, [switch]$Reset, [switch]$NoAgent, [switch]$NoConsole)
$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..')
Set-Location $root

if (-not (Test-Path secrets/dev-cert.pin.txt)) { throw 'secrets/dev-cert.pin.txt 없음: README "개발 환경 실행" 1)을 먼저 하세요.' }
if (-not $NoBuild) {
    dotnet build RemoteHub.sln -v q -nologo; if ($LASTEXITCODE) { throw 'solution build failed' }
    dotnet build tools/DevSim -v q -nologo; if ($LASTEXITCODE) { throw 'DevSim build failed' }
}

$listening = Get-NetTCPConnection -LocalPort 8443 -State Listen -ErrorAction SilentlyContinue
if ($listening) { Write-Output '서버가 이미 8443에서 실행 중 - 그대로 씁니다.' }
else { Start-Process pwsh -ArgumentList '-NoExit', '-Command', "Set-Location '$root'; `$env:RemoteHub__LoginRateLimitPerMinute = '1000'; dotnet run --project src/RemoteHub.Server --no-build" }

# The login window has no server settings: give a Console that was never configured the dev server address and pin.
$consoleJson = Join-Path $env:APPDATA 'RemoteHub/console.json'
if (-not (Test-Path $consoleJson)) {
    New-Item -ItemType Directory -Force (Split-Path $consoleJson) | Out-Null
    @{ serverUrl = 'https://localhost:8443'; certPin = (Get-Content secrets/dev-cert.pin.txt -Raw).Trim() } | ConvertTo-Json | Set-Content $consoleJson
}
if (-not $NoConsole) { Start-Process (Join-Path $root 'src/RemoteHub.Console/bin/Debug/net10.0-windows/RemoteHub.Console.exe') }

$simArgs = @()
if ($Reset) { $simArgs += '--reset' }
if ($NoAgent) { $simArgs += '--no-agent' }
dotnet run --project tools/DevSim --no-build -- @simArgs
