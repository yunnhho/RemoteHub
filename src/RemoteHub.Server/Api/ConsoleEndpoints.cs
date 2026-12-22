using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RemoteHub.Protocol;
using RemoteHub.Server.Data;
using RemoteHub.Server.Realtime;
using RemoteHub.Server.Security;

namespace RemoteHub.Server.Api;

public sealed record DiskDto(string Name, ulong TotalBytes, ulong FreeBytes);
public sealed record MonitorDto(int Index, string Name, int X, int Y, int Width, int Height, bool Primary);
/// <summary>The last update the PC could not install, see UpdateFailure in remotehub.proto.</summary>
public sealed record UpdateFailureDto(string Version, string Stage, int Code, int Attempts, bool GaveUp, long AtUnixMs);
public sealed record DeviceDto(
    Guid Id, string Name, int CustomerId, string CustomerName, string Os,
    string AgentVersion, bool Online, DateTimeOffset? LastSeen, double CpuPercent, ulong MemTotalBytes, ulong MemUsedBytes,
    IReadOnlyList<DiskDto> Disks, string LoggedInUser, IReadOnlyList<string> IpAddresses, IReadOnlyList<MonitorDto> Monitors,
    IReadOnlyList<string> ActiveSessions, bool Revoked, string Permission, bool HardwareConflict = false, bool HardwareIdMissing = false,
    UpdateFailureDto? UpdateFailure = null);
public sealed record CustomerNode(int Id, string Name);

/// <summary>Console read APIs (CO-01). Every account sees every device; <c>permission</c> tells whether it may control it.</summary>
public static class ConsoleEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/me", (CurrentAdmin me) => Results.Ok(new
        {
            login = me.Login, role = me.Role,
            permissions = me.Grants.Select(g => new { scope = g.Scope, scopeId = g.ScopeId, level = g.Level }),
        }));
        api.MapGet("/tree", async (AppDb db) =>
            Results.Ok(await db.Customers.OrderBy(c => c.Name).Select(c => new CustomerNode(c.Id, c.Name)).ToListAsync()));
        api.MapGet("/devices", async (CurrentAdmin me, AppDb db, Presence presence) =>
            Results.Ok((await LoadDevicesAsync(db, null)).Select(d => ToDto(d, me, presence))));
        api.MapGet("/devices/{id:guid}", async (Guid id, CurrentAdmin me, AppDb db, Presence presence) =>
            (await LoadDevicesAsync(db, id)).Select(d => ToDto(d, me, presence)).FirstOrDefault() is { } dto
                ? Results.Ok(dto) : Api.NotFound());
    }

    private static Task<List<Device>> LoadDevicesAsync(AppDb db, Guid? id) =>
        db.Devices.AsNoTracking().Include(d => d.Customer)
            .Where(d => id == null || d.Id == id).OrderBy(d => d.Name).ToListAsync();

    private static DeviceDto ToDto(Device d, CurrentAdmin me, Presence presence)
    {
        var groupId = d.CustomerId ?? Rbac.NoGroup;
        var state = presence.Get(d.Id);
        Heartbeat? hb = null;
        var online = false;
        DateTimeOffset? lastSeen = d.LastSeen;
        List<string> sessions = [];
        var conflict = false;
        var idMissing = false;
        if (state is not null)
        {
            lock (state)
            {
                hb = state.LastHeartbeat;
                online = state.Online;
                lastSeen = state.LastSeen ?? lastSeen;
                sessions = [.. state.ActiveSessions];
                conflict = state.HardwareConflict;
                idMissing = state.HardwareIdMissing;
            }
        }
        var monitors = hb is { Monitors.Count: > 0 } ? hb.Monitors.Select(ToMonitor).ToList() : ParseMonitors(d.MonitorsJson);
        return new DeviceDto(
            d.Id, d.Name, groupId, d.Customer?.Name ?? "",
            string.IsNullOrEmpty(hb?.Os) ? d.Os : hb.Os,
            string.IsNullOrEmpty(hb?.AgentVersion) ? d.AgentVersion : hb.AgentVersion,
            online, lastSeen, hb?.CpuPercent ?? 0, hb?.MemTotalBytes ?? 0, hb?.MemUsedBytes ?? 0,
            hb?.Disks.Select(x => new DiskDto(x.Name, x.TotalBytes, x.FreeBytes)).ToList() ?? [],
            hb?.LoggedInUser ?? "", hb?.IpAddresses.ToList() ?? [], monitors, sessions, d.Revoked, Rbac.ToWire(me.LevelFor(groupId)), conflict, idMissing,
            hb?.UpdateFailure is { } f ? new UpdateFailureDto(f.Version, f.Stage, f.Code, f.Attempts, f.GaveUp, f.AtUnixMs) : null);
    }

    public static MonitorDto ToMonitor(MonitorInfo m) => new(m.Index, m.Name, m.X, m.Y, m.Width, m.Height, m.Primary);

    public static string MonitorsToJson(IEnumerable<MonitorInfo> monitors) =>
        JsonSerializer.Serialize(monitors.Select(ToMonitor), Json);

    private static List<MonitorDto> ParseMonitors(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<MonitorDto>>(json, Json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
