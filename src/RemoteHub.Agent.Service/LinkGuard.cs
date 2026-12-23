using System;
using System.ComponentModel;
using System.IO;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace RemoteHub.Agent.Service
{
    /// <summary>The path leads through a junction or symlink, or the file is a hard link. The message (Korean, shown to the user) says what to do.</summary>
    public sealed class LinkedPathException : IOException
    {
        public LinkedPathException(string path, string realDir)
            : base("링크된 폴더입니다. " + (realDir == null ? "링크가 없는 경로에서 작업하세요: " + path : "실제 위치 " + realDir + "에서 작업하세요.")) { }

        public LinkedPathException(string hardLink)
            : base("다른 파일과 연결된 하드 링크라 쓰지 않았습니다. 이 파일을 지운 뒤 다시 전송하세요: " + hardLink) { }
    }

    /// <summary>
    /// The service writes and deletes as SYSTEM in folders that ordinary users control: a folder swapped for a junction would redirect it
    /// (to C:\Windows, say). So the real path of what was opened must be the path that was asked for.
    /// <see cref="Open"/> and <see cref="DeleteFile"/> check the very handle they use. <see cref="CheckFolder"/> only looks: a short gap
    /// remains between it and the create, move, replace or folder delete that follows.
    /// </summary>
    internal static class LinkGuard
    {
        private const string Prefix = @"\\?\";
        private const string NetworkDevice = @"\Device\Mup\";

        /// <summary>Checks the folder <paramref name="path"/> is in or, when that is missing, its nearest existing parent.</summary>
        /// <exception cref="LinkedPathException">it is reached through a link</exception>
        public static void CheckFolder(string path)
        {
            for (var dir = Path.GetDirectoryName(path); dir != null; dir = Path.GetDirectoryName(dir))
            {
                int error;
                using (var h = Handle(dir, 0, FileMode.Open, FileShare.ReadWrite | FileShare.Delete, false, out error))
                {
                    if (!h.IsInvalid)
                    {
                        Verify(h, dir);
                        return;
                    }
                }
                if (error != NativeMethods.ERROR_FILE_NOT_FOUND && error != NativeMethods.ERROR_PATH_NOT_FOUND) throw Failure(error, dir);
                if (IsLink(dir)) throw new LinkedPathException(path, null); // its target is missing
            }
        }

        /// <summary>Opens for writing without truncating (that would come before the check). Creates only in a checked folder.</summary>
        /// <exception cref="LinkedPathException">the file is reached through a link, or has another name (writing would change that file too)</exception>
        public static FileStream Open(string path, FileMode mode)
        {
            CheckFolder(path);
            int error;
            var h = Handle(path, NativeMethods.GENERIC_WRITE | NativeMethods.FILE_READ_ATTRIBUTES, mode, FileShare.None, false, out error);
            try
            {
                if (h.IsInvalid) throw Failure(error, path);
                Verify(h, path);
                RefuseHardLink(h, path);
                return new FileStream(h, FileAccess.Write);
            }
            catch
            {
                h.Dispose();
                throw;
            }
        }

        /// <summary>
        /// For a part about to replace its target, which gives the part's file the access rights of the target. Not for the target itself, nor for
        /// deleting: those act on the name, and the file keeps its content under its other names.
        /// </summary>
        /// <exception cref="LinkedPathException">the file has another name</exception>
        public static void CheckNoHardLink(string path)
        {
            int error;
            using (var h = Handle(path, NativeMethods.FILE_READ_ATTRIBUTES, FileMode.Open, FileShare.ReadWrite | FileShare.Delete, false, out error))
            {
                if (h.IsInvalid) throw Failure(error, path);
                RefuseHardLink(h, path);
            }
        }

        /// <summary>A volume that cannot tell has no hard links, or is a file server that writes with its own rights.</summary>
        private static void RefuseHardLink(SafeFileHandle h, string path)
        {
            NativeMethods.BY_HANDLE_FILE_INFORMATION info;
            if (NativeMethods.GetFileInformationByHandle(h, out info) && info.NumberOfLinks > 1) throw new LinkedPathException(path);
        }

        /// <summary>
        /// Deletes the file (a link itself, never its target). False when there is no such file, or it was written after
        /// <paramref name="writtenBefore"/> (UTC): then <paramref name="tooNew"/> is true.
        /// </summary>
        /// <exception cref="LinkedPathException">the file is reached through a link; nothing was deleted</exception>
        public static bool DeleteFile(string path, DateTime writtenBefore, out bool tooNew)
        {
            tooNew = false;
            int error;
            using (var h = Handle(path, NativeMethods.DELETE | NativeMethods.FILE_READ_ATTRIBUTES, FileMode.Open,
                FileShare.ReadWrite | FileShare.Delete, true, out error))
            {
                if (error == NativeMethods.ERROR_FILE_NOT_FOUND) return false;
                if (h.IsInvalid) throw Failure(error, path);
                Verify(h, path);
                long created, accessed, written;
                if (!NativeMethods.GetFileTime(h, out created, out accessed, out written)) throw Failure(path);
                tooNew = DateTime.FromFileTimeUtc(written) > writtenBefore;
                if (tooNew) return false;
                var delete = true;
                if (!NativeMethods.SetFileInformationByHandle(h, NativeMethods.FileDispositionInfo, ref delete, 1)) throw Failure(path);
                return true;
            }
        }

        public static void DeleteFile(string path)
        {
            bool tooNew;
            DeleteFile(path, DateTime.MaxValue, out tooNew);
        }

        private static bool IsLink(string path)
        {
            try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
            catch (Exception ex) when (ex is FileNotFoundException || ex is DirectoryNotFoundException) { return false; }
        }

        /// <summary>
        /// Compares device names (\Device\HarddiskVolume3\...) below the opened drive root, so SUBST and mapped drives work, and names as they
        /// were opened, so 8.3 names stay as given while links are still resolved.
        /// </summary>
        private static void Verify(SafeFileHandle h, string path)
        {
            var root = Path.GetPathRoot(path);
            int error;
            string rootName;
            using (var r = Handle(root, 0, FileMode.Open, FileShare.ReadWrite | FileShare.Delete, false, out error))
                rootName = r.IsInvalid ? null : FinalName(r, NativeMethods.VOLUME_NAME_NT, out error);
            // The whole volume cannot answer (some redirectors and RAM disks): nothing a user of this PC can bring about, so go on as before.
            if (rootName == null && error != NativeMethods.ERROR_ACCESS_DENIED) return;
            var name = FinalName(h, NativeMethods.VOLUME_NAME_NT, out error);
            // Within a network drive the file server resolves links with its own rights; DFS may answer with another server's name.
            if (IsNetwork(rootName) && (name == null || IsNetwork(name))) return;
            if (rootName == null || name == null) throw Failure(error, path);
            var expected = rootName.TrimEnd('\\') + "\\" + path.Substring(root.Length).Trim('\\');
            if (string.Equals(name.TrimEnd('\\'), expected.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return;
            var real = FinalName(h, 0, out error);
            if (real != null)
            {
                real = real.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + real.Substring(8) : real.Substring(Prefix.Length);
                if (!Directory.Exists(path)) real = Path.GetDirectoryName(real);
            }
            throw new LinkedPathException(path, real);
        }

        private static bool IsNetwork(string name) { return name != null && name.StartsWith(NetworkDevice, StringComparison.OrdinalIgnoreCase); }

        private static string FinalName(SafeFileHandle h, uint volumeName, out int error)
        {
            var buf = new StringBuilder(short.MaxValue + 1);
            var n = NativeMethods.GetFinalPathNameByHandle(h, buf, (uint)buf.Capacity, volumeName | NativeMethods.FILE_NAME_OPENED);
            error = n == 0 ? System.Runtime.InteropServices.Marshal.GetLastWin32Error() : 0;
            return n == 0 || n > buf.Capacity ? null : buf.ToString();
        }

        private static SafeFileHandle Handle(string path, uint access, FileMode mode, FileShare share, bool linkItself, out int error)
        {
            var full = path.StartsWith(@"\\", StringComparison.Ordinal) ? Prefix + @"UNC\" + path.Substring(2) : Prefix + path;
            var h = NativeMethods.CreateFile(full, access, (uint)share, IntPtr.Zero, (uint)mode,
                NativeMethods.FILE_FLAG_BACKUP_SEMANTICS | (linkItself ? NativeMethods.FILE_FLAG_OPEN_REPARSE_POINT : 0), IntPtr.Zero);
            error = h.IsInvalid ? System.Runtime.InteropServices.Marshal.GetLastWin32Error() : 0;
            return h;
        }

        private static Exception Failure(string path) { return Failure(System.Runtime.InteropServices.Marshal.GetLastWin32Error(), path); }

        /// <summary>The same exceptions File.* throws, so <see cref="FileSessionHandler.ToError"/> gives the same codes.</summary>
        private static Exception Failure(int error, string path)
        {
            var message = new Win32Exception(error).Message + ": " + path;
            switch (error)
            {
                case NativeMethods.ERROR_FILE_NOT_FOUND: return new FileNotFoundException(message, path);
                case NativeMethods.ERROR_PATH_NOT_FOUND: return new DirectoryNotFoundException(message);
                case NativeMethods.ERROR_ACCESS_DENIED: return new UnauthorizedAccessException(message);
                default: return new IOException(message, unchecked((int)0x80070000) | error);
            }
        }
    }
}
