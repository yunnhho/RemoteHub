using Google.Protobuf;
using RemoteHub.Protocol;

namespace RemoteHub.Server.Realtime;

/// <param name="Refusal">
/// Set for writes on the field PC (upload, file operation): they must not happen unaudited. When the audit row cannot
/// be written the message is dropped and this answer goes back to the console instead.
/// </param>
public sealed record AuditEntry(string Action, object Detail, (MsgType Type, IMessage Message)? Refusal = null);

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
        if (fromAgent) return (true, FromAgent(s, env));
        if (s.Mode == SessionMode.View && (Envelopes.IsInput(env.Type) || IsFileType(env.Type))) return (false, null);
        if (Envelopes.IsInput(env.Type)) s.MarkInput();
        return (true, FromConsole(s, env));
    }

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
                        (MsgType.FileUploadReady, new FileUploadReady { TransferId = up.TransferId, Error = AuditUnavailable }));
                case MsgType.FileOp:
                    var op = env.Unpack(FileOp.Parser);
                    return new AuditEntry("file.op", new { sessionId = s.Id, kind = op.Kind.ToString(), path = op.Path, newPath = op.NewPath, op.Recursive },
                        (MsgType.FileOpResult, new FileOpResult { RequestId = op.RequestId, Error = AuditUnavailable }));
                case MsgType.FileComplete:
                    return Complete(s.Id, env, "console");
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
                        : new AuditEntry("file.download", new { sessionId = s.Id, path = info.RemotePath, size = info.Size, sha256 = info.Sha256Hex });
                case MsgType.FileComplete:
                    return Complete(s.Id, env, "agent");
                default:
                    return null;
            }
        }
        catch (InvalidProtocolBufferException)
        {
            return null;
        }
    }

    private static AuditEntry Complete(Guid sessionId, Envelope env, string reporter)
    {
        var c = env.Unpack(FileComplete.Parser);
        return new AuditEntry("file.complete", new { sessionId, transferId = c.TransferId, c.Ok, sha256 = c.Sha256Hex, reporter, error = c.Error?.Code });
    }
}
