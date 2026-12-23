using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;
using Google.Protobuf;
using RemoteHub.Console.Logic;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Console.Services;

/// <summary>Logical transfer failure (not worth an automatic retry): integrity, remote error, protocol violation.</summary>
public class FileTransferException : Exception
{
    public FileTransferException(string message) : base(message) { }
}

/// <summary>The relay connection dropped; transfers can resume on a new session.</summary>
public sealed class FileSessionClosedException : IOException
{
    /// <summary>An admin took control of the PC over: not retried, that admin must be able to rely on the transfers having stopped.</summary>
    public bool TakenOver { get; }

    public FileSessionClosedException(bool takenOver = false)
        : base(takenOver ? ErrorText.SessionEndReason(TakenOverReason) : "파일 전송 연결이 끊어졌습니다.") => TakenOver = takenOver;

    internal const string TakenOverReason = "taken_over"; // close reason from the server
}

/// <summary>What a transfer is doing; everything but Transferring is reported only when it takes a while.</summary>
public enum TransferStage { Transferring, CheckingLocal, CheckingRemote, Listing, WaitingForDevice, Compressing }

public readonly record struct TransferProgress(string Name, long Done, long Total, TransferStage Stage = TransferStage.Transferring);

/// <summary>One FILE relay session: list/ops/upload/download, stop-and-wait 1 MiB chunks (DESIGN.md "파일").</summary>
public sealed class FileSession : IDisposable
{
    public const string PartialSuffix = ".rhpart";
    /// <summary>Next to a download's .rhpart: SHA-256 of the remote file it belongs to. Resume only when it still matches.</summary>
    public const string PartialShaSuffix = ".rhpart.sha256";
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    /// <summary>For replies the agent can only give after reading a whole file (SHA-256) or a whole folder tree. A PC that
    /// dies meanwhile is noticed earlier: the server ends the session.</summary>
    // ponytail: fixed cap, about 360 GB at 100 MB/s; let the agent report hash progress if larger files show up.
    public static readonly TimeSpan DefaultCheckTimeout = TimeSpan.FromHours(1);
    /// <summary>A check shorter than this is not reported (small files would make the status flicker).</summary>
    private static readonly TimeSpan SlowCheck = TimeSpan.FromSeconds(1);
    private readonly EnvelopeConnection _conn;
    private readonly TimeSpan _timeout, _checkTimeout;
    private readonly Func<string, long?> _freeBytes;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<Envelope>> _requests = new();
    private readonly ConcurrentDictionary<string, Channel<Envelope>> _transfers = new();
    private Task? _pump;
    private int _closed;

    /// <summary>Called before the waiting requests fail when an admin took control over. Not on the UI thread.</summary>
    public Action? OnTakenOver { get; set; }
    private volatile bool _takenOver;

    public bool IsClosed => Volatile.Read(ref _closed) == 1;

    /// <param name="timeout">How long to wait for each agent reply before the session is declared dead (default 30 s).</param>
    /// <param name="checkTimeout">Same for replies that follow a whole-file check (default 1 h).</param>
    /// <param name="freeBytes">Free bytes on the volume of a local path, null when unknown (default <see cref="LocalFreeBytes"/>).</param>
    public FileSession(EnvelopeConnection conn, TimeSpan? timeout = null, TimeSpan? checkTimeout = null, Func<string, long?>? freeBytes = null)
    {
        _conn = conn;
        _timeout = timeout ?? DefaultTimeout;
        _checkTimeout = checkTimeout ?? DefaultCheckTimeout;
        _freeBytes = freeBytes ?? LocalFreeBytes;
    }

    /// <summary>Null for a path without a drive letter (network share): the copy itself reports a full disk then.</summary>
    public static long? LocalFreeBytes(string path)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace; }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { return null; }
    }

    /// <exception cref="FileTransferException">not enough room for <paramref name="needed"/> more bytes</exception>
    public static void EnsureLocalSpace(string path, long needed, Func<string, long?>? freeBytes = null)
    {
        if (needed > 0 && (freeBytes ?? LocalFreeBytes)(path) is { } free && free < needed)
            throw new FileTransferException("내 PC의 디스크 공간이 부족합니다: " + ViewModels.FileItem.FormatSize(needed) + " 필요, "
                + ViewModels.FileItem.FormatSize(free) + " 남음");
    }

    /// <summary>Awaits a long check, calling <paramref name="onSlow"/> once if it is not done within a second.</summary>
    internal static async Task<T> WithSlowNoticeAsync<T>(Task<T> work, Action onSlow, CancellationToken ct)
    {
        if (await Task.WhenAny(work, Task.Delay(SlowCheck, ct)) != work && !ct.IsCancellationRequested) onSlow();
        return await work;
    }

    /// <summary>Waits for an agent reply; a silent agent closes the session so <see cref="FileTransferService"/> reopens it.</summary>
    private async Task<T> ReplyAsync<T>(Task<T> reply, TimeSpan timeout, CancellationToken ct)
    {
        try { return await reply.WaitAsync(timeout, ct); }
        catch (TimeoutException)
        {
            Interlocked.Exchange(ref _closed, 1);
            _conn.Dispose();
            throw Closed();
        }
    }

    public void Start(CancellationToken ct) => _pump = Task.Run(() => PumpAsync(ct), CancellationToken.None);

    private async Task PumpAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var env = await _conn.ReceiveAsync(ct);
                if (env == null) break;
                Route(env);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidProtocolBufferException or ObjectDisposedException or OperationCanceledException) { }
        _takenOver = _conn.Transport.CloseReason == FileSessionClosedException.TakenOverReason;
        Interlocked.Exchange(ref _closed, 1);
        if (_takenOver) OnTakenOver?.Invoke();
        var closed = Closed();
        foreach (var t in _transfers.Values) t.Writer.TryComplete(closed);
        foreach (var r in _requests.Values) r.TrySetException(closed);
    }

    private FileSessionClosedException Closed() => new(_takenOver);

    private void Route(Envelope env)
    {
        string id = env.Type switch
        {
            MsgType.FileListResponse => env.Unpack(FileListResponse.Parser).RequestId,
            MsgType.FileOpResult => env.Unpack(FileOpResult.Parser).RequestId,
            MsgType.FileUploadReady => env.Unpack(FileUploadReady.Parser).TransferId,
            MsgType.FileChunk => env.Unpack(FileChunk.Parser).TransferId,
            MsgType.FileChunkAck => env.Unpack(FileChunkAck.Parser).TransferId,
            MsgType.FileDownloadInfo => env.Unpack(FileDownloadInfo.Parser).TransferId,
            MsgType.FileComplete => env.Unpack(FileComplete.Parser).TransferId,
            MsgType.FileError => env.Unpack(FileError.Parser).TransferId,
            _ => "",
        };
        if (_transfers.TryGetValue(id, out var ch)) ch.Writer.TryWrite(env);
        else if (_requests.TryRemove(id, out var tcs)) tcs.TrySetResult(env);
        else if (env.Type == MsgType.FileError) // not addressed to a known transfer: fail every waiter
        {
            var err = new FileTransferException(ErrorText.ToKorean(env.Unpack(FileError.Parser).Error));
            foreach (var r in _requests.Values) r.TrySetException(err);
        }
    }

    private async Task<Envelope> RequestAsync(MsgType type, IMessage msg, string requestId, TimeSpan timeout, CancellationToken ct)
    {
        if (IsClosed) throw Closed();
        var tcs = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _requests[requestId] = tcs;
        try
        {
            await SendAsync(type, msg, ct);
            return await ReplyAsync(tcs.Task, timeout, ct);
        }
        finally { _requests.TryRemove(requestId, out _); }
    }

    private async Task SendAsync(MsgType type, IMessage msg, CancellationToken ct)
    {
        try { await _conn.SendAsync(type, msg, ct); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or System.Net.Sockets.SocketException) { throw Closed(); }
    }

    private static string NewId() => Guid.NewGuid().ToString("N");
    private const string FileChanged = "전송 중 파일이 바뀌었습니다. 다시 시도하세요.";

    // ---- list / ops ----
    public async Task<IReadOnlyList<FileEntry>> ListAsync(string path, bool recursive, CancellationToken ct) =>
        (await RequestListAsync(path, recursive, ct)).Entries;

    /// <summary>The whole answer: also names the folders a recursive listing had to leave out.</summary>
    public async Task<FileListResponse> RequestListAsync(string path, bool recursive, CancellationToken ct)
    {
        var id = NewId();
        var env = await RequestAsync(MsgType.FileListRequest, new FileListRequest { RequestId = id, Path = path, Recursive = recursive }, id,
            recursive ? _checkTimeout : _timeout, ct);
        var resp = env.Unpack(FileListResponse.Parser);
        if (resp.Error != null && resp.Error.Code.Length > 0) throw new FileTransferException(ErrorText.ToKorean(resp.Error));
        return resp;
    }

    public async Task OpAsync(FileOpKind kind, string path, string newPath = "", bool recursive = false, CancellationToken ct = default,
        IEnumerable<string>? paths = null)
    {
        var id = NewId();
        var env = await RequestAsync(MsgType.FileOp,
            new FileOp { RequestId = id, Kind = kind, Path = path, NewPath = newPath, Recursive = recursive, Paths = { paths ?? [] } }, id,
            // Deleting a large folder takes a while; packing one has no limit (the user can cancel, a lost PC ends the session).
            kind == FileOpKind.Zip ? Timeout.InfiniteTimeSpan : recursive ? _checkTimeout : _timeout, ct);
        var r = env.Unpack(FileOpResult.Parser);
        if (!r.Ok) throw new FileTransferException(ErrorText.ToKorean(r.Error));
    }

    // ---- transfers ----
    private Task<Envelope> NextAsync(Channel<Envelope> q, MsgType expected, CancellationToken ct) => NextAsync(q, expected, _timeout, ct);

    private async Task<Envelope> NextAsync(Channel<Envelope> q, MsgType expected, TimeSpan timeout, CancellationToken ct)
    {
        Envelope env;
        try { env = await ReplyAsync(q.Reader.ReadAsync(ct).AsTask(), timeout, ct); }
        catch (ChannelClosedException) { throw Closed(); }
        if (env.Type == MsgType.FileError) throw new FileTransferException(ErrorText.ToKorean(env.Unpack(FileError.Parser).Error));
        if (env.Type != expected) throw new FileTransferException("예상하지 못한 응답을 받았습니다: " + env.Type);
        return env;
    }

    private Channel<Envelope> Open(string transferId)
    {
        if (IsClosed) throw Closed();
        var q = System.Threading.Channels.Channel.CreateUnbounded<Envelope>();
        _transfers[transferId] = q;
        return q;
    }

    public static async Task<string> Sha256HexAsync(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        return Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
    }

    /// <param name="onExists">Asked when the remote file exists and <paramref name="overwrite"/> is false: true = overwrite, false = skip.</param>
    /// <param name="onAccepted">Called once the agent has accepted the upload.</param>
    /// <returns>False when the file was skipped.</returns>
    public async Task<bool> UploadAsync(string localPath, string remotePath, bool overwrite, IProgress<TransferProgress>? progress, CancellationToken ct,
        Func<Task<bool>>? onExists = null, Action? onAccepted = null)
    {
        var name = Path.GetFileName(localPath);
        long size;
        using (var source = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            size = source.Length; // not FileInfo.Length: that is 0 for a symbolic link
        var sha = await WithSlowNoticeAsync(Sha256HexAsync(localPath, ct),
            () => progress?.Report(new TransferProgress(name, 0, size, TransferStage.CheckingLocal)), ct);
        var id = NewId();
        var q = Open(id);
        try
        {
            var ready = await BeginUploadAsync();
            if (ready.Error?.Code == "exists" && !overwrite && onExists != null)
            {
                if (!await onExists()) return false;
                overwrite = true;
                ready = await BeginUploadAsync();
            }
            if (ready.Error != null && ready.Error.Code.Length > 0) throw new FileTransferException(ErrorText.ToKorean(ready.Error));
            onAccepted?.Invoke();
            long offset = (long)ready.ResumeOffset;
            if (offset > size) throw new FileTransferException("원격 임시 파일이 원본보다 큽니다. 원격의 .rhpart 파일을 삭제한 뒤 다시 시도하세요.");

            progress?.Report(new TransferProgress(name, offset, size));
            await using var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
            fs.Seek(offset, SeekOrigin.Begin);
            var buf = new byte[ProtocolInfo.FileChunkSize];
            // Empty file or already-complete .rhpart: the agent sends FileComplete right after Ready, no chunks.
            while (offset < size)
            {
                int n = (int)Math.Min(buf.Length, size - offset); // what was appended since the start is left out
                if (await ReadFullAsync(fs, buf.AsMemory(0, n), ct) < n) throw new FileTransferException(FileChanged);
                await SendAsync(MsgType.FileChunk,
                    new FileChunk { TransferId = id, Offset = (ulong)offset, Data = ByteString.CopyFrom(buf, 0, n) }, ct);
                var ack = (await NextAsync(q, MsgType.FileChunkAck, ct)).Unpack(FileChunkAck.Parser);
                if ((long)ack.NextOffset != offset + n)
                    throw new FileTransferException("전송 오프셋이 일치하지 않습니다. (예상 " + (offset + n) + ", 수신 " + ack.NextOffset + ")");
                offset += n;
                progress?.Report(new TransferProgress(name, offset, size));
            }

            var done = (await WithSlowNoticeAsync(NextAsync(q, MsgType.FileComplete, _checkTimeout, ct),
                () => progress?.Report(new TransferProgress(name, size, size, TransferStage.CheckingRemote)), ct)).Unpack(FileComplete.Parser);
            if (!done.Ok) throw new FileTransferException("원격 저장 실패: " + ErrorText.ToKorean(done.Error));
            if (!string.Equals(done.Sha256Hex, sha, StringComparison.OrdinalIgnoreCase))
                throw new FileTransferException("무결성 검증 실패: 원격 SHA-256이 원본과 다릅니다.");
            return true;
        }
        finally { _transfers.TryRemove(id, out _); }

        async Task<FileUploadReady> BeginUploadAsync()
        {
            await SendAsync(MsgType.FileUploadBegin,
                new FileUploadBegin { TransferId = id, RemotePath = remotePath, Size = (ulong)size, Sha256Hex = sha, Overwrite = overwrite }, ct);
            return (await NextAsync(q, MsgType.FileUploadReady, ct)).Unpack(FileUploadReady.Parser);
        }
    }

    private static async Task<int> ReadFullAsync(Stream s, Memory<byte> buf, CancellationToken ct)
    {
        int total = 0;
        while (total < buf.Length)
        {
            int n = await s.ReadAsync(buf[total..], ct);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    public async Task DownloadAsync(string remotePath, string localPath, IProgress<TransferProgress>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(localPath))!);
        // A stale .rhpart (other version of the remote file) is only detected once the agent reports the hash:
        // that attempt is cancelled and the second one starts from 0.
        if (!await TryDownloadAsync(remotePath, localPath, progress, ct)
            && !await TryDownloadAsync(remotePath, localPath, progress, ct))
            throw new FileTransferException("임시 파일을 정리하지 못해 다운로드를 시작할 수 없습니다. 다시 시도하세요.");
    }

    /// <summary>False when the local .rhpart belonged to another file (it is deleted; retry from 0).</summary>
    private async Task<bool> TryDownloadAsync(string remotePath, string localPath, IProgress<TransferProgress>? progress, CancellationToken ct)
    {
        var name = RemotePath.FileName(remotePath);
        var partial = localPath + PartialSuffix;
        var record = localPath + PartialShaSuffix;
        long offset = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        var id = NewId();
        var q = Open(id);
        try
        {
            await SendAsync(MsgType.FileDownloadBegin, new FileDownloadBegin { TransferId = id, RemotePath = remotePath, Offset = (ulong)offset }, ct);
            var info = (await WithSlowNoticeAsync(NextAsync(q, MsgType.FileDownloadInfo, _checkTimeout, ct),
                () => progress?.Report(new TransferProgress(name, offset, 0, TransferStage.CheckingRemote)), ct)).Unpack(FileDownloadInfo.Parser);
            if (offset > 0 && info.Error?.Code == "bad_offset") // remote file shrank: the partial is from another version
            {
                File.Delete(partial);
                File.Delete(record);
                return false; // the agent registered no download: nothing to cancel
            }
            if (info.Error != null && info.Error.Code.Length > 0) throw new FileTransferException(ErrorText.ToKorean(info.Error));
            long size = (long)info.Size;
            if (offset > 0 && (offset > size || !PartialBelongsTo(record, info.Sha256Hex)))
            {
                await CancelDownloadAsync("stale partial");
                File.Delete(partial);
                File.Delete(record);
                return false;
            }
            try { EnsureLocalSpace(localPath, size - offset, _freeBytes); }
            catch (FileTransferException)
            {
                await CancelDownloadAsync("disk full");
                throw;
            }
            await File.WriteAllTextAsync(record, info.Sha256Hex, ct);

            progress?.Report(new TransferProgress(name, offset, size));
            await using (var fs = new FileStream(partial, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, 81920, true))
            {
                fs.SetLength(offset);
                fs.Seek(offset, SeekOrigin.Begin);
                while (offset < size)
                {
                    var chunk = (await NextAsync(q, MsgType.FileChunk, ct)).Unpack(FileChunk.Parser);
                    if ((long)chunk.Offset != offset) throw new FileTransferException("수신 오프셋이 일치하지 않습니다.");
                    if (chunk.Data.Length == 0) throw new FileTransferException(FileChanged); // from an older agent; it would go on forever
                    await fs.WriteAsync(chunk.Data.Memory, ct);
                    offset += chunk.Data.Length;
                    await SendAsync(MsgType.FileChunkAck, new FileChunkAck { TransferId = id, NextOffset = (ulong)offset }, ct);
                    progress?.Report(new TransferProgress(name, offset, size));
                }
            }

            var sha = await WithSlowNoticeAsync(Sha256HexAsync(partial, ct),
                () => progress?.Report(new TransferProgress(name, size, size, TransferStage.CheckingLocal)), ct);
            bool ok = string.Equals(sha, info.Sha256Hex, StringComparison.OrdinalIgnoreCase);
            await SendAsync(MsgType.FileComplete, new FileComplete { TransferId = id, Ok = ok, Sha256Hex = sha }, ct);
            if (!ok)
            {
                File.Delete(partial);
                File.Delete(record);
                throw new FileTransferException("무결성 검증 실패: 다운로드한 파일의 SHA-256이 원본과 다릅니다. 임시 파일을 삭제했습니다.");
            }
            File.Move(partial, localPath, true);
            File.Delete(record);
            return true;
        }
        finally { _transfers.TryRemove(id, out _); }

        Task CancelDownloadAsync(string why) =>
            SendAsync(MsgType.FileError, new FileError { TransferId = id, Error = new Error { Code = "cancelled", Message = why } }, ct);
    }

    private static bool PartialBelongsTo(string record, string sha256Hex) =>
        sha256Hex.Length > 0 && File.Exists(record)
        && string.Equals(File.ReadAllText(record).Trim(), sha256Hex.Trim(), StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        Interlocked.Exchange(ref _closed, 1); // at once, not when the pump ends: a cancelled transfer's session must not be reused
        _conn.Dispose();
        try { _pump?.Wait(TimeSpan.FromSeconds(1)); } catch (AggregateException) { }
    }
}
