using ILD.Data.Entities;
using ILD.Data.Enums;

namespace ILD.Data.Stores.Interfaces;

/// <summary>
/// Issue Comment Proposals (ADR-0046): agents suggest a comment for the issue a
/// work item is linked to, and a human approves or rejects it. The store only
/// moves a proposal between statuses; posting the comment is the decision
/// service's job.
/// </summary>
public interface IIssueCommentProposalStore
{
    /// <summary>
    /// Store a new pending proposal; its source's earlier pending proposal for
    /// the same work item is superseded in the same transaction.
    /// </summary>
    Task<IssueCommentProposal> ProposeAsync(IssueCommentProposal proposal, CancellationToken ct);

    /// <summary>Newest first.</summary>
    Task<IReadOnlyList<IssueCommentProposal>> ListForWorkItemAsync(string workItemId, IssueCommentProposalStatus? status, CancellationToken ct);

    Task<IReadOnlyList<IssueCommentProposal>> ListPendingForWorkItemsAsync(IReadOnlyCollection<string> workItemIds, CancellationToken ct);

    Task<IssueCommentProposal?> GetAsync(Guid id, CancellationToken ct);

    /// <summary>Pending to Approved for <paramref name="decidedBy"/>, once: the rows written (0 when it was no longer pending).</summary>
    Task<int> ClaimApprovalAsync(Guid id, string decidedBy, CancellationToken ct);

    /// <summary>Records where the approved comment landed. The rows written.</summary>
    Task<int> RecordPostedAsync(Guid id, string? commentUrl, CancellationToken ct);

    /// <summary>Approved to Stale, for an approval whose post was refused, keeping why. The rows written.</summary>
    Task<int> RevertToStaleAsync(Guid id, string? failureMessage, CancellationToken ct);

    /// <summary>Pending to Rejected, keeping the trimmed reason (null when empty). The rows written.</summary>
    Task<int> RejectAsync(Guid id, string? reason, string decidedBy, CancellationToken ct);

    /// <summary>Every pending proposal for the work item that targets an issue other than <paramref name="currentUrl"/> goes Stale. The rows written.</summary>
    Task<int> StalePendingExceptForUrlAsync(string workItemId, string? currentUrl, CancellationToken ct);
}
