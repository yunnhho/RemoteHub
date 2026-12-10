using Microsoft.AspNetCore.DataProtection;
using RemoteHub.Server.Data;

namespace RemoteHub.Server.Security;

/// <summary>Encrypts TOTP secrets at rest with ASP.NET Data Protection.</summary>
public sealed class TotpProtector(IDataProtectionProvider provider)
{
    private readonly IDataProtector _protector = provider.CreateProtector("RemoteHub.TotpSecret.v1");

    public string Protect(byte[] secret) => Convert.ToBase64String(_protector.Protect(secret));
    public byte[] Unprotect(string protectedSecret) => _protector.Unprotect(Convert.FromBase64String(protectedSecret));
}

public sealed class PendingTotp(int userId, byte[] secret)
{
    public int UserId { get; } = userId;
    public byte[] Secret { get; } = secret;
}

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
