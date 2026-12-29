using System.Text.Json.Serialization;
using ILD.Core.Services.Remote;

namespace ILD.Core.Services.Interfaces;

/// <summary>What the person agreed to with the move: the run it may abandon, and going past the repository's limit.</summary>
public sealed record BoardConfirmation(Guid? RunId = null, bool RepositoryLimit = false);

public enum BoardMoveResult
{
    Moved,
    NotFound,
    /// <summary>The move is not allowed as the item stands, or names no usable drop spot; nothing changed.</summary>
    Refused,
    /// <summary>The person has to agree to <see cref="BoardMoveOutcome.Needed"/> first; nothing changed.</summary>
    NeedsConfirmation,
}

public sealed record BoardMoveOutcome(BoardMoveResult Result, string? Error = null, WorkItemMove? Needed = null)
{
    public static readonly BoardMoveOutcome Moved = new(BoardMoveResult.Moved);
    public static readonly BoardMoveOutcome NotFound = new(BoardMoveResult.NotFound);
    public static BoardMoveOutcome Refused(string error) => new(BoardMoveResult.Refused, error);
}

/// <summary>The answer to a move the person has to agree to first.</summary>
public sealed record BoardConfirmationNeeded(
    string Error, [property: JsonConverter(typeof(WorkItemMoveConfirmationConverter))] WorkItemMoveConfirmation? Confirm, Guid? RunId)
{
    public BoardConfirmationNeeded(string error, WorkItemMove needed) : this(error, needed.Confirm, needed.RunId)
    {
    }
}

/// <summary>A person's moves of cards on the taskboard, which do what the work item dialog's buttons for the same do.</summary>
public interface IBoardMoves
{
    Task<BoardMoveOutcome> MoveAsync(
        WorkItemActor actor, string workItemId, RemoteWorkItemStatus column, BoardConfirmation confirmed, CancellationToken ct = default);

    /// <summary>As <see cref="MoveAsync"/>, to a drop spot; without a column, or in the item's own, it only reorders.</summary>
    Task<BoardMoveOutcome> ReorderAsync(
        WorkItemActor actor, string workItemId, string? aboveId, string? belowId, RemoteWorkItemStatus? column,
        BoardConfirmation confirmed, CancellationToken ct = default);
}
