using System.Text.Json.Serialization;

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
    /// <summary>Group ("customer" on the server), <see cref="NamedItem.NoGroup"/> = none.</summary>
    public int CustomerId { get; set; }
    public string CustomerName { get; set; } = "";
    private int? _editedGroup;
    /// <summary>The group picked in the admin list; <see cref="CustomerId"/> until it is changed there.</summary>
    [JsonIgnore] public int GroupId { get => _editedGroup ?? CustomerId; set => _editedGroup = value == CustomerId ? null : value; }
    [JsonIgnore] public bool GroupEdited => _editedGroup != null;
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
    public bool HardwareConflict { get; set; }
    public bool HardwareIdMissing { get; set; }
}

public sealed class TreeCustomer
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
}

public sealed class LoginResponse
{
    public string? Token { get; set; }
    public string Login { get; set; } = "";
    public string Role { get; set; } = "User";
}

public sealed class PermissionDto
{
    public string Scope { get; set; } = "customer";
    public int ScopeId { get; set; }
    /// <summary>Always control: every account may view every PC.</summary>
    public string Level { get; set; } = "control";
}

public sealed class NamedItem
{
    public const string NoGroupName = "그룹 없음";
    /// <summary>The choice for PCs without a group. Real ids start at 1.</summary>
    public static readonly NamedItem NoGroup = new() { Id = 0, Name = NoGroupName };
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public override string ToString() => Name;
}

public sealed class UserDto
{
    public int Id { get; set; }
    public string Login { get; set; } = "";
    public string Role { get; set; } = "User";
    public bool Disabled { get; set; }
    public bool Locked { get; set; }
}

public sealed class EnrollCodeDto
{
    public int Id { get; set; }
    public int? CustomerId { get; set; }
    public string? CustomerName { get; set; }
    public string? DeviceName { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
    public bool Used => UsedAt != null;
    public string? Code { get; set; }
}

public sealed class ReleaseDto
{
    public int Id { get; set; }
    public string Version { get; set; } = "";
    public int RolloutPercent { get; set; }
    /// <summary>For the list's dropdown; keeps a value set before the steps of 10 selectable.</summary>
    public IEnumerable<int> RolloutChoices => ViewModels.AdminViewModel.Rollouts.Append(RolloutPercent).Distinct().Order();
    /// <summary>Only the newest upload can be changed; older ones keep the value they were rolled out with.</summary>
    [JsonIgnore] public bool IsLatest { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}

public sealed class AuditCountDto
{
    public int Total { get; set; }
}

public sealed class AuditEntryDto
{
    public long Id { get; set; }
    public DateTimeOffset? At { get; set; }
    public string? Actor { get; set; }
    public string? Action { get; set; }
    public string ActionText => Logic.AuditActions.Label(Action ?? "");
    public string? DeviceId { get; set; }
    public string? DeviceName { get; set; }
    /// <summary>A deleted device has no name any more.</summary>
    public string? DeviceText => DeviceName ?? DeviceId;
    public string? Detail { get; set; }
}
