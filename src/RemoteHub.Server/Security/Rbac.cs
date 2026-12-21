namespace RemoteHub.Server.Security;

public enum AccessLevel { None = 0, View = 1, Control = 2 }

public sealed record Grant(string Scope, int ScopeId, string Level);

public static class Roles
{
    public const string Admin = "Admin";
    public const string User = "User";
    public static bool IsValid(string? role) => role is Admin or User;
}

public static class Rbac
{
    public const string ScopeCustomer = "customer";
    public const string LevelControl = "control";
    public const string LevelView = "view";
    /// <summary>Scope id of the devices without a group (their CustomerId is null in the database).</summary>
    public const int NoGroup = 0;

    /// <summary>
    /// Every account may view every device (user decision 2026-12-21). Control needs the Admin role or a control grant on the
    /// device's group ("customer" in code and database), or on <see cref="NoGroup"/> for a device without one.
    /// </summary>
    public static AccessLevel Resolve(bool isAdmin, IEnumerable<Grant> grants, int customerId)
    {
        var control = isAdmin || grants.Any(g => g.Scope == ScopeCustomer && g.ScopeId == customerId && g.Level == LevelControl);
        return control ? AccessLevel.Control : AccessLevel.View;
    }

    public static string ToWire(AccessLevel level) => level == AccessLevel.Control ? LevelControl : LevelView;

    public static bool IsValidGrant(Grant g) =>
        g.Scope == ScopeCustomer && g.Level == LevelControl && g.ScopeId >= NoGroup;
}
