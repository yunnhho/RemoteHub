using System.Collections.Concurrent;
using RemoteHub.Protocol;
using RemoteHub.Server.Security;

namespace RemoteHub.Server.Realtime;

public sealed class ConsoleClient(int userId, string login, bool isAdmin, IReadOnlyList<Grant> grants, string tokenHash, WsConn conn)
{
    public int UserId { get; } = userId;
    public string Login { get; } = login;
    public bool IsAdmin { get; set; } = isAdmin;
    public IReadOnlyList<Grant> Grants { get; set; } = grants;
    public string TokenHash { get; } = tokenHash;
    public WsConn Conn { get; } = conn;

    public AccessLevel LevelFor(int siteId, int customerId) => Rbac.Resolve(IsAdmin, Grants, siteId, customerId);
}

/// <summary>Live /ws/console connections; pushes DeviceStatus only to consoles allowed to see the device.</summary>
public sealed class ConsoleRegistry
{
    private readonly ConcurrentDictionary<ConsoleClient, byte> _clients = new();

    public int Count => _clients.Count;
    public IEnumerable<ConsoleClient> All => _clients.Select(x => x.Key); // lock-free, no copy
    public void Add(ConsoleClient c) => _clients[c] = 0;
    public void Remove(ConsoleClient c) => _clients.TryRemove(c, out _);
    public IEnumerable<ConsoleClient> ForUser(int userId) => All.Where(c => c.UserId == userId);

    public Task PushAsync(DeviceStatus status, int siteId, int customerId) =>
        Task.WhenAll(_clients.Keys
            .Where(c => c.LevelFor(siteId, customerId) != AccessLevel.None)
            .Select(c => c.Conn.TrySendAsync(Channel.Control, MsgType.DeviceStatus, status)));
}

/// <summary>Publishes the current status of a device to authorized consoles.</summary>
public sealed class Notifier(Presence presence, ConsoleRegistry consoles)
{
    /// <summary>
    /// Fire-and-forget: a stalled console (half-open TCP) holds its send for up to 10 s, which must not delay session
    /// starts, agent message handling or housekeeping. Sends never throw (TrySendAsync).
    /// </summary>
    public void DeviceChanged(Guid deviceId)
    {
        var s = presence.Get(deviceId);
        if (s is not null) _ = consoles.PushAsync(presence.StatusOf(s), s.SiteId, s.CustomerId);
    }
}
