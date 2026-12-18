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

    public Task UploadAsync(string local, string remote, bool overwrite, IProgress<TransferProgress>? p, CancellationToken ct) =>
        WithRetryAsync(async s => { await s.UploadAsync(local, remote, overwrite, p, ct); return 0; }, ct, waitForDevice: true);

    public Task DownloadAsync(string remote, string local, IProgress<TransferProgress>? p, CancellationToken ct) =>
        WithRetryAsync(async s => { await s.DownloadAsync(remote, local, p, ct); return 0; }, ct, waitForDevice: true);

    /// <summary>Uploads a local folder as <paramref name="remoteParent"/>\folderName (MKDIR each dir, then each file).</summary>
    public async Task UploadFolderAsync(string localDir, string remoteParent, bool overwrite, IProgress<TransferProgress>? p, CancellationToken ct)
    {
        var root = RemotePath.Combine(remoteParent, Path.GetFileName(localDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
        var files = Directory.EnumerateFiles(localDir, "*", SearchOption.AllDirectories).ToList();
        long total = files.Sum(f => new FileInfo(f).Length), done = 0;

        await MakeDirAsync(root, ct);
        foreach (var dir in Directory.EnumerateDirectories(localDir, "*", SearchOption.AllDirectories))
            await MakeDirAsync(RemotePath.Combine(root, ToRemoteRelative(localDir, dir)), ct);

        foreach (var file in files)
        {
            long baseDone = done;
            var inner = p == null ? null : new Progress<TransferProgress>(x => p.Report(new TransferProgress(x.Name, baseDone + x.Done, total)));
            await UploadAsync(file, RemotePath.Combine(root, ToRemoteRelative(localDir, file)), overwrite, inner, ct);
            done += new FileInfo(file).Length;
        }
        p?.Report(new TransferProgress(Path.GetFileName(localDir), total, total));
    }

    private static string ToRemoteRelative(string root, string full) =>
        Path.GetRelativePath(root, full).Replace('/', '\\');

    private async Task MakeDirAsync(string remoteDir, CancellationToken ct)
    {
        try { await OpAsync(FileOpKind.Mkdir, remoteDir, "", false, ct, waitForDevice: true); }
        catch (FileTransferException ex) when (ex is not DeviceOfflineException) { /* already exists is fine; a real failure surfaces on the file upload */ }
    }

    /// <summary>Downloads <paramref name="remoteDir"/> into <paramref name="localParent"/>\folderName using a recursive listing.</summary>
    public async Task DownloadFolderAsync(string remoteDir, string localParent, IProgress<TransferProgress>? p, CancellationToken ct)
    {
        var localRoot = SafeLocal(localParent, RemotePath.FileName(remoteDir));
        Directory.CreateDirectory(localRoot);
        var entries = await ListAsync(remoteDir, true, ct, waitForDevice: true);
        long total = entries.Where(e => !e.IsDirectory).Sum(e => (long)e.Size), done = 0;

        foreach (var e in entries.Where(e => e.IsDirectory))
            if (RemotePath.Relative(remoteDir, e.FullPath) is { } rel) Directory.CreateDirectory(SafeLocal(localRoot, rel));

        foreach (var e in entries.Where(e => !e.IsDirectory))
        {
            var rel = RemotePath.Relative(remoteDir, e.FullPath);
            if (rel == null) continue;
            long baseDone = done;
            var inner = p == null ? null : new Progress<TransferProgress>(x => p.Report(new TransferProgress(x.Name, baseDone + x.Done, total)));
            await DownloadAsync(e.FullPath, SafeLocal(localRoot, rel), inner, ct);
            done += (long)e.Size;
        }
        p?.Report(new TransferProgress(RemotePath.FileName(remoteDir), total, total));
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
