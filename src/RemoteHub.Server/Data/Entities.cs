namespace RemoteHub.Server.Data;

/// <summary>A group of devices ("그룹" in the Console). A device needs none.</summary>
public class Customer
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
}

public class Device
{
    public Guid Id { get; set; }
    public int? CustomerId { get; set; }
    public Customer? Customer { get; set; }
    /// <summary>The name the admin gave on the enroll code: unique across all devices.</summary>
    public string Name { get; set; } = "";
    public string MachineName { get; set; } = "";
    public string Os { get; set; } = "";
    public string AgentVersion { get; set; } = "";
    public string MonitorsJson { get; set; } = "[]";
    public DateTimeOffset? LastSeen { get; set; }
    public string TokenHash { get; set; } = "";
    public bool Revoked { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>Hardware fingerprint pinned on the first agent connection; another value = cloned PC (refused).</summary>
    public string? HardwareId { get; set; }
}

public class EnrollCode
{
    public int Id { get; set; }
    public string CodeHash { get; set; } = "";
    public int? CustomerId { get; set; }
    public Customer? Customer { get; set; }
    /// <summary>The device enrolled with this code gets this name.</summary>
    public string DeviceName { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
    public Guid? UsedByDeviceId { get; set; }
}

public class AdminUser
{
    public int Id { get; set; }
    public string Login { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public string Role { get; set; } = "User";
    public int FailedCount { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
    public bool Disabled { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public List<Permission> Permissions { get; set; } = [];
}

public class Permission
{
    public int Id { get; set; }
    public int AdminUserId { get; set; }
    public string Scope { get; set; } = "";
    public int ScopeId { get; set; }
    public string Level { get; set; } = "";
}

public class Session
{
    public Guid Id { get; set; }
    public Guid DeviceId { get; set; }
    public int AdminUserId { get; set; }
    public string Kind { get; set; } = "";
    public string Mode { get; set; } = "";
    public int Monitor { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public string? EndReason { get; set; }
}

public class AuditLog
{
    public long Id { get; set; }
    public DateTimeOffset At { get; set; }
    public string Actor { get; set; } = "";
    public Guid? DeviceId { get; set; }
    public string Action { get; set; } = "";
    public string Detail { get; set; } = "{}";
}

public class AgentRelease
{
    public int Id { get; set; }
    public string Version { get; set; } = "";
    public byte[] Package { get; set; } = [];
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
    public string Signature { get; set; } = "";
    /// <summary>Offered to every device; <see cref="GroupIds"/> is empty then.</summary>
    public bool AllGroups { get; set; }
    /// <summary>Offered to the devices of these groups (0 = the devices without one). Empty = to nobody. The id of a deleted group stays: ids are never reused.</summary>
    public List<int> GroupIds { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
}

public class Setting
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}
