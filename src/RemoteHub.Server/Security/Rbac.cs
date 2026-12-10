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
    public const string ScopeSite = "site";
    public const string LevelControl = "control";
    public const string LevelView = "view";

    /// <summary>Admin → control. Otherwise the highest grant matching the device's site or customer; none → no access.</summary>
    public static AccessLevel Resolve(bool isAdmin, IEnumerable<Grant> grants, int siteId, int customerId)
    {
        if (isAdmin) return AccessLevel.Control;
        var best = AccessLevel.None;
        foreach (var g in grants)
        {
            var matches = (g.Scope == ScopeSite && g.ScopeId == siteId) || (g.Scope == ScopeCustomer && g.ScopeId == customerId);
            if (!matches) continue;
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
        g.Scope is ScopeCustomer or ScopeSite && g.Level is LevelControl or LevelView && g.ScopeId > 0;
}
