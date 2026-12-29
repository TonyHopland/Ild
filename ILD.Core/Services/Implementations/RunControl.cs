using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Core.Services.RunHosts;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <inheritdoc />
public sealed class RunControl(
    IWorkItemManager workItems,
    ILoopRunStore runs,
    ILoopEngine engine,
    IEventLogService events,
    IRunHolders holders,
    IRemoteWorkItemCoordinator coordinator,
    ISchedulerSettingsService schedulerSettings,
    IWorkItemServerOptionsResolver serverOptions,
    IWorkItemScheduler scheduler,
    BranchHolds branchHolds,
    ILogger<RunControl> logger) : IRunControl
{
    public Task<RunControlOutcome> StartAsync(WorkItemActor actor, string workItemId, CancellationToken ct = default)
        => StartAsync(actor, workItemId, withinRepositoryLimit: false, ct);

    public Task<RunControlOutcome> StartWithinRepositoryLimitAsync(WorkItemActor actor, string workItemId, CancellationToken ct = default)
        => StartAsync(actor, workItemId, withinRepositoryLimit: true, ct);

    private async Task<RunControlOutcome> StartAsync(WorkItemActor actor, string workItemId, bool withinRepositoryLimit, CancellationToken ct)
    {
        var opts = await serverOptions.ResolveForWorkItemAsync(workItemId, ct);
        var maxConcurrent = await schedulerSettings.GetMaxConcurrentAsync(ct);
        var start = withinRepositoryLimit
            ? await coordinator.StartWithinRepositoryLimitAsync(opts, workItemId, maxConcurrent, actor, ct)
            : await coordinator.StartIgnoringRepositoryLimitAsync(opts, workItemId, maxConcurrent, actor, ct);
        switch (start.Result)
        {
            case HandStartResult.NotFound:
                return RunControlOutcome.WorkItemNotFound;
            case HandStartResult.NotReady:
                return RunControlOutcome.Refused(start.Refusal ?? "Only a Ready item can be started.");
            case HandStartResult.Blocked:
                return RunControlOutcome.Refused(start.StartBlock!.Reason);
            case HandStartResult.ServerTooOld:
                return RunControlOutcome.Refused(WorkItemClaims.ServerTooOld);
            case HandStartResult.BranchInUse:
                return RunControlOutcome.Refused(branchHolds.Get(workItemId)?.Reason ?? "The branch of this item is in use by another item.");
            case HandStartResult.AtConcurrencyLimit:
                return RunControlOutcome.Refused($"No free slot: {start.SlotsInUse} of {start.SlotLimit} are in use. "
                    + "Wait for one, or change \"Max concurrent running work items\" in Settings → General.");
            case HandStartResult.AtRepositoryLimit:
                return new RunControlOutcome(RunControlResult.PastRepositoryLimit, WorkItemMoveRules.RepositoryLimitReached(start.RepositoryHold!));
            case HandStartResult.ShuttingDown:
                return RunControlOutcome.Refused("ILD is shutting down.");
        }
        // A pass now recounts the repository, so the items it still holds show the slot this one took.
        scheduler.Pulse();
        return RunControlOutcome.Done;
    }

    public Task<RunControlOutcome> PauseAsync(WorkItemActor actor, string workItemId, Guid runId)
        => OnCurrentRunAsync(workItemId, runId,
            run => run.IsPaused ? RunControlOutcome.Refused("The run is already paused.") : null,
            async run =>
            {
                await engine.PauseRunAsync(run.Id);
                await events.TryAppendAsync(run.Id, EventType.RunPaused, $"Run paused by {NameOf(actor)}", logger);
            }, needsTheServer: false);

    public Task<RunControlOutcome> ResumeAsync(WorkItemActor actor, string workItemId, Guid runId)
        => OnCurrentRunAsync(workItemId, runId,
            run => StepLimitRefusal(run)
                ?? (run is { Status: LoopRunStatus.WaitingHuman, IsHalted: true } ? RunControlOutcome.Refused("The run is halted while it waits for a person; only the operator can resume it.")
                : run is { Status: LoopRunStatus.WaitingHuman, IsPaused: false } ? RunControlOutcome.Refused("The run is waiting for a human answer; answer it instead.")
                : !run.IsPaused ? RunControlOutcome.Refused("The run is not paused.")
                : PredatesContainersException.Applies(holders, run.WorktreePath) ? RunControlOutcome.Invalid(PredatesContainersException.Text)
                : null),
            async run =>
            {
                await engine.ResumeRunAsync(run.Id);
                await events.TryAppendAsync(run.Id, EventType.RunResumed, $"Run resumed by {NameOf(actor)}", logger);
            });

    public Task<RunControlOutcome> StopAsync(WorkItemActor actor, string workItemId, Guid runId)
        => OnCurrentRunAsync(workItemId, runId, StepLimitRefusal, async _ =>
            await workItems.CleanupToBacklogAsync(actor, workItemId)
                ? RunControlOutcome.Done
                : RunControlOutcome.Refused("The run was stopped, but the work item could not be moved to Backlog."));

    private static RunControlOutcome? StepLimitRefusal(LoopRun run)
        => run is { Status: LoopRunStatus.WaitingHuman, IsHalted: true, HaltReason: HaltReason.MaxAiTraversals }
            ? RunControlOutcome.Refused(WorkItemManager.StepLimitReason(run))
            : null;

    private static string NameOf(WorkItemActor actor) => actor.Detail ?? actor.Username;

    private async Task<RunControlOutcome> OnCurrentRunAsync(
        string workItemId, Guid runId, Func<LoopRun, RunControlOutcome?> refuse, Func<LoopRun, Task> act, bool needsTheServer = true)
        => await OnCurrentRunAsync(workItemId, runId, refuse, async run =>
        {
            await act(run);
            return RunControlOutcome.Done;
        }, needsTheServer);

    private async Task<RunControlOutcome> OnCurrentRunAsync(
        string workItemId, Guid runId, Func<LoopRun, RunControlOutcome?> refuse, Func<LoopRun, Task<RunControlOutcome>> act,
        bool needsTheServer = true)
    {
        try
        {
            if (await workItems.GetWorkItemAsync(workItemId) is null)
                return RunControlOutcome.WorkItemNotFound;
        }
        catch (Exception ex) when (!needsTheServer && WorkItemClaims.IsNoAnswer(ex, CancellationToken.None))
        {
            logger.LogWarning(ex, "Work item {WorkItemId} could not be read; its run {RunId} is stopped all the same", workItemId, runId);
        }
        var run = await runs.GetLatestByWorkItemAsync(workItemId);
        if (run is null || run.Id != runId)
            return RunControlOutcome.Refused("That is not the item's current run.");
        if (run.Status is LoopRunStatus.Completed or LoopRunStatus.Failed or LoopRunStatus.Cancelled)
            return RunControlOutcome.Refused("The run has already ended.");
        if (refuse(run) is { } refusal)
            return refusal;

        return await act(run);
    }
}
