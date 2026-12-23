#pragma warning disable CS8600, CS8603, CS8618, CS8625 // also compiled into the Console tests, which check for null
using System;
using System.IO;
using System.Runtime.InteropServices;
using Xunit;

namespace RemoteHub.Tests
{
    /// <summary>
    /// A symbolic link to a file with content. Creating one needs admin rights or Windows developer mode; without them the link that
    /// an Office installation brings along is used (only read).
    /// </summary>
    internal sealed class FileLink : IDisposable
    {
        private const string OfficeLink = @"C:\Program Files\Microsoft Office\root\Office16\C2R64.dll";
        private const int AllowUnprivileged = 2; // SYMBOLIC_LINK_FLAG_ALLOW_UNPRIVILEGED_CREATE, for developer mode

        public string Path { get; private set; }
        private string _folder; // null: not ours

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool CreateSymbolicLink(string link, string target, int flags);

        /// <summary>Null when there is none on this PC.</summary>
        public static FileLink Get()
        {
            var folder = Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rhlink" + Guid.NewGuid().ToString("N"))).FullName;
            var target = System.IO.Path.Combine(folder, "target.bin");
            var link = System.IO.Path.Combine(folder, "link.bin");
            File.WriteAllText(target, "content of the target");
            if (CreateSymbolicLink(link, target, AllowUnprivileged)) return new FileLink { Path = link, _folder = folder };
            Directory.Delete(folder, true);
            var isLink = File.Exists(OfficeLink) && (File.GetAttributes(OfficeLink) & FileAttributes.ReparsePoint) != 0;
            return isLink ? new FileLink { Path = OfficeLink } : null;
        }

        public void Dispose() { if (_folder != null) Directory.Delete(_folder, true); }
    }

    /// <summary>Reported as skipped where no file link can be had.</summary>
    internal sealed class FileLinkFactAttribute : FactAttribute
    {
        public FileLinkFactAttribute()
        {
            using (var link = FileLink.Get())
                if (link == null) Skip = "needs a symbolic link to a file: run as administrator or with Windows developer mode on";
        }
    }
}
