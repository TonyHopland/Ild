using System.Net.Http.Headers;
using ILD.Api.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog.Core;
using Serilog.Events;

namespace ILD.Tests.Integration;

/// <summary>
/// ASP.NET's loggers and the request log write to the static logger, which belongs to whichever test host
/// started last, so this runs alone: beside other hosts the token could be logged where nothing looks.
/// </summary>
[Collection(ProcessGlobalStateCollection.Name)]
public sealed class SignInTokenLoggingTests(SharedApiFactory factory) : IClassFixture<SharedApiFactory>
{
    [Theory]
    [InlineData(LogEventLevel.Information)]
    [InlineData(LogEventLevel.Verbose)]
    public async Task A_token_in_the_address_is_in_no_log_line(LogEventLevel level)
    {
        var ct = TestContext.Current.CancellationToken;
        var token = await factory.GetAdminTokenAsync();
        var client = factory.CreateClient();
        var buffer = factory.Services.GetRequiredService<LogEntryBuffer>();
        factory.Services.GetRequiredService<LoggingLevelSwitch>().MinimumLevel = level;

        (await client.PostAsync($"/hubs/loop-run/negotiate?negotiateVersion=1&access_token={token}", null, ct)).EnsureSuccessStatusCode();
        var hub = new Uri(factory.Server.BaseAddress, $"/hubs/loop-run?access_token={token}");
        using (await factory.Server.CreateWebSocketClient().ConnectAsync(hub, ct)) { }
        (await client.GetAsync($"/api/v1/auth/me?access_token={token}", ct)).EnsureSuccessStatusCode();
        var loggers = factory.Services.GetRequiredService<ILoggerFactory>();
        loggers.CreateLogger("Microsoft.AspNetCore.Probe").LogWarning("ASP.NET warning at {Probe}", level);

        var lines = buffer.Entries(buffer.Capacity);
        Assert.DoesNotContain(lines, line => line.Message.Contains(token) || line.Detail?.Contains(token) == true);
        Assert.Contains(lines, line => line.Source.StartsWith("Serilog.AspNetCore") && line.Message.Contains("/api/v1/auth/me"));
        Assert.Contains(lines, line => line.Message.Contains($"ASP.NET warning at {level}"));
    }
}
