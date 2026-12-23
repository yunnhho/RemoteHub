using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Agent.Service
{
    /// <summary>
    /// Path policy for the FILE channel. The service runs as SYSTEM, so any absolute drive path is allowed by design,
    /// but relative, drive-relative, UNC, device (\\.\ \\?\), alternate-data-stream and reserved-name paths are rejected.
    /// </summary>
    public static class PathGuard
    {
        private static readonly Regex DriveAbsolute = new Regex(@"^[A-Za-z]:\\", RegexOptions.CultureInvariant);
        private static readonly Regex Reserved = new Regex(@"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(\..*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <exception cref="ArgumentException">path is not acceptable</exception>
        public static string Normalize(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("empty path");
            var p = path.Replace('/', '\\');
            if (!DriveAbsolute.IsMatch(p)) throw new ArgumentException("absolute drive path required: " + path);
            if (p.IndexOf(':', 2) >= 0) throw new ArgumentException("alternate data streams are not allowed: " + path);
            string full;
            try { full = Path.GetFullPath(p); }
            catch (NotSupportedException ex) { throw new ArgumentException(ex.Message); }
            catch (PathTooLongException ex) { throw new ArgumentException(ex.Message); }
            if (!DriveAbsolute.IsMatch(full)) throw new ArgumentException("device path not allowed: " + path);
            foreach (var seg in full.Substring(3).Split('\\'))
                if (Reserved.IsMatch(seg.TrimEnd(' ', '.'))) throw new ArgumentException("reserved device name: " + path);
            return full;
        }
    }

    /// <summary>A file being sent became shorter than it was at the start; the message is shown to the user.</summary>
    public sealed class FileChangedException : IOException
    {
        public FileChangedException() : base("전송 중 파일이 바뀌었습니다. 다시 시도하세요.") { }
    }

    /// <summary>
    /// Agent side of the FILE protocol (DESIGN "파일"). One instance per FILE session; messages handled one at a time.
    /// Upload: Begin → Ready{resume} → Chunk/Ack (stop-and-wait) → SHA-256 verify → rename .rhpart → Complete.
    /// Download: Begin{offset} → Info{size,sha} → Chunk, next chunk on each Ack → Console sends Complete.
    /// Whatever writes or deletes goes through <see cref="LinkGuard"/>. File deletes and chunk writes check the handle they use. A short gap
    /// remains between the check and the create of a folder, of a zip or of an empty file, the move or replace, and the delete of a folder.
    /// </summary>
    public sealed class FileSessionHandler
    {
        public const string PartSuffix = ".rhpart";
        /// <summary>Next to the .rhpart: final SHA-256 of the file it belongs to. Resume only when the new upload has the same hash.</summary>
        public const string PartShaSuffix = ".rhpart.sha256";
        private readonly EnvelopeConnection _conn;
        private readonly int _chunkSize;
        private readonly Dictionary<string, Upload> _uploads = new Dictionary<string, Upload>();
        private readonly Dictionary<string, Download> _downloads = new Dictionary<string, Download>();

        private sealed class Upload { public string Path; public ulong Size; public string Sha; }
        private sealed class Download { public string Path; public ulong Size; }

        private readonly PartRegistry _parts;
        private readonly Func<string, long> _freeBytes;

        /// <param name="parts">records unfinished parts for cleanup; null = not recorded (tests)</param>
        /// <param name="freeBytes">free bytes on the volume of a path; null = <see cref="FreeBytes"/></param>
        public FileSessionHandler(EnvelopeConnection conn, int chunkSize = ProtocolInfo.FileChunkSize, PartRegistry parts = null,
            Func<string, long> freeBytes = null)
        {
            _conn = conn;
            _chunkSize = chunkSize;
            _parts = parts;
            _freeBytes = freeBytes ?? FreeBytes;
        }

        public static long FreeBytes(string path) { return new DriveInfo(Path.GetPathRoot(path)).AvailableFreeSpace; }

        private Task<Envelope> _next; // pending receive while a message is handled; null when RunAsync is not used (tests)

        /// <summary>The Console closed the session (or the connection broke) while a message is being handled.</summary>
        private bool PeerLeft
        {
            get { return _next != null && _next.IsCompleted && (_next.Status != TaskStatus.RanToCompletion || _next.Result == null); }
        }

        public async Task RunAsync(CancellationToken ct)
        {
            // The next receive is already pending while a message is handled: it answers the server's pings. Hashing a large
            // file takes minutes, and a side that stays silent for about 45 s is disconnected.
            _next = _conn.ReceiveAsync(ct);
            while (!ct.IsCancellationRequested)
            {
                var env = await _next.ConfigureAwait(false);
                if (env == null) return;
                _next = _conn.ReceiveAsync(ct);
                await HandleAsync(env, ct).ConfigureAwait(false);
            }
        }

        /// <summary>Never throws for a bad message: protocol errors are answered, I/O errors become Error payloads.</summary>
        public async Task HandleAsync(Envelope env, CancellationToken ct)
        {
            try
            {
                switch (env.Type)
                {
                    case MsgType.FileListRequest: await ListAsync(FileListRequest.Parser.ParseFrom(env.Payload), ct).ConfigureAwait(false); break;
                    case MsgType.FileUploadBegin: await UploadBeginAsync(FileUploadBegin.Parser.ParseFrom(env.Payload), ct).ConfigureAwait(false); break;
                    case MsgType.FileChunk: await ChunkAsync(FileChunk.Parser.ParseFrom(env.Payload), ct).ConfigureAwait(false); break;
                    case MsgType.FileDownloadBegin: await DownloadBeginAsync(FileDownloadBegin.Parser.ParseFrom(env.Payload), ct).ConfigureAwait(false); break;
                    case MsgType.FileChunkAck: await AckAsync(FileChunkAck.Parser.ParseFrom(env.Payload), ct).ConfigureAwait(false); break;
                    case MsgType.FileComplete: OnComplete(FileComplete.Parser.ParseFrom(env.Payload)); break;
                    case MsgType.FileError: OnPeerError(FileError.Parser.ParseFrom(env.Payload)); break;
                    case MsgType.FileOp: await OpAsync(FileOp.Parser.ParseFrom(env.Payload), ct).ConfigureAwait(false); break;
                    default: Log.Warn("file session: ignored message " + env.Type); break;
                }
            }
            catch (InvalidProtocolBufferException ex) { Log.Warn("file session: bad payload for " + env.Type, ex); }
        }

        // ---- list ----

        private async Task ListAsync(FileListRequest req, CancellationToken ct)
        {
            var resp = new FileListResponse { RequestId = req.RequestId, Path = req.Path };
            try
            {
                if (string.IsNullOrEmpty(req.Path)) AddDrives(resp.Entries);
                else
                {
                    var dir = PathGuard.Normalize(req.Path);
                    if (!Directory.Exists(dir)) throw new DirectoryNotFoundException("not found: " + dir);
                    AddDirectory(new DirectoryInfo(dir), req.Recursive, resp.Entries, resp.Skipped);
                }
                if (resp.CalculateSize() > ProtocolInfo.MaxMessageSize - 1024)
                {
                    // ponytail: one message per listing; paging would need a proto change.
                    resp.Entries.Clear();
                    resp.Skipped.Clear();
                    resp.Error = new Error { Code = "too_large", Message = "목록이 너무 큽니다. 하위 폴더를 나눠 요청하세요." };
                }
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                resp.Entries.Clear();
                resp.Skipped.Clear();
                resp.Error = ToError(ex);
            }
            await SendAsync(MsgType.FileListResponse, resp, ct).ConfigureAwait(false);
        }

        private static void AddDrives(ICollection<FileEntry> entries)
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                if (!d.IsReady) continue;
                entries.Add(new FileEntry { Name = d.Name, FullPath = d.Name, IsDirectory = true, Size = (ulong)d.TotalSize });
            }
        }

        /// <param name="skipped">recursive only: folders listed without (all of) their content</param>
        private static void AddDirectory(DirectoryInfo dir, bool recursive, ICollection<FileEntry> entries, ICollection<string> skipped)
        {
            foreach (var info in dir.EnumerateFileSystemInfos())
            {
                bool isDir = (info.Attributes & FileAttributes.Directory) != 0;
                entries.Add(new FileEntry
                {
                    Name = info.Name,
                    FullPath = info.FullName,
                    IsDirectory = isDir,
                    Size = isDir ? 0 : (ulong)((FileInfo)info).Length,
                    ModifiedUnixMs = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
                });
                if (!recursive || !isDir) continue;
                // Reparse points (junctions) are listed but not followed to avoid cycles.
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0) { skipped.Add(info.FullName); continue; }
                try { AddDirectory((DirectoryInfo)info, true, entries, skipped); }
                catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException) { skipped.Add(info.FullName); }
            }
        }

        // ---- upload ----

        private async Task UploadBeginAsync(FileUploadBegin req, CancellationToken ct)
        {
            var ready = new FileUploadReady { TransferId = req.TransferId };
            try
            {
                var path = PathGuard.Normalize(req.RemotePath);
                LinkGuard.CheckFolder(path);
                if (Directory.Exists(path)) throw new IOException("a directory exists at " + path);
                if (File.Exists(path) && !req.Overwrite) { ready.Error = new Error { Code = "exists", Message = "파일이 이미 있습니다: " + path }; }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    var part = path + PartSuffix;
                    var expected = req.Sha256Hex ?? "";
                    ulong have = File.Exists(part) ? (ulong)new FileInfo(part).Length : 0;
                    // A part of another file at this path (e.g. an older installer version) would only fail the final hash check.
                    if (File.Exists(part) && (have > req.Size || !PartBelongsTo(path, expected))) { LinkGuard.DeleteFile(part); have = 0; }
                    var needed = req.Size - have;
                    var free = _freeBytes(path);
                    if (needed > 0 && (ulong)Math.Max(free, 0) < needed)
                    {
                        ready.Error = new Error
                        {
                            Code = "disk_full",
                            Message = "원격 PC의 디스크 공간이 부족합니다: " + FormatMb(needed) + " 필요, " + FormatMb((ulong)Math.Max(free, 0)) + " 남음",
                        };
                    }
                    else
                    {
                        using (var record = LinkGuard.Open(path + PartShaSuffix, FileMode.OpenOrCreate))
                        {
                            record.SetLength(0);
                            var bytes = System.Text.Encoding.UTF8.GetBytes(expected);
                            record.Write(bytes, 0, bytes.Length);
                        }
                        if (_parts != null) _parts.Add(path);
                        _uploads[req.TransferId] = new Upload { Path = path, Size = req.Size, Sha = req.Sha256Hex ?? "" };
                        ready.ResumeOffset = have;
                    }
                }
            }
            catch (Exception ex) when (IsFileError(ex)) { ready.Error = ToError(ex); }
            await SendAsync(MsgType.FileUploadReady, ready, ct).ConfigureAwait(false);
            // Nothing left to send (empty file, or a fully transferred .rhpart from an interrupted run): finish now.
            Upload up;
            if (ready.Error == null && _uploads.TryGetValue(req.TransferId, out up) && ready.ResumeOffset == up.Size)
                await FinishUploadAsync(req.TransferId, up, ct).ConfigureAwait(false);
        }

        private static string FormatMb(ulong bytes) { return (bytes / (1024.0 * 1024)).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " MB"; }

        private static bool PartBelongsTo(string path, string sha256Hex)
        {
            var record = path + PartShaSuffix;
            return sha256Hex.Length > 0 && File.Exists(record)
                && string.Equals(File.ReadAllText(record).Trim(), sha256Hex.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        private async Task ChunkAsync(FileChunk chunk, CancellationToken ct)
        {
            Upload up;
            if (!_uploads.TryGetValue(chunk.TransferId, out up))
            {
                await SendFileErrorAsync(chunk.TransferId, "unknown_transfer", "알 수 없는 전송입니다.", ct).ConfigureAwait(false);
                return;
            }
            ulong next;
            try
            {
                var part = up.Path + PartSuffix;
                using (var fs = LinkGuard.Open(part, FileMode.OpenOrCreate))
                {
                    if ((ulong)fs.Length != chunk.Offset || chunk.Offset + (ulong)chunk.Data.Length > up.Size)
                    {
                        await SendFileErrorAsync(chunk.TransferId, "bad_offset", "offset mismatch: have " + fs.Length + ", got " + chunk.Offset, ct).ConfigureAwait(false);
                        return;
                    }
                    fs.Seek(0, SeekOrigin.End);
                    chunk.Data.WriteTo(fs);
                    next = (ulong)fs.Length;
                }
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                _uploads.Remove(chunk.TransferId);
                await SendAsync(MsgType.FileError, new FileError { TransferId = chunk.TransferId, Error = ToError(ex) }, ct).ConfigureAwait(false);
                return;
            }
            await SendAsync(MsgType.FileChunkAck, new FileChunkAck { TransferId = chunk.TransferId, NextOffset = next }, ct).ConfigureAwait(false);
            if (next == up.Size) await FinishUploadAsync(chunk.TransferId, up, ct).ConfigureAwait(false);
        }

        private async Task FinishUploadAsync(string transferId, Upload up, CancellationToken ct)
        {
            _uploads.Remove(transferId);
            var part = up.Path + PartSuffix;
            var done = new FileComplete { TransferId = transferId };
            try
            {
                LinkGuard.CheckFolder(part);
                if (up.Size == 0 && !File.Exists(part)) using (LinkGuard.Open(part, FileMode.OpenOrCreate)) { }
                done.Sha256Hex = Sha256File(part);
                if (!string.Equals(done.Sha256Hex, up.Sha, StringComparison.OrdinalIgnoreCase))
                {
                    LinkGuard.DeleteFile(part);
                    LinkGuard.DeleteFile(up.Path + PartShaSuffix);
                    done.Error = new Error { Code = "hash_mismatch", Message = "SHA-256 불일치. 다시 전송하세요." };
                }
                else
                {
                    LinkGuard.CheckFolder(up.Path); // again: hashing a large file takes minutes
                    LinkGuard.CheckNoHardLink(part);
                    // One step: a crash between deleting the old file and moving the part must not lose both.
                    if (File.Exists(up.Path)) File.Replace(part, up.Path, null, true);
                    else File.Move(part, up.Path);
                    done.Ok = true;
                }
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                done.Ok = !File.Exists(part) && AlreadyStored(up);
                if (done.Ok) done.Sha256Hex = up.Sha;
                else done.Error = ToError(ex);
            }
            if (done.Ok) ForgetPart(up.Path);
            Log.Info("file upload " + up.Path + " ok=" + done.Ok);
            await SendAsync(MsgType.FileComplete, done, ct).ConfigureAwait(false);
        }

        /// <summary>After a reconnect the check of the old session may still run on the same part, and stores the file first.</summary>
        private bool AlreadyStored(Upload up)
        {
            try
            {
                LinkGuard.CheckFolder(up.Path); // a refused path stays an error
                var stored = new FileInfo(up.Path);
                return stored.Exists && (ulong)stored.Length == up.Size
                    && string.Equals(Sha256File(up.Path), up.Sha, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (IsFileError(ex)) { Log.Warn("file upload: cannot check " + up.Path, ex); return false; }
        }

        /// <summary>The file is stored: a hash record that cannot be deleted now (another session may be deleting it) is left to the sweep.</summary>
        private void ForgetPart(string path)
        {
            try
            {
                LinkGuard.DeleteFile(path + PartShaSuffix);
                if (_parts != null) _parts.Remove(path);
            }
            catch (Exception ex) when (IsFileError(ex)) { Log.Warn("file upload: cannot delete the hash record of " + path, ex); }
        }

        // ---- download ----

        private async Task DownloadBeginAsync(FileDownloadBegin req, CancellationToken ct)
        {
            var info = new FileDownloadInfo { TransferId = req.TransferId, RemotePath = req.RemotePath };
            try
            {
                var path = PathGuard.Normalize(req.RemotePath);
                if (!File.Exists(path)) throw new FileNotFoundException("not found: " + path);
                info.RemotePath = path;
                using (var fs = OpenRead(path))
                {
                    info.Size = (ulong)fs.Length; // not FileInfo.Length: that is 0 for a symbolic link
                    if (req.Offset > info.Size) info.Error = new Error { Code = "bad_offset", Message = "offset이 파일 크기보다 큽니다." };
                    else info.Sha256Hex = Sha256(fs, (long)info.Size);
                }
            }
            catch (Exception ex) when (IsFileError(ex)) { info.Error = ToError(ex); }
            await SendAsync(MsgType.FileDownloadInfo, info, ct).ConfigureAwait(false);
            if (info.Error != null) return;
            _downloads[req.TransferId] = new Download { Path = info.RemotePath, Size = info.Size };
            await SendChunkAsync(req.TransferId, req.Offset, ct).ConfigureAwait(false);
        }

        private async Task AckAsync(FileChunkAck ack, CancellationToken ct)
        {
            if (!_downloads.ContainsKey(ack.TransferId)) return;
            await SendChunkAsync(ack.TransferId, ack.NextOffset, ct).ConfigureAwait(false);
        }

        private async Task SendChunkAsync(string transferId, ulong offset, CancellationToken ct)
        {
            var dl = _downloads[transferId];
            if (offset >= dl.Size) return; // all sent; Console verifies and sends FileComplete
            var chunk = new FileChunk { TransferId = transferId, Offset = offset };
            try
            {
                using (var fs = OpenRead(dl.Path))
                {
                    fs.Seek((long)offset, SeekOrigin.Begin);
                    var buf = new byte[(int)Math.Min((ulong)_chunkSize, dl.Size - offset)];
                    int n = 0, r;
                    while (n < buf.Length && (r = fs.Read(buf, n, buf.Length - n)) > 0) n += r;
                    if (n < buf.Length) throw new FileChangedException();
                    chunk.Data = ByteString.CopyFrom(buf);
                }
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                _downloads.Remove(transferId);
                await SendAsync(MsgType.FileError, new FileError { TransferId = transferId, Error = ToError(ex) }, ct).ConfigureAwait(false);
                return;
            }
            await SendAsync(MsgType.FileChunk, chunk, ct).ConfigureAwait(false);
        }

        private void OnComplete(FileComplete c)
        {
            Download dl;
            if (_downloads.TryGetValue(c.TransferId, out dl)) Log.Info("file download " + dl.Path + " ok=" + c.Ok);
            _downloads.Remove(c.TransferId);
        }

        private void OnPeerError(FileError e)
        {
            Log.Warn("file session: peer error " + e.TransferId + " " + (e.Error == null ? "" : e.Error.Code));
            _downloads.Remove(e.TransferId);
            _uploads.Remove(e.TransferId); // .rhpart is kept for resume
        }

        // ---- ops ----

        private async Task OpAsync(FileOp op, CancellationToken ct)
        {
            var result = new FileOpResult { RequestId = op.RequestId };
            try
            {
                var path = PathGuard.Normalize(op.Path);
                switch (op.Kind)
                {
                    case FileOpKind.Mkdir: LinkGuard.CheckFolder(path); Directory.CreateDirectory(path); break;
                    case FileOpKind.Delete: Delete(path, op.Recursive); break;
                    case FileOpKind.Rename: Rename(path, PathGuard.Normalize(op.NewPath)); break;
                    case FileOpKind.Zip: result.Error = Zip(path, op.Paths, ct); break;
                    default: throw new ArgumentException("unknown op " + op.Kind);
                }
                result.Ok = result.Error == null;
            }
            catch (Exception ex) when (IsFileError(ex)) { result.Error = ToError(ex); }
            Log.Info("file op " + op.Kind + " " + op.Path + " ok=" + result.Ok);
            if (PeerLeft) return; // nobody to answer
            await SendAsync(MsgType.FileOpResult, result, ct).ConfigureAwait(false);
        }

        /// <summary>Can take long, so it stops when the Console leaves (that is how it is cancelled) or the service stops.</summary>
        private Error Zip(string target, IEnumerable<string> paths, CancellationToken ct)
        {
            var sources = new List<string>();
            foreach (var p in paths)
            {
                var source = PathGuard.Normalize(p);
                if (Path.GetPathRoot(source) == source) throw new ArgumentException("refusing to pack a whole drive: " + source);
                sources.Add(source);
            }
            if (sources.Count == 0) throw new ArgumentException("nothing to pack");
            LinkGuard.CheckFolder(target);
            if (File.Exists(target) || Directory.Exists(target)) return new Error { Code = "exists", Message = target };
            // Registered like an unfinished upload: if the service dies meanwhile, the sweep deletes the leftover.
            var part = target + "." + Guid.NewGuid().ToString("N");
            if (_parts != null) _parts.Add(part);
            try
            {
                ZipPacker.Create(sources, target, part + PartSuffix, (path, done, total) =>
                {
                    if (ct.IsCancellationRequested || PeerLeft) throw new IOException("zip cancelled");
                    LinkGuard.CheckFolder(target); // listing and packing take long
                });
            }
            finally { if (_parts != null && !File.Exists(part + PartSuffix)) _parts.Remove(part); }
            return null;
        }

        private static void Delete(string path, bool recursive)
        {
            if (Path.GetPathRoot(path) == path) throw new ArgumentException("refusing to delete a whole drive: " + path);
            if (File.Exists(path)) LinkGuard.DeleteFile(path);
            else if (Directory.Exists(path))
            {
                LinkGuard.CheckFolder(path);
                Directory.Delete(path, recursive); // of a link: only the link; links inside are not followed either
            }
            else throw new FileNotFoundException("not found: " + path);
        }

        private static void Rename(string path, string newPath)
        {
            LinkGuard.CheckFolder(path);
            LinkGuard.CheckFolder(newPath);
            if (File.Exists(path)) File.Move(path, newPath);
            else if (Directory.Exists(path)) Directory.Move(path, newPath);
            else throw new FileNotFoundException("not found: " + path);
        }

        // ---- helpers ----

        private static FileStream OpenRead(string path)
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }

        private static string Sha256File(string path)
        {
            using (var fs = OpenRead(path)) return Sha256(fs, fs.Length);
        }

        /// <summary>SHA-256 of the first <paramref name="length"/> bytes: a log file may grow meanwhile.</summary>
        /// <exception cref="FileChangedException">the file is shorter</exception>
        public static string Sha256(Stream fs, long length)
        {
            using (var sha = SHA256.Create())
            {
                var buf = new byte[81920];
                for (long left = length; left > 0;)
                {
                    int n = fs.Read(buf, 0, (int)Math.Min(buf.Length, left));
                    if (n == 0) throw new FileChangedException();
                    sha.TransformBlock(buf, 0, n, null, 0);
                    left -= n;
                }
                sha.TransformFinalBlock(buf, 0, 0);
                return BitConverter.ToString(sha.Hash).Replace("-", "");
            }
        }

        private Task SendAsync(MsgType type, IMessage msg, CancellationToken ct) { return _conn.SendAsync(type, msg, ct); }

        private Task SendFileErrorAsync(string transferId, string code, string message, CancellationToken ct)
        {
            return SendAsync(MsgType.FileError, new FileError { TransferId = transferId, Error = new Error { Code = code, Message = message } }, ct);
        }

        private static bool IsFileError(Exception ex)
        {
            return ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException
                || ex is System.Security.SecurityException;
        }

        private const int DiskFullHResult = unchecked((int)0x80070070);

        public static Error ToError(Exception ex)
        {
            string code;
            if (ex is FileNotFoundException || ex is DirectoryNotFoundException) code = "not_found";
            else if (ex is UnauthorizedAccessException || ex is System.Security.SecurityException) code = "access_denied";
            else if (ex is ArgumentException || ex is NotSupportedException) code = "invalid_path";
            else if (ex is ZipSourceException) code = "zip_source"; // the message names the file
            else if (ex is LinkedPathException) code = "linked_path"; // the message names the real folder
            else if (ex is FileChangedException) code = "file_changed";
            else if (ex.HResult == DiskFullHResult) code = "disk_full";
            else code = "io_error";
            return new Error { Code = code, Message = ex.Message };
        }
    }
}
