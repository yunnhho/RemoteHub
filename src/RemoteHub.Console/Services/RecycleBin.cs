using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace RemoteHub.Console.Services;

/// <summary>Deletes local files like Explorer: to the recycle bin, with Windows' own progress and error dialogs.</summary>
internal static class RecycleBin
{
    private const uint Delete = 3;
    // AllowUndo = recycle bin. NoConfirmation: the caller has asked. WantNukeWarning: Windows still asks before deleting
    // for good what the bin cannot take (network drive, USB stick, too large).
    private const ushort AllowUndo = 0x40, NoConfirmation = 0x10, WantNukeWarning = 0x4000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FileOperation
    {
        public IntPtr Window;
        public uint Function;
        public string From;
        public string? To;
        public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)] public bool Aborted;
        public IntPtr NameMappings;
        public string? ProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref FileOperation operation);

    /// <param name="paths">full paths</param>
    /// <exception cref="IOException">Windows could not delete them (not thrown when the user cancels)</exception>
    public static void Send(IReadOnlyList<string> paths)
    {
        var window = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive);
        var op = new FileOperation
        {
            Window = window == null ? IntPtr.Zero : new WindowInteropHelper(window).Handle,
            Function = Delete, From = string.Join('\0', paths) + '\0', // the marshaller adds the second terminator
            Flags = AllowUndo | NoConfirmation | WantNukeWarning,
        };
        const int cancelledByUser = 1223, cancelled = 0x75;
        var error = SHFileOperationW(ref op);
        if (error != 0 && !op.Aborted && error != cancelledByUser && error != cancelled)
            throw new IOException("삭제하지 못했습니다. (오류 0x" + error.ToString("X") + ")");
    }
}
