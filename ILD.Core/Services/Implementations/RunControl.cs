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
    public async Task<RunControlOutcome> StartAsync(WorkItemActor actor, string workItemId, CancellationToken ct = default)
    {
        var opts = await serverOptions.ResolveForWorkItemAsync(workItemId, ct);
        var maxConcurrent = await schedulerSettings.GetMaxConcurrentAsync(ct);
        switch (await coordinator.StartIgnoringRepositoryLimitAsync(opts, workItemId, maxConcurrent, actor, ct))
        {
            case HandStartResult.NotFound:
                return RunControlOutcome.WorkItemNotFound;
            case HandStartResult.NotReady:
                return RunControlOutcome.Refused("Only a Ready item can be started.");
            case HandStartResult.NoLoop:
                return RunControlOutcome.Refused(LoopRequiredException.Text);
            case HandStartResult.MissingRepository:
                return RunControlOutcome.Refused(new WorkItemStartBlock(WorkItemStartBlockKind.MissingRepository).Reason);
            case HandStartResult.NoRepositoryAddress:
                return RunControlOutcome.Refused(new WorkItemStartBlock(WorkItemStartBlockKind.NoRepositoryAddress).Reason);
            case HandStartResult.SeveralRepositoriesMatch:
                return RunControlOutcome.Refused(new WorkItemStartBlock(WorkItemStartBlockKind.SeveralRepositoriesMatch).Reason);
            case HandStartResult.ServerTooOld:
                return RunControlOutcome.Refused(WorkItemClaims.ServerTooOld);
            case HandStartResult.BranchInUse:
                return RunControlOutcome.Refused(branchHolds.Get(workItemId)?.Reason ?? "The branch of this item is in use by another item.");
            case HandStartResult.AtConcurrencyLimit:
                return RunControlOutcome.Refused("ILD is already running as many work items as it is allowed to.");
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
            });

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
        => OnCurrentRunAsync(workItemId, runId, StepLimitRefusal, _ => workItems.CleanupToBacklogAsync(actor, workItemId));

    private static RunControlOutcome? StepLimitRefusal(LoopRun run)
        => run is { Status: LoopRunStatus.WaitingHuman, IsHalted: true, HaltReason: HaltReason.MaxAiTraversals }
            ? RunControlOutcome.Refused(WorkItemManager.StepLimitReason(run))
            : null;

    private static string NameOf(WorkItemActor actor) => actor.Detail ?? actor.Username;

    private async Task<RunControlOutcome> OnCurrentRunAsync(
        string workItemId, Guid runId, Func<LoopRun, RunControlOutcome?> refuse, Func<LoopRun, Task> act)
    {
        if (await workItems.GetWorkItemAsync(workItemId) is null)
            return RunControlOutcome.WorkItemNotFound;
        var run = await runs.GetLatestByWorkItemAsync(workItemId);
        if (run is null || run.Id != runId)
            return RunControlOutcome.Refused("That is not the item's current run.");
        if (run.Status is LoopRunStatus.Completed or LoopRunStatus.Failed or LoopRunStatus.Cancelled)
            return RunControlOutcome.Refused("The run has already ended.");
        if (refuse(run) is { } refusal)
            return refusal;

        await act(run);
        return RunControlOutcome.Done;
    }
}
