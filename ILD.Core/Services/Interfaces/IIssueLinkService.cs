using ILD.Data.Entities;

namespace ILD.Core.Services.Interfaces;

/// <summary>A link change that was refused: the message says why and is safe to show a person or an agent.</summary>
public sealed class IssueLinkRefusedException(string message) : InvalidOperationException(message);

/// <summary>What ILD keeps about a work item's issue: its link and the comment proposals waiting on a person.</summary>
public sealed record LinkedIssueState(string? Url, int PendingComments);

/// <summary>The link an update leaves on the work item: the canonical address, or null to remove it.</summary>
public sealed record IssueLinkPlan(string? Url);

/// <summary>
/// What a proposed link comes to when it is made: the canonical address to carry (empty to unlink), or the reason
/// it is refused.
/// </summary>
public sealed record ProposedIssueLink(string? Url, string? Error);

public enum IssueLinkApprovalVerdict
{
    /// <summary>The approval ran, and the link was written with the rest if the approval applied.</summary>
    Approved,

    /// <summary>The link changed since the proposal was made, so nothing was run.</summary>
    Stale,

    /// <summary>The proposed address is not an issue on the repository's provider any more, so nothing was run.</summary>
    Refused,
}

public sealed record IssueLinkApproval<T>(IssueLinkApprovalVerdict Verdict, T? Result = default, string? Error = null);

/// <param name="ProposedUrl">The proposal's link; empty to unlink.</param>
/// <param name="RepositoryId">The repository the work item has now.</param>
/// <param name="ItemUnchanged">Whether the item still matches the proposal's snapshot; when it does not, the approval is Stale whatever the link.</param>
public sealed record IssueLinkApprovalRequest(string WorkItemId, Guid ProposalId, string ProposedUrl, Guid? RepositoryId, bool ItemUnchanged, string ApprovedBy);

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
    /// What an update does to the link, refused before anything is written: a given address must be on the provider of
    /// the repository the item will have, and so must the existing one when the item moves repository. Null leaves the link.
    /// </summary>
    Task<IssueLinkPlan?> PlanUpdateAsync(
        string workItemId, Guid? currentRepositoryId, Guid? newRepositoryId, string? issueUrl, CancellationToken ct = default);

    /// <summary>Writes a link <see cref="ValidateNewAsync"/> or <see cref="PlanUpdateAsync"/> returned (null removes it); nothing is checked again.</summary>
    Task StoreAsync(string workItemId, string? canonicalUrl, string updatedBy, CancellationToken ct = default);

    /// <summary>Checks the link an agent proposes now, rather than when a person approves it.</summary>
    Task<ProposedIssueLink> CheckProposedAsync(string workItemId, Guid? repositoryId, string issueUrl, CancellationToken ct = default);

    /// <summary>
    /// Runs <paramref name="createOnServer"/>, a proposal's creation, recording the link half of it beside the server's
    /// row together with the link as it was just before.
    /// </summary>
    Task<T> RecordProposalAsync<T>(
        string workItemId, string proposedUrl, Func<Task<T>> createOnServer, Func<T, Guid?> createdProposalId, CancellationToken ct = default);

    /// <summary>
    /// Approves a proposal that changes the link so that all of it applies or none: it is Stale when the link is no
    /// longer the one it was made against, refused when its address is not valid any more, and otherwise
    /// <paramref name="approve"/> runs and, if <paramref name="applied"/> says it applied, the link already checked is
    /// written with no second look at the provider.
    /// </summary>
    Task<IssueLinkApproval<T>> ApproveAsync<T>(
        IssueLinkApprovalRequest request, Func<Task<T>> approve, Func<T, bool> applied, CancellationToken ct = default);

    /// <summary>Runs <paramref name="action"/> with the work item's link, which cannot change until it returns.</summary>
    Task<T> WithCurrentLinkAsync<T>(string workItemId, Func<string?, Task<T>> action, CancellationToken ct = default);

    /// <summary>Drop everything kept for a work item that no longer exists.</summary>
    Task ForgetAsync(string workItemId, CancellationToken ct = default);
}
