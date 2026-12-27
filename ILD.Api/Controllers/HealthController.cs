using System.Reflection;
using ILD.Data.Entities;
using ILD.Data.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ILD.Api.Controllers;

[ApiController]
[Route("api/v1/[controller]")]
// Readiness has to answer before anyone can log in: container orchestrators and
// uptime probes carry no ILD token.
[AllowAnonymous]
public class HealthController : ControllerBase
{
    private static readonly TimeSpan DatabaseTimeout = TimeSpan.FromSeconds(3);

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<HealthController> _logger;

    public HealthController(IServiceScopeFactory scopes, ILogger<HealthController> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    [HttpGet]
    public async Task<IActionResult> Check(CancellationToken ct)
    {
        var health = new HealthResponse();
        // Report the build-time informational version (CI stamps it to the
        // release tag via -p:Version; see docs/adr/0012). Read it from this
        // assembly rather than the entry assembly so it resolves to ILD.Api
        // under the test host as well as the published app.
        health.Version = typeof(HealthController).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

        var connected = await CanReachDatabaseAsync(ct);
        health.Database.Status = connected ? "healthy" : "unhealthy";
        health.Database.Message = connected ? "Connected" : "Cannot connect";

        try
        {
            var dataDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data");
            if (Directory.Exists(dataDir))
            {
                var drive = new DriveInfo(Path.GetPathRoot(dataDir)!);
                var freeGb = drive.AvailableFreeSpace / (1024 * 1024 * 1024);
                health.DiskSpace.Status = freeGb < 1 ? "unhealthy" : "healthy";
                health.DiskSpace.Message = $"{freeGb:F1} GB free";
            }
            else
            {
                Directory.CreateDirectory(dataDir);
                health.DiskSpace.Status = "healthy";
                health.DiskSpace.Message = "Data directory created";
            }
        }
        catch (Exception ex)
        {
            health.DiskSpace.Status = "unhealthy";
            health.DiskSpace.Message = ex.Message;
        }

        health.Connectivity.Status = "healthy";
        health.Connectivity.Message = "OK";
        health.CheckedAt = DateTime.UtcNow;

        var allHealthy = health.Database.Status == "healthy" && health.DiskSpace.Status == "healthy";

        return allHealthy ? Ok(health) : StatusCode(StatusCodes.Status503ServiceUnavailable, health);
    }

    // The reason goes to the log and not into the answer: the answer is anonymous,
    // and an exception's message can name the database server and user.
    private async Task<bool> CanReachDatabaseAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(DatabaseTimeout);
        try
        {
            // Npgsql does not observe the token while it connects to a server that
            // never answers, so the wait has a limit of its own.
            return await ProbeDatabaseAsync(timeout.Token).WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Health check: the database did not answer within {Seconds} seconds", DatabaseTimeout.TotalSeconds);
            return false;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Health check: the database could not be checked");
            return false;
        }
    }

    // In a scope of its own: the probe can outlive the request, and a context
    // that is still connecting cannot be disposed.
    private async Task<bool> ProbeDatabaseAsync(CancellationToken ct)
    {
        await using var scope = _scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.CanConnectAsync(ct);
    }
}
