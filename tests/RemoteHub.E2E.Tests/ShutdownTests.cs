using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RemoteHub.Console.Models;
using RemoteHub.Protocol;

namespace RemoteHub.E2E.Tests;

[Collection(E2ECollection.Name)]
public sealed class ShutdownTests
{
    /// <summary>Open sockets used to hold the stop for 30 s and then crash the service, which Windows restarts a minute later: in the middle of an update.</summary>
    [Fact]
    public async Task Server_stops_promptly_while_agents_and_consoles_are_connected()
    {
        var server = new E2EServer();
        await server.InitializeAsync();
        try
        {
            using var session = server.Session();
            var c = await session.Api.SendAsync<NamedItem>(HttpMethod.Post, "api/admin/customers", new { name = "c" });
            var s = await session.Api.SendAsync<NamedItem>(HttpMethod.Post, "api/admin/sites", new { customerId = c.Id, name = "s" });
            var code = await session.Api.SendAsync<EnrollCodeDto>(HttpMethod.Post, "api/admin/enroll-codes", new { siteId = s.Id, expiresHours = 1 });
            await using var agent = new FakeAgent(server.BaseUrl, server.Pin);
            await agent.EnrollAsync(code.Code!, "PC", "Windows 10 Pro");
            await agent.ConnectAsync();
            await agent.ExpectAsync(MsgType.AgentConfig, AgentConfig.Parser);
            session.StartControl();
            await TestUtil.Eventually(() => session.Control.IsConnected, "console control connected");

            var watch = Stopwatch.StartNew();
            var stop = () => server.Services.GetRequiredService<IHost>().StopAsync(); // limit: HostOptions.ShutdownTimeout, 30 s

            await stop.Should().NotThrowAsync();
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
        }
        finally { await ((IAsyncLifetime)server).DisposeAsync(); }
    }
}
