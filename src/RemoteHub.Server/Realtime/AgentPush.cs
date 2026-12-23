using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;
using RemoteHub.Server.Data;
using RemoteHub.Server.Security;

namespace RemoteHub.Server.Realtime;

public sealed record ReleaseInfo(string Version, string Sha256, string Signature, bool AllGroups, List<int> GroupIds);

/// <summary>Staged rollout (AG-06): a device is in a release when the release targets its group, or every group.</summary>
public static class Rollout
{
    /// <summary>Highest release that is newer than <paramref name="currentVersion"/> and targets the device's group (0 = none).</summary>
    public static ReleaseInfo? Pick(IEnumerable<ReleaseInfo> releases, int groupId, string? currentVersion)
    {
        if (!Version.TryParse(currentVersion, out var current)) return null;
        return releases
            .Select(r => (Release: r, Parsed: Version.TryParse(r.Version, out var v) ? v : null))
            .Where(x => x.Parsed is not null && x.Parsed > current && (x.Release.AllGroups || x.Release.GroupIds.Contains(groupId)))
            .OrderByDescending(x => x.Parsed)
            .Select(x => x.Release)
            .FirstOrDefault();
    }
}

/// <summary>Server → agent pushes: AgentConfig (on connect / settings change) and UpdateAvailable.</summary>
public sealed class AgentPush(
    IDbContextFactory<AppDb> dbFactory, Presence presence, IConfiguration config)
{
    public const string ProtectionHashKey = "AgentProtectionPasswordHash";
    public const int HeartbeatIntervalSec = 10;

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
        return await db.AgentReleases.Select(r => new ReleaseInfo(r.Version, r.Sha256, r.Signature, r.AllGroups, r.GroupIds)).ToListAsync();
    }

    /// <summary>
    /// Sends the best release, unless a remote session is active (msiexec restarts the service and kills it):
    /// <see cref="SessionManager"/> offers again via <see cref="OfferLatestAsync"/> when the last session ends.
    /// Nothing to install = an empty version: the agent ignores it, but forgets an earlier offer it would try again
    /// (the rollout was stopped, or the PC is in another group now).
    /// </summary>
    private static Task OfferAsync(DeviceState state, IEnumerable<ReleaseInfo> releases, int groupId)
    {
        lock (state) if (state.ActiveSessions.Count > 0) return Task.CompletedTask;
        var agent = state.Agent;
        var pick = Rollout.Pick(releases, groupId, state.LastHeartbeat?.AgentVersion);
        if (agent is null) return Task.CompletedTask;
        return agent.TrySendAsync(Channel.Control, MsgType.UpdateAvailable, pick is null ? new UpdateAvailable() : new UpdateAvailable
        {
            Version = pick.Version,
            DownloadPath = $"/api/agent/releases/{Uri.EscapeDataString(pick.Version)}/package",
            Sha256Hex = pick.Sha256,
            SignatureB64 = pick.Signature,
        });
    }

    /// <summary>First heartbeat of a connection, the device's last session ended (offer deferred by it), or it is in another group now.</summary>
    public async Task OfferLatestAsync(DeviceState state)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var device = await db.Devices.Where(d => d.Id == state.Id).Select(d => new { GroupId = d.CustomerId ?? Rbac.NoGroup }).FirstOrDefaultAsync();
        if (device is not null) await OfferAsync(state, await LoadReleasesAsync(), device.GroupId);
    }

    /// <summary>Offers to every online agent at once. ponytail: fine for 50 PCs and a 1.4 MB package; spread the offers if either grows a lot.</summary>
    public async Task OfferToAllAsync()
    {
        var releases = await LoadReleasesAsync();
        await using var db = await dbFactory.CreateDbContextAsync();
        var groups = await db.Devices.Select(d => new { d.Id, GroupId = d.CustomerId ?? Rbac.NoGroup }).ToDictionaryAsync(d => d.Id, d => d.GroupId);
        await Task.WhenAll(presence.All.Where(s => s.Online && groups.ContainsKey(s.Id)).Select(s => OfferAsync(s, releases, groups[s.Id])));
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
