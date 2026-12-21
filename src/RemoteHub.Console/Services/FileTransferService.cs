using RemoteHub.Console.Logic;
using RemoteHub.Protocol;

namespace RemoteHub.Console.Services;

/// <summary>The server refused a FILE session because the PC is offline; a transfer waits for it to come back.</summary>
public sealed class DeviceOfflineException : FileTransferException
{
    public DeviceOfflineException(string message) : base(message) { }
}

/// <summary>
/// Owns the current <see cref="FileSession"/> and re-opens a new FILE session when it drops, re-issuing Begin so the
/// transfer resumes from the remote/local .rhpart offset. While the PC is offline, transfers wait for it (up to
/// <see cref="DefaultOfflineWait"/>); listing and single file operations fail at once, since the user is watching.
/// </summary>
public sealed class FileTransferService : IDisposable
{
    /// <summary>Covers the slowest automatic recovery: the watchdog restarts a hung agent after about 6 minutes.</summary>
    public static readonly TimeSpan DefaultOfflineWait = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan DefaultOfflinePoll = TimeSpan.FromSeconds(3);
    private readonly TimeSpan _offlineWait, _offlinePoll;
    private readonly Func<CancellationToken, Task<FileSession>> _open;
    private readonly Func<int, TimeSpan> _backoff;
    private readonly int _maxAttempts;
    private FileSession? _session;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Raised on every refused attempt while a transfer waits for an offline PC.</summary>
    public event Action? WaitingForDevice;

    public FileTransferService(Func<CancellationToken, Task<FileSession>> open, int maxAttempts = 5, Func<int, TimeSpan>? backoff = null,
        TimeSpan? offlineWait = null, TimeSpan? offlinePoll = null)
    {
        _offlineWait = offlineWait ?? DefaultOfflineWait;
        _offlinePoll = offlinePoll ?? DefaultOfflinePoll;
        _open = open;
        _maxAttempts = maxAttempts;
        _backoff = backoff ?? (a => TimeSpan.FromSeconds(Math.Min(10, a + 1)));
    }

    private async Task<FileSession> SessionAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_session == null || _session.IsClosed)
            {
                _session?.Dispose();
                _session = await _open(ct);
            }
            return _session;
        }
        finally { _gate.Release(); }
    }

    /// <summary>The wait starts over with each outage: it is measured from the first refusal.</summary>
    private async Task<FileSession> SessionWhenOnlineAsync(CancellationToken ct)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try { return await SessionAsync(ct); }
            catch (DeviceOfflineException) when (waited.Elapsed < _offlineWait)
            {
                WaitingForDevice?.Invoke();
                await Task.Delay(_offlinePoll, ct);
            }
        }
    }

    private async Task<T> WithRetryAsync<T>(Func<FileSession, Task<T>> op, CancellationToken ct, bool waitForDevice = false)
    {
        for (int attempt = 0; ; attempt++)
        {
            FileSession? session = null;
            try
            {
                session = await (waitForDevice ? SessionWhenOnlineAsync(ct) : SessionAsync(ct));
                return await op(session);
            }
            catch (OperationCanceledException) when (waitForDevice && ct.IsCancellationRequested)
            {
                // The agent may still be reading a large file for the cancelled transfer; the next request gets a fresh session.
                session?.Dispose();
                throw;
            }
            catch (Exception ex) when (IsRetryable(ex, opening: session == null) && attempt + 1 < _maxAttempts && !ct.IsCancellationRequested)
            {
                await Task.Delay(_backoff(attempt), ct);
            }
        }
    }

    /// <summary>Opening a relay retries on network IO errors; once open, only a dropped session is retried (a local disk error is not).</summary>
    private static bool IsRetryable(Exception ex, bool opening) =>
        ex is FileSessionClosedException or System.Net.Sockets.SocketException || (opening && ex is IOException);

    /// <param name="waitForDevice">True for a step of a folder transfer: wait for an offline PC instead of failing.</param>
    public Task<IReadOnlyList<FileEntry>> ListAsync(string path, bool recursive, CancellationToken ct, bool waitForDevice = false) =>
        WithRetryAsync(s => s.ListAsync(path, recursive, ct), ct, waitForDevice);

    /// <inheritdoc cref="ListAsync"/>
    public Task OpAsync(FileOpKind kind, string path, string newPath, bool recursive, CancellationToken ct, bool waitForDevice = false) =>
        WithRetryAsync(async s => { await s.OpAsync(kind, path, newPath, recursive, ct); return 0; }, ct, waitForDevice);

    /// <param name="onExists">Asked with the destination path when that file exists: true = overwrite, false = skip. Null = overwrite.
    /// Asked at most once per file; an OperationCanceledException thrown by it ends the transfer.</param>
    /// <returns>Number of skipped files.</returns>
    public Task<int> UploadAsync(string local, string remote, Func<string, bool>? onExists, IProgress<TransferProgress>? p, CancellationToken ct)
    {
        // Once accepted, a retry overwrites without asking: the file there may be this very upload, finished just before the drop.
        var overwrite = onExists == null;
        return WithRetryAsync(async s =>
        {
            var sent = await s.UploadAsync(local, remote, overwrite, p, ct,
                () => overwrite = onExists!(remote), () => overwrite = true);
            return sent ? 0 : 1;
        }, ct, waitForDevice: true);
    }

    /// <inheritdoc cref="UploadAsync"/>
    public async Task<int> DownloadAsync(string remote, string local, Func<string, bool>? onExists, IProgress<TransferProgress>? p, CancellationToken ct)
    {
        if (onExists != null && File.Exists(local) && !onExists(local)) return 1;
        return await WithRetryAsync(async s => { await s.DownloadAsync(remote, local, p, ct); return 0; }, ct, waitForDevice: true);
    }

    /// <summary>One file's progress as part of its folder's. Not a Progress&lt;T&gt;: a second hop would let updates arrive late.</summary>
    private sealed class FolderProgress(IProgress<TransferProgress> outer, long before, long total) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress x) => outer.Report(x with { Done = before + x.Done, Total = total });
    }

    /// <summary>Uploads a local folder as <paramref name="remoteParent"/>\folderName (MKDIR each dir, then each file).</summary>
    /// <inheritdoc cref="UploadAsync"/>
    public async Task<int> UploadFolderAsync(string localDir, string remoteParent, Func<string, bool>? onExists, IProgress<TransferProgress>? p, CancellationToken ct)
    {
        var root = RemotePath.Combine(remoteParent, Path.GetFileName(localDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
        var files = Directory.EnumerateFiles(localDir, "*", SearchOption.AllDirectories).ToList();
        long total = files.Sum(f => new FileInfo(f).Length), done = 0;
        int skipped = 0;

        await MakeDirAsync(root, ct);
        foreach (var dir in Directory.EnumerateDirectories(localDir, "*", SearchOption.AllDirectories))
            await MakeDirAsync(RemotePath.Combine(root, ToRemoteRelative(localDir, dir)), ct);

        foreach (var file in files)
        {
            var inner = p == null ? null : new FolderProgress(p, done, total);
            skipped += await UploadAsync(file, RemotePath.Combine(root, ToRemoteRelative(localDir, file)), onExists, inner, ct);
            done += new FileInfo(file).Length;
        }
        p?.Report(new TransferProgress(Path.GetFileName(localDir), total, total));
        return skipped;
    }

    private static string ToRemoteRelative(string root, string full) =>
        Path.GetRelativePath(root, full).Replace('/', '\\');

    private async Task MakeDirAsync(string remoteDir, CancellationToken ct)
    {
        try { await OpAsync(FileOpKind.Mkdir, remoteDir, "", false, ct, waitForDevice: true); }
        catch (FileTransferException ex) when (ex is not DeviceOfflineException) { /* already exists is fine; a real failure surfaces on the file upload */ }
    }

    /// <summary>Downloads <paramref name="remoteDir"/> into <paramref name="localParent"/>\folderName using a recursive listing.</summary>
    /// <inheritdoc cref="UploadAsync"/>
    public async Task<int> DownloadFolderAsync(string remoteDir, string localParent, Func<string, bool>? onExists, IProgress<TransferProgress>? p, CancellationToken ct)
    {
        var localRoot = SafeLocal(localParent, RemotePath.FileName(remoteDir));
        Directory.CreateDirectory(localRoot);
        var entries = await FileSession.WithSlowNoticeAsync(ListAsync(remoteDir, true, ct, waitForDevice: true),
            () => p?.Report(new TransferProgress(RemotePath.FileName(remoteDir), 0, 0, TransferStage.Listing)), ct);
        long total = entries.Where(e => !e.IsDirectory).Sum(e => (long)e.Size), done = 0;
        int skipped = 0;

        foreach (var e in entries.Where(e => e.IsDirectory))
            if (RemotePath.Relative(remoteDir, e.FullPath) is { } rel) Directory.CreateDirectory(SafeLocal(localRoot, rel));

        var files = entries.Where(e => !e.IsDirectory && RemotePath.Relative(remoteDir, e.FullPath) != null)
            .Select(e => (Entry: e, Local: SafeLocal(localRoot, RemotePath.Relative(remoteDir, e.FullPath)!))).ToList();
        // Up front, so a large folder does not fail halfway. Files already here (skipped, replaced or resumed) are checked one by one.
        var fresh = files.Where(f => !File.Exists(f.Local) && !File.Exists(f.Local + FileSession.PartialSuffix)).Sum(f => (long)f.Entry.Size);
        FileSession.EnsureLocalSpace(localRoot, fresh);

        foreach (var (e, local) in files)
        {
            var inner = p == null ? null : new FolderProgress(p, done, total);
            skipped += await DownloadAsync(e.FullPath, local, onExists, inner, ct);
            done += (long)e.Size;
        }
        p?.Report(new TransferProgress(RemotePath.FileName(remoteDir), total, total));
        return skipped;
    }

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Validates one path segment received from the (untrusted) agent. Throws a Korean FileTransferException if unsafe.</summary>
    internal static string SafeSegment(string? name)
    {
        var bad = string.IsNullOrEmpty(name) || name == "." || name == ".."
            || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.IndexOfAny(new[] { '/', '\\', ':' }) >= 0
            || Path.IsPathRooted(name) || name[^1] == '.' || name[^1] == ' '
            || ReservedDeviceNames.Contains(name.Split('.')[0].TrimEnd(' '));
        if (bad) throw new FileTransferException("원격에서 받은 이름이 안전하지 않아 거부했습니다: '" + name + "'");
        return name!;
    }

    /// <summary>Resolves a remote-relative path under root: every segment is validated and the result must stay under root (a malicious agent must not write elsewhere).</summary>
    internal static string SafeLocal(string root, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(new[] { root }.Concat((relative ?? "").Split('\\').Select(SafeSegment)).ToArray()));
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
            throw new FileTransferException("원격 경로가 대상 폴더를 벗어납니다: " + relative);
        return full;
    }

    public void Dispose()
    {
        _session?.Dispose();
        _gate.Dispose();
    }
}
