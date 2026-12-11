using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RemoteHub.Protocol;
using RemoteHub.Server.Data;
using RemoteHub.Server.Realtime;
using RemoteHub.Server.Security;

namespace RemoteHub.Server.Api;

public sealed record DiskDto(string Name, ulong TotalBytes, ulong FreeBytes);
public sealed record MonitorDto(int Index, string Name, int X, int Y, int Width, int Height, bool Primary);
public sealed record DeviceDto(
    Guid Id, string Name, int SiteId, string SiteName, int CustomerId, string CustomerName, string Line, string Os,
    string AgentVersion, bool Online, DateTimeOffset? LastSeen, double CpuPercent, ulong MemTotalBytes, ulong MemUsedBytes,
    IReadOnlyList<DiskDto> Disks, string LoggedInUser, IReadOnlyList<string> IpAddresses, IReadOnlyList<MonitorDto> Monitors,
    IReadOnlyList<string> ActiveSessions, bool Revoked, string Permission, bool HardwareConflict = false, bool HardwareIdMissing = false);
public sealed record SiteNode(int Id, string Name, IReadOnlyList<string> Lines);
public sealed record CustomerNode(int Id, string Name, IReadOnlyList<SiteNode> Sites);

/// <summary>Console read APIs (CO-01). Everything is filtered by RBAC: no access = not listed.</summary>
public static class ConsoleEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/me", (CurrentAdmin me) => Results.Ok(new
        {
            login = me.Login, role = me.Role, mustChangePassword = me.MustChangePassword,
            permissions = me.Grants.Select(g => new { scope = g.Scope, scopeId = g.ScopeId, level = g.Level }),
        })).WithMetadata(AllowPendingPasswordChange.Instance);
        api.MapGet("/tree", TreeAsync);
        api.MapGet("/devices", async (CurrentAdmin me, AppDb db, Presence presence) =>
            Results.Ok((await LoadDevicesAsync(db, null)).Select(d => ToDto(d, me, presence)).OfType<DeviceDto>()));
        api.MapGet("/devices/{id:guid}", async (Guid id, CurrentAdmin me, AppDb db, Presence presence) =>
            (await LoadDevicesAsync(db, id)).Select(d => ToDto(d, me, presence)).FirstOrDefault() is { } dto
                ? Results.Ok(dto) : Api.NotFound());
    }

    private static Task<List<Device>> LoadDevicesAsync(AppDb db, Guid? id) =>
        db.Devices.AsNoTracking().Include(d => d.Site!).ThenInclude(s => s.Customer)
            .Where(d => id == null || d.Id == id).OrderBy(d => d.Name).ToListAsync();

    private static async Task<IResult> TreeAsync(CurrentAdmin me, AppDb db)
    {
        var customers = await db.Customers.AsNoTracking().Include(c => c.Sites).OrderBy(c => c.Name).ToListAsync();
        var lines = (await db.Devices.AsNoTracking().Where(d => d.Line != "").Select(d => new { d.SiteId, d.Line }).Distinct().ToListAsync())
            .ToLookup(x => x.SiteId, x => x.Line);
        var tree = customers
            .Select(c => new CustomerNode(c.Id, c.Name, c.Sites
                .Where(s => me.LevelFor(s.Id, c.Id) != AccessLevel.None)
                .OrderBy(s => s.Name)
                .Select(s => new SiteNode(s.Id, s.Name, lines[s.Id].Order().ToList()))
                .ToList()))
            .Where(c => c.Sites.Count > 0 || me.IsAdmin || me.LevelFor(0, c.Id) != AccessLevel.None)
            .ToList();
        return Results.Ok(tree);
    }

    /// <summary>Null when the admin has no access to the device.</summary>
    public static DeviceDto? ToDto(Device d, CurrentAdmin me, Presence presence)
    {
        var level = me.LevelFor(d.SiteId, d.Site!.CustomerId);
        if (level == AccessLevel.None) return null;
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
            d.Id, d.Name, d.SiteId, d.Site.Name, d.Site.CustomerId, d.Site.Customer?.Name ?? "", d.Line,
            string.IsNullOrEmpty(hb?.Os) ? d.Os : hb.Os,
            string.IsNullOrEmpty(hb?.AgentVersion) ? d.AgentVersion : hb.AgentVersion,
            online, lastSeen, hb?.CpuPercent ?? 0, hb?.MemTotalBytes ?? 0, hb?.MemUsedBytes ?? 0,
            hb?.Disks.Select(x => new DiskDto(x.Name, x.TotalBytes, x.FreeBytes)).ToList() ?? [],
            hb?.LoggedInUser ?? "", hb?.IpAddresses.ToList() ?? [], monitors, sessions, d.Revoked, Rbac.ToWire(level), conflict, idMissing);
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
