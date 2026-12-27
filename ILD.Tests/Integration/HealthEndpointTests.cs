using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using ILD.Api.Controllers;
using ILD.Data.Entities;
using ILD.Data.DTOs;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ILD.Tests.Integration;

/// <summary>
/// Proves the ILD image surfaces the build-time informational version on
/// <c>/health</c>, which is what CI stamps to the release tag (docs/adr/0012).
/// </summary>
public sealed class HealthEndpointTests
{
    [Fact]
    public async Task Health_reports_the_stamped_informational_version()
    {
        using var factory = new ApiFactory();
        var client = factory.CreateClient();

        var resp = await client.GetAsync("/api/v1/health", TestContext.Current.CancellationToken);
        var body = await resp.Content.ReadFromJsonAsync<HealthResponse>(
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }, TestContext.Current.CancellationToken);

        var expected = typeof(HealthController).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

        Assert.NotNull(body);
        // /health must report the informational version (release stamp == tag),
        // not the numeric AssemblyVersion the props pin.
        Assert.Equal(expected, body!.Version);
        // A plain build carries no source-revision suffix, so a release stamp of
        // X.Y.Z surfaces exactly as the tag rather than X.Y.Z+<sha>.
        Assert.DoesNotContain("+", body.Version);
    }

    [Fact]
    public async Task Health_answers_503_without_connection_details_when_the_database_is_unreachable()
    {
        // Port 1 is privileged and unused, so the connection is refused at once.
        await using var services = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseNpgsql(
                "Host=127.0.0.1;Port=1;Database=secret_db;Username=secret_user;Password=secret_password;Pooling=false"))
            .BuildServiceProvider();
        var controller = new HealthController(
            services.GetRequiredService<IServiceScopeFactory>(), NullLogger<HealthController>.Instance);

        var result = Assert.IsType<ObjectResult>(
            await controller.Check(TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, result.StatusCode);
        var body = Assert.IsType<HealthResponse>(result.Value);
        Assert.Equal("unhealthy", body.Database.Status);
        Assert.NotEmpty(body.Version);
        var json = JsonSerializer.Serialize(body);
        Assert.DoesNotContain("127.0.0.1", json);
        Assert.DoesNotContain("secret_", json);
    }
}
