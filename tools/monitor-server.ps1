# Watches the RemoteHub server from ANOTHER PC: a Windows notification and an event log entry when it does not answer, or when its
# database or its daily backup fails. Watching needs a signed-in user; nothing is watched while this PC is off or asleep.
# Install (as administrator, signed in as the user who should see the notifications; address and certificate come from the Console's console.json):
#   powershell -ExecutionPolicy Bypass -File monitor-server.ps1 -Install
# Remove: ... -Uninstall     One check without installing: ... -Once
param(
    [string]$ServerUrl,
    [string]$CertPin,
    [switch]$Install,
    [switch]$Uninstall,
    [switch]$Once
)
$ErrorActionPreference = 'Stop'
$taskName = 'RemoteHub Server Monitor'
$source = 'RemoteHubMonitor'
$installDir = Join-Path $env:ProgramFiles 'RemoteHub Monitor'
$checkEvery = 60            # seconds
$startupCheck = 5           # seconds
$failuresBeforeAlert = 3    # a restart of the server is no alarm
$repeatAlert = [TimeSpan]::FromHours(1)
$eventProblem, $eventRecovered = 1, 2

function Stop-Monitor {
    Stop-ScheduledTask $taskName -ErrorAction SilentlyContinue
    # Stopping the task ends conhost, but not the PowerShell inside it.
    Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" |
        Where-Object { $_.ProcessId -ne $PID -and $_.CommandLine -like "*-File `"$installDir\monitor-server.ps1`"*" } |
        ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
}

if ($Uninstall) {
    Stop-Monitor
    Unregister-ScheduledTask $taskName -Confirm:$false
    Remove-Item -LiteralPath (Join-Path $installDir 'monitor-server.ps1')
    Write-Host '감시를 제거했습니다.'
    return
}

if (-not $ServerUrl) {
    $console = Get-Content -LiteralPath (Join-Path $env:APPDATA 'RemoteHub\console.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $ServerUrl = $console.serverUrl
    $CertPin = $console.certPin
}
$ServerUrl = $ServerUrl.TrimEnd('/')
if ($ServerUrl -notmatch '^https://[A-Za-z0-9.\-]+(:\d+)?$') { throw "서버 주소가 올바르지 않습니다: $ServerUrl" }
$pins = @($CertPin.ToUpperInvariant().Replace(':', '') -split '[,;\s]+' | Where-Object { $_ })
if ($pins | Where-Object { $_ -notmatch '^[0-9A-F]{64}$' }) { throw '인증서 지문이 올바르지 않습니다.' }

if ($Install) {
    if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole('Administrators')) { throw '관리자 권한으로 실행하세요.' }
    if (-not [Diagnostics.EventLog]::SourceExists($source)) { [Diagnostics.EventLog]::CreateEventSource($source, 'Application') }
    # Program Files: only administrators can change what the task runs.
    New-Item -ItemType Directory -Force $installDir | Out-Null
    $script = Join-Path $installDir 'monitor-server.ps1'
    Copy-Item -LiteralPath $PSCommandPath -Destination $script -Force
    $user = [Security.Principal.WindowsIdentity]::GetCurrent().Name
    $arguments = "`"$(Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe')`" -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$script`" -ServerUrl $ServerUrl"
    if ($pins) { $arguments += " -CertPin $($pins -join ',')" }
    # conhost: Windows 11 would otherwise put the hidden window into a Terminal on the taskbar, where it can be closed.
    $action = New-ScheduledTaskAction -Execute (Join-Path $env:SystemRoot 'System32\conhost.exe') -Argument $arguments
    # At sign-in, and every 10 minutes in case it stopped; a running one is left alone (IgnoreNew).
    $triggers = (New-ScheduledTaskTrigger -AtLogOn -User $user), (New-ScheduledTaskTrigger -Once -At (Get-Date) -RepetitionInterval (New-TimeSpan -Minutes 10))
    $options = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -ExecutionTimeLimit ([TimeSpan]::Zero) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
    Stop-Monitor
    Register-ScheduledTask $taskName -Action $action -Trigger $triggers -Settings $options -Principal (New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive) -Force | Out-Null
    Start-ScheduledTask $taskName
    # conhost ends with exit code 0 even when what it should run does not exist, so only the state tells.
    Start-Sleep $startupCheck
    if ((Get-ScheduledTask $taskName).State -ne 'Running') {
        throw "감시 작업이 바로 끝났습니다. 서버를 감시하고 있지 않습니다. 작업 스케줄러에서 '$taskName'을 확인하세요."
    }
    Write-Host "감시를 시작했습니다: $ServerUrl ($user 로그인 중에만 동작)"
    return
}

# Compiled: a script block cannot answer the certificate check on another thread. Like Console and Agent: a pinned certificate, else normal validation.
Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
public static class RemoteHubHealth
{
    public static string Get(string url, string[] pins)
    {
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        var request = (HttpWebRequest)WebRequest.Create(url);
        request.Timeout = request.ReadWriteTimeout = 20000;
        request.KeepAlive = false;
        request.ServerCertificateValidationCallback = (s, cert, chain, errors) =>
        {
            if (pins.Length == 0) return errors == SslPolicyErrors.None;
            using (var sha = SHA256.Create())
                return cert != null && Array.IndexOf(pins, BitConverter.ToString(sha.ComputeHash(cert.GetRawCertData())).Replace("-", "")) >= 0;
        };
        try { using (var response = request.GetResponse()) return Read(response); }
        catch (WebException ex)
        {
            var response = ex.Response as HttpWebResponse;
            if (response == null || response.StatusCode != HttpStatusCode.ServiceUnavailable) throw;
            using (response) return Read(response);
        }
    }
    private static string Read(WebResponse response) { using (var r = new StreamReader(response.GetResponseStream())) return r.ReadToEnd(); }
}
'@

# '' = all is well.
function Get-Problem {
    try {
        $state = [RemoteHubHealth]::Get("$ServerUrl/health", [string[]]$pins) | ConvertFrom-Json
        $failed = @()
        if ($state.database -ne 'ok') { $failed += '서버가 데이터베이스를 사용하지 못합니다.' }
        if ($state.backup -eq 'failed') { $failed += '정기 백업이 되지 않았습니다. 서버의 백업 폴더와 이벤트 로그를 확인하세요.' }
        $failed -join ' '
    }
    catch { "서버가 응답하지 않습니다. ($($_.Exception.GetBaseException().Message))" }
}

function Send-Alert([string]$Title, [string]$Text, [Diagnostics.EventLogEntryType]$Type, [int]$Id) {
    try { [Diagnostics.EventLog]::WriteEntry($source, "$Title`n$ServerUrl`n$Text", $Type, $Id) } catch { Write-Warning "이벤트 로그: $($_.Exception.Message)" }
    try {
        [void][Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime]
        [void][Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom, ContentType = WindowsRuntime]
        $xml = New-Object Windows.Data.Xml.Dom.XmlDocument
        # "reminder" with a button: stays on the screen until somebody closes it.
        $xml.LoadXml("<toast scenario=`"reminder`"><visual><binding template=`"ToastGeneric`"><text>$([Security.SecurityElement]::Escape($Title))</text><text>$([Security.SecurityElement]::Escape($Text))</text></binding></visual><actions><action activationType=`"system`" arguments=`"dismiss`" content=`"닫기`"/></actions></toast>")
        $app = '{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\WindowsPowerShell\v1.0\powershell.exe'
        [Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier($app).Show((New-Object Windows.UI.Notifications.ToastNotification $xml))
    }
    catch { Write-Warning "알림: $($_.Exception.Message)" }
}

if ($Once) {
    $problem = Get-Problem
    if ($problem) { Send-Alert 'RemoteHub 서버 이상' $problem Error $eventProblem; Write-Host $problem; exit 1 }
    Write-Host '정상'
    exit 0
}

$failures, $alerted, $alertedAt = 0, $null, [DateTime]::MinValue
while ($true) {
    $problem = Get-Problem
    if (-not $problem) {
        if ($alerted) { Send-Alert 'RemoteHub 서버 정상' '문제가 해결되었습니다.' Information $eventRecovered }
        $failures, $alerted = 0, $null
    }
    else {
        $failures++
        # The start of the text: details in brackets may differ from check to check.
        $kind = $problem.Split('(')[0]
        if ($failures -ge $failuresBeforeAlert -and ($kind -ne $alerted -or (Get-Date) - $alertedAt -ge $repeatAlert)) {
            Send-Alert 'RemoteHub 서버 이상' $problem Error $eventProblem
            $alerted, $alertedAt = $kind, (Get-Date)
        }
    }
    Start-Sleep $checkEvery
}
