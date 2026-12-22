using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Console.Services;

public enum ConflictChoice { Overwrite, Skip, Cancel }

public interface IDialogService
{
    /// <summary>A file is already there. <paramref name="several"/> adds "모두 적용"; ForAll tells whether it was checked.</summary>
    (ConflictChoice Choice, bool ForAll) AskConflict(string path, bool several);
    /// <param name="defaultNo">For what cannot be undone: 아니요 has the focus, so a stray Enter changes nothing.</param>
    bool Confirm(string message, string title, bool defaultNo = false);
    void Info(string message, string title = "RemoteHub");
    void Error(string message, string title = "오류");
    /// <summary>Returns null when cancelled.</summary>
    string? Prompt(string title, string label, string defaultValue = "", bool isPassword = false);
    /// <summary>
    /// Asks until <paramref name="check"/> returns null. Its text is shown in the dialog, which stays open with the box emptied
    /// and focused. Returns null when cancelled.
    /// </summary>
    string? PromptPassword(string title, string label, Func<string, Task<string?>> check);
    /// <summary>전체, or any of the groups. Returns null when cancelled.</summary>
    Models.ReleaseTarget? PickReleaseTarget(IReadOnlyList<Models.NamedItem> groups, Models.ReleaseTarget current);
    /// <param name="filter">Same format as OpenFileDialog.Filter.</param>
    string[]? PickFiles(string filter);
    string? PickFolder();
    void CopyText(string text);
}

public interface IWindowService
{
    void OpenViewer(AppSession session, Logic.DeviceRow device, SessionMode mode, int monitor);
    void OpenFiles(AppSession session, Logic.DeviceRow device);
    void OpenTerminal(AppSession session, Logic.DeviceRow device);
    void OpenAdmin(AppSession session);
    void OpenMonitoring(AppSession session, System.Collections.ObjectModel.ObservableCollection<Logic.DeviceRow> devices);
}

/// <summary>Everything one logged-in console needs: REST client, /ws/console, relay opener. Raises <see cref="Expired"/> once on 401.</summary>
public sealed class AppSession : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private int _expired;

    public ConsoleSettings Settings { get; }
    public ApiClient Api { get; }
    public ControlConnection Control { get; }
    public string Login { get; }
    public string Role { get; }
    public bool IsAdmin => string.Equals(Role, "Admin", StringComparison.OrdinalIgnoreCase);

    /// <summary>Marshals a callback to the UI thread. Replaced by the app; tests run inline.</summary>
    public Action<Action> Post { get; set; } = a => a();

    public event Action? Expired;

    /// <summary>Opens relay sockets; replaceable so tests can run without a server.</summary>
    internal Func<string, Channel, CancellationToken, Task<EnvelopeConnection>> RelayOpener { get; set; }

    /// <param name="control">Tests inject a control connection; the app connects /ws/console with the pinned certificate.</param>
    public AppSession(ConsoleSettings settings, ApiClient api, string login, string role, ControlConnection? control = null)
    {
        Settings = settings;
        Api = api;
        Login = login;
        Role = role;
        RelayOpener = ConnectRelayAsync;
        Control = control ?? new ControlConnection(async ct =>
            await WsClient.ConnectAsync(settings.ToWebSocketUri("/ws/console"), AuthHeaders(), settings.NormalizedPin, ct));
        Api.Unauthorized += NotifyExpired;
        Control.Unauthorized += NotifyExpired;
    }

    private Dictionary<string, string> AuthHeaders() => new() { ["Authorization"] = "Bearer " + Api.Token };

    private async Task<EnvelopeConnection> ConnectRelayAsync(string sessionId, Channel channel, CancellationToken ct)
    {
        var uri = Settings.ToWebSocketUri("/ws/relay?session_id=" + Uri.EscapeDataString(sessionId));
        var ws = await WsClient.ConnectAsync(uri, AuthHeaders(), Settings.NormalizedPin, ct);
        return new EnvelopeConnection(ws, channel, sessionId);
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
        Expired = null;   // a 401 queued before logout/close must not reach the next login
        Api.Unauthorized -= NotifyExpired;
        Control.Unauthorized -= NotifyExpired;
        _cts.Cancel();
        Api.Dispose();
    }
}
