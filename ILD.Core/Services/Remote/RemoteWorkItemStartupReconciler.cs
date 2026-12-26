using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ILD.Core.Services.Remote;

/// <summary>
/// Runs once at startup to reconcile local loop-run state with the remote
/// WorkItem server. For every local LoopRun in Running or WaitingHuman
/// status the reconciler polls the server for the work item's current state
/// and either resumes execution via the recovery manager (server says
/// Running), leaves the run parked without resuming (server says
/// HumanFeedback/WaitingForIld — a human has to respond first), takes the item
/// back first (server says Ready, see <see cref="WorkItemTakeBack"/>), or
/// cancels the local run (item gone, Done, moved away, or claimed by someone
/// else) so an orphaned Running row can't be resurrected by a later restart
/// and fight the fresh run.
///
/// The poll heartbeats every item before it returns the statuses, so the
/// server cannot hand one back to Ready between the read and the next
/// heartbeat.
///
/// Cancelling is what makes the poller's derived active set honest: the
/// scheduler heartbeats exactly the work items behind live local runs, so a
/// run left Running here would keep an item alive on the server forever,
/// and a run wrongly cancelled would drop it out of the heartbeat and let
/// the server hand it to a second concurrent run.
///
/// Registered as a IHostedService so it runs before the poller's first
/// tick but is guaranteed to complete within the host startup timeout.
/// </summary>
public sealed class RemoteWorkItemStartupReconciler : IHostedService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IOptionsMonitor<WorkItemSchedulerOptions> _options;
    private readonly ILogger<RemoteWorkItemStartupReconciler> _log;

    public RemoteWorkItemStartupReconciler(
        IServiceScopeFactory scopes,
        IOptionsMonitor<WorkItemSchedulerOptions> options,
        ILogger<RemoteWorkItemStartupReconciler> log)
    {
        _scopes = scopes;
        _options = options;
        _log = log;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var parkScope = _scopes.CreateScope();
            var parked = await parkScope.ServiceProvider.GetRequiredService<ILoopEngine>().ParkRunsOfTheRetiredProcessWaitAsync();
            if (parked > 0)
                _log.LogInformation("Startup reconcile: {Count} run(s) that waited for their agent's leftover processes are parked for a person", parked);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Startup reconcile: could not convert the runs that waited for their agent's leftover processes");
        }

        var opts = _options.CurrentValue;

        if (!opts.Enabled || string.IsNullOrWhiteSpace(opts.BaseUrl))
        {
            _log.LogDebug("Remote work item server not configured — skipping startup reconciliation");
            return;
        }

        try
        {
            using var scope = _scopes.CreateScope();
            var sp = scope.ServiceProvider;

            var loopRunStore = sp.GetRequiredService<ILoopRunStore>();
            var recovery = sp.GetRequiredService<IRecoveryManager>();
            var engine = sp.GetRequiredService<ILoopEngine>();
            var client = sp.GetRequiredService<IWorkItemServerClient>();
            var takeBack = sp.GetRequiredService<WorkItemTakeBack>();
            var actor = WorkItemActor.System(sp.GetRequiredService<BootstrapCredentials>().Username, "recovery");

            var serverOpts = new WorkItemServerOptions
            {
                BaseUrl = opts.BaseUrl,
                ApiKey = opts.ApiKey,
            };

            // Running runs plus runs parked WaitingHuman for a person —
            // the engine considers both active.
            var allActive = await loopRunStore.GetActiveRunsAsync();

            var reconciled = 0;
            var resumed = 0;
            var cleaned = 0;

            var items = allActive.Count == 0
                ? new Dictionary<string, RemoteWorkItem>()
                : (await client.PollAsync(serverOpts, allActive.Select(r => r.WorkItemId).Distinct().ToList(), actor, cancellationToken))
                    .ActiveItems.ToDictionary(w => w.Id);

            foreach (var run in allActive)
            {
                if (!items.TryGetValue(run.WorkItemId, out var wi))
                {
                    // Work item no longer exists on server — cancel the orphan
                    // run so a later restart can't resurrect it.
                    await engine.StopRunAsync(run.Id, "Work item no longer exists on server");
                    cleaned++;
                    _log.LogInformation(
                        "Startup reconcile: work item {WorkItemId} for run {RunId} not found on server — run cancelled",
                        run.WorkItemId, run.Id);
                    continue;
                }

                var status = wi.Status;
                if (status == RemoteWorkItemStatus.Ready)
                {
                    try
                    {
                        if (!await takeBack.TakeBackAsync(run))
                        {
                            cleaned++;
                            continue;
                        }
                    }
                    catch (Exception ex)
                    {
                        // Not a refusal: the run is kept, and a scheduler pass tries again.
                        _log.LogWarning(ex,
                            "Startup reconcile: could not take work item {WorkItemId} back for run {RunId}",
                            run.WorkItemId, run.Id);
                        reconciled++;
                        continue;
                    }
                    status = RemoteWorkItemStatus.Running;
                }

                switch (status)
                {
                    case RemoteWorkItemStatus.Running:
                        if (run.Status == LoopRunStatus.Running)
                        {
                            // RecoveryManager honors the run's RecoveryPolicy and
                            // parks a run with an unhealthy worktree for review.
                            await recovery.RecoverRunAsync(run.Id);
                            resumed++;
                            _log.LogInformation(
                                "Startup reconcile: work item {WorkItemId} still Running on server — recovering run {RunId}",
                                run.WorkItemId, run.Id);
                        }
                        else if (run.IsShutdownHalted)
                        {
                            // The one WaitingHuman run with no pending signal
                            // coming: what it was waiting for was this process
                            // starting again. Through the recovery manager, so
                            // its RecoveryPolicy and worktree health still get a
                            // say, and it resumes against the agent session the
                            // drain parked it on.
                            await recovery.RecoverRunAsync(run.Id);
                            resumed++;
                            _log.LogInformation(
                                "Startup reconcile: run {RunId} was parked by a shutdown drain and its work item {WorkItemId} is still Running — resuming",
                                run.Id, run.WorkItemId);
                        }
                        else
                        {
                            // WaitingHuman runs resume via their pending signal.
                            // Counted apart from the resumed ones so the tally
                            // below adds up to the number of runs seen.
                            reconciled++;
                        }
                        break;

                    // Stopped half way into or out of a wait: nobody can answer it until it is recovered.
                    case RemoteWorkItemStatus.HumanFeedback when await ParkedNode.UnfinishedWaitAsync(loopRunStore, run) is not null:
                        await recovery.RecoverRunAsync(run.Id);
                        resumed++;
                        _log.LogInformation(
                            "Startup reconcile: run {RunId} stopped part way through a wait for a person — recovering",
                            run.Id);
                        break;

                    case RemoteWorkItemStatus.HumanFeedback:
                    case RemoteWorkItemStatus.WaitingForIld:
                        // Item is parked: leave the run alive so the poller
                        // keeps heartbeating it, but don't resume the engine (a
                        // human needs to respond first). Cancelling here would
                        // drop the item out of the heartbeat and the stale
                        // reclaimer would hand it to a second concurrent run
                        // ~15 minutes after a human resumes it.
                        _log.LogInformation(
                            "Startup reconcile: work item {WorkItemId} in {Status} — left parked (no resume)",
                            run.WorkItemId, wi.Status);
                        reconciled++;
                        break;

                    case RemoteWorkItemStatus.Done:
                        // Inconsistent: normal completion marks the run terminal
                        // before the item goes Done. Cancel so the run isn't
                        // resurrected by a later restart.
                        await engine.StopRunAsync(run.Id, "Work item already Done on server");
                        cleaned++;
                        _log.LogInformation(
                            "Startup reconcile: work item {WorkItemId} is Done on server — cancelled stale run {RunId}",
                            run.WorkItemId, run.Id);
                        break;

                    default:
                        // Backlog, WorkQueue — a person reset the item and it
                        // will be handed out as a fresh run. Cancel the local
                        // run so two loops never fight over one work item.
                        await engine.StopRunAsync(run.Id, $"Server reset work item to {wi.Status}");
                        cleaned++;
                        _log.LogInformation(
                            "Startup reconcile: work item {WorkItemId} in {Status} — cancelled superseded run {RunId}",
                            run.WorkItemId, wi.Status, run.Id);
                        break;
                }
            }

            _log.LogInformation(
                "Startup reconciliation complete: {Reconciled} kept alive, {Resumed} resumed, {Cleaned} cleaned up",
                reconciled, resumed, cleaned);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Host shutting down during reconciliation — nothing to do.
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Startup reconciliation failed — poller will pick up work on next cycle");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
