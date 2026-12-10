using System.Collections.Concurrent;
using RemoteHub.Protocol;

namespace RemoteHub.Server.Realtime;

public sealed class DeviceState(Guid id)
{
    public Guid Id { get; } = id;
    public int SiteId { get; set; }
    public int CustomerId { get; set; }
    public WsConn? Agent { get; set; }
    public bool Online { get; set; }
    public Heartbeat? LastHeartbeat { get; set; }
    public DateTimeOffset? LastSeen { get; set; }
    /// <summary>Set when a heartbeat arrived since the last DB flush.</summary>
    public bool Dirty { get; set; }
    /// <summary>"control:&lt;login&gt;" / "view:&lt;login&gt;" labels, maintained by <see cref="SessionManager"/>.</summary>
    public List<string> ActiveSessions { get; } = [];
}

/// <summary>In-memory online state (SV-04). Only last_seen and heartbeat facts are flushed to the DB.</summary>
public sealed class Presence(TimeProvider clock)
{
    public static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<Guid, DeviceState> _devices = new();

    public DeviceState? Get(Guid id) => _devices.GetValueOrDefault(id);

    public IEnumerable<DeviceState> All => _devices.Select(x => x.Value); // lock-free, no copy

    public int OnlineCount => _devices.Values.Count(d => d.Online);

    /// <summary>Registers a new agent connection. Returns the previous connection (to be closed), if any.</summary>
    public WsConn? Connect(Guid id, int siteId, int customerId, WsConn conn)
    {
        var s = _devices.GetOrAdd(id, i => new DeviceState(i));
        lock (s)
        {
            var old = s.Agent;
            s.Agent = conn;
            s.SiteId = siteId;
            s.CustomerId = customerId;
            s.Online = true;
            s.LastSeen = clock.GetUtcNow();
            return old;
        }
    }

    /// <summary>True when <paramref name="conn"/> was the current connection and the device went offline.</summary>
    public bool Disconnect(Guid id, WsConn conn)
    {
        if (!_devices.TryGetValue(id, out var s)) return false;
        lock (s)
        {
            if (!ReferenceEquals(s.Agent, conn)) return false;
            s.Agent = null;
            s.Online = false;
            return true;
        }
    }

    public void Heartbeat(Guid id, Heartbeat hb)
    {
        if (!_devices.TryGetValue(id, out var s)) return;
        lock (s)
        {
            s.LastHeartbeat = hb;
            s.LastSeen = clock.GetUtcNow();
            s.Online = s.Agent is not null;
            s.Dirty = true;
        }
    }

    public void UpdatePlacement(Guid id, int siteId, int customerId)
    {
        if (!_devices.TryGetValue(id, out var s)) return;
        lock (s)
        {
            s.SiteId = siteId;
            s.CustomerId = customerId;
        }
    }

    /// <summary>Marks devices without a heartbeat for 30 s offline and aborts their sockets. Returns them.</summary>
    public List<DeviceState> SweepTimeouts()
    {
        var now = clock.GetUtcNow();
        var expired = new List<DeviceState>();
        foreach (var s in _devices.Values)
        {
            WsConn? conn;
            lock (s)
            {
                if (!s.Online || s.LastSeen is null || now - s.LastSeen < HeartbeatTimeout) continue;
                conn = s.Agent;
                s.Agent = null;
                s.Online = false;
            }
            conn?.Abort();
            expired.Add(s);
        }
        return expired;
    }

    /// <summary>Snapshot of devices with unsaved heartbeat data; clears their dirty flag.</summary>
    public List<(Guid Id, DateTimeOffset LastSeen, Heartbeat Heartbeat)> TakeDirty()
    {
        var list = new List<(Guid, DateTimeOffset, Heartbeat)>();
        foreach (var s in _devices.Values)
        {
            lock (s)
            {
                if (!s.Dirty || s.LastHeartbeat is null || s.LastSeen is null) continue;
                s.Dirty = false;
                list.Add((s.Id, s.LastSeen.Value, s.LastHeartbeat));
            }
        }
        return list;
    }

    public void Forget(Guid id) => _devices.TryRemove(id, out _);

    public DeviceStatus StatusOf(DeviceState s, DateTimeOffset? dbLastSeen = null)
    {
        lock (s)
        {
            var status = new DeviceStatus { DeviceId = s.Id.ToString(), Online = s.Online };
            if (s.LastHeartbeat is not null) status.LastHeartbeat = s.LastHeartbeat;
            var seen = s.LastSeen ?? dbLastSeen;
            if (seen is not null) status.LastSeenUnixMs = seen.Value.ToUnixTimeMilliseconds();
            status.ActiveSessions.AddRange(s.ActiveSessions);
            return status;
        }
    }
}
