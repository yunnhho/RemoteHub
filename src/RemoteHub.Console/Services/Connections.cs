using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Console.Services;

/// <summary>Opens authenticated, cert-pinned WebSockets. One place so every window shares the same pinning rules.</summary>
public sealed class Connections
{
    private readonly ConsoleSettings _settings;
    private readonly Func<string?> _token;

    public Connections(ConsoleSettings settings, Func<string?> token)
    {
        _settings = settings;
        _token = token;
    }

    private Dictionary<string, string> Headers() => new() { ["Authorization"] = "Bearer " + _token() };

    public async Task<IMessageTransport> ConnectConsoleAsync(CancellationToken ct) =>
        await WsClient.ConnectAsync(_settings.ToWebSocketUri("/ws/console"), Headers(), _settings.NormalizedPin, ct);

    public async Task<EnvelopeConnection> ConnectRelayAsync(string sessionId, Channel channel, CancellationToken ct)
    {
        var uri = _settings.ToWebSocketUri("/ws/relay?session_id=" + Uri.EscapeDataString(sessionId));
        var ws = await WsClient.ConnectAsync(uri, Headers(), _settings.NormalizedPin, ct);
        return new EnvelopeConnection(ws, channel, sessionId);
    }
}
