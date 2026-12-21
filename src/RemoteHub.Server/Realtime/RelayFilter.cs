using Google.Protobuf;
using RemoteHub.Protocol;

namespace RemoteHub.Server.Realtime;

/// <param name="Refusal">
/// Set for writes on the field PC (upload, file operation): they must not happen unaudited. When the audit row cannot
/// be written the message is dropped and this answer goes back to the console instead.
/// </param>
/// <param name="Transfer">
/// Set for the ordinary steps of an upload/download, which a <see cref="FileJob"/> records as a whole. Failures, deletes,
/// renames and zips never are. Path is null when the message has none (it only ends a file that began before).
/// </param>
public sealed record AuditEntry(string Action, object Detail, (MsgType Type, IMessage Message)? Refusal = null,
    (string Direction, string? Path, string TransferId)? Transfer = null);

/// <summary>
/// Relay inspection (SV-05/SV-06): payloads pass through untouched; the relay only drops input in view mode
/// and extracts audit metadata (monitor switches, file names/sizes/hashes).
/// </summary>
public static class RelayFilter
{
    public static (bool Forward, AuditEntry? Audit) Inspect(RelaySession s, bool fromAgent, byte[] message)
    {
        Envelope env;
        try
        {
            env = Envelope.Parser.ParseFrom(message);
        }
        catch (InvalidProtocolBufferException)
        {
            return (false, null);
        }
        // Mode changes come from the server only; a control request is answered by the server, never forwarded.
        if (env.Type is MsgType.SessionMode or MsgType.ControlRequest) return (false, null);
        // Shell messages only inside a terminal session (Admin only): no other session may reach the agent's shell.
        if (IsTerminalType(env.Type) && s.Kind != SessionKind.Terminal) return (false, null);
        if (fromAgent) return (true, FromAgent(s, env));
        if (s.Mode == SessionMode.View && (Envelopes.IsInput(env.Type) || IsFileType(env.Type))) return (false, null);
        if (Envelopes.IsInput(env.Type)) s.MarkInput();
        var entry = FromConsole(s, env);
        // Writes on the field PC always carry an audit entry; one that cannot be parsed (or an oversized line) is dropped.
        if (entry is null && MustAudit(env.Type)) return (false, null);
        return (true, entry);
    }

    private static bool MustAudit(MsgType t) => t is MsgType.FileUploadBegin or MsgType.FileOp or MsgType.TerminalOpen or MsgType.TerminalInput;

    private static Error AuditUnavailable => new() { Code = "audit_unavailable", Message = "감사 기록을 남길 수 없어 실행하지 않았습니다." };

    /// <summary>Console asked to get control back (handled by the relay, see <see cref="SessionManager.RegainControlAsync"/>).</summary>
    public static bool IsControlRequest(byte[] message)
    {
        try
        {
            return Envelope.Parser.ParseFrom(message).Type == MsgType.ControlRequest;
        }
        catch (InvalidProtocolBufferException)
        {
            return false;
        }
    }

    private static bool IsFileType(MsgType t) => (int)t >= 300 && (int)t < 400;
    private const int MaxAuditedPaths = 50; // zip of many files: the count tells the rest

    private static bool IsTerminalType(MsgType t) => (int)t >= 400 && (int)t < 500;

    private static AuditEntry? FromConsole(RelaySession s, Envelope env)
    {
        try
        {
            switch (env.Type)
            {
                case MsgType.StreamSettings:
                    var settings = env.Unpack(StreamSettings.Parser);
                    if (settings.Monitor == s.Monitor) return null;
                    var from = s.Monitor;
                    s.Monitor = settings.Monitor;
                    return new AuditEntry("session.monitor_switch", new { sessionId = s.Id, from, to = settings.Monitor });
                case MsgType.FileUploadBegin:
                    var up = env.Unpack(FileUploadBegin.Parser);
                    return new AuditEntry("file.upload", new { sessionId = s.Id, path = up.RemotePath, size = up.Size, sha256 = up.Sha256Hex, up.Overwrite },
                        (MsgType.FileUploadReady, new FileUploadReady { TransferId = up.TransferId, Error = AuditUnavailable }),
                        (FileJobs.Upload, up.RemotePath, up.TransferId));
                case MsgType.FileOp:
                    var op = env.Unpack(FileOp.Parser);
                    return new AuditEntry("file.op", new { sessionId = s.Id, kind = op.Kind.ToString(), path = op.Path, newPath = op.NewPath, op.Recursive,
                            sources = op.Paths.Take(MaxAuditedPaths), sourceCount = op.Paths.Count },
                        (MsgType.FileOpResult, new FileOpResult { RequestId = op.RequestId, Error = AuditUnavailable }),
                        op.Kind == FileOpKind.Mkdir ? (FileJobs.Upload, op.Path, op.RequestId) : null);
                case MsgType.FileComplete:
                    return Complete(s.Id, env, "console", FileJobs.Download);
                case MsgType.TerminalOpen:
                    var open = env.Unpack(TerminalOpen.Parser);
                    return new AuditEntry("terminal.open", new { sessionId = s.Id, shell = open.Shell.ToString() },
                        (MsgType.TerminalExit, new TerminalExit { ExitCode = -1, Error = AuditUnavailable }));
                case MsgType.TerminalInput:
                    var input = env.Unpack(TerminalInput.Parser);
                    if (input.Text.Length > ProtocolInfo.MaxTerminalInputChars) return null;
                    return new AuditEntry("terminal.input", new { sessionId = s.Id, input.Text },
                        (MsgType.TerminalOutput, new TerminalOutput { Text = "[" + AuditUnavailable.Message + "]\r\n" }));
                default:
                    return null;
            }
        }
        catch (InvalidProtocolBufferException)
        {
            return null;
        }
    }

    private static AuditEntry? FromAgent(RelaySession s, Envelope env)
    {
        try
        {
            switch (env.Type)
            {
                case MsgType.FileDownloadInfo:
                    var info = env.Unpack(FileDownloadInfo.Parser);
                    return info.Error is not null ? null
                        : new AuditEntry("file.download", new { sessionId = s.Id, path = info.RemotePath, size = info.Size, sha256 = info.Sha256Hex },
                            Transfer: (FileJobs.Download, info.RemotePath, info.TransferId));
                case MsgType.FileComplete:
                    return Complete(s.Id, env, "agent", FileJobs.Upload);
                default:
                    return null;
            }
        }
        catch (InvalidProtocolBufferException)
        {
            return null;
        }
    }

    private static AuditEntry Complete(Guid sessionId, Envelope env, string reporter, string direction)
    {
        var c = env.Unpack(FileComplete.Parser);
        return new AuditEntry("file.complete", new { sessionId, transferId = c.TransferId, c.Ok, sha256 = c.Sha256Hex, reporter, error = c.Error?.Code },
            Transfer: c.Ok ? (direction, null, c.TransferId) : null);
    }
}
