using System;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.ServiceProcess;

namespace RemoteHub.Agent.Service
{
    /// <summary>Ctrl+Alt+Del, reboot, logoff and service DACL hardening. Thin Win32 wrappers, not unit-testable.</summary>
    [ExcludeFromCodeCoverage]
    public static class SystemControl
    {
        /// <summary>
        /// SYSTEM: full control. Administrators / interactive / service users: query, start, interrogate, read only
        /// (no stop, pause, change-config, write-DAC). AG-07: only SYSTEM (e.g. msiexec upgrade/uninstall) can stop the service.
        /// </summary>
        public const string ServiceSddl =
            "D:(A;;CCLCSWRPWPDTLOCRSDRCWDWO;;;SY)(A;;CCLCSWRPLOCRRC;;;BA)(A;;CCLCSWLOCRRC;;;IU)(A;;CCLCSWLOCRRC;;;SU)";

        /// <summary>Requires HKLM\...\Policies\System SoftwareSASGeneration=1 (set by the MSI).</summary>
        public static void SendSas()
        {
            NativeMethods.SendSAS(false);
        }

        public static void Reboot()
        {
            EnablePrivilege("SeShutdownPrivilege");
            if (!NativeMethods.InitiateSystemShutdownEx(null, "RemoteHub: 원격 재부팅", 0, true, true,
                    NativeMethods.SHTDN_REASON_MAJOR_OTHER | NativeMethods.SHTDN_REASON_MINOR_OTHER | NativeMethods.SHTDN_REASON_FLAG_PLANNED))
                throw new Win32Exception();
        }

        /// <summary>False when there is no console session to log off.</summary>
        public static bool LogoffConsole()
        {
            var id = Sessions.ActiveConsoleSessionId();
            if (id == null) return false;
            if (!NativeMethods.WTSLogoffSession(NativeMethods.WTS_CURRENT_SERVER_HANDLE, id.Value, false)) throw new Win32Exception();
            return true;
        }

        public static void HardenServiceDacl(string serviceName)
        {
            IntPtr sd;
            uint size;
            if (!NativeMethods.ConvertStringSecurityDescriptorToSecurityDescriptor(ServiceSddl, 1, out sd, out size)) throw new Win32Exception();
            try
            {
                using (var sc = new ServiceController(serviceName))
                {
                    if (!NativeMethods.SetServiceObjectSecurity(sc.ServiceHandle, NativeMethods.DACL_SECURITY_INFORMATION, sd)) throw new Win32Exception();
                }
            }
            finally { NativeMethods.LocalFree(sd); }
        }

        internal static void EnablePrivilege(string name)
        {
            IntPtr token;
            if (!NativeMethods.OpenProcessToken(NativeMethods.GetCurrentProcess(), NativeMethods.TOKEN_ADJUST_PRIVILEGES | NativeMethods.TOKEN_QUERY, out token))
                throw new Win32Exception();
            try
            {
                var tp = new NativeMethods.TOKEN_PRIVILEGES { PrivilegeCount = 1, Attributes = NativeMethods.SE_PRIVILEGE_ENABLED };
                if (!NativeMethods.LookupPrivilegeValue(null, name, out tp.Luid)) throw new Win32Exception();
                if (!NativeMethods.AdjustTokenPrivileges(token, false, ref tp, Marshal.SizeOf(tp), IntPtr.Zero, IntPtr.Zero)) throw new Win32Exception();
            }
            finally { NativeMethods.CloseHandle(token); }
        }
    }
}
