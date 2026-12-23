using System.Collections.Concurrent;
using Google.Protobuf;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Console.Services;

public sealed class ControlException : Exception
{
    public string Code { get; }
    public ControlException(string code, string message) : base(message) { Code = code; }
}

public static class Backoff
{
    /// <summary>1s, 2s, 4s ... capped at 30s.</summary>
    public static TimeSpan Delay(int attempt) => TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, Math.Min(attempt, 10))));
}

public static class ErrorText
{
    /// <summary>Friendly Korean text for SessionEnd.reason.</summary>
    public static string SessionEndReason(string reason) => reason switch
    {
        "no_user_session" => "장비에 로그인한 사용자가 없어 화면을 볼 수 없습니다.",
        "helper_failed" => "장비에서 화면 캡처 프로그램을 시작하지 못했습니다.",
        "timeout" => "장비가 제시간에 응답하지 않아 세션이 종료되었습니다.",
        "peer_disconnected" => "상대방 연결이 끊어져 세션이 종료되었습니다.",
        "reboot" => "장비가 재부팅되어 세션이 종료되었습니다.",
        // also a group move, fewer rights, a disabled account, a logout
        "revoked" => "접속 권한이 바뀌었거나 장비 인증이 폐기되어 세션이 종료되었습니다.",
        "taken_over" => "다른 관리자가 제어권을 가져가 세션이 종료되었습니다.",
        "agent_offline" => "장비가 30초 넘게 응답하지 않아 세션이 종료되었습니다.",
        "audit_unavailable" => "서버가 감사 기록을 남길 수 없어 세션을 열지 않았습니다.",
        "closed" => "세션이 종료되었습니다.",
        _ => "알 수 없는 이유로 세션이 종료되었습니다.",
    };

    /// <summary>The server names the control holder ("kim 님이 제어 중입니다.") when it knows one.</summary>
    private static string BusyText(string? holderMessage) =>
        (holderMessage != null && holderMessage.Contains("님이 제어 중") ? holderMessage : "이미 다른 제어 세션이 사용 중입니다.")
        + " " + OrView + "잠시 후 다시 시도하세요.";

    /// <summary>Left out where the user is back in view already.</summary>
    public const string OrView = "보기 모드로 접속하거나 ";

    /// <summary>"busy" as the answer to a view request.</summary>
    public const string ViewLimitText = "이 장비를 보는 접속 수가 한도에 도달했습니다. 열려 있는 다른 보기 창을 닫거나 잠시 후 다시 시도하세요.";

    public static string ToKorean(Error? e)
    {
        if (e == null) return "알 수 없는 오류가 발생했습니다.";
        return e.Code switch
        {
            "busy" => BusyText(e.Message),
            "offline" => "장비가 오프라인입니다.",
            "forbidden" => "이 작업을 수행할 권한이 없습니다.",
            "not_found" => "대상을 찾을 수 없습니다.",
            "revoked" => "폐기된 장비입니다. 다시 사용하려면 새 등록 코드로 Agent를 등록하세요.",
            "timeout" => "장비가 제시간에 응답하지 않았습니다.",
            "no_user_session" => "장비에 로그인한 사용자가 없어 화면을 볼 수 없습니다.",
            "access_denied" => "원격 장비에서 접근이 거부되었습니다.",
            "invalid_path" => "경로가 올바르지 않습니다. (X:\\ 형식의 절대 경로만 사용할 수 있습니다)",
            "io_error" => "원격 장비에서 파일 입출력 오류가 발생했습니다.",
            "exists" => "이미 같은 이름이 존재합니다.",
            "hash_mismatch" => "무결성 검증 실패: SHA-256이 일치하지 않습니다.",
            "bad_offset" => "전송 위치가 일치하지 않습니다. 다시 시도하세요.",
            "unknown_transfer" => "알 수 없는 전송입니다. 다시 시도하세요.",
            "too_large" => "파일이 너무 큽니다.",
            "audit_unavailable" => "서버가 감사 기록을 남길 수 없어 실행하지 않았습니다. 잠시 후 다시 시도하세요.",
            "disk_full" => string.IsNullOrWhiteSpace(e.Message) ? "원격 PC의 디스크 공간이 부족합니다." : e.Message,
            _ => string.IsNullOrWhiteSpace(e.Message) || e.Message == e.Code ? "알 수 없는 오류가 발생했습니다." : e.Message,
        };
    }
}

/// <summary>/ws/console: pushes DeviceStatus, correlates request/response messages by request_id, reconnects with backoff.</summary>
public sealed class ControlConnection
{
    private readonly Func<CancellationToken, Task<IMessageTransport>> _connect;
    private readonly Func<int, TimeSpan> _backoff;
    private readonly TimeSpan _requestTimeout;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<Envelope>> _pending = new();
    private EnvelopeConnection? _conn;

    public event Action<DeviceStatus>? DeviceStatusReceived;
    public event Action<SessionEnd>? SessionEnded;
    public event Action<bool>? ConnectionChanged;
    public event Action? Unauthorized;

    public bool IsConnected => _conn != null;

    public ControlConnection(Func<CancellationToken, Task<IMessageTransport>> connect,
        Func<int, TimeSpan>? backoff = null, TimeSpan? requestTimeout = null)
    {
        _connect = connect;
        _backoff = backoff ?? Backoff.Delay;
        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(30);
    }

    /// <summary>Runs until cancelled or the server rejects the token (then raises <see cref="Unauthorized"/>).</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        int attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var transport = await _connect(ct);
                attempt = 0;
                await PumpAsync(new EnvelopeConnection(transport, Channel.Control), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (WsHandshakeException ex) when (ex.StatusCode == 401)
            {
                Unauthorized?.Invoke();
                return;
            }
            catch (Exception ex) when (ex is IOException or WsHandshakeException or System.Net.Sockets.SocketException
                                           or System.Security.Authentication.AuthenticationException or ObjectDisposedException
                                           or Google.Protobuf.InvalidProtocolBufferException)
            {
                // transient: fall through to backoff
            }
            try { await Task.Delay(_backoff(attempt++), ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task PumpAsync(EnvelopeConnection conn, CancellationToken ct)
    {
        _conn = conn;
        ConnectionChanged?.Invoke(true);
        try
        {
            while (true)
            {
                var env = await conn.ReceiveAsync(ct);
                if (env == null) return;
                Dispatch(env);
            }
        }
        finally
        {
            _conn = null;
            FailPending(new ControlException("disconnected", "서버와의 연결이 끊어졌습니다."));
            conn.Dispose();
            ConnectionChanged?.Invoke(false);
        }
    }

    private void Dispatch(Envelope env)
    {
        switch (env.Type)
        {
            case MsgType.DeviceStatus: DeviceStatusReceived?.Invoke(env.Unpack(DeviceStatus.Parser)); break;
            case MsgType.SessionEnd: SessionEnded?.Invoke(env.Unpack(SessionEnd.Parser)); break;
            case MsgType.SessionResponse: Complete(env.Unpack(SessionResponse.Parser).RequestId, env); break;
            case MsgType.CommandResult: Complete(env.Unpack(CommandResult.Parser).RequestId, env); break;
            case MsgType.ThumbnailResult: Complete(env.Unpack(ThumbnailResult.Parser).RequestId, env); break;
            case MsgType.Error: Complete(env.Unpack(Error.Parser).RequestId, env); break;
        }
    }

    private void Complete(string requestId, Envelope env)
    {
        if (_pending.TryRemove(requestId, out var tcs)) tcs.TrySetResult(env);
    }

    private void FailPending(Exception ex)
    {
        foreach (var key in _pending.Keys)
            if (_pending.TryRemove(key, out var tcs)) tcs.TrySetException(ex);
    }

    private async Task<Envelope> RequestAsync(MsgType type, IMessage payload, string requestId, CancellationToken ct)
    {
        var conn = _conn ?? throw new ControlException("disconnected", "서버와 연결되어 있지 않습니다. 잠시 후 다시 시도하세요.");
        var tcs = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[requestId] = tcs;
        try
        {
            try { await conn.SendAsync(type, payload, ct); }
            catch (Exception ex) when (ex is ObjectDisposedException or IOException or System.Net.Sockets.SocketException
                                           or System.Net.WebSockets.WebSocketException or WsHandshakeException)
            {
                throw new ControlException("disconnected", "서버와의 연결이 끊어졌습니다.");
            }
            Envelope env;
            try { env = await tcs.Task.WaitAsync(_requestTimeout, ct); }
            catch (TimeoutException) { throw new ControlException("timeout", "서버 응답 시간이 초과되었습니다."); }
            if (env.Type == MsgType.Error) throw new ControlException(env.Unpack(Error.Parser).Code, ErrorText.ToKorean(env.Unpack(Error.Parser)));
            return env;
        }
        finally { _pending.TryRemove(requestId, out _); }
    }

    private static string NewId() => Guid.NewGuid().ToString("N");

    /// <param name="takeover">Admin only: end the current control session instead of getting "busy".</param>
    public async Task<SessionResponse> RequestSessionAsync(string deviceId, SessionKind kind, SessionMode mode, int monitor,
        CancellationToken ct = default, bool takeover = false)
    {
        var id = NewId();
        var env = await RequestAsync(MsgType.SessionRequest,
            new SessionRequest { RequestId = id, DeviceId = deviceId, Kind = kind, Mode = mode, Monitor = monitor, Takeover = takeover }, id, ct);
        return env.Unpack(SessionResponse.Parser);
    }

    public async Task<CommandResult> PowerAsync(string deviceId, PowerAction action, CancellationToken ct = default)
    {
        var id = NewId();
        var env = await RequestAsync(MsgType.PowerCommand, new PowerCommand { RequestId = id, DeviceId = deviceId, Action = action }, id, ct);
        return env.Unpack(CommandResult.Parser);
    }

    public async Task<CommandResult> SasAsync(string deviceId, CancellationToken ct = default)
    {
        var id = NewId();
        var env = await RequestAsync(MsgType.SasRequest, new SasRequest { RequestId = id, DeviceId = deviceId }, id, ct);
        return env.Unpack(CommandResult.Parser);
    }

    public async Task<ThumbnailResult> ThumbnailsAsync(string deviceId, int maxWidth = 320, CancellationToken ct = default)
    {
        var id = NewId();
        var env = await RequestAsync(MsgType.ThumbnailRequest,
            new ThumbnailRequest { RequestId = id, DeviceId = deviceId, MaxWidth = maxWidth }, id, ct);
        return env.Unpack(ThumbnailResult.Parser);
    }
}
