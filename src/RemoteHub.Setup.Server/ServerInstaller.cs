using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using RemoteHub.Setup.Core;

namespace RemoteHub.Setup.Server
{
    internal sealed class ServerInput
    {
        public ServerInput(string host, string adminLogin, string adminPassword, string ipRanges)
        {
            Host = host;
            AdminLogin = adminLogin;
            AdminPassword = adminPassword;
            IpRanges = ipRanges;
        }

        public string Host { get; private set; }
        public string AdminLogin { get; private set; }
        public string AdminPassword { get; private set; }
        /// <summary>Normalized by <see cref="RemoteHub.Setup.Core.IpRanges"/>.</summary>
        public string IpRanges { get; private set; }
    }

    internal sealed class ServerResult
    {
        public ServerResult(string certPin, bool adminCreated, string warning) { CertPin = certPin; AdminCreated = adminCreated; Warning = warning; }
        public string CertPin { get; private set; }
        public bool AdminCreated { get; private set; }
        /// <summary>Installed, but something needs attention. "" = nothing.</summary>
        public string Warning { get; private set; }
    }

    /// <summary>Installs or updates the server. Safe to run again after a failure. Failures are <see cref="SetupException"/>s.</summary>
    internal sealed class ServerInstaller
    {
        private const string Service = EnvironmentCheck.ServerService;
        private const string ServiceAccount = @"NT SERVICE\" + Service;
        private const string EventSource = "RemoteHub.Server"; // = the server's application name
        private const string FirewallRule = "RemoteHub Server 443";
        private const string ExeName = "RemoteHub.Server.exe";
        private static readonly TimeSpan ServiceTimeout = TimeSpan.FromSeconds(60);
        private const int RetryMilliseconds = 1000, MoveAttempts = 15, ConnectTimeoutMs = 2000;

        private readonly string _payload;
        private readonly SetupLog _log;
        /// <summary>Folder of the backup made by the last --setup; "" = none.</summary>
        private string _backup = "";

        public ServerInstaller(string folder, SetupLog log)
        {
            _payload = Path.Combine(folder, Payload.FolderName);
            _log = log;
        }

        private static string InstallDir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RemoteHub Server"); } }
        private static string ConfigPath { get { return Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RemoteHub Server"), "appsettings.json"); } }

        /// <summary>The settings file is written last by --setup, so it marks a finished database and certificate.</summary>
        public static bool IsConfigured { get { return File.Exists(ConfigPath); } }

        public void VerifyPayload()
        {
            var error = Payload.Verify(_payload, Payload.ReadManifest(Assembly.GetExecutingAssembly()));
            if (error != null) throw new SetupException(error);
        }

        public ServerResult Install(ServerInput input, bool installSql, Action<string> report)
        {
            if (installSql)
            {
                report("SQL Server Express를 설치하는 중입니다. 10분 이상 걸릴 수 있습니다...");
                InstallSqlServer();
            }
            VerifyPayload(); // again: the SQL Server step may have taken long
            // Before the settings file exists: from then on a retry takes the update path, which leaves the firewall alone.
            report("방화벽을 설정하는 중입니다...");
            AllowFirewall(input.IpRanges);
            report("서버 파일을 복사하는 중입니다...");
            StageFiles();
            report("Windows 서비스를 준비하는 중입니다...");
            CreateService();
            StopService();
            report("데이터베이스와 인증서를 준비하는 중입니다...");
            var result = RunServerSetup(new Dictionary<string, object>
            {
                { "serverHost", input.Host }, { "adminLogin", input.AdminLogin }, { "adminPassword", input.AdminPassword },
                { "serviceAccount", ServiceAccount }, { "update", false },
            });
            SwapFiles();
            report("서버를 시작하는 중입니다...");
            StartService();
            DeleteOldFiles();
            return result;
        }

        /// <summary>
        /// Copy next to the running version → stop → back up and migrate → swap folders → start. Until the new version answers, a failure
        /// leaves the previous files: they are started again and refuse a database that was already migrated (Bootstrap.UnknownMigrationAsync).
        /// While rolling back, the previous files are the newer version: starting it migrates the restored database again (README step 4).
        /// </summary>
        public ServerResult Update(Action<string> report)
        {
            report("새 서버 파일을 복사하는 중입니다...");
            StageFiles();
            report("서버를 멈추는 중입니다...");
            CreateService(); // repairs a deleted service
            ServerResult result;
            try
            {
                StopService(); // may still stop after its time ran out
                report("데이터베이스를 백업하고 업데이트하는 중입니다...");
                result = RunServerSetup(new Dictionary<string, object> { { "serviceAccount", ServiceAccount }, { "update", true } });
                report("서버 파일을 바꾸는 중입니다...");
                SwapFiles();
            }
            catch (Exception ex)
            {
                _log.Write("update failed: " + ex);
                report("업데이트하지 못해 설치되어 있던 버전을 시작하는 중입니다...");
                throw new SetupException(ex.Message + "\n\n" + (TryStartPreviousVersion()
                    ? "설치되어 있던 버전의 서버를 다시 시작했습니다."
                    : "설치되어 있던 버전의 서버도 시작되지 않아 서버가 꺼져 있을 수 있습니다. 데이터베이스가 이미 새 버전으로 바뀌었으면 설치되어 있던 버전은 시작하지 않습니다. 이 프로그램을 다시 실행해 업데이트를 마치거나, README의 \"업데이트 되돌리기\"를 따르세요." + BackupNote));
            }
            report("서버를 시작하는 중입니다...");
            try { StartService(); }
            catch (SetupException ex)
            {
                throw new SetupException("새 버전을 설치했지만 시작을 확인하지 못했습니다. " + ex.Message
                    + "\n\n계속 시작되지 않으면 README의 \"업데이트 되돌리기\"를 따르세요." + BackupNote);
            }
            DeleteOldFiles();
            return result;
        }

        private string BackupNote { get { return _backup.Length == 0 ? "" : "\n업데이트 전 백업: " + _backup; } }

        private void InstallSqlServer()
        {
            var installer = Directory.GetFiles(_payload, "SQLEXPR*.exe");
            if (installer.Length == 0) throw new SetupException("SQL Server Express 설치 파일이 없습니다. 폴더 전체를 다시 복사하세요.");
            // S-1-5-32-544 = Administrators: the account name differs between Windows languages.
            var admins = new System.Security.Principal.SecurityIdentifier("S-1-5-32-544").Translate(typeof(System.Security.Principal.NTAccount)).Value;
            var exit = ProcessRunner.Run(installer[0], "/Q /IACCEPTSQLSERVERLICENSETERMS /ACTION=Install /FEATURES=SQLEngine /INSTANCENAME=SQLEXPRESS"
                + " /UPDATEENABLED=False /TCPENABLED=0 /SQLSYSADMINACCOUNTS=\"" + admins + "\"", null).ExitCode;
            _log.Write("SQL Server Express exit code " + exit);
            if (ExitCodes.Classify(exit) == ExitKind.Failed) throw new SetupException(ExitCodes.Describe("SQL Server Express", exit));
            if (!PcFacts.ServiceExists(EnvironmentCheck.SqlService))
                throw new SetupException("SQL Server Express 설치를 마치려면 PC를 다시 시작한 뒤 이 프로그램을 다시 실행하세요.");
        }

        private void CreateService()
        {
            if (!PcFacts.ServiceExists(Service))
                Sc("create " + Service + " binPath= \"\\\"" + Path.Combine(InstallDir, ExeName) + "\\\"\" obj= \"" + ServiceAccount
                    + "\" start= auto depend= \"" + EnvironmentCheck.SqlService + "\" DisplayName= \"RemoteHub Server\"");
            Sc("config " + Service + " start= auto"); // restore-server.ps1 -NoStart leaves it disabled
            Sc("failure " + Service + " reset= 86400 actions= restart/60000/restart/60000/restart/60000");
            Sc("failureflag " + Service + " 1"); // also when it stops with an error code
            // The service account may not create an event source itself.
            if (!EventLog.SourceExists(EventSource)) EventLog.CreateEventSource(EventSource, "Application");
        }

        private void Sc(string arguments) { RunTool("sc.exe", arguments, "Windows 서비스를 설정하지 못했습니다."); }

        private void RunTool(string exe, string arguments, string failure)
        {
            var r = ProcessRunner.Run(Path.Combine(Environment.SystemDirectory, exe), arguments, null);
            _log.Write(exe + " " + arguments + " → " + r.ExitCode);
            if (r.ExitCode != 0) throw new SetupException(failure + " (" + exe + " 오류 코드 " + r.ExitCode + ")");
        }

        private static void StopService()
        {
            using (var s = new ServiceController(Service))
            {
                try
                {
                    if (s.Status == ServiceControllerStatus.StartPending) s.WaitForStatus(ServiceControllerStatus.Running, ServiceTimeout);
                    if (s.Status != ServiceControllerStatus.Stopped && s.Status != ServiceControllerStatus.StopPending) s.Stop();
                    s.WaitForStatus(ServiceControllerStatus.Stopped, ServiceTimeout);
                }
                catch (InvalidOperationException ex) { throw new SetupException("실행 중인 서버를 멈추지 못했습니다. (" + ex.Message + ")"); }
                catch (System.ServiceProcess.TimeoutException) { throw new SetupException("실행 중인 서버가 1분 안에 멈추지 않았습니다. 잠시 뒤 다시 시도하세요."); }
            }
        }

        private void StartService()
        {
            using (var s = new ServiceController(Service))
            {
                try
                {
                    if (s.Status == ServiceControllerStatus.StopPending) s.WaitForStatus(ServiceControllerStatus.Stopped, ServiceTimeout);
                    if (s.Status == ServiceControllerStatus.Stopped) s.Start(); // else it never stopped
                    s.WaitForStatus(ServiceControllerStatus.Running, ServiceTimeout);
                }
                catch (InvalidOperationException ex) { throw new SetupException("서버를 시작하지 못했습니다. (" + ex.Message + ")"); }
                catch (System.ServiceProcess.TimeoutException) { throw new SetupException("서버가 1분 안에 시작되지 않았습니다. 이벤트 뷰어의 응용 프로그램 로그를 확인하세요."); }
            }
            var local = new SetupConfig("https://127.0.0.1", new string('0', 64), "");
            var deadline = DateTime.UtcNow + ServiceTimeout;
            while (Reachability.Check(local, ConnectTimeoutMs) != null)
            {
                if (DateTime.UtcNow > deadline) throw new SetupException("서버가 443 포트에서 응답하지 않습니다. 이벤트 뷰어의 응용 프로그램 로그를 확인하세요.");
                Thread.Sleep(RetryMilliseconds);
            }
        }

        private bool TryStartPreviousVersion()
        {
            if (!File.Exists(Path.Combine(InstallDir, ExeName))) return false;
            try
            {
                StartService();
                return true;
            }
            catch (SetupException ex)
            {
                _log.Write("previous version did not start: " + ex.Message);
                return false;
            }
        }

        /// <summary>The password goes through stdin and is never logged.</summary>
        private ServerResult RunServerSetup(Dictionary<string, object> request)
        {
            var exe = Path.Combine(Path.Combine(_payload, "Server"), ExeName);
            var r = ProcessRunner.Run(exe, "--setup", SetupJson.Serialize(request));
            string json = null;
            foreach (var line in r.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)) if (line.StartsWith("{", StringComparison.Ordinal)) json = line;
            _log.Write("server --setup exit code " + r.ExitCode + (json == null ? " " + r.Output : ""));
            if (json == null) throw new SetupException("서버 설정 프로그램이 실행되지 않았습니다. (오류 코드 " + r.ExitCode + ")");
            var d = SetupJson.Parse(json);
            _backup = SetupJson.GetString(d, "backup");
            if (_backup.Length > 0) _log.Write("backup before update: " + _backup);
            if (SetupJson.GetString(d, "ok") != "True") throw new SetupException(SetupJson.GetString(d, "error"));
            return new ServerResult(SetupJson.GetString(d, "certPin"), SetupJson.GetString(d, "adminCreated") == "True", SetupJson.GetString(d, "warning"));
        }

        private static string NewDir { get { return InstallDir + ".new"; } }
        private static string OldDir { get { return InstallDir + ".old"; } }

        /// <summary>Everything that needs time or disk space, before the server is stopped or the database changed.</summary>
        private void StageFiles()
        {
            MoveFiles("서버 파일을 복사하지 못했습니다.", () =>
            {
                if (Directory.Exists(NewDir)) Directory.Delete(NewDir, true);
                if (Directory.Exists(OldDir) && !Directory.Exists(InstallDir)) MoveWithRetry(OldDir, InstallDir); // an earlier swap was cut off
                if (Directory.Exists(OldDir)) Directory.Delete(OldDir, true);
                Folders.Copy(Path.Combine(_payload, "Server"), NewDir);
            });
        }

        /// <summary>Only renames. A failure puts the old version back.</summary>
        private void SwapFiles()
        {
            MoveFiles("서버 파일을 바꾸지 못했습니다.", () =>
            {
                if (Directory.Exists(InstallDir)) MoveWithRetry(InstallDir, OldDir);
                try { MoveWithRetry(NewDir, InstallDir); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    if (Directory.Exists(OldDir)) MoveWithRetry(OldDir, InstallDir);
                    throw;
                }
            });
        }

        private void MoveFiles(string failure, Action work)
        {
            try { work(); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                _log.Write(failure + " " + ex);
                throw new SetupException(failure + " (" + ex.Message + ")");
            }
        }

        /// <summary>Called once the new version answers.</summary>
        private void DeleteOldFiles()
        {
            try { if (Directory.Exists(OldDir)) Directory.Delete(OldDir, true); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { _log.Write("old files kept: " + ex.Message); }
        }

        /// <summary>A stopped service or a virus scanner may hold files for a moment.</summary>
        private static void MoveWithRetry(string from, string to)
        {
            for (int i = 1; ; i++)
            {
                try { Directory.Move(from, to); return; }
                catch (Exception ex) when (i < MoveAttempts && (ex is IOException || ex is UnauthorizedAccessException)) { Thread.Sleep(RetryMilliseconds); }
            }
        }

        private void AllowFirewall(string ranges)
        {
            var netsh = Path.Combine(Environment.SystemDirectory, "netsh.exe");
            ProcessRunner.Run(netsh, "advfirewall firewall delete rule name=\"" + FirewallRule + "\"", null); // fails when there is none
            RunTool("netsh.exe", "advfirewall firewall add rule name=\"" + FirewallRule + "\" dir=in action=allow protocol=TCP localport=443 remoteip=" + ranges,
                "방화벽 규칙을 추가하지 못했습니다.");
        }

        /// <summary>setup.json for the client setup folder, console.json for %APPDATA%\RemoteHub on administrator PCs.</summary>
        public static void SaveDeploymentFiles(string folder, string host, string certPin)
        {
            Directory.CreateDirectory(folder);
            var config = new SetupConfig("https://" + host + ":443", certPin, "");
            config.Save(Path.Combine(folder, SetupConfig.FileName));
            File.WriteAllText(Path.Combine(folder, "console.json"),
                SetupJson.Serialize(new Dictionary<string, object> { { "serverUrl", config.ServerUrl }, { "certPin", config.CertPin } }), new UTF8Encoding(false));
        }
    }
}
