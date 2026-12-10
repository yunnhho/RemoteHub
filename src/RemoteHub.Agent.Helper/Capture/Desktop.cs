using System;
using System.Diagnostics.CodeAnalysis;
using static RemoteHub.Agent.Helper.NativeMethods;

namespace RemoteHub.Agent.Helper
{
    /// <summary>Attaches the calling thread to the current input desktop (Default / Winlogon / UAC secure desktop).</summary>
    [ExcludeFromCodeCoverage] // pure Win32 interop; behavior depends on session/desktop state
    internal static class DesktopSync
    {
        [ThreadStatic] private static IntPtr _current;

        /// <summary>Must be called on a thread without windows or hooks. Returns false when not permitted (e.g. not SYSTEM on Winlogon).</summary>
        public static bool SwitchToInputDesktop()
        {
            var desk = OpenInputDesktop(0, false, GENERIC_ALL);
            if (desk == IntPtr.Zero) return false;
            if (!SetThreadDesktop(desk))
            {
                CloseDesktop(desk);
                return false;
            }
            if (_current != IntPtr.Zero) CloseDesktop(_current);
            _current = desk;
            return true;
        }
    }
}
