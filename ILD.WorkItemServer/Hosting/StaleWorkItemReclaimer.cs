using ILD.WorkItemServer.Domain;
using ILD.WorkItemServer.Services;

namespace ILD.WorkItemServer.Hosting;

/// <summary>
/// Periodically ends the claims of ILD instances that have stopped
/// heartbeating. Default cadence and timeout are configurable via the
/// WorkItemServer:StaleTimeoutMinutes / StaleScanIntervalSeconds settings.
/// </summary>
public sealed class StaleWorkItemReclaimer : BackgroundService
{
    private static readonly WorkItemActor Actor = new("system", WorkItemActorKind.System, "system: stale reclaim", null);

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<StaleWorkItemReclaimer> _logger;
    private readonly TimeSpan _interval;
    private readonly TimeSpan _timeout;
    private readonly ImportGate _importGate;

    public StaleWorkItemReclaimer(
        IServiceScopeFactory scopes,
        IConfiguration config,
        ILogger<StaleWorkItemReclaimer> logger,
        ImportGate importGate)
    {
        _scopes = scopes;
        _logger = logger;
        _importGate = importGate;
        _timeout = ClaimTimeout.From(config).Value;
        // A longer interval would look like an outage to the next pass, which then gives every claim fresh time.
        _interval = TimeSpan.FromSeconds(Math.Min(config.GetValue<int?>("WorkItemServer:StaleScanIntervalSeconds") ?? 30, 60));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // An import in progress holds the gate, and the rows it restores carry heartbeats
                // from when the backup was made: a pass now would reclaim every claimed item.
                using var pass = _importGate.TryEnterPass();
                if (pass is not null)
                {
                    using var scope = _scopes.CreateScope();
                    scope.ServiceProvider.GetRequiredService<WorkItemServerDbContext>().HistoryActor = Actor;
                    var svc = scope.ServiceProvider.GetRequiredService<IWorkItemService>();
                    var n = await svc.ReclaimStaleAsync(_timeout, stoppingToken);
                    if (n > 0) _logger.LogInformation("Ended {Count} claim(s) of ILDs that stopped answering", n);
                }
            }
            catch (OperationCanceledException) { /* shutdown */ }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Stale reclaim pass failed");
            }

            try { await Task.Delay(_interval, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }
}
