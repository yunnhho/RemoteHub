using CommunityToolkit.Mvvm.ComponentModel;
using RemoteHub.Console.Models;
using RemoteHub.Protocol;

namespace RemoteHub.Console.Logic;

/// <summary>Observable device list item. Live <see cref="DeviceStatus"/> pushes mutate it in place.</summary>
public sealed partial class DeviceRow : ObservableObject
{
    public string Id { get; }
    public string SiteId { get; }
    public string SiteName { get; }
    public string CustomerId { get; }
    public string CustomerName { get; }
    public string Permission { get; }
    public bool CanControl => Permission == "control";

    [ObservableProperty] private string _name;
    [ObservableProperty] private string _line;
    [ObservableProperty] private bool _online;
    [ObservableProperty] private double _cpuPercent;
    [ObservableProperty] private double _memPercent;
    [ObservableProperty] private double _diskUsedPercent;
    [ObservableProperty] private string _loggedInUser;
    [ObservableProperty] private string _ipText;
    [ObservableProperty] private string _os;
    [ObservableProperty] private string _agentVersion;
    [ObservableProperty] private DateTimeOffset? _lastSeen;
    [ObservableProperty] private string _sessionsText;
    [ObservableProperty] private List<MonitorDto> _monitors;
    /// <summary>"복제 의심" when another PC with this device's token was refused (cloned image), else empty.</summary>
    [ObservableProperty] private string _warningText;

    public const string CloneSuspectedText = "복제 의심";
    public const string HardwareIdMissingText = "식별값 없음";

    /// <summary>Clone suspicion wins: it is the actionable one.</summary>
    public static string WarningFor(bool conflict, bool idMissing) =>
        conflict ? CloneSuspectedText : idMissing ? HardwareIdMissingText : "";

    public DeviceRow(DeviceDto d)
    {
        Id = d.Id; SiteId = d.SiteId; SiteName = d.SiteName; CustomerId = d.CustomerId; CustomerName = d.CustomerName;
        Permission = d.Permission;
        _name = d.Name; _line = d.Line ?? ""; _online = d.Online; _cpuPercent = d.CpuPercent;
        _memPercent = Percent(d.MemUsedBytes, d.MemTotalBytes);
        _diskUsedPercent = WorstDiskUsed(d.Disks.Select(x => (x.TotalBytes, x.FreeBytes)));
        _loggedInUser = d.LoggedInUser ?? ""; _ipText = string.Join(", ", d.IpAddresses);
        _os = d.Os ?? ""; _agentVersion = d.AgentVersion ?? ""; _lastSeen = d.LastSeen;
        _sessionsText = string.Join(", ", d.ActiveSessions); _monitors = d.Monitors;
        _warningText = WarningFor(d.HardwareConflict, d.HardwareIdMissing);
    }

    public static double Percent(ulong used, ulong total) => total == 0 ? 0 : Math.Round(used * 100.0 / total, 1);

    public static double WorstDiskUsed(IEnumerable<(ulong Total, ulong Free)> disks)
    {
        double worst = 0;
        foreach (var (total, free) in disks)
            if (total > 0) worst = Math.Max(worst, Percent(total - Math.Min(free, total), total));
        return worst;
    }

    public void ApplyStatus(DeviceStatus s)
    {
        Online = s.Online;
        if (s.LastSeenUnixMs > 0) LastSeen = DateTimeOffset.FromUnixTimeMilliseconds(s.LastSeenUnixMs);
        SessionsText = string.Join(", ", s.ActiveSessions);
        WarningText = WarningFor(s.HardwareConflict, s.HardwareIdMissing);
        var hb = s.LastHeartbeat;
        if (hb == null) return;
        CpuPercent = Math.Round(hb.CpuPercent, 1);
        MemPercent = Percent(hb.MemUsedBytes, hb.MemTotalBytes);
        DiskUsedPercent = WorstDiskUsed(hb.Disks.Select(x => (x.TotalBytes, x.FreeBytes)));
        LoggedInUser = hb.LoggedInUser;
        IpText = string.Join(", ", hb.IpAddresses);
        if (hb.Os.Length > 0) Os = hb.Os;
        if (hb.AgentVersion.Length > 0) AgentVersion = hb.AgentVersion;
        if (hb.Monitors.Count > 0)
            Monitors = hb.Monitors.Select(m => new MonitorDto
            { Index = m.Index, Name = m.Name, X = m.X, Y = m.Y, Width = m.Width, Height = m.Height, Primary = m.Primary }).ToList();
    }
}

public sealed record TreeSelection(string? CustomerId = null, string? SiteId = null, string? Line = null);

public static class DeviceFilter
{
    public static bool Matches(DeviceRow r, string? search, bool onlineOnly, TreeSelection? sel)
    {
        if (onlineOnly && !r.Online) return false;
        if (sel != null)
        {
            if (sel.CustomerId != null && r.CustomerId != sel.CustomerId) return false;
            if (sel.SiteId != null && r.SiteId != sel.SiteId) return false;
            if (sel.Line != null && r.Line != sel.Line) return false;
        }
        if (string.IsNullOrWhiteSpace(search)) return true;
        foreach (var term in search.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var hay = string.Join('\n', r.Name, r.LoggedInUser, r.IpText, r.Os, r.SiteName, r.CustomerName, r.Line);
            if (!hay.Contains(term, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }
}
