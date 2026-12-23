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
The bootstrap admin logs in with that id and password. The password is never forced to change, so pick a strong one
(change it with `POST /api/auth/change-password` or Console > admin > password reset).

## Production configuration

An installed server reads `%ProgramData%\RemoteHub Server\appsettings.json`, written by the server setup. Its values win over
environment variables, and only this file is part of the daily backup, so put settings there and not in the environment.
Restart the service `RemoteHubServer` after a change. A `:` below is one level of nesting in the JSON:
`"Audit": { "RetentionDays": 365 }`.

| Key | Meaning |
| --- | --- |
| `ConnectionStrings:Db` | SQL Server connection string (required, written by the setup) |
| `Kestrel:Certificates:Default:Path` / `:Password` | PFX for TLS (written by the setup; keep the file name `hub.pfx`) |
| `Kestrel:Endpoints:Https:Url` | default `https://*:443` (all IPv4 + IPv6 interfaces) |
| `Backup:Folder` / `:Time` / `:KeepDays` | daily backup (written by the setup), see the main README |
| `RemoteHub:LoginRateLimitPerMinute` | per-IP limit for login / agent enroll (default 10) |
| `Audit:RetentionDays` | audit purge age, 0 = keep forever (default) |
| `RemoteHub:AgentCertPins` | comma-separated server certificate pins (current + next), pushed to agents before a certificate change |
| `RemoteHub:KnownProxies` | array of reverse proxy IPs whose `X-Forwarded-For` is trusted; empty (default) = forwarded headers ignored |

`RemoteHub:BootstrapAdmin` / `RemoteHub:BootstrapAdminPassword` (first Admin, used only when there are no users) are for development:
the setup creates the first Admin of an installed server.

The audit table is append-only through trigger `TR_AuditLogs_AppendOnly`. Run the app under a DB login without
`ALTER` rights on that table, or the trigger can be disabled.

## Tests

```powershell
dotnet test tests/RemoteHub.Server.Tests --collect:"XPlat Code Coverage"
```

Integration tests create `RemoteHub_Test_<guid>` on `.\SQLEXPRESS` and drop it at the end.
