using RemoteHub.Console.Logic;
using RemoteHub.Protocol;

namespace RemoteHub.Console.Services;

/// <summary>The server refused a FILE session because the PC is offline; a transfer waits for it to come back.</summary>
public sealed class DeviceOfflineException : FileTransferException
{
    public DeviceOfflineException(string message) : base(message) { }
}

/// <summary>What one transfer has already done, kept while it is cancelled so that resuming does not redo or ask again.</summary>
public sealed class TransferState
{
    /// <summary>Destination paths finished or skipped (folder transfers).</summary>
    public HashSet<string> Finished { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Destination paths this transfer may write: free when it started them, or the user chose to overwrite.</summary>
    public HashSet<string> Accepted { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int Skipped { get; set; }
    /// <summary>Folders the agent could not read or did not follow (folder downloads): their files are missing here.</summary>
    public int MissingFolders { get; set; }
}

/// <summary>Asked with the destination path when that file exists: true = overwrite, false = skip.</summary>
public delegate Task<bool> ConflictHandler(string path, CancellationToken ct);

/// <summary>
/// Runs file requests on FILE sessions, one request per session at a time: parallel transfers use a session each, idle ones
/// are reused. A dropped session is replaced and Begin re-issued, so the transfer resumes from the remote/local .rhpart
/// offset. While the PC is offline, transfers wait for it (up to <see cref="DefaultOfflineWait"/>); listing and single
/// file operations fail at once, since the user is watching.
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
    private readonly List<FileSession> _idle = new(); // also the lock
    private bool _disposed;

    public FileTransferService(Func<CancellationToken, Task<FileSession>> open, int maxAttempts = 5, Func<int, TimeSpan>? backoff = null,
        TimeSpan? offlineWait = null, TimeSpan? offlinePoll = null)
    {
        _offlineWait = offlineWait ?? DefaultOfflineWait;
        _offlinePoll = offlinePoll ?? DefaultOfflinePoll;
        _open = open;
        _maxAttempts = maxAttempts;
        _backoff = backoff ?? (a => TimeSpan.FromSeconds(Math.Min(10, a + 1)));
    }

    private async Task<FileSession> RentAsync(CancellationToken ct)
    {
        while (TakeIdle() is { } session)
        {
            if (!session.IsClosed) return session;
            session.Dispose();
        }
        return await _open(ct);
    }

    private FileSession? TakeIdle()
    {
        lock (_idle)
        {
            if (_idle.Count == 0) return null;
            var last = _idle[^1];
            _idle.RemoveAt(_idle.Count - 1);
            return last;
        }
    }

    private void Return(FileSession session)
    {
        lock (_idle)
        {
            if (!_disposed && !session.IsClosed)
            {
                _idle.Add(session);
                return;
            }
        }
        session.Dispose();
    }

    /// <summary>Closes the sessions only parallel transfers needed; one stays for browsing.</summary>
    public void TrimIdle() => CloseIdle(keep: 1);

    public void CloseIdle(int keep = 0)
    {
        List<FileSession> extra;
        lock (_idle)
        {
            extra = _idle.Skip(keep).ToList();
            _idle.RemoveRange(_idle.Count - extra.Count, extra.Count);
        }
        foreach (var s in extra) s.Dispose();
    }

    /// <summary>The wait starts over with each outage: it is measured from the first refusal.</summary>
    private async Task<FileSession> RentWhenOnlineAsync(IProgress<TransferProgress>? p, CancellationToken ct)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try { return await RentAsync(ct); }
            catch (DeviceOfflineException) when (waited.Elapsed < _offlineWait)
            {
                p?.Report(new TransferProgress("", 0, 0, TransferStage.WaitingForDevice));
                await Task.Delay(_offlinePoll, ct);
            }
        }
    }

    private async Task<T> WithRetryAsync<T>(Func<FileSession, Task<T>> op, CancellationToken ct, bool waitForDevice = false,
        IProgress<TransferProgress>? p = null, bool copies = false)
    {
        for (int attempt = 0; ; attempt++)
        {
            FileSession? session = null;
            try
            {
                session = await (waitForDevice ? RentWhenOnlineAsync(p, ct) : RentAsync(ct));
                var result = await op(session);
                Return(session);
                return result;
            }
            catch (Exception ex)
            {
                // Cancelled, or a copy that broke off: the agent may still be busy with it, so that session is not reused.
                if (copies || ex is OperationCanceledException) session?.Dispose();
                else if (session != null) Return(session);
                if (!IsRetryable(ex, opening: session == null) || attempt + 1 >= _maxAttempts || ct.IsCancellationRequested) throw;
            }
            await Task.Delay(_backoff(attempt), ct);
        }
    }

    /// <summary>Opening a relay retries on network IO errors; once open, only a dropped session is retried (a local disk error or a takeover is not).</summary>
    private static bool IsRetryable(Exception ex, bool opening) =>
        ex is FileSessionClosedException { TakenOver: false } or System.Net.Sockets.SocketException || (opening && ex is IOException);

    public Task<IReadOnlyList<FileEntry>> ListAsync(string path, bool recursive, CancellationToken ct) =>
        WithRetryAsync(s => s.ListAsync(path, recursive, ct), ct);

    /// <param name="waitForDevice">True for a step of a folder transfer: wait for an offline PC instead of failing.</param>
    public Task OpAsync(FileOpKind kind, string path, string newPath, bool recursive, CancellationToken ct, bool waitForDevice = false,
        IProgress<TransferProgress>? p = null) =>
        WithRetryAsync(async s => { await s.OpAsync(kind, path, newPath, recursive, ct); return 0; }, ct, waitForDevice, p);

    /// <summary>Packs remote files and folders into a new zip on the remote PC. Cancelling closes the session, which stops the agent.</summary>
    public Task ZipAsync(IReadOnlyList<string> sources, string target, IProgress<TransferProgress>? p, CancellationToken ct) =>
        WithRetryAsync(async s =>
        {
            p?.Report(new TransferProgress(Path.GetFileName(target), 0, 0, TransferStage.Compressing));
            await s.OpAsync(FileOpKind.Zip, target, ct: ct, paths: sources);
            return 0;
        }, ct, waitForDevice: true, p, copies: true);

    /// <param name="onExists">Null = overwrite. Asked at most once per file; an OperationCanceledException thrown by it ends the transfer.</param>
    /// <param name="state">Pass the same instance again to resume a cancelled or failed transfer.</param>
    /// <returns>Number of skipped files.</returns>
    public async Task<int> UploadAsync(string local, string remote, ConflictHandler? onExists, IProgress<TransferProgress>? p, CancellationToken ct,
        TransferState? state = null)
    {
        // Once accepted, a retry overwrites without asking: the file there may be this very upload, finished just before the drop.
        var accepted = (state ?? new TransferState()).Accepted;
        if (onExists == null) accepted.Add(remote);
        var sent = await WithRetryAsync(s => s.UploadAsync(local, remote, accepted.Contains(remote), p, ct,
            () => onExists!(remote, ct), () => accepted.Add(remote)), ct, waitForDevice: true, p, copies: true);
        return sent ? 0 : 1;
    }

    /// <inheritdoc cref="UploadAsync"/>
    public async Task<int> DownloadAsync(string remote, string local, ConflictHandler? onExists, IProgress<TransferProgress>? p, CancellationToken ct,
        TransferState? state = null)
    {
        var accepted = (state ?? new TransferState()).Accepted;
        if (onExists != null && !accepted.Contains(local) && File.Exists(local) && !await onExists(local, ct)) return 1;
        accepted.Add(local);
        return await WithRetryAsync(async s => { await s.DownloadAsync(remote, local, p, ct); return 0; }, ct, waitForDevice: true, p, copies: true);
    }

    /// <summary>One file's progress as part of its folder's. Not a Progress&lt;T&gt;: a second hop would let updates arrive late.</summary>
    private sealed class FolderProgress(IProgress<TransferProgress> outer, long before, long total) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress x) => outer.Report(x with { Done = before + x.Done, Total = total });
    }

    /// <summary>Uploads a local folder as <paramref name="remoteParent"/>\folderName (MKDIR each dir, then each file).</summary>
    /// <inheritdoc cref="UploadAsync"/>
    public async Task<int> UploadFolderAsync(string localDir, string remoteParent, ConflictHandler? onExists, IProgress<TransferProgress>? p,
        CancellationToken ct, TransferState? state = null)
    {
        var root = RemotePath.Combine(remoteParent, Path.GetFileName(localDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
        string Remote(string local)
        {
            ct.ThrowIfCancellationRequested();
            return RemotePath.Combine(root, ToRemoteRelative(localDir, local));
        }
        // Not on the UI thread: a folder with many files takes seconds.
        var (files, dirs) = await Task.Run(() => (
            Directory.EnumerateFiles(localDir, "*", SearchOption.AllDirectories)
                .Select(f => new FolderFile(f, Remote(f), new FileInfo(f).Length)).ToList(),
            Directory.EnumerateDirectories(localDir, "*", SearchOption.AllDirectories).Select(Remote).ToList()), ct);

        await MakeDirAsync(root, p, ct);
        foreach (var dir in dirs) await MakeDirAsync(dir, p, ct);
        return await CopyAllAsync(files, state ?? new TransferState(), p,
            (f, inner, st) => UploadAsync(f.Source, f.Destination, onExists, inner, ct, st));
    }

    private sealed record FolderFile(string Source, string Destination, long Size);

    /// <summary>Copies the files not finished yet, one after another; returns how many were skipped, earlier runs included.</summary>
    private static async Task<int> CopyAllAsync(List<FolderFile> files, TransferState state, IProgress<TransferProgress>? p,
        Func<FolderFile, IProgress<TransferProgress>?, TransferState, Task<int>> copy)
    {
        long total = files.Sum(f => f.Size), done = 0;
        foreach (var f in files)
        {
            if (!state.Finished.Contains(f.Destination))
            {
                state.Skipped += await copy(f, p == null ? null : new FolderProgress(p, done, total), state);
                state.Finished.Add(f.Destination);
            }
            done += f.Size;
        }
        p?.Report(new TransferProgress("", total, total));
        return state.Skipped;
    }

    private static string ToRemoteRelative(string root, string full) =>
        Path.GetRelativePath(root, full).Replace('/', '\\');

    private async Task MakeDirAsync(string remoteDir, IProgress<TransferProgress>? p, CancellationToken ct)
    {
        try { await OpAsync(FileOpKind.Mkdir, remoteDir, "", false, ct, waitForDevice: true, p); }
        catch (FileTransferException ex) when (ex is not DeviceOfflineException) { /* already exists is fine; a real failure surfaces on the file upload */ }
    }

    /// <summary>Downloads <paramref name="remoteDir"/> into <paramref name="localParent"/>\folderName using a recursive listing.</summary>
    /// <inheritdoc cref="UploadAsync"/>
    public async Task<int> DownloadFolderAsync(string remoteDir, string localParent, ConflictHandler? onExists, IProgress<TransferProgress>? p,
        CancellationToken ct, TransferState? state = null)
    {
        var localRoot = SafeLocal(localParent, RemotePath.FileName(remoteDir));
        Directory.CreateDirectory(localRoot);
        state ??= new TransferState();
        var list = await FileSession.WithSlowNoticeAsync(WithRetryAsync(s => s.RequestListAsync(remoteDir, true, ct), ct, waitForDevice: true, p),
            () => p?.Report(new TransferProgress(RemotePath.FileName(remoteDir), 0, 0, TransferStage.Listing)), ct);
        state.MissingFolders = list.Skipped.Count;
        var entries = list.Entries;

        foreach (var e in entries.Where(e => e.IsDirectory))
            if (RemotePath.Relative(remoteDir, e.FullPath) is { } rel) Directory.CreateDirectory(SafeLocal(localRoot, rel));

        var files = entries.Where(e => !e.IsDirectory && RemotePath.Relative(remoteDir, e.FullPath) != null)
            .Select(e => new FolderFile(e.FullPath, SafeLocal(localRoot, RemotePath.Relative(remoteDir, e.FullPath)!), (long)e.Size)).ToList();
        // Up front, so a large folder does not fail halfway. Files already here (skipped, replaced or resumed) are checked one by one.
        FileSession.EnsureLocalSpace(localRoot,
            files.Where(f => !File.Exists(f.Destination) && !File.Exists(f.Destination + FileSession.PartialSuffix)).Sum(f => f.Size));
        return await CopyAllAsync(files, state, p,
            (f, inner, st) => DownloadAsync(f.Source, f.Destination, onExists, inner, ct, st));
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

    /// <summary>Sessions in use are closed by the cancellation of their request.</summary>
    public void Dispose()
    {
        lock (_idle) _disposed = true;
        CloseIdle(keep: 0);
    }
}
