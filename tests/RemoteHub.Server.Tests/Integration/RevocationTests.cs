using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RemoteHub.Protocol;
using RemoteHub.Server.Realtime;
using RemoteHub.Server.Security;

namespace RemoteHub.Server.Tests.Integration;

/// <summary>H2 / L3: live relay sessions end when the rights or the token behind them go away.</summary>
[Collection(ServerCollection.Name)]
public class RevocationTests(ServerFixture f)
{
    private sealed record Live(TestUser Admin, TestUser User, Guid DeviceId, int CustomerId, int SiteId, WsPeer Agent, WsPeer Console);

    private async Task<Live> SetupAsync(string role, params Func<int, int, Grant>[] grants)
    {
        var admin = await f.CreateUserAsync(Roles.Admin);
        var (customerId, siteId) = await f.CreateSiteAsync();
        var (deviceId, token) = await f.EnrollDeviceAsync(admin.Token, siteId);
        var user = await f.CreateUserAsync(role, grants.Select(g => g(customerId, siteId)).ToArray());
        var agent = await f.ConnectAsync("/ws/agent", "Device " + token);
        await agent.ExpectAsync(MsgType.AgentConfig);
        await agent.SendAsync(MsgType.Heartbeat, AgentTests.Beat());
        var console = await f.ConnectAsync("/ws/console", "Bearer " + user.Token);
        await AgentTests.ExpectStatusAsync(console, deviceId, s => s.Online);
        return new Live(admin, user, deviceId, customerId, siteId, agent, console);
    }

    /// <summary>Starts and pairs a session; returns the console- and agent-side relay sockets.</summary>
    private async Task<(string Id, WsPeer ConsoleRelay, WsPeer AgentRelay)> OpenAsync(Live l, SessionKind kind, SessionMode mode, string? token = null, WsPeer? console = null)
    {
        console ??= l.Console;
        await console.SendAsync(MsgType.SessionRequest, new SessionRequest { RequestId = "r", DeviceId = l.DeviceId.ToString(), Kind = kind, Mode = mode });
        var resp = (await console.ExpectAsync(MsgType.SessionResponse)).Unpack(SessionResponse.Parser);
        resp.Ok.Should().BeTrue(resp.Error?.Code);
        var start = (await l.Agent.ExpectAsync(MsgType.SessionStart)).Unpack(SessionStart.Parser);
        var consoleRelay = await f.ConnectAsync($"/ws/relay?session_id={resp.SessionId}", "Bearer " + (token ?? l.User.Token));
        var agentRelay = await f.ConnectAsync($"/ws/relay?session_id={resp.SessionId}", "Session " + start.AgentToken);
        return (resp.SessionId, consoleRelay, agentRelay);
    }

    private async Task ExpectRevokedAsync(Live l, string sessionId, WsPeer agentRelay)
    {
        (await agentRelay.WaitClosedAsync()).Should().BeTrue();
        SessionEnd end;
        do end = (await l.Agent.ExpectAsync(MsgType.SessionEnd)).Unpack(SessionEnd.Parser);
        while (end.SessionId != sessionId);
        end.Reason.Should().Be("revoked");
    }

    private bool IsActive(string sessionId) => f.Get<SessionManager>().Get(Guid.Parse(sessionId)) is not null;

    [Fact]
    public async Task PermissionDowngrade_EndsFileSession_ButKeepsViewSession()
    {
        var l = await SetupAsync(Roles.User, (customer, _) => new Grant("customer", customer, "control"));
        await using var agentCtl = l.Agent;
        await using var consoleCtl = l.Console;
        var file = await OpenAsync(l, SessionKind.File, SessionMode.Control);
        var view = await OpenAsync(l, SessionKind.Stream, SessionMode.View);

        (await f.Client(l.Admin.Token).PutAsJsonAsync($"/api/admin/users/{l.User.Id}/permissions", new[] { new { scope = "customer", scopeId = l.CustomerId, level = "view" } }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        await ExpectRevokedAsync(l, file.Id, file.AgentRelay);
        IsActive(view.Id).Should().BeTrue();

        (await f.Client(l.Admin.Token).PutAsJsonAsync($"/api/admin/users/{l.User.Id}/permissions", Array.Empty<object>()))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        await ExpectRevokedAsync(l, view.Id, view.AgentRelay);
    }

    [Fact]
    public async Task AdminDemotedToUser_LosesSession()
    {
        var l = await SetupAsync(Roles.Admin);
        await using var agentCtl = l.Agent;
        await using var consoleCtl = l.Console;
        var s = await OpenAsync(l, SessionKind.Stream, SessionMode.Control);
        (await f.Client(l.Admin.Token).PutAsJsonAsync($"/api/admin/users/{l.User.Id}", new { role = "User", disabled = false }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        await ExpectRevokedAsync(l, s.Id, s.AgentRelay);
    }

    [Fact]
    public async Task DeviceMovedToUngrantedCustomer_EndsSession()
    {
        var l = await SetupAsync(Roles.User, (customer, _) => new Grant("customer", customer, "control"));
        await using var agentCtl = l.Agent;
        await using var consoleCtl = l.Console;
        var s = await OpenAsync(l, SessionKind.Stream, SessionMode.Control);
        var (_, otherSite) = await f.CreateSiteAsync();
        (await f.Client(l.Admin.Token).PutAsJsonAsync($"/api/admin/devices/{l.DeviceId}", new { name = "pc", siteId = otherSite, line = "" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        await ExpectRevokedAsync(l, s.Id, s.AgentRelay);
    }

    [Fact]
    public async Task SiteMovedToOtherCustomer_EndsCustomerScopedSession()
    {
        var l = await SetupAsync(Roles.User, (customer, _) => new Grant("customer", customer, "control"));
        await using var agentCtl = l.Agent;
        await using var consoleCtl = l.Console;
        var s = await OpenAsync(l, SessionKind.File, SessionMode.Control);
        var (otherCustomer, _) = await f.CreateSiteAsync();
        (await f.Client(l.Admin.Token).PutAsJsonAsync($"/api/admin/sites/{l.SiteId}", new { customerId = otherCustomer, name = ServerFixture.UniqueName("site") }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        await ExpectRevokedAsync(l, s.Id, s.AgentRelay);
    }

    [Fact]
    public async Task Logout_EndsSessionsOfThatToken()
    {
        var l = await SetupAsync(Roles.User, (customer, _) => new Grant("customer", customer, "control"));
        await using var agentCtl = l.Agent;
        await using var consoleCtl = l.Console;
        var s = await OpenAsync(l, SessionKind.File, SessionMode.Control);
        (await f.Client(l.User.Token).PostAsync("/api/auth/logout", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await ExpectRevokedAsync(l, s.Id, s.AgentRelay);
    }

    [Fact]
    public async Task ExpiredToken_EndsSession_OnSweep()
    {
        var l = await SetupAsync(Roles.User, (customer, _) => new Grant("customer", customer, "control"));
        await using var agentCtl = l.Agent;
        await using var consoleCtl = l.Console;
        var s = await OpenAsync(l, SessionKind.Stream, SessionMode.Control);
        f.Get<AdminTokenStore>().Revoke(l.User.Token); // same effect as idle/absolute expiry
        await f.Services.GetServices<IHostedService>().OfType<Housekeeping>().Single().FastSweepAsync();
        await ExpectRevokedAsync(l, s.Id, s.AgentRelay);
    }

    [Fact]
    public async Task RelayAttach_RequiresTheTokenThatStartedTheSession()
    {
        var l = await SetupAsync(Roles.User, (customer, _) => new Grant("customer", customer, "control"));
        await using var agentCtl = l.Agent;
        await using var consoleCtl = l.Console;
        var second = await f.LoginAsync(l.User);
        await l.Console.SendAsync(MsgType.SessionRequest, new SessionRequest { RequestId = "r", DeviceId = l.DeviceId.ToString(), Kind = SessionKind.Stream, Mode = SessionMode.View });
        var resp = (await l.Console.ExpectAsync(MsgType.SessionResponse)).Unpack(SessionResponse.Parser);
        (await f.ConnectFailureAsync($"/ws/relay?session_id={resp.SessionId}", "Bearer " + second)).Should().Be(401);
    }

    [Fact]
    public async Task ChangePassword_RevokesOtherTokens_AndTheirSessions()
    {
        var l = await SetupAsync(Roles.User, (customer, _) => new Grant("customer", customer, "control"));
        await using var agentCtl = l.Agent;
        await using var consoleCtl = l.Console;
        var s = await OpenAsync(l, SessionKind.File, SessionMode.Control);
        var other = await f.LoginAsync(l.User);

        (await f.Client(other).PostAsJsonAsync("/api/auth/change-password", new { currentPassword = l.User.Password, newPassword = "brand-new-password-1" }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        await ExpectRevokedAsync(l, s.Id, s.AgentRelay);
        (await f.Client(l.User.Token).GetAsync("/api/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await f.Client(other).GetAsync("/api/me")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ViewSessions_AreCappedPerUserPerDevice()
    {
        var l = await SetupAsync(Roles.User, (customer, _) => new Grant("customer", customer, "view"));
        await using var agentCtl = l.Agent;
        await using var consoleCtl = l.Console;
        for (var i = 0; i < SessionPolicy.MaxViewSessionsPerUserPerDevice; i++)
        {
            await l.Console.SendAsync(MsgType.SessionRequest, new SessionRequest { RequestId = "v" + i, DeviceId = l.DeviceId.ToString(), Kind = SessionKind.Stream, Mode = SessionMode.View });
            (await l.Console.ExpectAsync(MsgType.SessionResponse)).Unpack(SessionResponse.Parser).Ok.Should().BeTrue();
        }
        await l.Console.SendAsync(MsgType.SessionRequest, new SessionRequest { RequestId = "vx", DeviceId = l.DeviceId.ToString(), Kind = SessionKind.Stream, Mode = SessionMode.View });
        (await l.Console.ExpectAsync(MsgType.SessionResponse)).Unpack(SessionResponse.Parser).Error.Code.Should().Be("busy");
        await f.Get<SessionManager>().EndForDeviceAsync(l.DeviceId, "closed");
    }
}
