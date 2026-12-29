using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <inheritdoc />
public sealed class BoardMoves(IWorkItemManager workItems, IRunControl runControl, ILogger<BoardMoves> logger) : IBoardMoves
{
    private const string NotAllowed = "The work item changed meanwhile, so it could not be moved.";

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
        var spot = aboveId is not null || belowId is not null;
        if (item.Moves.FirstOrDefault(m => m.Column == column) is not { } move)
        {
            // Its own column, or Ready, which has none.
            if (spot) return OutcomeOf(await workItems.ReorderAsync(actor, workItemId, aboveId, belowId, column));
            return await workItems.MoveAsync(actor, workItemId, column)
                ? BoardMoveOutcome.Moved
                : BoardMoveOutcome.Refused("The work item is already there.");
        }

        if (!move.Allowed) return BoardMoveOutcome.Refused(move.Reason ?? NotAllowed);
        if (move.Confirm == WorkItemMoveConfirmation.EndsRun && confirmed.RunId != move.RunId)
            return NeedsConfirmation(move, "This abandons the item's active run.");

        if (column != RemoteWorkItemStatus.Running)
            return OutcomeOf(await workItems.MoveCardAsync(
                actor, workItemId, column, move.Confirm == WorkItemMoveConfirmation.EndsRun, aboveId, belowId));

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
        ReorderOutcome.InvalidNeighbour => BoardMoveOutcome.Refused("aboveId or belowId must name another work item."),
        _ => BoardMoveOutcome.Refused(NotAllowed),
    };
}
