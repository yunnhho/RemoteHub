using System;
using System.IO;
using System.Reflection;
using System.ServiceProcess;
using System.Threading;
using RemoteHub.Setup.Core;

namespace RemoteHub.Setup.Agent
{
    /// <summary>The steps behind the client setup pages. Every failure is a <see cref="SetupException"/> with a message for the installer.</summary>
    internal sealed class AgentInstaller
    {
        private const string DotNetFile = "ndp48-x86-x64-allos-enu.exe";
        private const int PollMilliseconds = 1000;
        /// <summary>The Agent retries a failed enrollment after at most 72 s (60 s backoff + 20 % jitter).</summary>
        private static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(90);

        private readonly string _folder;
        private readonly SetupLog _log;

        public AgentInstaller(string folder, SetupLog log)
        {
            _folder = folder;
            _log = log;
        }

        private static string DataDir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RemoteHub"); } }
        private static string AgentJson { get { return Path.Combine(DataDir, "agent.json"); } }
        private static string StatusPath { get { return Path.Combine(DataDir, "status.json"); } }
        private string PayloadFolder { get { return Path.Combine(_folder, Payload.FolderName); } }

        public static bool IsInstalled { get { return PcFacts.ServiceExists(EnvironmentCheck.AgentService); } }
        public static bool IsEnrolled { get { return File.Exists(Path.Combine(DataDir, "device.dat")); } }

        public static string CurrentState()
        {
            using (var s = new ServiceController(EnvironmentCheck.AgentService))
                if (s.Status != ServiceControllerStatus.Running) return AgentStatusReader.ServiceStopped;
            return AgentStatusReader.TryRead(StatusPath, DateTime.MinValue);
        }

        public SetupConfig LoadConfig() { return SetupConfig.Load(Path.Combine(_folder, SetupConfig.FileName)); }

        public void VerifyPayload()
        {
            var error = Payload.Verify(PayloadFolder, Payload.ReadManifest(Assembly.GetExecutingAssembly()));
            if (error == null) return;
            _log.Write("payload check failed: " + error);
            throw new SetupException(error);
        }

        /// <summary>True when Windows must restart before continuing.</summary>
        public bool InstallDotNet(bool sha2UpdatesMissing)
        {
            var logFile = Path.Combine(Path.GetDirectoryName(_log.FilePath), "dotnet48.htm");
            var installer = Path.Combine(PayloadFolder, DotNetFile);
            if (!File.Exists(installer)) // built with -WithoutPrereqs
                throw new SetupException("이 설치 폴더에는 .NET Framework 4.8이 들어 있지 않습니다. 본사에 전체 설치 폴더를 요청하세요.");
            var code = ProcessRunner.Run(installer, "/q /norestart /log \"" + logFile + "\"", null).ExitCode;
            _log.Write(".NET Framework 4.8 exit code " + code);
            var kind = ExitCodes.Classify(code);
            if (kind == ExitKind.Failed)
                throw new SetupException(ExitCodes.Describe(".NET Framework 4.8", code)
                    + (sha2UpdatesMissing ? "\nWindows 7 보안 업데이트 KB4490628과 KB4474419를 설치한 뒤 다시 실행하세요." : ""));
            return kind == ExitKind.RebootRequired;
        }

        /// <summary>Installs the MSI, or only replaces the code when the Agent is already installed. Returns the Agent's state, null on timeout.</summary>
        public string InstallAndWait(SetupConfig config, string code, Action<string> report)
        {
            var normalized = EnrollCode.Normalize(code);
            if (!EnrollCode.IsValid(normalized)) throw new SetupException("등록 코드 형식이 올바르지 않습니다.");
            var invalid = config.Validate();
            if (invalid != null) throw new SetupException(invalid);

            DateTime since;
            if (IsInstalled)
            {
                report("등록 코드를 바꾸는 중입니다...");
                WriteConfig(config, normalized);
                since = DateTime.UtcNow;
            }
            else
            {
                report("Agent를 설치하는 중입니다...");
                since = DateTime.UtcNow;
                InstallMsi(config, normalized);
            }
            report("서버 연결을 확인하는 중입니다. 최대 1분 30초 걸립니다...");
            return WaitForState(since);
        }

        /// <summary>New address or certificate from setup.json for an enrolled PC, or null; see <see cref="SetupConfig.ForInstalled"/>.</summary>
        public static SetupConfig NewServerInfo(SetupConfig config, string state) { return config.ForInstalled(state, AgentJson); }

        /// <summary>The PC stays enrolled (device.dat is not touched). Returns the Agent's state, null on timeout.</summary>
        public string ApplyServerInfo(SetupConfig change)
        {
            WriteConfig(change, "");
            _log.Write("server info applied: " + change.ServerUrl);
            return WaitForState(DateTime.UtcNow, AgentStatusReader.CertMismatch); // may come from an attempt with the old pin
        }

        private void InstallMsi(SetupConfig config, string code)
        {
            var msi = Path.Combine(PayloadFolder, IntPtr.Size == 8 ? "RemoteHubAgent-x64.msi" : "RemoteHubAgent-x86.msi");
            var logFile = Path.Combine(Path.GetDirectoryName(_log.FilePath), "agent-msi.log");
            // All values were validated: no quotes or spaces. The MSI keeps the code and pin out of its log (Hidden properties).
            var arguments = "/i \"" + msi + "\" /qn /norestart /l*v \"" + logFile + "\" SERVER_URL=" + config.ServerUrl
                + " CERT_PIN=" + config.CertPin + " ENROLL_CODE=" + code + (config.Proxy.Length == 0 ? "" : " PROXY=" + config.Proxy);
            var exit = ProcessRunner.Run(Path.Combine(Environment.SystemDirectory, "msiexec.exe"), arguments, null).ExitCode;
            _log.Write("agent msi exit code " + exit);
            if (ExitCodes.Classify(exit) == ExitKind.Failed) throw new SetupException(ExitCodes.Describe("RemoteHub Agent", exit));
        }

        private void WriteConfig(SetupConfig config, string code)
        {
            var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"RemoteHub Agent\RemoteHub.Agent.Service.exe");
            var r = ProcessRunner.Run(exe, config.WriteConfigArguments(code), null);
            _log.Write("write-config exit code " + r.ExitCode);
            if (r.ExitCode != 0) throw new SetupException("등록 정보를 저장하지 못했습니다. " + r.Output.Trim());
        }

        /// <summary>Refused credentials too: an attempt that began before the new code was written still reports them; the next one uses the code.</summary>
        private static bool MayStillRecover(string state)
        {
            return state == AgentStatusReader.Unreachable || state == "error" || state == AgentStatusReader.Revoked || state == AgentStatusReader.HardwareConflict;
        }

        private string WaitForState(DateTime since, string alsoMayRecover = null)
        {
            string last = null;
            var deadline = DateTime.UtcNow + StatusTimeout;
            while (DateTime.UtcNow < deadline)
            {
                last = AgentStatusReader.TryRead(StatusPath, since) ?? last;
                if (last != null && !MayStillRecover(last) && last != alsoMayRecover) break;
                Thread.Sleep(PollMilliseconds);
            }
            // "connected" is written once; if that happened just before `since`, the file still holds it.
            if (last == null && IsEnrolled) last = CurrentState();
            _log.Write("agent state: " + (last ?? "none"));
            return last;
        }
    }
}
