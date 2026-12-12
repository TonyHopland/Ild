using ILD.Data.Entities;

namespace ILD.Core.Services.Interfaces;

/// <summary>A link change that was refused: the message says why and is safe to show a person or an agent.</summary>
public sealed class IssueLinkRefusedException(string message) : InvalidOperationException(message);

/// <summary>What ILD keeps about a work item's issue: its link and the comment proposals waiting on a person.</summary>
public sealed record LinkedIssueState(string? Url, int PendingComments);

/// <summary>
/// What a proposed link comes to when it is made: the canonical address to carry (empty to unlink), or the reason
/// it is refused.
/// </summary>
public sealed record ProposedIssueLink(string? Url, string? Error);

public enum IssueLinkApprovalVerdict
{
    /// <summary>The approval ran, and the link was written with the rest if the approval applied.</summary>
    Approved,

    /// <summary>The link changed since the proposal was made, or the item changed and its proposed address is not valid any more, so nothing was run.</summary>
    Stale,

    /// <summary>The proposed address is not an issue on the repository's provider any more, so nothing was run.</summary>
    Refused,
}

public sealed record IssueLinkApproval<T>(IssueLinkApprovalVerdict Verdict, T? Result = default, string? Error = null);

/// <param name="ProposedUrl">The proposal's link; empty to unlink.</param>
public sealed record IssueLinkApprovalRequest(string WorkItemId, Guid ProposalId, string ProposedUrl, string ApprovedBy);

/// <summary>The work item as the approval finds it under the lock: its repository, and whether it still matches the proposal's snapshot.</summary>
public sealed record ApprovedItemState(Guid? RepositoryId, bool MatchesSnapshot);

/// <summary>
/// The rules of the link between a work item and an issue (ADR-0046): it is validated against the provider of
/// the work item's repository wherever it is set, is written only as an already-validated canonical address under
/// a per-work-item lock this service keeps to itself, and a change to it makes the work item's pending issue
/// comment proposals stale.
/// </summary>
public interface IIssueLinkService
{
    Task<IReadOnlyDictionary<string, LinkedIssueState>> StatesAsync(IReadOnlyCollection<string> workItemIds, CancellationToken ct = default);

    /// <summary>The issue link side of edit proposals that change it, which the WorkItem server does not hold.</summary>
    Task<IReadOnlyDictionary<Guid, WorkItemEditProposalIssueLink>> ProposalLinksAsync(IReadOnlyCollection<Guid> proposalIds, CancellationToken ct = default);

    /// <summary>The canonical address for a new work item's link, or null when none is given. Refuses with <see cref="IssueLinkRefusedException"/>.</summary>
    Task<string?> ValidateNewAsync(Guid? repositoryId, string? issueUrl, CancellationToken ct = default);

    /// <summary>
    /// Runs a work item update that may change its link, so the link it leaves is on the provider of the repository the item
    /// will have: a given address (empty removes it) is checked, and so is the existing one when the item moves repository,
    /// before <paramref name="update"/> runs, and the result is written, checked, once <paramref name="update"/> says it
    /// applied. Nothing changes when the link is refused with <see cref="IssueLinkRefusedException"/>.
    /// </summary>
    Task<T> UpdateAsync<T>(
        string workItemId, Guid? newRepositoryId, string? issueUrl, string updatedBy,
        Func<Task<Guid?>> currentRepository, Func<Task<T>> update, Func<T, bool> applied, CancellationToken ct = default);

    /// <summary>Writes a link <see cref="ValidateNewAsync"/> returned (null removes it); nothing is checked again.</summary>
    Task StoreAsync(string workItemId, string? canonicalUrl, string updatedBy, CancellationToken ct = default);

    /// <summary>Checks the link an agent proposes now, rather than when a person approves it.</summary>
    Task<ProposedIssueLink> CheckProposedAsync(string workItemId, Guid? repositoryId, string issueUrl, CancellationToken ct = default);

    /// <summary>
    /// Runs <paramref name="createOnServer"/>, a proposal's creation, recording the link half of it beside the server's
    /// row together with the link as it was just before.
    /// The record is written even if the caller goes away; if it still cannot be written, <paramref name="markStale"/> stales the
    /// server's proposal so one that lost its link cannot be approved, and the failure is rethrown (with the one from staling it, in an <see cref="AggregateException"/>, when that fails too).
    /// </summary>
    Task<T> RecordProposalAsync<T>(
        string workItemId, string proposedUrl, Func<Task<T>> createOnServer, Func<T, Guid?> createdProposalId,
        Func<Guid, Task> markStale, CancellationToken ct = default);

    /// <summary>
    /// Approves a proposal that changes the link so that all of it applies or none: it is Stale when the link is no
    /// longer the one it was made against, refused when its address is not valid any more, and otherwise
    /// <paramref name="approve"/> runs and, if <paramref name="applied"/> says it applied, the link already checked is
    /// written with no second look at the provider.
    /// </summary>
    Task<IssueLinkApproval<T>> ApproveAsync<T>(
        IssueLinkApprovalRequest request, Func<Task<ApprovedItemState>> readItem, Func<Task<T>> approve, Func<T, bool> applied,
        CancellationToken ct = default);

    /// <summary>Runs <paramref name="action"/> with the work item's link, which cannot change until it returns.</summary>
    Task<T> WithCurrentLinkAsync<T>(string workItemId, Func<string?, Task<T>> action, CancellationToken ct = default);

    /// <summary>Drop everything kept for a work item that no longer exists.</summary>
    Task ForgetAsync(string workItemId, CancellationToken ct = default);
}
