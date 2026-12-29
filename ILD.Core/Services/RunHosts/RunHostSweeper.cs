using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.RunHosts;

/// <summary>
/// Removes the objects of runs that are finished or gone, on a timer. A run host deletes a run's objects when the run ends;
/// this is for what an ILD that was killed mid-run, or a cluster or socket that was unreachable, left behind.
/// It only ever touches objects labelled with its own instance. The same sweep runs once at startup, with the other leftovers.
/// Beside the sweep, it keeps the agents ILD has installed in the toolchain store, so a run or chat does not wait for them,
/// removes the listed tools' replaced versions within hours, and prunes the store once a day, when it is told the
/// repositories ILD has (the zone of any other is removed).
/// </summary>
public sealed class RunHostSweeper(
    IRunSweep? sweep, Func<CancellationToken, Task<IReadOnlySet<Guid>>> liveIds, ILogger<RunHostSweeper>? logger = null,
    Func<CancellationToken, Task<IReadOnlySet<Guid>>>? repositoryIds = null)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Only a host with environments of its own has anything to sweep.
        if (sweep is null) return;

        await sweep.CheckAsync(stoppingToken);
        await Task.WhenAll(SweepLoopAsync(sweep, stoppingToken), WarmLoopAsync(sweep, stoppingToken), RetiredToolsLoopAsync(sweep, stoppingToken), PruneLoopAsync(sweep, stoppingToken));
    }

    private async Task SweepLoopAsync(IRunSweep isolated, CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(isolated.SweepInterval);
        while (await WaitForNextAsync(timer, stoppingToken))
        {
            try
            {
                await SweepAsync(isolated, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogWarning(ex, "A sweep of what runs left behind failed; the next one tries again");
            }
        }
    }

    // Often, and from the start: an agent ILD installs or updates is in the store within a minute, not at the next run.
    private static async Task WarmLoopAsync(IRunSweep isolated, CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(WarmInterval);
        do
        {
            await isolated.WarmAgentToolsAsync(stoppingToken);
        }
        while (await WaitForNextAsync(timer, stoppingToken));
    }

    private static readonly TimeSpan WarmInterval = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan RetiredToolsInterval = TimeSpan.FromMinutes(30);

    private static async Task RetiredToolsLoopAsync(IRunSweep isolated, CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(RetiredToolsInterval);
        do
        {
            await isolated.RemoveRetiredToolsAsync(stoppingToken);
        }
        while (await WaitForNextAsync(timer, stoppingToken));
    }

    /// <summary>How long after ILD starts the store is first pruned: after the agents are warmed and the first runs have asked for their tools.</summary>
    internal TimeSpan PruneStart { get; init; } = TimeSpan.FromMinutes(15);

    internal TimeSpan PruneInterval { get; init; } = TimeSpan.FromDays(1);

    private async Task PruneLoopAsync(IRunSweep isolated, CancellationToken stoppingToken)
    {
        if (repositoryIds is null || !isolated.PrunesToolStore) return;
        try { await Task.Delay(PruneStart, stoppingToken); }
        catch (OperationCanceledException) { return; }
        using var timer = new PeriodicTimer(PruneInterval);
        do
        {
            await PruneAsync(isolated, stoppingToken);
        }
        while (await WaitForNextAsync(timer, stoppingToken));
    }

    internal async Task PruneAsync(IRunSweep isolated, CancellationToken ct)
    {
        if (repositoryIds is null || !isolated.PrunesToolStore) return;
        try
        {
            await isolated.PruneToolStoreAsync(await repositoryIds(ct), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "Pruning the toolchain store failed; the next pass tries again");
        }
    }

    internal async Task SweepAsync(IRunSweep isolated, CancellationToken ct)
    {
        var leftovers = await isolated.ListLeftoversAsync(await liveIds(ct), ct);
        foreach (var leftover in leftovers)
        {
            if (await isolated.DeleteLeftoverAsync(leftover, ct))
                logger?.LogInformation("Removed the leftover {Run}, which is finished or gone", leftover.Location);
        }
        await isolated.ReapIdleChatAsync(ct);
    }

    private static async Task<bool> WaitForNextAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct); }
        catch (OperationCanceledException) { return false; }
    }
}
