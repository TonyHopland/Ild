using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Remote;

/// <summary>
/// Claims a work item back that the server returned to Ready while its run is
/// still alive here, so the run's work is kept.
/// </summary>
public sealed class WorkItemTakeBack(
    IWorkItemManager workItems,
    ILoopRunStore loopRunStore,
    ILoopEngine engine,
    BootstrapCredentials instance,
    ILogger<WorkItemTakeBack>? logger = null)
{
    private readonly WorkItemActor _actor = WorkItemActor.System(instance.Username, "recovery");

    /// <summary>
    /// Claim the item of <paramref name="run"/> again. A run that waits for a
    /// person waits for them still. False when the claim was refused, which
    /// ends the run. Throws when the server gave no answer; the run is kept.
    /// Does not resume the run.
    /// </summary>
    public async Task<bool> TakeBackAsync(LoopRun run)
    {
        if (!await workItems.TransitionAsync(_actor, run.WorkItemId, RemoteWorkItemStatus.Running,
                reason: "ILD took the item back to continue its run", currentLoopRunId: run.Id))
        {
            logger?.LogInformation("Work item {WorkItemId} could not be claimed again, ending run {RunId}",
                run.WorkItemId, run.Id);
            await engine.StopRunAsync(run.Id, "The work item could not be claimed again");
            return false;
        }
        logger?.LogInformation("Took work item {WorkItemId} back for run {RunId}", run.WorkItemId, run.Id);

        if (run.Status == LoopRunStatus.WaitingHuman && !run.IsShutdownHalted)
            await ReturnToPersonAsync(run);
        return true;
    }

    // The claim moved the item to Running and cleared its buttons.
    private async Task ReturnToPersonAsync(LoopRun run)
    {
        var reason = run.HumanFeedbackReason ?? "The run waits for a person";
        string? actions = null;
        if (ParkedNode.WaitingVisitOf(run, await loopRunStore.GetRunNodesAsync(run.Id)) is { } visit)
            actions = ParkedNode.Actions(await ParkedNode.AnswersAtAsync(loopRunStore, run, visit.LoopNodeId, reason));
        if (!await workItems.TransitionAsync(_actor, run.WorkItemId, RemoteWorkItemStatus.HumanFeedback,
                reason: reason, actions: actions, humanFeedbackReason: reason, currentLoopRunId: run.Id))
            logger?.LogWarning("Could not move work item {WorkItemId} back to HumanFeedback for run {RunId}",
                run.WorkItemId, run.Id);
    }
}
