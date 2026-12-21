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

    public AccessLevel LevelFor(int customerId) => Rbac.Resolve(IsAdmin, Grants, customerId);

    // Latest unsent status per device. One send loop per console: a slow console gets the newest status of each
    // device when it catches up instead of a growing pile of send tasks (bounded by the number of devices).
    private readonly Dictionary<string, DeviceStatus> _pending = [];
    private bool _sending;

    /// <summary>Queues <paramref name="status"/>, replacing an unsent older status of the same device. Never blocks.</summary>
    public void Enqueue(DeviceStatus status)
    {
        lock (_pending)
        {
            _pending[status.DeviceId] = status;
            if (_sending) return;
            _sending = true;
        }
        _ = DrainAsync();
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            DeviceStatus next;
            lock (_pending)
            {
                if (_pending.Count == 0)
                {
                    _sending = false;
                    return;
                }
                var first = _pending.First();
                _pending.Remove(first.Key);
                next = first.Value;
            }
            await Conn.TrySendAsync(Channel.Control, MsgType.DeviceStatus, next); // never throws
        }
    }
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

    public void Push(DeviceStatus status, int customerId)
    {
        foreach (var c in _clients.Keys.Where(c => c.LevelFor(customerId) != AccessLevel.None)) c.Enqueue(status);
    }
}

/// <summary>Publishes the current status of a device to authorized consoles.</summary>
public sealed class Notifier(Presence presence, ConsoleRegistry consoles)
{
    /// <summary>
    /// Never waits: a stalled console (half-open TCP) holds its send for up to 10 s, which must not delay session
    /// starts, agent message handling or housekeeping. Each console coalesces queued statuses per device.
    /// </summary>
    public void DeviceChanged(Guid deviceId)
    {
        var s = presence.Get(deviceId);
        if (s is not null) consoles.Push(presence.StatusOf(s), s.CustomerId);
    }

    /// <summary>The device was deleted (it may never have been in <see cref="Presence"/>): consoles drop it from their lists.</summary>
    public void DeviceRemoved(Guid deviceId, int customerId) =>
        consoles.Push(new DeviceStatus { DeviceId = deviceId.ToString(), Removed = true }, customerId);
}
