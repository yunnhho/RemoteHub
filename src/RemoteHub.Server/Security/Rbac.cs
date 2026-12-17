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

    /// <summary>Admin → control. Otherwise the highest grant on the device's customer; none → no access.</summary>
    public static AccessLevel Resolve(bool isAdmin, IEnumerable<Grant> grants, int customerId)
    {
        if (isAdmin) return AccessLevel.Control;
        var best = AccessLevel.None;
        foreach (var g in grants)
        {
            if (g.Scope != ScopeCustomer || g.ScopeId != customerId) continue;
            var level = ParseLevel(g.Level);
            if (level > best) best = level;
        }
        return best;
    }

    public static AccessLevel ParseLevel(string? level) => level switch
    {
        LevelControl => AccessLevel.Control,
        LevelView => AccessLevel.View,
        _ => AccessLevel.None,
    };

    public static string ToWire(AccessLevel level) => level == AccessLevel.Control ? LevelControl : LevelView;

    public static bool IsValidGrant(Grant g) =>
        g.Scope == ScopeCustomer && g.Level is LevelControl or LevelView && g.ScopeId > 0;
}
