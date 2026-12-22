using System.Collections.Concurrent;
using RemoteHub.Protocol;

namespace RemoteHub.Server.Realtime;

public sealed class DeviceState(Guid id)
{
    public Guid Id { get; } = id;
    public WsConn? Agent { get; set; }
    public bool Online { get; set; }
    public Heartbeat? LastHeartbeat { get; set; }
    public DateTimeOffset? LastSeen { get; set; }
    /// <summary>When a heartbeat last went out to consoles (see <see cref="Presence.Heartbeat"/>).</summary>
    public DateTimeOffset? LastHeartbeatPush { get; set; }
    /// <summary>Set when a heartbeat arrived since the last DB flush.</summary>
    public bool Dirty { get; set; }
    /// <summary>A PC with another hardware id was refused as this device (cloned image?), until an admin resets it.</summary>
    public bool HardwareConflict { get; set; }
    public DateTimeOffset? LastConflictAudit { get; set; }
    /// <summary>Its current connection carried no hardware id although one is pinned: the clone check was skipped.</summary>
    public bool HardwareIdMissing { get; set; }
    public DateTimeOffset? LastMissingAudit { get; set; }
    /// <summary>UpdateFailure.at_unix_ms known to be in the audit log, and when that was last looked at.</summary>
    public long? AuditedUpdateFailure { get; set; }
    public DateTimeOffset? LastUpdateFailureCheck { get; set; }
    /// <summary>"control:&lt;login&gt;" / "view:&lt;login&gt;" labels, maintained by <see cref="SessionManager"/>.</summary>
    public List<string> ActiveSessions { get; } = [];
}

/// <summary>In-memory online state (SV-04). Only last_seen and heartbeat facts are flushed to the DB.</summary>
public sealed class Presence(TimeProvider clock)
{
    public static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromSeconds(30);
    /// <summary>A heartbeat that only moves CPU/memory/disk figures reaches consoles at most this often.</summary>
    public static readonly TimeSpan MetricsPushInterval = TimeSpan.FromSeconds(60);
    private readonly ConcurrentDictionary<Guid, DeviceState> _devices = new();

    public DeviceState? Get(Guid id) => _devices.GetValueOrDefault(id);

    public IEnumerable<DeviceState> All => _devices.Select(x => x.Value); // lock-free, no copy

    public int OnlineCount => _devices.Values.Count(d => d.Online);

    /// <summary>Registers a new agent connection. Returns the previous connection (to be closed), if any.</summary>
    public WsConn? Connect(Guid id, WsConn conn)
    {
        var s = _devices.GetOrAdd(id, i => new DeviceState(i));
        lock (s)
        {
            var old = s.Agent;
            s.Agent = conn;
            s.Online = true;
            s.LastSeen = clock.GetUtcNow();
            // A reconnect (e.g. after a reboot) can come before the user's auto-logon: the old heartbeat's user is
            // stale until the next heartbeat. Copy, not mutate: pushed DeviceStatus objects share the instance.
            if (s.LastHeartbeat is { LoggedInUser.Length: > 0 } hb)
            {
                var fresh = hb.Clone();
                fresh.LoggedInUser = "";
                s.LastHeartbeat = fresh;
            }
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

    /// <summary>
    /// Records a heartbeat. True when consoles should get it now: the first one, a change they act on (logged-in user,
    /// monitors, addresses, OS, version, name, failed update) or <see cref="MetricsPushInterval"/> since the last push.
    /// </summary>
    public bool Heartbeat(Guid id, Heartbeat hb)
    {
        if (!_devices.TryGetValue(id, out var s)) return false;
        lock (s)
        {
            var now = clock.GetUtcNow();
            var due = s.LastHeartbeat is not { } old || !SameFacts(old, hb)
                || s.LastHeartbeatPush is not { } pushed || now - pushed >= MetricsPushInterval;
            s.LastHeartbeat = hb;
            s.LastSeen = now;
            s.Online = s.Agent is not null;
            s.Dirty = true;
            if (due) s.LastHeartbeatPush = now;
            return due;
        }
    }

    private static bool SameFacts(Heartbeat a, Heartbeat b) =>
        a.LoggedInUser == b.LoggedInUser && a.Os == b.Os && a.AgentVersion == b.AgentVersion && a.MachineName == b.MachineName
        && Equals(a.UpdateFailure, b.UpdateFailure) && a.Monitors.Equals(b.Monitors) && a.IpAddresses.Equals(b.IpAddresses);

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

    /// <summary>Flags a refused clone. True when it should be audited (at most once per hour per device: clones retry every minute).</summary>
    public bool MarkHardwareConflict(Guid id)
    {
        var s = _devices.GetOrAdd(id, i => new DeviceState(i));
        lock (s)
        {
            s.HardwareConflict = true;
            var now = clock.GetUtcNow();
            if (s.LastConflictAudit is { } last && now - last < TimeSpan.FromHours(1)) return false;
            s.LastConflictAudit = now;
            return true;
        }
    }

    /// <summary>
    /// Records whether the connecting agent sent a hardware id although one is pinned. True when a missing id should
    /// be audited (at most once per hour per device).
    /// </summary>
    public bool SetHardwareIdMissing(Guid id, bool missing)
    {
        var s = _devices.GetOrAdd(id, i => new DeviceState(i));
        lock (s)
        {
            s.HardwareIdMissing = missing;
            if (!missing) return false;
            var now = clock.GetUtcNow();
            if (s.LastMissingAudit is { } last && now - last < TimeSpan.FromHours(1)) return false;
            s.LastMissingAudit = now;
            return true;
        }
    }

    /// <summary>
    /// True when this failed update may still have to be audited: set <see cref="DeviceState.AuditedUpdateFailure"/> once it is. At most once a
    /// minute per device whatever the agent sends (real tries are an hour apart), so it cannot flood the audit log.
    /// </summary>
    public bool ShouldAuditUpdateFailure(DeviceState s, long at)
    {
        lock (s)
        {
            var now = clock.GetUtcNow();
            if (s.AuditedUpdateFailure == at || s.LastUpdateFailureCheck is { } last && now - last < TimeSpan.FromMinutes(1)) return false;
            s.LastUpdateFailureCheck = now;
            return true;
        }
    }

    public void ClearHardwareConflict(Guid id)
    {
        if (!_devices.TryGetValue(id, out var s)) return;
        lock (s)
        {
            s.HardwareConflict = false;
            s.LastConflictAudit = null;
        }
    }

    public DeviceStatus StatusOf(DeviceState s, DateTimeOffset? dbLastSeen = null)
    {
        lock (s)
        {
            var status = new DeviceStatus
            {
                DeviceId = s.Id.ToString(), Online = s.Online, HardwareConflict = s.HardwareConflict, HardwareIdMissing = s.HardwareIdMissing,
            };
            if (s.LastHeartbeat is not null) status.LastHeartbeat = s.LastHeartbeat;
            var seen = s.LastSeen ?? dbLastSeen;
            if (seen is not null) status.LastSeenUnixMs = seen.Value.ToUnixTimeMilliseconds();
            status.ActiveSessions.AddRange(s.ActiveSessions);
            return status;
        }
    }
}
