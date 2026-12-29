using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <inheritdoc />
public sealed class BoardMoves(IWorkItemManager workItems, IRunControl runControl, ILogger<BoardMoves> logger) : IBoardMoves
{
    private const string NotAllowed = "The work item changed meanwhile, so it could not be moved.";
    private const string AbandonsRun = "This abandons the item's active run.";

    public Task<BoardMoveOutcome> MoveAsync(
        WorkItemActor actor, string workItemId, RemoteWorkItemStatus column, BoardConfirmation confirmed, CancellationToken ct = default)
        => ToColumnAsync(actor, workItemId, column, aboveId: null, belowId: null, confirmed, ct);

    public async Task<BoardMoveOutcome> ReorderAsync(
        WorkItemActor actor, string workItemId, string? aboveId, string? belowId, RemoteWorkItemStatus? column,
        BoardConfirmation confirmed, CancellationToken ct = default)
        => column is { } target
            ? await ToColumnAsync(actor, workItemId, target, aboveId, belowId, confirmed, ct)
            : OutcomeOf(await workItems.ReorderAsync(actor, workItemId, aboveId, belowId));

    private async Task<BoardMoveOutcome> ToColumnAsync(
        WorkItemActor actor, string workItemId, RemoteWorkItemStatus column, string? aboveId, string? belowId,
        BoardConfirmation confirmed, CancellationToken ct)
    {
        if (await workItems.GetWorkItemAsync(workItemId) is not { } item) return BoardMoveOutcome.NotFound;
        // A confirmation was given for a run at work, never to reopen an item that has finished since.
        if (confirmed.RunId is not null && item.Status == RemoteWorkItemStatus.Done) return BoardMoveOutcome.Refused(NotAllowed);
        var spot = aboveId is not null || belowId is not null;
        // Without an entry the column is the item's own, or the status is Ready, which has none.
        var move = item.Moves!.FirstOrDefault(m => m.Column == column);

        if (move is { Allowed: false }) return BoardMoveOutcome.Refused(move.Reason ?? NotAllowed);
        var endsRun = move?.Confirm == WorkItemMoveConfirmation.EndsRun;
        if (endsRun && confirmed.RunId != move!.RunId) return NeedsConfirmation(move, AbandonsRun);

        if (move is null || column != RemoteWorkItemStatus.Running)
        {
            var outcome = await workItems.MoveCardAsync(actor, workItemId, column, endsRun ? move!.RunId : null, aboveId, belowId);
            return outcome == ReorderOutcome.RunChanged ? await RunChangedAsync(workItemId, column) : OutcomeOf(outcome);
        }

        if (move.Confirm == WorkItemMoveConfirmation.PastRepositoryLimit && !confirmed.RepositoryLimit)
            return NeedsConfirmation(move, move.Reason!);
        var started = confirmed.RepositoryLimit
            ? await runControl.StartAsync(actor, workItemId, ct)
            : await runControl.StartWithinRepositoryLimitAsync(actor, workItemId, ct);
        switch (started.Result)
        {
            case RunControlResult.WorkItemNotFound:
                return BoardMoveOutcome.NotFound;
            case RunControlResult.PastRepositoryLimit:
                return NeedsConfirmation(
                    move with { Confirm = WorkItemMoveConfirmation.PastRepositoryLimit, Reason = started.Error }, started.Error!);
            case RunControlResult.Refused or RunControlResult.Invalid:
                return BoardMoveOutcome.Refused(started.Error ?? NotAllowed);
        }
        if (spot) await PlaceStartedAsync(actor, workItemId, aboveId, belowId);
        return BoardMoveOutcome.Moved;
    }

    /// <summary>The run changed between the rules and the move, so the rules are asked again.</summary>
    private async Task<BoardMoveOutcome> RunChangedAsync(string workItemId, RemoteWorkItemStatus column)
    {
        var move = (await workItems.GetWorkItemAsync(workItemId))?.Moves!.FirstOrDefault(m => m.Column == column);
        return move switch
        {
            { Confirm: WorkItemMoveConfirmation.EndsRun } => NeedsConfirmation(move, AbandonsRun),
            { Allowed: false, Reason: { } reason } => BoardMoveOutcome.Refused(reason),
            _ => BoardMoveOutcome.Refused(NotAllowed),
        };
    }

    /// <summary>The item has started, so a spot that can no longer be had only leaves the card where it is.</summary>
    private async Task PlaceStartedAsync(WorkItemActor actor, string workItemId, string? aboveId, string? belowId)
    {
        try
        {
            await workItems.ReorderAsync(actor, workItemId, aboveId, belowId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Started work item {WorkItemId} could not be placed where it was dropped", workItemId);
        }
    }

    private static BoardMoveOutcome NeedsConfirmation(WorkItemMove move, string error)
        => new(BoardMoveResult.NeedsConfirmation, error, move);

    private static BoardMoveOutcome OutcomeOf(ReorderOutcome outcome) => outcome switch
    {
        ReorderOutcome.Moved => BoardMoveOutcome.Moved,
        ReorderOutcome.NotFound => BoardMoveOutcome.NotFound,
        ReorderOutcome.InvalidNeighbour => BoardMoveOutcome.Refused("The card it was dropped next to is no longer there. Try again."),
        ReorderOutcome.RunEndedNotMoved => BoardMoveOutcome.Refused(WorkItemTransitions.RunEndedButNotMoved + " Try again."),
        _ => BoardMoveOutcome.Refused(NotAllowed),
    };
}
