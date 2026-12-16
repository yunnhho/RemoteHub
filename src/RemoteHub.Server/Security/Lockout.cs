using RemoteHub.Server.Data;

namespace RemoteHub.Server.Security;

/// <summary>Login lockout policy: 5 consecutive failures → locked for 15 minutes.</summary>
public static class Lockout
{
    public const int MaxFailures = 5;
    public static readonly TimeSpan Duration = TimeSpan.FromMinutes(15);

    public static bool IsLocked(AdminUser u, DateTimeOffset now) => u.LockedUntil is { } until && until > now;

    // Failures are counted atomically in the DB by AuthEndpoints.FailAsync.

    public static void RegisterSuccess(AdminUser u)
    {
        u.FailedCount = 0;
        u.LockedUntil = null;
    }
}
