using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using RemoteHub.Protocol;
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
public sealed class AgentPush(IDbContextFactory<AppDb> dbFactory, Presence presence)
{
    public const string ProtectionHashKey = "AgentProtectionPasswordHash";
    public const int HeartbeatIntervalSec = 10;

    public async Task<AgentConfig> BuildConfigAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var hash = await db.Settings.Where(s => s.Key == ProtectionHashKey).Select(s => s.Value).FirstOrDefaultAsync();
        return new AgentConfig { ProtectionPasswordHash = hash ?? "", HeartbeatIntervalSec = HeartbeatIntervalSec };
    }

    public async Task PushConfigToAllAsync()
    {
        var config = await BuildConfigAsync();
        await Task.WhenAll(presence.All.Select(s => s.Agent).OfType<WsConn>()
            .Select(a => a.TrySendAsync(Channel.Control, MsgType.AgentConfig, config)));
    }

    public async Task<List<ReleaseInfo>> LoadReleasesAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.AgentReleases.Select(r => new ReleaseInfo(r.Version, r.Sha256, r.Signature, r.RolloutPercent)).ToListAsync();
    }

    public static Task OfferAsync(DeviceState state, IEnumerable<ReleaseInfo> releases)
    {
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

    public async Task OfferToAllAsync()
    {
        var releases = await LoadReleasesAsync();
        await Task.WhenAll(presence.All.Where(s => s.Online).Select(s => OfferAsync(s, releases)));
    }
}

public sealed class PendingThumbnail(string requestId, Guid deviceId, ConsoleClient console)
{
    private int _done;
    public string RequestId { get; } = requestId;
    public Guid DeviceId { get; } = deviceId;
    public ConsoleClient Console { get; } = console;
    public bool Complete() => Interlocked.Exchange(ref _done, 1) == 0;
}

/// <summary>Thumbnail requests (CO-02): one-time upload token per request, 20 s answer deadline.</summary>
public sealed class ThumbnailBroker(TimeProvider clock)
{
    public static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(20);
    private readonly Security.OneTimeTokens<PendingThumbnail> _tokens = new(clock, TimeSpan.FromSeconds(60));

    public string Register(PendingThumbnail pending)
    {
        var token = _tokens.Issue(pending);
        _ = TimeoutAsync(pending);
        return token;
    }

    private async Task TimeoutAsync(PendingThumbnail p)
    {
        await Task.Delay(AnswerTimeout, clock);
        _tokens.RemoveWhere(x => ReferenceEquals(x, p));
        await DeliverAsync(p, new ThumbnailResult { Error = new Error { Code = "timeout", Message = "썸네일 응답 시간 초과" } });
    }

    public PendingThumbnail? Take(string? token) => _tokens.Take(token);

    public static async Task<bool> DeliverAsync(PendingThumbnail p, ThumbnailResult result)
    {
        if (!p.Complete()) return false;
        result.RequestId = p.RequestId;
        result.DeviceId = p.DeviceId.ToString();
        await p.Console.Conn.TrySendAsync(Channel.Control, MsgType.ThumbnailResult, result);
        return true;
    }

    public void Sweep() => _tokens.Sweep();
}
