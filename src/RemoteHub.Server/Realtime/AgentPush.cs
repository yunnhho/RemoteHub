using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;
using RemoteHub.Server.Data;

namespace RemoteHub.Server.Realtime;

public sealed record ReleaseInfo(string Version, string Sha256, string Signature, int RolloutPercent);

/// <summary>Staged rollout (AG-06): a device is in a release when Bucket(deviceId) &lt; rolloutPercent.</summary>
public static class Rollout
{
    /// <summary>Stable 0..99 bucket: first 4 bytes of SHA-256 over the device id ("D" format) mod 100.</summary>
    public static int Bucket(Guid deviceId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(deviceId.ToString("D")));
        return (int)(BinaryPrimitives.ReadUInt32BigEndian(hash) % 100);
    }

    /// <summary>Highest release that is newer than <paramref name="currentVersion"/> and includes this device.</summary>
    public static ReleaseInfo? Pick(IEnumerable<ReleaseInfo> releases, Guid deviceId, string? currentVersion)
    {
        if (!Version.TryParse(currentVersion, out var current)) return null;
        var bucket = Bucket(deviceId);
        return releases
            .Select(r => (Release: r, Parsed: Version.TryParse(r.Version, out var v) ? v : null))
            .Where(x => x.Parsed is not null && x.Parsed > current && bucket < x.Release.RolloutPercent)
            .OrderByDescending(x => x.Parsed)
            .Select(x => x.Release)
            .FirstOrDefault();
    }
}

/// <summary>Server → agent pushes: AgentConfig (on connect / settings change) and UpdateAvailable.</summary>
public sealed class AgentPush(
    IDbContextFactory<AppDb> dbFactory, Presence presence, IConfiguration config, TimeProvider clock, IHostApplicationLifetime lifetime)
{
    public const string ProtectionHashKey = "AgentProtectionPasswordHash";
    public const int HeartbeatIntervalSec = 10;
    /// <summary>Default for <c>Updates:SpreadSeconds</c>: release offers to all agents are spread over this window.</summary>
    public const int DefaultUpdateSpreadSeconds = 600;

    public async Task<AgentConfig> BuildConfigAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var hash = await db.Settings.Where(s => s.Key == ProtectionHashKey).Select(s => s.Value).FirstOrDefaultAsync();
        var agentConfig = new AgentConfig { ProtectionPasswordHash = hash ?? "", HeartbeatIntervalSec = HeartbeatIntervalSec };
        // Certificate renewal: list the current and the next server certificate pins here before switching; agents
        // store the list and keep connecting after the switch. Empty = agents keep their installed pins.
        agentConfig.CertPins.AddRange(CertPinning.ParsePins(config["RemoteHub:AgentCertPins"]));
        return agentConfig;
    }

    public async Task PushConfigToAllAsync()
    {
        var agentConfig = await BuildConfigAsync();
        await Task.WhenAll(presence.All.Select(s => s.Agent).OfType<WsConn>()
            .Select(a => a.TrySendAsync(Channel.Control, MsgType.AgentConfig, agentConfig)));
    }

    public async Task<List<ReleaseInfo>> LoadReleasesAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.AgentReleases.Select(r => new ReleaseInfo(r.Version, r.Sha256, r.Signature, r.RolloutPercent)).ToListAsync();
    }

    /// <summary>
    /// Sends the best release, unless a remote session is active (msiexec restarts the service and kills it):
    /// <see cref="SessionManager"/> offers again via <see cref="OfferWhenIdleAsync"/> when the last session ends.
    /// </summary>
    public static Task OfferAsync(DeviceState state, IEnumerable<ReleaseInfo> releases)
    {
        lock (state) if (state.ActiveSessions.Count > 0) return Task.CompletedTask;
        var agent = state.Agent;
        var pick = Rollout.Pick(releases, state.Id, state.LastHeartbeat?.AgentVersion);
        if (agent is null || pick is null) return Task.CompletedTask;
        return agent.TrySendAsync(Channel.Control, MsgType.UpdateAvailable, new UpdateAvailable
        {
            Version = pick.Version,
            DownloadPath = $"/api/agent/releases/{Uri.EscapeDataString(pick.Version)}/package",
            Sha256Hex = pick.Sha256,
            SignatureB64 = pick.Signature,
        });
    }

    /// <summary>Offer deferred by an active session: called when a device's last session ended.</summary>
    public async Task OfferWhenIdleAsync(DeviceState state) => await OfferAsync(state, await LoadReleasesAsync());

    /// <summary>
    /// Offers to every online agent, each after a random delay in 0..Updates:SpreadSeconds so the fleet does not
    /// download the package at once. Returns without waiting for delayed offers (0 = send now).
    /// </summary>
    public async Task OfferToAllAsync()
    {
        var releases = await LoadReleasesAsync();
        var spread = config.GetValue("Updates:SpreadSeconds", DefaultUpdateSpreadSeconds);
        var online = presence.All.Where(s => s.Online).ToList();
        if (spread <= 0)
        {
            await Task.WhenAll(online.Select(s => OfferAsync(s, releases)));
            return;
        }
        foreach (var s in online) _ = OfferLaterAsync(s, releases, TimeSpan.FromSeconds(Random.Shared.NextDouble() * spread));
    }

    /// <summary>
    /// First heartbeat of a connection: offer after a random delay in 0..Updates:SpreadSeconds, like
    /// <see cref="OfferToAllAsync"/>. After a server restart every agent reconnects within seconds; without the spread
    /// they would all download the package at once. Releases are read when the delay is over.
    /// </summary>
    public async Task OfferAfterConnectAsync(DeviceState state)
    {
        var spread = config.GetValue("Updates:SpreadSeconds", DefaultUpdateSpreadSeconds);
        if (spread <= 0)
        {
            await OfferAsync(state, await LoadReleasesAsync());
            return;
        }
        _ = OfferLaterAsync(state, null, TimeSpan.FromSeconds(Random.Shared.NextDouble() * spread));
    }

    private async Task OfferLaterAsync(DeviceState state, List<ReleaseInfo>? releases, TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, clock, lifetime.ApplicationStopping);
        }
        catch (OperationCanceledException)
        {
            return; // shutting down
        }
        try
        {
            await OfferAsync(state, releases ?? await LoadReleasesAsync()); // re-reads the connection and version at send time
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Detached task: a DB blip must not become an unobserved exception; the next connect or release change retries.
        }
    }
}

/// <summary>The one in-flight thumbnail request of a device and every console request waiting for its answer.</summary>
public sealed class PendingThumbnail(Guid deviceId)
{
    private readonly List<(string RequestId, ConsoleClient Console)> _waiters = [];
    private bool _done;
    public Guid DeviceId { get; } = deviceId;
    /// <summary>Cancelled once answered: stops the answer-deadline timer.</summary>
    public CancellationTokenSource Answered { get; } = new();

    /// <summary>Adds a waiter; returns its position (1 = first, it sends the agent request), 0 when already answered.</summary>
    public int Join(string requestId, ConsoleClient console)
    {
        lock (_waiters)
        {
            if (_done) return 0;
            _waiters.Add((requestId, console));
            return _waiters.Count;
        }
    }

    /// <summary>The waiters to answer; null when already answered.</summary>
    public IReadOnlyList<(string RequestId, ConsoleClient Console)>? Complete()
    {
        lock (_waiters)
        {
            if (_done) return null;
            _done = true;
            return [.. _waiters];
        }
    }
}

/// <summary>
/// Thumbnail requests (CO-02): at most one agent request (= one helper process) per device at a time; concurrent
/// console requests share its answer. One-time upload token per agent request, 20 s answer deadline.
/// </summary>
public sealed class ThumbnailBroker(TimeProvider clock)
{
    public static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(20);
    private readonly Security.OneTimeTokens<PendingThumbnail> _tokens = new(clock, TimeSpan.FromSeconds(60));
    private readonly ConcurrentDictionary<Guid, PendingThumbnail> _byDevice = new();

    /// <summary>
    /// Joins the device's in-flight request, or starts one. UploadToken is non-null only for a new request, which the
    /// caller must forward to the agent.
    /// </summary>
    public (PendingThumbnail Pending, string? UploadToken) Join(Guid deviceId, string requestId, ConsoleClient console)
    {
        while (true)
        {
            var p = _byDevice.GetOrAdd(deviceId, id => new PendingThumbnail(id));
            var position = p.Join(requestId, console);
            if (position == 0)
            {
                _byDevice.TryRemove(KeyValuePair.Create(deviceId, p)); // answered just now: start a fresh one
                continue;
            }
            if (position > 1) return (p, null);
            var token = _tokens.Issue(p);
            _ = TimeoutAsync(p);
            return (p, token);
        }
    }

    private async Task TimeoutAsync(PendingThumbnail p)
    {
        try
        {
            await Task.Delay(AnswerTimeout, clock, p.Answered.Token);
        }
        catch (OperationCanceledException)
        {
            return; // answered in time
        }
        await DeliverAsync(p, new ThumbnailResult { Error = new Error { Code = "timeout", Message = "썸네일 응답 시간 초과" } });
    }

    public PendingThumbnail? Take(string? token) => _tokens.Take(token);

    /// <summary>Answers every waiting console (each with its own request id). False when already answered.</summary>
    public async Task<bool> DeliverAsync(PendingThumbnail p, ThumbnailResult result)
    {
        var waiters = p.Complete();
        if (waiters is null) return false;
        p.Answered.Cancel();
        _byDevice.TryRemove(KeyValuePair.Create(p.DeviceId, p));
        _tokens.RemoveWhere(x => ReferenceEquals(x, p));
        await Task.WhenAll(waiters.Select(w =>
        {
            var r = result.Clone();
            r.RequestId = w.RequestId;
            r.DeviceId = p.DeviceId.ToString();
            return w.Console.Conn.TrySendAsync(Channel.Control, MsgType.ThumbnailResult, r);
        }));
        return true;
    }

    public void Sweep() => _tokens.Sweep();
}
