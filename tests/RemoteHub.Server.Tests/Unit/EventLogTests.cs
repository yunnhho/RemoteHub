using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.EventLog;

namespace RemoteHub.Server.Tests.Unit;

/// <summary>As a Windows service the event log is the only place the server's log goes to, and .NET keeps only warnings there by default.</summary>
[SupportedOSPlatform("windows")]
public class EventLogTests
{
    [Theory]
    [InlineData("RemoteHub.Server.Realtime.AgentSocket", LogLevel.Information, true)] // who connected and disconnected
    [InlineData("Microsoft.Hosting.Lifetime", LogLevel.Information, true)]            // started, stopping
    [InlineData("Microsoft.AspNetCore.Routing", LogLevel.Information, false)]         // one line per request
    [InlineData("Microsoft.EntityFrameworkCore.Database", LogLevel.Information, false)]
    [InlineData("Microsoft.AspNetCore.Routing", LogLevel.Warning, true)]
    public void ShippedSettings_DecideWhatReachesTheEventLog(string category, LogLevel level, bool written)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = ServerProject(), EnvironmentName = "Production" });
        builder.Services.RemoveAll<ILoggerProvider>();
        builder.Services.AddSingleton<ILoggerProvider, EventLogLoggerProvider>();
        using var services = builder.Services.BuildServiceProvider();

        services.GetRequiredService<ILoggerFactory>().CreateLogger(category).IsEnabled(level).Should().Be(written);
    }

    private static string ServerProject()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RemoteHub.sln"))) dir = dir.Parent;
        return Path.Combine(dir!.FullName, "src", "RemoteHub.Server");
    }
}
