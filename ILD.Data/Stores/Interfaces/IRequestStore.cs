using ILD.Data.Entities;

namespace ILD.Data.Stores.Interfaces;

/// <summary>
/// Requests (ADR-0048): what an AI asks and a human decides. The store only moves a request between states,
/// each move a compare-and-set against the state it expects, so exactly one decision lands. Doing what was asked
/// is the request service's job.
/// </summary>
public interface IRequestStore
{
    /// <summary>
    /// Store a new pending request. The requester's earlier pending request for the same target goes stale in the
    /// same transaction. Nothing is stored when the work item already has <see cref="Request.MaxWorkItemRequests"/> pending ones,
    /// except for the ask to open a pull request, which a parked run waits on and is always stored; nor for a create request
    /// (which has no work item) when its requester already has that many pending creates.
    /// </summary>
    Task<RequestCreation> CreateAsync(Request request, CancellationToken ct);

    Task<Request?> GetAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Stores requests that already existed elsewhere, under their own ids, and skips the ones stored already, so running
    /// it twice stores each once. One that would be a second pending request of its requester for the target is stored stale.
    /// A request whose requester is not in this database came from another instance and is left alone. Answers the ids
    /// that are stored here now, whether this call stored them or an earlier one did.
    /// </summary>
    Task<IReadOnlyList<Guid>> ImportAsync(IReadOnlyList<Request> requests, CancellationToken ct);

    /// <summary>Whether the request is about an item of another WorkItem Server than the one in use.</summary>
    Task<bool> IsOfAnotherServerAsync(Request request, CancellationToken ct);

    /// <summary>Newest first. A filter left null does not narrow the list. Only of the WorkItem Server in use, unless the query says otherwise.</summary>
    Task<IReadOnlyList<Request>> ListAsync(RequestQuery query, CancellationToken ct);

    Task<IReadOnlyDictionary<string, int>> PendingCountsAsync(IReadOnlyCollection<string> workItemIds, CancellationToken ct);

    /// <summary>
    /// Pending to approved for the human, once, keeping <paramref name="approvedPayload"/> as what they approved when they edited
    /// it: the rows written (0 when it was no longer pending). Going back to pending or stale drops it.
    /// </summary>
    Task<int> ClaimApprovalAsync(Guid id, string decidedBy, string? approvedPayload, CancellationToken ct, string decidedByKind = DeciderKinds.Human);

    /// <summary>Records what the approved request came to. The rows written.</summary>
    Task<int> RecordOutcomeAsync(Guid id, string? outcome, CancellationToken ct);

    /// <summary>Approved to stale, for an approval whose action failed, keeping why. The rows written.</summary>
    Task<int> RevertToStaleAsync(Guid id, string? failureMessage, CancellationToken ct);

    /// <summary>Notes that an approval of the request sent its write and no answer came. The rows written.</summary>
    Task<int> MarkWriteUnansweredAsync(Guid id, DateTime at, CancellationToken ct);

    /// <summary>
    /// As <see cref="MarkWriteUnansweredAsync(Guid, DateTime, CancellationToken)"/>, also replacing the request's payload with
    /// <paramref name="payload"/>: what the unanswered write sent, so a retry sends the same. The rows written.
    /// </summary>
    Task<int> MarkWriteUnansweredAsync(Guid id, DateTime at, string payload, CancellationToken ct);

    /// <summary>Approved back to pending with <paramref name="reason"/>, for an action whose gate is not met yet. Stale instead when the requester asked again meanwhile. The rows written.</summary>
    Task<int> RevertToPendingAsync(Guid id, string? reason, CancellationToken ct);

    /// <summary>Rejected back to pending with <paramref name="reason"/>, for a rejection that could not be delivered. Stale instead when the requester asked again meanwhile. The rows written.</summary>
    Task<int> ReopenRejectedAsync(Guid id, string? reason, CancellationToken ct);

    /// <summary>Pending to rejected, keeping a copy of the trimmed reason cut to fit (null when empty). The rows written.</summary>
    Task<int> RejectAsync(Guid id, string? reason, string decidedBy, CancellationToken ct, string decidedByKind = DeciderKinds.Human);

    /// <summary>Pending to withdrawn, by the requester that made it. The rows written.</summary>
    Task<int> WithdrawAsync(Guid id, string requesterKind, Guid requesterId, CancellationToken ct);

    /// <summary>
    /// Every pending request of <paramref name="kind"/> that <paramref name="movedOn"/> says no longer holds goes stale
    /// with <paramref name="reason"/>. When <paramref name="workItemId"/> is null, every work item's are read.
    /// </summary>
    Task<IReadOnlyList<Request>> StalePendingAsync(
        string kind, string? workItemId, Func<Request, bool> movedOn, string reason, CancellationToken ct);
}

public sealed record RequestQuery(
    string? WorkItemId = null,
    string? RequesterKind = null,
    Guid? RequesterId = null,
    string? State = null,
    string? Kind = null,
    IReadOnlyCollection<Guid>? RequesterIds = null,
    bool OfEveryServer = false);

/// <param name="Request">The stored request; null when the work item already had too many pending.</param>
/// <param name="Superseded">The requester's earlier pending requests this one replaced.</param>
public sealed record RequestCreation(Request? Request, IReadOnlyList<Request> Superseded);
