using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <summary>
/// Deletes finished runs past retention, and removes what finished runs left
/// behind. A run's worktree, local branch and session snapshots go when it ends
/// (<see cref="IFinishedRunCleaner"/>); its row stays so its history can be read.
/// Each pass:
/// <list type="number">
/// <item>deletes the whole run — worktree, local branch, and the run row (nodes,
/// edge traversals, event logs and session snapshots cascade) — once its work
/// item is <c>Done</c> and the run finished more than
/// <see cref="AppSettingKeys.RunRetentionDays"/> days ago;</item>
/// <item>as a backstop, removes the worktree, branch and session snapshots still
/// left by a finished run (a crash, a failed removal, a run that ended before
/// end-of-run removal existed) through the same cleaner, keeping the row. A
/// Failed run is only cleaned once its work item is Done or gone, since one of
/// an item still in play may be reopened; while the server has no such item, or
/// the run is of another server, it is cleaned only after the retention time. A run that lost its work item
/// (<c>LoopRun.WorkKept</c>) is only cleaned after the retention time, and then
/// whatever became of the item: it may be another ILD's for good.</item>
/// </list>
///
/// Safety rails:
/// <list type="bullet">
/// <item>Runs pinned with <c>Retain == true</c>, and runs the engine still
/// drives, are never touched.</item>
/// <item>No run of a work item that is not <c>Done</c> is deleted — neither
/// its current run nor one a newer run superseded — so a parked Failed run isn't
/// yanked out from under a human reviewing it. Runs of a work item the server no
/// longer has are deleted.</item>
/// <item>Remote branches/PRs are left intact — only local state is reclaimed.</item>
/// </list>
/// A pass runs every 6 hours, the first 10 minutes after start, and pages
/// through every candidate: the runs it keeps are the oldest, and would
/// otherwise fill one batch forever. Each work item's status is looked up once
/// per pass. The window is read from settings on every pass, so changing it in
/// the UI takes effect on the next sweep without a restart.
/// </summary>
public sealed class WorktreeRetentionSweeper : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromHours(6);
    // Short first delay: a 6h wait before the first pass means a deployment
    // that restarts more often than every 6h never reclaims anything.
    private static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(10);
    private const int PageSize = 200;

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<WorktreeRetentionSweeper> _log;
    private readonly IFinishedRunCleaner _cleaner;

    public WorktreeRetentionSweeper(
        IServiceScopeFactory scopes, IFinishedRunCleaner cleaner, ILogger<WorktreeRetentionSweeper> log)
    {
        _scopes = scopes;
        _cleaner = cleaner;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Reclamation is never urgent (the window is days); wait before the
        // first sweep so it doesn't contend with app startup.
        var delay = InitialDelay;
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(delay, stoppingToken); }
            catch (OperationCanceledException) { return; }
            delay = SweepInterval;

            try
            {
                await SweepOnceAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Worktree retention sweep failed");
            }
        }
    }

    internal async Task SweepOnceAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var settings = sp.GetRequiredService<ISchedulerSettingsService>();
        var runStore = sp.GetRequiredService<ILoopRunStore>();

        var retentionDays = await settings.GetRunRetentionDaysAsync(ct);
        var cutoff = DateTime.UtcNow - TimeSpan.FromDays(retentionDays);

        // Kept candidates stay in the result set and reclaimed ones drop out,
        // so skipping the kept ones reaches the next unseen candidate.
        var reclaimed = 0;
        var kept = 0;
        // Whether each work item is still in play, looked up once per pass: kept
        // runs pile up under items that are not Done, and every lookup loads all
        // of the item's runs.
        var itemInPlay = new Dictionary<string, bool>(StringComparer.Ordinal);
        while (true)
        {
            var page = await runStore.GetReclaimableRunsAsync(cutoff, kept, PageSize);
            foreach (var candidate in page)
            {
                if (ct.IsCancellationRequested) return;
                if (await TryReclaimAsync(candidate.Id, cutoff, itemInPlay, ct))
                    reclaimed++;
                else
                    kept++;
            }
            if (page.Count < PageSize) break;
        }

        if (reclaimed > 0)
            _log.LogInformation("Worktree retention reclaimed {Count} runs terminal before {Cutoff:o}", reclaimed, cutoff);

        var cleaned = 0;
        var left = 0;
        // Paged by the runs left as they were: a cleaned run no longer matches the
        // query and drops out, so skipping the ones left reaches the next unseen
        // candidate. Were a cleaned run still to match, the worst case is that a
        // candidate is skipped and waits for the next pass.
        while (true)
        {
            var page = await runStore.GetRunsWithLeftoverLocalStateAsync(left, PageSize);
            foreach (var candidate in page)
            {
                if (ct.IsCancellationRequested) return;
                if (await TryRemoveLeftoversAsync(candidate, cutoff, itemInPlay))
                    cleaned++;
                else
                    left++;
            }
            if (page.Count < PageSize) break;
        }

        if (cleaned > 0)
            _log.LogInformation("Worktree retention removed what {Count} finished runs left behind", cleaned);
    }

    private async Task<bool> TryRemoveLeftoversAsync(LoopRun run, DateTime cutoff, Dictionary<string, bool> itemInPlay)
    {
        if (run.WorkKept)
            return await _cleaner.RemoveLocalStateAsync(run.Id, includeKept: run.CompletedAt < cutoff);
        if (run.Status != LoopRunStatus.Failed)
            return await _cleaner.RemoveLocalStateAsync(run.Id);

        using var scope = _scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var workItems = sp.GetRequiredService<IWorkItemManager>();
        var elsewhere = await sp.GetRequiredService<IWorkItemClaims>().IsOfAnotherServerAsync(run);
        if (!elsewhere && await IsInPlayAsync(workItems, run.WorkItemId, itemInPlay))
            return false;
        if (run.CompletedAt >= cutoff && (elsewhere || await workItems.GetWorkItemAsync(run.WorkItemId) is null))
            return false;
        return await _cleaner.RemoveLocalStateAsync(run.Id, includeKept: true);
    }

    internal static async Task<bool> IsInPlayAsync(IWorkItemManager workItems, string workItemId, Dictionary<string, bool> itemInPlay)
    {
        if (!itemInPlay.TryGetValue(workItemId, out var inPlay))
        {
            var wi = await workItems.GetWorkItemAsync(workItemId);
            inPlay = wi is not null && wi.Status != RemoteWorkItemStatus.Done;
            itemInPlay[workItemId] = inPlay;
        }
        return inPlay;
    }

    private async Task<bool> TryReclaimAsync(
        Guid runId, DateTime cutoff, Dictionary<string, bool> itemInPlay, CancellationToken ct)
    {
        // A scope of its own: looking up a work item tracks all its runs, and a
        // re-read in a shared scope would return those copies instead of the
        // database, missing a pin or a retry made since.
        using var scope = _scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var runStore = sp.GetRequiredService<ILoopRunStore>();
        var workItems = sp.GetRequiredService<IWorkItemManager>();
        var reclaimer = sp.GetRequiredService<IRunReclaimer>();

        // Re-read the run just before touching it: between the candidate
        // query and now the user may have pinned it or retried it back to
        // Running — destroying an active run's worktree out from under it
        // would strand the resumed run.
        var run = await runStore.GetByIdAsync(runId);
        if (run is null || run.Retain) return false;
        if (run.Status is not (LoopRunStatus.Completed or LoopRunStatus.Failed or LoopRunStatus.Cancelled)) return false;
        if (run.CompletedAt is null || run.CompletedAt >= cutoff) return false;

        // Keep every run of a work item that is still in play, superseded or
        // not; only reclaim once the work item is Done.
        // Another server's item has the same number as one here; that one says nothing about this run.
        if (!await sp.GetRequiredService<IWorkItemClaims>().IsOfAnotherServerAsync(run, ct)
            && await IsInPlayAsync(workItems, run.WorkItemId, itemInPlay)) return false;
        if (await RunCleanup.IsDrivenByEngineAsync(sp, run.Id)) return false;

        // Only drop the run row once its local git state is verified gone;
        // otherwise keep the row so the next sweep can retry — a deleted
        // row makes the leftover worktree/branch permanently invisible.
        if (!await reclaimer.ReclaimLocalStateAsync(run))
        {
            _log.LogWarning("Run {RunId} reclaim incomplete; keeping run row for retry next sweep", run.Id);
            return false;
        }

        await workItems.WithdrawPendingRequestsOfRunAsync(run.Id, ct);
        return await workItems.DeleteRunAsync(run.Id);
    }
}
