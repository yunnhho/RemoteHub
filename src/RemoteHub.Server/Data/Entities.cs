namespace RemoteHub.Server.Data;

public class Customer
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public List<Site> Sites { get; set; } = [];
}

public class Site
{
    public int Id { get; set; }
    public int CustomerId { get; set; }
    public Customer? Customer { get; set; }
    public string Name { get; set; } = "";
}

public class Device
{
    public Guid Id { get; set; }
    public int SiteId { get; set; }
    public Site? Site { get; set; }
    public string Name { get; set; } = "";
    public string Line { get; set; } = "";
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
    public int SiteId { get; set; }
    public Site? Site { get; set; }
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
    /// <summary>Data Protection ciphertext; null = TOTP not enrolled yet.</summary>
    public string? TotpSecretProtected { get; set; }
    public long TotpLastStep { get; set; }
    public string Role { get; set; } = "User";
    public int FailedCount { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
    public bool Disabled { get; set; }
    public bool MustChangePassword { get; set; }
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
    public int RolloutPercent { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class Setting
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}
