using ILD.Core.Services.Interfaces;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations.Checks;

/// <summary>
/// Removes the test results of passed and skipped tests once their run is over, keeping the counts and what the run view
/// shows (<see cref="ICheckExecutionStore.TrimTestResultsAsync"/>): a Completed or Cancelled run at once, a Failed one only
/// when it can no longer be retried, since a retry reuses its results. A pass runs every ten minutes, the first two after
/// start, one execution per transaction.
/// </summary>
public sealed class CheckResultTrimmer(IServiceScopeFactory scopes, ILogger<CheckResultTrimmer> log) : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = InitialDelay;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(delay, stoppingToken);
                delay = Interval;
                await TrimOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Trimming check results failed");
            }
        }
    }

    internal async Task TrimOnceAsync(CancellationToken ct)
    {
        IReadOnlyList<UntrimmedCheckExecution> untrimmed;
        using (var scope = scopes.CreateScope())
            untrimmed = await scope.ServiceProvider.GetRequiredService<ICheckExecutionStore>().ListUntrimmedAsync(ct);

        var itemInPlay = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var run in untrimmed.GroupBy(e => (e.LoopRunId, e.WorkItemId, e.RunStatus)))
        {
            var (runId, workItemId, status) = run.Key;
            try
            {
                using var scope = scopes.CreateScope();
                var sp = scope.ServiceProvider;
                if (await RunCleanup.IsDrivenByEngineAsync(sp, runId)
                    || (status == LoopRunStatus.Failed && await MayBeRetriedAsync(sp, runId, workItemId, itemInPlay)))
                    continue;

                var store = sp.GetRequiredService<ICheckExecutionStore>();
                foreach (var execution in run)
                    await store.TrimTestResultsAsync(execution.Id, status, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Trimming the check results of run {RunId} failed; the next pass tries again", runId);
            }
        }
    }

    /// <summary>Only the latest run of a work item that is still in play can be reopened.</summary>
    private static async Task<bool> MayBeRetriedAsync(IServiceProvider sp, Guid runId, string workItemId, Dictionary<string, bool> itemInPlay)
        => (await sp.GetRequiredService<ILoopRunStore>().GetLatestByWorkItemAsync(workItemId))?.Id == runId
            && await WorktreeRetentionSweeper.IsInPlayAsync(sp.GetRequiredService<IWorkItemManager>(), workItemId, itemInPlay);
}
