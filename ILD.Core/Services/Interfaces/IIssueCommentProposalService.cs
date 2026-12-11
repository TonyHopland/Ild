using ILD.Data.Entities;

namespace ILD.Core.Services.Interfaces;

/// <summary>
/// The rules of Issue Comment Proposals (ADR-0046): what may be suggested for the issue a work item is
/// linked to, and what approving or rejecting a suggestion does. Nothing reaches the tracker until a person
/// approves. The decider is a plain name, so a person's click and a later automatic approver go through
/// the same calls.
/// </summary>
public interface IIssueCommentProposalService
{
    /// <summary>Store a suggestion from the given run, chat or external-agent grant for the work item's linked issue.</summary>
    Task<IssueCommentProposalResult> ProposeAsync(
        string workItemId, string body, Guid? runId, Guid? chatSessionId, CancellationToken ct, Guid? externalGrantId = null);

    /// <summary>
    /// Claim a pending suggestion, then post its body exactly as proposed under the provider's credentials.
    /// A refused or failed post gives the claim back as Stale and says why, so nothing reads Approved that
    /// was not posted.
    /// </summary>
    Task<IssueCommentDecision> ApproveAsync(Guid id, string decidedBy, CancellationToken ct);

    Task<IssueCommentDecision> RejectAsync(Guid id, string? reason, string decidedBy, CancellationToken ct);
}

public enum IssueCommentProposalOutcome
{
    Created,
    NotFound,

    /// <summary>The work item has no linked issue.</summary>
    NotLinked,
}

public sealed record IssueCommentProposalResult(IssueCommentProposalOutcome Outcome, IssueCommentProposal? Proposal = null);

public enum IssueCommentDecisionOutcome
{
    Approved,
    Rejected,

    /// <summary>The comment was not posted — the link changed or the provider refused — and the proposal went Stale.</summary>
    Stale,

    /// <summary>Already decided, superseded or made stale, or decided by someone else a moment earlier.</summary>
    NotPending,

    NotFound,
}

/// <param name="Proposal">The suggestion after the decision; null only when it was not found.</param>
/// <param name="Error">Why nothing was posted, for <see cref="IssueCommentDecisionOutcome.Stale"/>.</param>
public sealed record IssueCommentDecision(IssueCommentDecisionOutcome Outcome, IssueCommentProposal? Proposal, string? Error = null);
