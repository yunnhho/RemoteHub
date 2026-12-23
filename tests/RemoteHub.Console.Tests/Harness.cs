using Google.Protobuf;
using RemoteHub.Console.Logic;
using RemoteHub.Console.Models;
using RemoteHub.Console.Services;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Console.Tests;

internal sealed class FakeDialogs : IDialogService
{
    public bool ConfirmResult = true;
    public Queue<string?> Prompts = new();
    public string[]? Files;
    public string? Folder;
    public List<string> Errors = new();
    public List<string> Infos = new();
    public List<string> Copied = new();
    public List<string> Confirms = new();

    public Queue<(ConflictChoice, bool)> ConflictAnswers = new();
    public List<(string Path, bool Several)> Conflicts = new();
    public (ConflictChoice Choice, bool ForAll) AskConflict(string path, bool several) { Conflicts.Add((path, several)); return ConflictAnswers.Dequeue(); }
    /// <summary>The questions whose default button is 아니요.</summary>
    public List<string> DefaultNo = new();
    /// <summary>What happens while a question is open.</summary>
    public Action? OnConfirm;
    public bool Confirm(string message, string title, bool defaultNo = false)
    {
        Confirms.Add(message);
        if (defaultNo) DefaultNo.Add(message);
        OnConfirm?.Invoke();
        return ConfirmResult;
    }
    public void Info(string message, string title = "RemoteHub") => Infos.Add(message);
    public void Error(string message, string title = "오류") => Errors.Add(message);
    public string? Prompt(string title, string label, string defaultValue = "", bool isPassword = false) =>
        Prompts.Count > 0 ? Prompts.Dequeue() : null;
    public string? PromptPassword(string title, string label, Func<string, Task<string?>> check)
    {
        while (Prompts.Count > 0 && Prompts.Dequeue() is { } entered)
        {
            if (check(entered).GetAwaiter().GetResult() is not { } problem) return entered;
            Errors.Add(problem);
        }
        return null;
    }
    /// <summary>Null = cancelled.</summary>
    public ReleaseTarget? Target;
    public ReleaseTarget? PickReleaseTarget(IReadOnlyList<NamedItem> groups, ReleaseTarget current) => Target;
    public string[]? PickFiles(string filter) => Files;
    public string? PickFolder() => Folder;
    public void CopyText(string text) => Copied.Add(text);
}

internal sealed class FakeWindows : IWindowService
{
    public List<(string Device, SessionMode Mode, int Monitor)> Viewers = new();
    public List<string> Files = new();
    public int AdminOpened;

    public void OpenViewer(AppSession session, DeviceRow device, SessionMode mode, int monitor) => Viewers.Add((device.Id, mode, monitor));
    public void OpenFiles(AppSession session, DeviceRow device) => Files.Add(device.Id);
    public List<string> Terminals = new();
    public void OpenTerminal(AppSession session, DeviceRow device) => Terminals.Add(device.Id);
    public void OpenAdmin(AppSession session) => AdminOpened++;
    public List<System.Collections.ObjectModel.ObservableCollection<DeviceRow>> Monitoring = new();
    public void OpenMonitoring(AppSession session, System.Collections.ObjectModel.ObservableCollection<DeviceRow> devices) => Monitoring.Add(devices);
}

/// <summary>Stands in for the server side of /ws/console.</summary>
internal sealed class FakeServer
{
    private readonly object _gate = new();
    public EnvelopeConnection Conn { get; }
    public List<Envelope> Received { get; } = new();
    public Func<SessionRequest, SessionResponse> OnSession { get; set; } =
        r => new SessionResponse { RequestId = r.RequestId, Ok = true, SessionId = "S" + Guid.NewGuid().ToString("N")[..6] };
    public bool PowerOk = true;
    public bool ThumbnailError;
    /// <summary>When set, answers ThumbnailRequest instead of the default one-monitor result; null = never answer.</summary>
    public Func<ThumbnailRequest, ThumbnailResult?>? OnThumbnail;

    public FakeServer(EnvelopeConnection conn) => Conn = conn;

    public IReadOnlyList<Envelope> Snapshot() { lock (_gate) return Received.ToList(); }
    public int Count(MsgType t) => Snapshot().Count(e => e.Type == t);

    public Task PushAsync(MsgType type, IMessage msg) => Conn.SendAsync(type, msg, CancellationToken.None);

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var env = await Conn.ReceiveAsync(ct);
                if (env == null) return;
                lock (_gate) Received.Add(env);
                await HandleAsync(env, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
    }

    private Task HandleAsync(Envelope env, CancellationToken ct)
    {
        switch (env.Type)
        {
            case MsgType.SessionRequest:
                return Conn.SendAsync(MsgType.SessionResponse, OnSession(env.Unpack(SessionRequest.Parser)), ct);
            case MsgType.PowerCommand:
                var p = env.Unpack(PowerCommand.Parser);
                return Conn.SendAsync(MsgType.CommandResult, new CommandResult
                {
                    RequestId = p.RequestId, Ok = PowerOk, Error = PowerOk ? null : new Error { Code = "forbidden" },
                }, ct);
            case MsgType.SasRequest:
                return Conn.SendAsync(MsgType.CommandResult, new CommandResult { RequestId = env.Unpack(SasRequest.Parser).RequestId, Ok = true }, ct);
            case MsgType.ThumbnailRequest:
                var t = env.Unpack(ThumbnailRequest.Parser);
                if (OnThumbnail != null)
                    return OnThumbnail(t) is { } answer ? Conn.SendAsync(MsgType.ThumbnailResult, answer, ct) : Task.CompletedTask;
                var res = new ThumbnailResult { RequestId = t.RequestId, DeviceId = t.DeviceId };
                if (ThumbnailError) res.Error = new Error { Code = "timeout" };
                else res.Thumbnails.Add(new MonitorThumbnail { Index = 0, Width = 1920, Height = 1080, Jpeg = ByteString.CopyFrom(1, 2, 3) });
                return Conn.SendAsync(MsgType.ThumbnailResult, res, ct);
            default:
                return Task.CompletedTask;
        }
    }
}

internal sealed class Harness : IDisposable
{
    public AppSession Session { get; }
    public FakeHandler Http { get; } = new();
    public FakeServer Server { get; }
    public FakeDialogs Dialogs { get; } = new();
    public FakeWindows Windows { get; } = new();
    public CancellationTokenSource Cts { get; } = new(TimeSpan.FromSeconds(30));
    public Queue<MemoryTransport> RelayPeers { get; } = new();
    public List<EnvelopeConnection> Agents { get; } = new();

    /// <summary>The next /ws/console connection, after the test closed the first one.</summary>
    public MemoryTransport? Reconnect;

    public Harness(string role = "Admin")
    {
        var (a, b) = MemoryTransport.CreatePair();
        var control = new ControlConnection(_ => Task.FromResult<IMessageTransport>(Reconnect ?? a), _ => TimeSpan.FromMilliseconds(5), TimeSpan.FromSeconds(10));
        var api = new ApiClient(Http, new Uri("https://srv/")) { Token = "tok" };
        Session = new AppSession(new ConsoleSettings(), api, "admin", role, control);
        Server = new FakeServer(new EnvelopeConnection(b, Channel.Control));
        Session.RelayOpener = (sessionId, channel, ct) =>
        {
            var (c, agent) = MemoryTransport.CreatePair();
            Agents.Add(new EnvelopeConnection(agent, channel, sessionId));
            return Task.FromResult(new EnvelopeConnection(c, channel, sessionId));
        };
    }

    public async Task StartAsync()
    {
        var connected = new TaskCompletionSource();
        Session.Control.ConnectionChanged += up => { if (up) connected.TrySetResult(); };
        Session.StartControl();
        _ = Server.RunAsync(Cts.Token);
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    public static async Task WaitUntil(Func<bool> cond, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("condition not met");
            await Task.Delay(10);
        }
    }

    public void Dispose()
    {
        Cts.Cancel();
        Session.Dispose();
    }
}
