namespace RemoteHub.Console.Models;

public sealed class DiskDto
{
    public string Name { get; set; } = "";
    public ulong TotalBytes { get; set; }
    public ulong FreeBytes { get; set; }
}

public sealed class MonitorDto
{
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool Primary { get; set; }
}

public sealed class DeviceDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string SiteId { get; set; } = "";
    public string SiteName { get; set; } = "";
    public string CustomerId { get; set; } = "";
    public string CustomerName { get; set; } = "";
    public string? Line { get; set; }
    public string? Os { get; set; }
    public string? AgentVersion { get; set; }
    public bool Online { get; set; }
    public DateTimeOffset? LastSeen { get; set; }
    public double CpuPercent { get; set; }
    public ulong MemTotalBytes { get; set; }
    public ulong MemUsedBytes { get; set; }
    public List<DiskDto> Disks { get; set; } = new();
    public string? LoggedInUser { get; set; }
    public List<string> IpAddresses { get; set; } = new();
    public List<MonitorDto> Monitors { get; set; } = new();
    public List<string> ActiveSessions { get; set; } = new();
    public bool Revoked { get; set; }
    public string Permission { get; set; } = "view";
}

public sealed class TreeSite
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public List<string> Lines { get; set; } = new();
}

public sealed class TreeCustomer
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public List<TreeSite> Sites { get; set; } = new();
}

public sealed class LoginResponse
{
    public string? Token { get; set; }
    public bool TotpSetupRequired { get; set; }
    public string? TotpSetupUri { get; set; }
    public string? PendingToken { get; set; }
    public string Login { get; set; } = "";
    public string Role { get; set; } = "User";
    public bool MustChangePassword { get; set; }
}

public sealed class TotpConfirmResponse
{
    public string Token { get; set; } = "";
    public string Login { get; set; } = "";
    public string Role { get; set; } = "User";
    public bool MustChangePassword { get; set; }
}

public sealed class PermissionDto
{
    public string Scope { get; set; } = "site";
    public string ScopeId { get; set; } = "";
    public string Level { get; set; } = "view";
}

public sealed class NamedItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string CustomerId { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore] public string CustomerName { get; set; } = "";
    public override string ToString() => Name;
}

public sealed class UserDto
{
    public string Id { get; set; } = "";
    public string Login { get; set; } = "";
    public string Role { get; set; } = "User";
    public bool Disabled { get; set; }
    public bool Locked { get; set; }
    public bool TotpEnrolled { get; set; }
}

public sealed class EnrollCodeDto
{
    public string Id { get; set; } = "";
    public string? SiteId { get; set; }
    public string? SiteName { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
    public bool Used => UsedAt != null;
    public string? Code { get; set; }
}

public sealed class ReleaseDto
{
    public string Id { get; set; } = "";
    public string Version { get; set; } = "";
    public int RolloutPercent { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}

public sealed class AuditEntryDto
{
    public string? Id { get; set; }
    public DateTimeOffset? Time { get; set; }
    public DateTimeOffset? At { get; set; }
    public DateTimeOffset? Timestamp { get; set; }
    public string? Actor { get; set; }
    public string? Action { get; set; }
    public string? DeviceId { get; set; }
    public string? DeviceName { get; set; }
    public string? Detail { get; set; }
    public string? Details { get; set; }
    public DateTimeOffset? When => Time ?? At ?? Timestamp;
    public string Text => Detail ?? Details ?? "";
}
