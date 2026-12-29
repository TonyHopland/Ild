using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;

namespace ILD.Core.Services.Implementations;

/// <summary>Where a person can move a card on the taskboard, by drag or by key, and what each move takes.</summary>
public static class WorkItemMoveRules
{
    private const string RunGoesOn = "A run goes on when it is answered, retried or resumed, not when its card is moved.";
    private const string RunIsLive = "Its run is still going. Answer it, or clean it up.";
    private const string RunIsPausedInTheDialog = "A run is paused or halted in the work item, not by moving its card.";

    private static readonly RemoteWorkItemStatus[] Columns =
        Enum.GetValues<RemoteWorkItemStatus>().Where(s => s != RemoteWorkItemStatus.Ready).ToArray();

    /// <summary>The column that shows items in this status; Ready items wait in the Work queue's.</summary>
    public static RemoteWorkItemStatus ColumnOf(RemoteWorkItemStatus status)
        => status == RemoteWorkItemStatus.Ready ? RemoteWorkItemStatus.WorkQueue : status;

    /// <summary>A move to every column but the item's own.</summary>
    /// <param name="liveRunId">The item's run that is running or waits, when this ILD has one.</param>
    /// <param name="canQueue">Whether a loop runs the item here, or will once it is queued.</param>
    public static IReadOnlyList<WorkItemMove> For(WorkItemView item, Guid? liveRunId, bool canQueue)
        => Columns.Where(column => column != ColumnOf(item.Status))
            .Select(column => To(column, item, liveRunId, canQueue))
            .ToList();

    private static WorkItemMove To(RemoteWorkItemStatus column, WorkItemView item, Guid? liveRunId, bool canQueue)
    {
        WorkItemMove Allowed() => new(column, true);
        WorkItemMove Refused(string reason) => new(column, false, reason);

        if (item.Claim is { IsMine: false, Holder: { } holder }) return Refused($"Claimed by {holder.Name}");
        if (column == RemoteWorkItemStatus.WaitingForIld) return Refused("Only ILD puts an item in Waiting for ILD.");
        if (liveRunId is { } runId)
        {
            return column switch
            {
                RemoteWorkItemStatus.Backlog or RemoteWorkItemStatus.Done
                    => new WorkItemMove(column, true, Confirm: WorkItemMoveConfirmation.EndsRun, RunId: runId),
                RemoteWorkItemStatus.Running => Refused(RunGoesOn),
                RemoteWorkItemStatus.HumanFeedback => Refused(RunIsPausedInTheDialog),
                _ => Refused(RunIsLive),
            };
        }

        return (column, item.Status) switch
        {
            (RemoteWorkItemStatus.Done or RemoteWorkItemStatus.HumanFeedback, _) => Allowed(),
            (RemoteWorkItemStatus.Backlog, RemoteWorkItemStatus.Done) => Refused("A done item cannot go back to the Backlog."),
            (RemoteWorkItemStatus.Backlog, RemoteWorkItemStatus.WaitingForIld) => Refused("ILD moves an item on from Waiting for ILD by itself."),
            (RemoteWorkItemStatus.Backlog, _) => Allowed(),
            (RemoteWorkItemStatus.WorkQueue, RemoteWorkItemStatus.Backlog or RemoteWorkItemStatus.HumanFeedback)
                => canQueue ? Allowed() : Refused(LoopRequiredException.Text),
            (RemoteWorkItemStatus.WorkQueue, RemoteWorkItemStatus.Done) => Refused("A done item cannot be queued again."),
            (RemoteWorkItemStatus.WorkQueue, _) => Refused("Only an item in the Backlog or in Waiting for you can be queued."),
            (RemoteWorkItemStatus.Running, RemoteWorkItemStatus.Ready) => Start(item),
            (RemoteWorkItemStatus.Running, RemoteWorkItemStatus.WorkQueue)
                => Refused(item.StartBlock?.Reason ?? "Waiting on dependencies"),
            (RemoteWorkItemStatus.Running, RemoteWorkItemStatus.Backlog) => Refused("Move it to the Work queue first."),
            (RemoteWorkItemStatus.Running, RemoteWorkItemStatus.HumanFeedback) => Refused(RunGoesOn),
            _ => Refused("Only a queued item that is ready can be started."),
        };
    }

    private static WorkItemMove Start(WorkItemView item)
    {
        const RemoteWorkItemStatus running = RemoteWorkItemStatus.Running;
        if ((item.StartBlock?.Reason ?? item.BranchHold?.Reason) is { } reason)
            return new(running, false, reason);
        if (item.ConcurrencyLimitHold is { } full)
            return new(running, false, $"Waiting for a free slot: {full.InUse} of {full.Limit} in use, {full.WaitingForPerson} waiting for you");
        return item.RepositoryParallelismHold is { } hold
            ? new(running, true, RepositoryLimitReached(hold), WorkItemMoveConfirmation.PastRepositoryLimit)
            : new(running, true);
    }

    public static string RepositoryLimitReached(RepositoryParallelismHold hold)
        => $"Waiting: repository parallelism limit ({hold.InProgress}/{hold.Limit} in progress)";
}
