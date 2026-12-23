using System;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;

namespace RemoteHub.Agent.Service
{
    /// <summary>
    /// Makes %ProgramData%\RemoteHub safe even if a non-admin pre-created it (Users may create folders in ProgramData and then own them):
    /// reparse points are removed, the dir and everything below get the current account as owner (SYSTEM for the service and the MSI CA),
    /// the dir gets a protected DACL (SYSTEM + Administrators full) and every child is reset to inherit only from it.
    /// Run by the service at startup and by the MSI (<c>--secure-data-dir</c>, deferred as SYSTEM).
    /// </summary>
    public static class DataDir
    {
        private static readonly SecurityIdentifier SystemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        private static readonly SecurityIdentifier AdminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

        /// <summary>SYSTEM, Administrators and the current account (= SYSTEM in production; lets non-elevated tests run the same code).</summary>
        internal static SecurityIdentifier[] Trusted()
        {
            return new[] { SystemSid, AdminsSid, WindowsIdentity.GetCurrent().User }.Distinct().ToArray();
        }

        /// <summary>True when <paramref name="dir"/> exists, is not a reparse point, is owned by a trusted SID and has a protected DACL granting only trusted SIDs.</summary>
        public static bool EnsureSecure(string dir, out string error) { return EnsureSecure(dir, null, out error); }

        /// <summary>
        /// Fresh install only (<c>--secure-new-data-dir</c>). A dir somebody else owns, or a file they put into one that was never locked,
        /// may still be open in their process with the right to change its DACL, and a handle outlives any lock put on afterwards: such a
        /// dir is moved aside and a new one is created locked. One left by an uninstall is locked and stays.
        /// Fails when it cannot be moved; it must not be locked first, or the next attempt would take it for ours.
        /// Not for updates and service starts: there a foreign owner means an administrator took ownership, and device.dat must survive.
        /// </summary>
        public static bool EnsureSecureNew(string dir, out string error) { return EnsureSecure(dir, new[] { SystemSid, AdminsSid }, out error); }

        /// <param name="owners">move the dir aside unless one of these owns it and it does not inherit rights; null = keep it</param>
        internal static bool EnsureSecure(string dir, SecurityIdentifier[] owners, out string error)
        {
            error = null;
            try
            {
                // Not held (non-SYSTEM) is reported as success by AdjustTokenPrivileges: fine as long as we can already write the owner.
                SystemControl.EnablePrivilege("SeTakeOwnershipPrivilege");
                RemoveIfReparsePoint(new DirectoryInfo(dir));
                if (owners != null && Directory.Exists(dir) && !IsProtectedAndOwnedBy(dir, owners))
                    Directory.Move(dir, dir + ".untrusted-" + Guid.NewGuid().ToString("N"));
                var isNew = !Directory.Exists(dir);
                Directory.CreateDirectory(dir, LockedSecurity());
                if (owners != null && isNew && !IsLocked(dir)) throw new IOException("somebody else created it first");
                var owner = WindowsIdentity.GetCurrent().User;
                // Owner first (WRITE_OWNER via SeTakeOwnership), then DACL (owner has WRITE_DAC): one combined call fails when the DACL denies us.
                SetOwner(dir, owner, true);
                Directory.SetAccessControl(dir, LockedSecurity());
                // Parent is locked now, so nobody untrusted can add children while we fix the existing ones.
                ResetChildren(new DirectoryInfo(dir), owner);
                if (IsLocked(dir)) return true;
                error = "data dir ACL verification failed: " + dir;
            }
            catch (Exception ex) // any failure → not secure (fail closed); the caller logs the reason
            {
                error = "cannot secure data dir " + dir + ": " + ex.GetType().Name + ": " + ex.Message;
            }
            return false;
        }

        /// <summary>Protected DACL: full control for <see cref="Trusted"/> only, inherited by everything below.</summary>
        internal static DirectorySecurity LockedSecurity()
        {
            var sec = new DirectorySecurity();
            sec.SetAccessRuleProtection(true, false);
            foreach (var sid in Trusted())
                sec.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            return sec;
        }

        public static bool IsLocked(string dir)
        {
            var info = new DirectoryInfo(dir);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            var sec = Directory.GetAccessControl(dir);
            var trusted = Trusted();
            if (!trusted.Contains(sec.GetOwner(typeof(SecurityIdentifier)))) return false;
            if (!sec.AreAccessRulesProtected) return false;
            return sec.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
                .All(r => r.AccessControlType == AccessControlType.Deny || trusted.Contains(r.IdentityReference));
        }

        /// <summary>Not <see cref="IsLocked"/>: an administrator who opens the dir in Explorer adds an entry for himself.</summary>
        private static bool IsProtectedAndOwnedBy(string dir, SecurityIdentifier[] owners)
        {
            try
            {
                var sec = Directory.GetAccessControl(dir, AccessControlSections.Owner | AccessControlSections.Access);
                return sec.AreAccessRulesProtected && owners.Contains(sec.GetOwner(typeof(SecurityIdentifier)));
            }
            catch (UnauthorizedAccessException) { return false; } // ours never denies SYSTEM
        }

        private static void ResetChildren(DirectoryInfo dir, SecurityIdentifier owner)
        {
            foreach (var child in dir.EnumerateFileSystemInfos())
            {
                if (RemoveIfReparsePoint(child)) continue;
                bool isDir = child is DirectoryInfo;
                SetOwner(child.FullName, owner, isDir);
                if (isDir)
                {
                    var sec = new DirectorySecurity();
                    sec.SetAccessRuleProtection(false, false); // no explicit ACEs, inherit from the locked parent
                    Directory.SetAccessControl(child.FullName, sec);
                    ResetChildren((DirectoryInfo)child, owner);
                }
                else
                {
                    var sec = new FileSecurity();
                    sec.SetAccessRuleProtection(false, false);
                    File.SetAccessControl(child.FullName, sec);
                }
            }
        }

        private static void SetOwner(string path, SecurityIdentifier owner, bool isDir)
        {
            if (isDir)
            {
                var sec = new DirectorySecurity();
                sec.SetOwner(owner);
                Directory.SetAccessControl(path, sec);
            }
            else
            {
                var sec = new FileSecurity();
                sec.SetOwner(owner);
                File.SetAccessControl(path, sec);
            }
        }

        /// <summary>Deletes a junction/symlink itself (never its target). True when something was removed.</summary>
        private static bool RemoveIfReparsePoint(FileSystemInfo info)
        {
            info.Refresh();
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) == 0) return false;
            if (info is DirectoryInfo) Directory.Delete(info.FullName, false); // RemoveDirectory on a junction removes only the link
            else File.Delete(info.FullName);
            return true;
        }
    }
}
