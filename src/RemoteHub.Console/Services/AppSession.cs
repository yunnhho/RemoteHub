using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Console.Services;

public interface IDialogService
{
    bool Confirm(string message, string title);
    void Info(string message, string title = "RemoteHub");
    void Error(string message, string title = "오류");
    /// <summary>Returns null when cancelled.</summary>
    string? Prompt(string title, string label, string defaultValue = "", bool isPassword = false);
    string[]? PickFiles();
    string? PickFolder();
    void CopyText(string text);
}

public interface IWindowService
{
    void OpenViewer(AppSession session, Logic.DeviceRow device, SessionMode mode, int monitor);
    void OpenFiles(AppSession session, Logic.DeviceRow device);
    void OpenAdmin(AppSession session);
}

/// <summary>Everything one logged-in console needs: REST client, /ws/console, relay opener. Raises <see cref="Expired"/> once on 401.</summary>
public sealed class AppSession : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private int _expired;

    public ConsoleSettings Settings { get; }
    public ApiClient Api { get; }
    public ControlConnection Control { get; }
    public Connections Connections { get; }
    public string Login { get; }
    public string Role { get; }
    public bool IsAdmin => string.Equals(Role, "Admin", StringComparison.OrdinalIgnoreCase);

    /// <summary>Marshals a callback to the UI thread. Replaced by the app; tests run inline.</summary>
    public Action<Action> Post { get; set; } = a => a();

    public event Action? Expired;

    /// <summary>Opens relay sockets; replaceable so tests can run without a server.</summary>
    internal Func<string, Channel, CancellationToken, Task<EnvelopeConnection>> RelayOpener { get; set; }

    public AppSession(ConsoleSettings settings, ApiClient api, string login, string role)
        : this(settings, api, login, role, null) { }

    internal AppSession(ConsoleSettings settings, ApiClient api, string login, string role, ControlConnection? control)
    {
        Settings = settings;
        Api = api;
        Login = login;
        Role = role;
        Connections = new Connections(settings, () => api.Token);
        RelayOpener = Connections.ConnectRelayAsync;
        Control = control ?? new ControlConnection(Connections.ConnectConsoleAsync);
        Api.Unauthorized += NotifyExpired;
        Control.Unauthorized += NotifyExpired;
    }

    public void StartControl() => _ = Control.RunAsync(_cts.Token);

    public void NotifyExpired()
    {
        if (Interlocked.Exchange(ref _expired, 1) == 0) Post(() => Expired?.Invoke());
    }

    /// <summary>Opens a relay WebSocket; a 401 handshake means the admin token expired.</summary>
    public async Task<EnvelopeConnection> OpenRelayAsync(string sessionId, Channel channel, CancellationToken ct)
    {
        try { return await RelayOpener(sessionId, channel, ct); }
        catch (WsHandshakeException ex) when (ex.StatusCode == 401)
        {
            NotifyExpired();
            throw;
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        Api.Dispose();
    }
}
