using ILD.Core.Services.Remote;
using ILD.Data.Entities;

namespace ILD.Core.Services.Interfaces;

/// <summary>
/// What a human does with a request (ADR-0048): the one place that creates requests, decides them and records who
/// decided. Only a person decides; a chat, a grant or a run is refused. Approval claims the request first, then does what
/// was asked, so of two approvals only one acts.
/// </summary>
public interface IRequestService
{
    /// <summary>Stores a pending request and announces it. The requester's earlier pending request for the same target goes stale.</summary>
    Task<RequestCreateResult> CreateAsync(NewRequest request, CancellationToken ct);

    /// <summary>
    /// Claims a pending request and does what it asks as <paramref name="decider"/>. A failed action gives the claim back as
    /// stale and says why; an action whose gate is not met yet (a merge) leaves the request pending with the reason.
    /// </summary>
    Task<RequestDecision> ApproveAsync(Guid id, WorkItemActor decider, CancellationToken ct);

    /// <summary>As above, handing the run what the person typed with the yes when the request is a run's ask to open a pull request.</summary>
    Task<RequestDecision> ApproveAsync(Guid id, WorkItemActor decider, string? input, CancellationToken ct);

    /// <summary>
    /// As above, with the title and description the person settled on for a run's ask to open a pull request. A field left null
    /// keeps the request's; what differs from the request is kept on it as what was approved. <see cref="RequestDecisionOutcome.Invalid"/>
    /// for a blank or too long title, a too long description, or any other kind of request.
    /// </summary>
    Task<RequestDecision> ApproveAsync(Guid id, WorkItemActor decider, OpenPrEdit edit, CancellationToken ct);

    Task<RequestDecision> RejectAsync(Guid id, string? reason, WorkItemActor decider, CancellationToken ct);

    /// <summary>The requester takes back its own pending request.</summary>
    Task<RequestDecision> WithdrawAsync(Guid id, string requesterKind, Guid requesterId, CancellationToken ct);

    /// <summary>
    /// <c>prComments</c> went to Ask: every unsent write in the work item's live run queue without a request gets one, so the
    /// PR node sends none of them until a person approves. Writes beyond the room for pending requests are removed.
    /// </summary>
    Task HoldQueuedPrWritesAsync(string workItemId, CancellationToken ct);

    /// <summary>
    /// <c>prComments</c> went to Allow: every pending pull-request write request of the work item that the switch held is
    /// approved as <paramref name="decider"/>, which releases its write to the PR node's next visit. One held because its
    /// actor has to ask first, or from before the reason was recorded, stays pending.
    /// </summary>
    Task ReleasePendingPrWritesAsync(string workItemId, WorkItemActor decider, CancellationToken ct);

    /// <summary>
    /// The pending request to open a pull request that a run parked on, if there is one. With <paramref name="expectedRunNodeId"/>,
    /// only while the run waits at that visit.
    /// </summary>
    Task<Request?> PendingOpenPrAsync(string workItemId, Guid runId, Guid? expectedRunNodeId, CancellationToken ct);

    /// <summary>
    /// What a person approved opening for the run's PR node <paramref name="loopNodeId"/>, as they approved it, while that
    /// approval still holds: it was asked at that node and no other node of the run has started since. Null otherwise.
    /// </summary>
    Task<RequestPayloads.OpenPr?> ApprovedOpenPrAsync(string workItemId, Guid runId, Guid loopNodeId, CancellationToken ct);
}

/// <param name="Snapshot">What the ask was made against, to tell whether it moved on.</param>
public sealed record NewRequest(
    string Kind,
    string? WorkItemId,
    string TargetKey,
    string Payload,
    string? Snapshot,
    string RequesterKind,
    Guid RequesterId,
    string? RequesterDetail,
    Guid? RunNodeId = null,
    int? ChatReplySequence = null);

/// <summary>The title and description a person gives a pull request before approving its opening; null keeps the request's.</summary>
public sealed record OpenPrEdit(string? Title, string? Description);

/// <param name="Request">The stored request; null when the work item already has too many pending.</param>
public sealed record RequestCreateResult(Request? Request);

public enum RequestDecisionOutcome
{
    Approved,
    Rejected,
    Withdrawn,

    /// <summary>What was asked was not done (it moved on or the action failed) and the request went stale.</summary>
    Stale,

    /// <summary>Approved, but the action's gate is not met yet: the request is still pending.</summary>
    StillPending,

    /// <summary>Already decided, stale or withdrawn, or decided by someone else a moment earlier.</summary>
    NotPending,

    /// <summary>The kind of request cannot be taken back: a run parked on it would be left with no ask.</summary>
    CannotWithdraw,

    NotFound,

    /// <summary>The decider is not a person.</summary>
    NotHuman,

    /// <summary>What the decider sent with the approval cannot be used: nothing was decided.</summary>
    Invalid,
}

/// <param name="Request">The request after the decision; null only when it was not found.</param>
/// <param name="Error">Why nothing was done, for <see cref="RequestDecisionOutcome.Stale"/> and <see cref="RequestDecisionOutcome.StillPending"/>.</param>
/// <param name="Code">What a caller tells the refusal by, such as an open agent terminal; null when it has none.</param>
public sealed record RequestDecision(RequestDecisionOutcome Outcome, Request? Request, string? Error = null, string? Code = null);

/// <summary>Tells everyone who needs to know that a request was made, decided or went stale (ADR-0048).</summary>
public interface IRequestEvents
{
    Task CreatedAsync(Request request);

    /// <summary>The hub only: the requester replaced it by asking again, so it is not told it was stale.</summary>
    Task SupersededAsync(Request request);

    /// <summary>The hub, the change feed that wakes a grant's wait, and a chat's wake-up when a chat asked and it was decided or went stale.</summary>
    Task DecidedAsync(Request request);

    /// <summary>
    /// Every pending request of <paramref name="kind"/> (of <paramref name="workItemId"/> when given) that
    /// <paramref name="movedOn"/> says no longer holds goes stale with <paramref name="reason"/>, and its requester is told. The requests that went stale are returned.
    /// </summary>
    Task<IReadOnlyList<Request>> StaleAsync(string kind, string? workItemId, Func<Request, bool> movedOn, string reason, CancellationToken ct = default);
}
