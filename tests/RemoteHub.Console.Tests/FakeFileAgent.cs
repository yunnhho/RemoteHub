using Google.Protobuf;
using System.Security.Cryptography;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Console.Tests;

/// <summary>Fake agent: in-memory remote file system speaking the file protocol over a MemoryTransport.</summary>
internal sealed class FakeFileAgent
{
    public readonly EnvelopeConnection Conn;
    private static string Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
    public readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> Files;
    public readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> Partials;
    /// <summary>Awaited before an upload or download is answered.</summary>
    public Func<Task> Hold = () => Task.CompletedTask;
    /// <summary>Awaited before a folder list is answered.</summary>
    public Func<Task> HoldList = () => Task.CompletedTask;
    public Action<int>? OnUploaded; // number of files uploaded through this agent
    private int _uploaded;
    private readonly List<string> _begins = new();
    public int BeginsOf(string path) { lock (_begins) return _begins.Count(p => p == path); }
    public readonly List<string> Deleted = new();
    public readonly List<FileOp> Zips = new();
    public readonly List<string> Dirs = new();
    public readonly List<FileEntry> ListEntries = new();
    public readonly List<string> ListSkipped = new();
    /// <summary>The folders asked for, in order.</summary>
    public readonly List<string> Listed = new();
    public bool CloseOnDelete;
    public Func<Task> OnDelete = () => Task.CompletedTask;
    public int DropAfterChunks = -1;      // close connection after this many upload chunks
    /// <summary>Downloads answer with empty chunks, like an agent up to 1.0.9 whose file was emptied meanwhile.</summary>
    public bool EmptyChunks;
    public bool CorruptHash, FailDownloadInfo, BadAckOffset, FailComplete;
    public int ChunksReceived;
    public int DownloadBegins, UploadBegins;
    public readonly List<string> PeerErrors = new();
    public Task Loop = Task.CompletedTask;

    /// <param name="sameDisk">Another agent whose files this one shares (parallel sessions on one PC).</param>
    public FakeFileAgent(MemoryTransport t, FakeFileAgent? sameDisk = null)
    {
        Conn = new EnvelopeConnection(t, Channel.File);
        Files = sameDisk?.Files ?? new();
        Partials = sameDisk?.Partials ?? new();
    }

    public void Start(CancellationToken ct) => Loop = Task.Run(() => RunAsync(ct));

    private async Task RunAsync(CancellationToken ct)
    {
        string? upPath = null; ulong upSize = 0; string upSha = "";
        Envelope? pending = null; // a message that arrived instead of a download ack (like the real agent, handle it next)
        try
        {
            while (true)
            {
                var env = pending ?? await Conn.ReceiveAsync(ct);
                pending = null;
                if (env == null) return;
                switch (env.Type)
                {
                    case MsgType.FileUploadBegin:
                        var b = env.Unpack(FileUploadBegin.Parser);
                        UploadBegins++;
                        lock (_begins) _begins.Add(b.RemotePath);
                        await Hold().WaitAsync(ct);
                        if (!b.Overwrite && Files.ContainsKey(b.RemotePath)) // like the real agent
                        {
                            await Conn.SendAsync(MsgType.FileUploadReady, new FileUploadReady { TransferId = b.TransferId, Error = new Error { Code = "exists" } }, ct);
                            break;
                        }
                        upPath = b.RemotePath; upSize = b.Size; upSha = b.Sha256Hex;
                        Partials.TryAdd(upPath, Array.Empty<byte>());
                        await Conn.SendAsync(MsgType.FileUploadReady, new FileUploadReady { TransferId = b.TransferId, ResumeOffset = (ulong)Partials[upPath].Length }, ct);
                        if ((ulong)Partials[upPath].Length >= upSize)   // empty / already complete: no chunks
                        {
                            var whole = Partials[upPath]; Files[upPath] = whole; Partials.TryRemove(upPath, out _);
                            await Conn.SendAsync(MsgType.FileComplete, new FileComplete { TransferId = b.TransferId, Ok = true, Sha256Hex = Hex(whole) }, ct);
                        }
                        break;
                    case MsgType.FileChunk:
                        var c = env.Unpack(FileChunk.Parser);
                        ChunksReceived++;
                        Partials[upPath!] = Partials[upPath!].Concat(c.Data.ToByteArray()).ToArray();
                        var next = (ulong)Partials[upPath!].Length + (BadAckOffset ? 1UL : 0);
                        await Conn.SendAsync(MsgType.FileChunkAck, new FileChunkAck { TransferId = c.TransferId, NextOffset = next }, ct);
                        if (DropAfterChunks > 0 && ChunksReceived >= DropAfterChunks) { await Conn.CloseAsync(ct); return; }
                        if ((ulong)Partials[upPath!].Length >= upSize)
                        {
                            var full = Partials[upPath!];
                            OnUploaded?.Invoke(++_uploaded);
                            Files[upPath!] = full; Partials.TryRemove(upPath!, out _);
                            await Conn.SendAsync(MsgType.FileComplete, new FileComplete
                            {
                                TransferId = c.TransferId, Ok = !FailComplete,
                                Sha256Hex = CorruptHash ? "deadbeef" : Hex(full),
                                Error = FailComplete ? new Error { Code = "disk_full", Message = "디스크 공간 부족" } : null,
                            }, ct);
                        }
                        break;
                    case MsgType.FileError:
                        PeerErrors.Add(env.Unpack(FileError.Parser).TransferId);
                        break;
                    case MsgType.FileDownloadBegin:
                        DownloadBegins++;
                        await Hold().WaitAsync(ct);
                        var d = env.Unpack(FileDownloadBegin.Parser);
                        if (FailDownloadInfo || !Files.ContainsKey(d.RemotePath))
                        {
                            await Conn.SendAsync(MsgType.FileDownloadInfo, new FileDownloadInfo { TransferId = d.TransferId, Error = new Error { Code = "not_found" } }, ct);
                            break;
                        }
                        var data = Files[d.RemotePath];
                        if (d.Offset > (ulong)data.Length) // like the real agent
                        {
                            await Conn.SendAsync(MsgType.FileDownloadInfo, new FileDownloadInfo { TransferId = d.TransferId, Error = new Error { Code = "bad_offset" } }, ct);
                            break;
                        }
                        await Conn.SendAsync(MsgType.FileDownloadInfo, new FileDownloadInfo
                        { TransferId = d.TransferId, RemotePath = d.RemotePath, Size = (ulong)data.Length, Sha256Hex = CorruptHash ? "bad" : Hex(data) }, ct);
                        for (long off = (long)d.Offset; off < data.Length; off += EmptyChunks ? 0 : ProtocolInfo.FileChunkSize)
                        {
                            int n = EmptyChunks ? 0 : (int)Math.Min(ProtocolInfo.FileChunkSize, data.Length - off);
                            await Conn.SendAsync(MsgType.FileChunk, new FileChunk { TransferId = d.TransferId, Offset = (ulong)off, Data = ByteString.CopyFrom(data, (int)off, n) }, ct);
                            var reply = await Conn.ReceiveAsync(ct); // ack (stop-and-wait)
                            if (reply?.Type != MsgType.FileChunkAck) { pending = reply; break; } // e.g. FileError cancelling this download
                        }
                        break;
                    case MsgType.FileListRequest:
                        var l = env.Unpack(FileListRequest.Parser);
                        await HoldList().WaitAsync(ct);
                        lock (Listed) Listed.Add(l.Path);
                        var resp = new FileListResponse { RequestId = l.RequestId, Path = l.Path };
                        if (l.Path == "C:\\denied") resp.Error = new Error { Code = "forbidden" };
                        else resp.Entries.AddRange(ListEntries);
                        if (l.Recursive) resp.Skipped.AddRange(ListSkipped);
                        await Conn.SendAsync(MsgType.FileListResponse, resp, ct);
                        break;
                    case MsgType.FileOp:
                        var o = env.Unpack(FileOp.Parser);
                        bool ok = o.Path != "C:\\bad";
                        if (o.Kind == FileOpKind.Zip) { Zips.Add(o); await Hold().WaitAsync(ct); }
                        if (o.Kind == FileOpKind.Mkdir && ok) Dirs.Add(o.Path);
                        if (o.Kind == FileOpKind.Delete && CloseOnDelete) { await Conn.CloseAsync(ct); return; }
                        if (o.Kind == FileOpKind.Delete) await OnDelete();
                        if (o.Kind == FileOpKind.Delete && ok) Deleted.Add(o.Path);
                        await Conn.SendAsync(MsgType.FileOpResult, new FileOpResult { RequestId = o.RequestId, Ok = ok, Error = ok ? null : new Error { Code = "forbidden" } }, ct);
                        break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
    }
}

