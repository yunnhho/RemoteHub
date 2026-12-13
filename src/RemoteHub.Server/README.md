# RemoteHub.Server

ASP.NET Core (net10.0) minimal API + Kestrel WebSocket + EF Core 10 / SQL Server. Contract: `docs/DESIGN.md`.

## Run locally (Development)

Prerequisites: .NET 10 SDK, SQL Server Express at `.\SQLEXPRESS` (Windows auth). The dev connection string is in
`appsettings.Development.json` (no secret). Migrations are applied automatically at startup (DB `RemoteHub_Dev`).

Secrets go in user-secrets (stored outside the repo), never in appsettings:

```powershell
cd src/RemoteHub.Server
dotnet user-secrets set "Kestrel:Certificates:Default:Path" "C:\00W_RemoteHub\secrets\dev-cert.pfx"
dotnet user-secrets set "Kestrel:Certificates:Default:Password" (Get-Content ..\..\secrets\dev-cert.password.txt -Raw).Trim()
dotnet user-secrets set "RemoteHub:BootstrapAdmin" "admin"
dotnet user-secrets set "RemoteHub:BootstrapAdminPassword" "<at least 10 chars>"
dotnet run
```

Listens on `https://localhost:8443` only (IPv4 + IPv6 loopback, TLS 1.2/1.3, no plaintext port).
First login as the bootstrap admin: enroll TOTP (`totpSetupUri` → authenticator app → `/api/auth/totp/confirm`),
then `/api/auth/change-password` (all other endpoints return 403 `password_change_required` until then).

## Production configuration (environment variables)

| Variable | Meaning |
| --- | --- |
| `ConnectionStrings__Db` | SQL Server connection string (required) |
| `Kestrel__Certificates__Default__Path` / `__Password` | PFX for TLS |
| `Kestrel__Endpoints__Https__Url` | default `https://*:443` (all IPv4 + IPv6 interfaces) |
| `RemoteHub__BootstrapAdmin` / `RemoteHub__BootstrapAdminPassword` | first Admin, used only when there are no users |
| `RemoteHub__DataProtectionKeysPath` | Data Protection key ring (encrypts TOTP secrets). Default `%LOCALAPPDATA%\RemoteHub\keys`, DPAPI-protected on Windows. Back it up: losing it invalidates all TOTP enrollments |
| `RemoteHub__LoginRateLimitPerMinute` | per-IP limit for login / TOTP confirm / agent enroll (default 10) |
| `Audit__RetentionDays` | audit purge age, 0 = keep forever (default) |
| `RemoteHub__AgentCertPins` | comma-separated server certificate pins (current + next), pushed to agents before a certificate change |
| `RemoteHub__KnownProxies__0`, `__1`… | reverse proxy IPs whose `X-Forwarded-For` is trusted; empty (default) = forwarded headers ignored |

The audit table is append-only through trigger `TR_AuditLogs_AppendOnly`. Run the app under a DB login without
`ALTER` rights on that table, or the trigger can be disabled.

## Tests

```powershell
dotnet test tests/RemoteHub.Server.Tests --collect:"XPlat Code Coverage"
```

Integration tests create `RemoteHub_Test_<guid>` on `.\SQLEXPRESS` and drop it at the end.
