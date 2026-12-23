# Restores a RemoteHub server from a daily backup folder (RemoteHub.bak, appsettings.json, hub.pfx), on this or on a new PC.
# New PC: run RemoteHubServerSetup.exe first (same version as the lost server or newer), give the PC the old server's address, then as administrator:
#   powershell -ExecutionPolicy Bypass -File restore-server.ps1 -Backup D:\RH_Backup\20261222-020000
# Going back to an older server version (README, 업데이트 되돌리기): add -NoStart, then run the old RemoteHubServerSetup.exe. The installed
# newer version must not start in between: it would update the database again.
# What is on this PC now is saved first. -Force goes on when that is impossible because the present database is damaged.
#Requires -RunAsAdministrator
param(
    [Parameter(Mandatory)][string]$Backup,
    [switch]$Force,
    [switch]$NoStart
)
$ErrorActionPreference = 'Stop'
$service = 'RemoteHubServer'
$dataDir = Join-Path $env:ProgramData 'RemoteHub Server'
$settingsFile = Join-Path $dataDir 'appsettings.json'
$startTimeout = [TimeSpan]::FromMinutes(3)

$bak, $newSettings, $newPfx = 'RemoteHub.bak', 'appsettings.json', 'hub.pfx' | ForEach-Object { Join-Path $Backup $_ }
foreach ($file in $bak, $newSettings, $newPfx) { if (-not (Test-Path -LiteralPath $file)) { throw "백업 폴더에 파일이 없습니다: $file" } }
if (-not (Get-Service $service -ErrorAction SilentlyContinue) -or -not (Test-Path -LiteralPath $settingsFile)) {
    throw '이 PC에 RemoteHub 서버가 없습니다. RemoteHubServerSetup.exe로 먼저 설치하세요.'
}
$settings = Get-Content -LiteralPath $newSettings -Raw -Encoding UTF8 | ConvertFrom-Json
$connection = New-Object System.Data.SqlClient.SqlConnectionStringBuilder $settings.ConnectionStrings.Db
$database = $connection.InitialCatalog
$connection.PSBase.InitialCatalog = 'master'
$connection.PSBase.Pooling = $false

function Invoke-Sql([string]$Query, [hashtable]$Values = @{}) {
    $sql = New-Object System.Data.SqlClient.SqlConnection $connection.PSBase.ConnectionString
    try {
        $sql.Open()
        $command = $sql.CreateCommand()
        $command.CommandText = $Query
        $command.CommandTimeout = 1800
        foreach ($key in $Values.Keys) { [void]$command.Parameters.AddWithValue($key, $Values[$key]) }
        $table = New-Object System.Data.DataTable
        $table.Load($command.ExecuteReader())
        , $table
    }
    finally { $sql.Dispose() }
}

$paths = (Invoke-Sql "SELECT CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS nvarchar(260)) AS Data, CAST(SERVERPROPERTY('InstanceDefaultLogPath') AS nvarchar(260)) AS Log, CAST(SERVERPROPERTY('InstanceDefaultBackupPath') AS nvarchar(260)) AS Backups").Rows[0]
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
# SQL Server can read its own backup folder, but not every folder or USB disk.
$copy = Join-Path $paths.Backups "RemoteHub-restore-$stamp.bak"
Write-Host '1/5 백업 파일 확인'
Copy-Item -LiteralPath $bak -Destination $copy
try {
    [void](Invoke-Sql 'RESTORE VERIFYONLY FROM DISK = @f WITH CHECKSUM' @{ '@f' = $copy })
    $files = (Invoke-Sql 'RESTORE FILELISTONLY FROM DISK = @f' @{ '@f' = $copy }).Rows

    Write-Host '2/5 서버 중지'
    # Disabled: Windows restarts a server that crashed after a minute, which would be in the middle of the restore.
    $restored = $false
    try {
        Set-Service $service -StartupType Disabled
        Stop-Service $service
        Write-Host '3/5 지금 상태 보관'
        $before = Join-Path $dataDir "before-restore-$stamp"
        New-Item -ItemType Directory $before | Out-Null
        Get-ChildItem -LiteralPath $dataDir -File | Copy-Item -Destination $before
        $oldDatabase = Join-Path $paths.Backups "RemoteHub-before-restore-$stamp.bak"
        try {
            if ((Invoke-Sql 'SELECT DB_ID(@db) AS Id' @{ '@db' = $database }).Rows[0].Id -isnot [DBNull]) {
                [void](Invoke-Sql 'BACKUP DATABASE @db TO DISK = @f WITH INIT, CHECKSUM' @{ '@db' = $database; '@f' = $oldDatabase })
                Write-Host "    설정: $before`n    DB: $oldDatabase"
            }
        }
        catch {
            if (-not $Force) { throw "지금 DB를 보관하지 못해 복구를 멈췄습니다. DB가 손상됐고 버려도 된다면 -Force를 붙여 다시 실행하세요. ($($_.Exception.Message))" }
            Write-Warning "지금 DB를 보관하지 못했습니다: $($_.Exception.Message)"
        }

        Write-Host '4/5 DB, 설정, 인증서 복구'
        $values = @{ '@db' = $database; '@f' = $copy }
        $moves = for ($i = 0; $i -lt $files.Count; $i++) {
            $isLog = $files[$i].Type -eq 'L'
            $values["@n$i"] = $files[$i].LogicalName
            $values["@p$i"] = Join-Path $(if ($isLog) { $paths.Log } else { $paths.Data }) ($database + $(if ($isLog) { "_log$i.ldf" } else { "_$i.mdf" }))
            "MOVE @n$i TO @p$i"
        }
        # Other programs still connected (SQL Server Management Studio, ...) would block the restore. A damaged database may refuse
        # SINGLE_USER, but nobody can be connected to it either. The restored database has the access mode of the backup.
        $restore = @"
DECLARE @sql nvarchar(max) = N'ALTER DATABASE ' + QUOTENAME(@db) + N' SET ', @m nvarchar(max);
BEGIN TRY
    SET @m = @sql + N'SINGLE_USER WITH ROLLBACK IMMEDIATE';
    IF DB_ID(@db) IS NOT NULL EXEC (@m);
END TRY
BEGIN CATCH END CATCH;
BEGIN TRY
    RESTORE DATABASE @db FROM DISK = @f WITH REPLACE, CHECKSUM, $($moves -join ', ');
END TRY
BEGIN CATCH
    SET @m = @sql + N'MULTI_USER';
    BEGIN TRY IF DB_ID(@db) IS NOT NULL EXEC (@m); END TRY BEGIN CATCH END CATCH;
    THROW;
END CATCH
"@
        [void](Invoke-Sql $restore $values)
        # Copied over the existing files, so their access rights stay.
        Copy-Item -LiteralPath $newPfx -Destination $settings.Kestrel.Certificates.Default.Path -Force
        Copy-Item -LiteralPath $newSettings -Destination $settingsFile -Force
        $connection.PSBase.InitialCatalog = $database
        [void](Invoke-Sql 'EXEC dbo.usp_GrantServiceAccount @a' @{ '@a' = "NT SERVICE\$service" })
        $restored = $true
    }
    finally {
        if (-not ($NoStart -and $restored)) {
            Set-Service $service -StartupType Automatic
            Start-Service $service
        }
    }
}
finally { Remove-Item -LiteralPath $copy }

$devices = (Invoke-Sql 'SELECT COUNT(*) AS N FROM dbo.Devices').Rows[0].N
Write-Host "    복구한 DB에 등록된 장비: ${devices}대"
if ($devices -eq 0) { Write-Warning '등록된 장비가 없습니다. 새로 설치한 서버의 빈 백업을 고른 것이 아닌지 확인하세요.' }
if ($NoStart) {
    Write-Host '복구했습니다. 서버는 꺼 둔 상태입니다. 이제 이전 버전의 RemoteHubServerSetup.exe를 실행하세요.'
    return
}

Write-Host '5/5 서버 확인'
# Only for this request to localhost: the certificate is self-signed.
Add-Type 'public static class LocalTls { public static void Trust() { System.Net.ServicePointManager.ServerCertificateValidationCallback = (a, b, c, d) => true; } }'
[LocalTls]::Trust()
[Net.ServicePointManager]::SecurityProtocol = 'Tls12'
$until = (Get-Date) + $startTimeout
do {
    Start-Sleep 2
    $health = try { (Invoke-WebRequest https://localhost/health -UseBasicParsing -TimeoutSec 10).Content } catch { "$($_.ErrorDetails.Message)" }
} until ($health.StartsWith('{') -or (Get-Date) -gt $until)
if (-not $health.StartsWith('{')) { throw '서버가 응답하지 않습니다. 이벤트 뷰어의 응용 프로그램 로그(RemoteHubServer)를 확인하세요.' }
$state = $health | ConvertFrom-Json
if ($state.database -ne 'ok') { throw "서버가 DB를 사용하지 못합니다: $health" }
Write-Host "복구했습니다. Agent와 Console은 자동으로 다시 연결됩니다. (DB: $($state.database), 정기 백업: $($state.backup))"
if ($state.backup -eq 'failed') { Write-Warning "정기 백업이 아직 없습니다. 서버가 곧 백업을 시도합니다. 백업 폴더($($settings.Backup.Folder))가 이 PC에 있는지 확인하세요." }
