using System;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;

namespace RemoteHub.Setup.Core
{
    /// <summary>%ProgramFiles%\RemoteHub Setup: logs and the copy that continues after a reboot. SYSTEM and Administrators only.</summary>
    public static class SetupFolder
    {
        private const string RunOnceKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce";
        private const string RunOnceName = "RemoteHubSetup";

        public static string Root { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RemoteHub Setup"); } }
        private static string Resume { get { return Path.Combine(Root, "resume"); } }

        public static SetupLog OpenLog(string name)
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
                security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            Directory.CreateDirectory(Root);
            Directory.SetAccessControl(Root, security);
            return new SetupLog(Path.Combine(Path.Combine(Root, "logs"), name + ".log"));
        }

        /// <summary>
        /// Copies the setup to the local disk (a USB stick may be gone after the reboot) and registers it to start at the
        /// next logon. Best effort (a standard user logging on first may dismiss it): the page also says to start the setup again.
        /// </summary>
        public static void ContinueAfterReboot(string sourceFolder, string exeName)
        {
            if (!IsResumeCopy(sourceFolder))
            {
                if (Directory.Exists(Resume)) Directory.Delete(Resume, true);
                Folders.Copy(sourceFolder, Resume);
            }
            using (var key = Registry.LocalMachine.CreateSubKey(RunOnceKey))
                key.SetValue(RunOnceName, "\"" + Path.Combine(Resume, exeName) + "\"");
        }

        /// <summary>Deletes the resume copy once this process has exited (a running exe cannot delete itself).</summary>
        public static void RemoveResumeCopyOnExit(string sourceFolder)
        {
            if (!IsResumeCopy(sourceFolder)) return;
            var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            Process.Start(new ProcessStartInfo(cmd, "/c ping -n 4 127.0.0.1 >nul & rmdir /s /q \"" + Resume + "\"")
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory,
            });
        }

        private static bool IsResumeCopy(string folder)
        {
            return string.Equals(Path.GetFullPath(folder).TrimEnd('\\'), Resume, StringComparison.OrdinalIgnoreCase);
        }
    }
}
