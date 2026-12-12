namespace ILD.Core.Services.Interfaces;

/// <summary>A link change that was refused: the message says why and is safe to show a person or an agent.</summary>
public sealed class IssueLinkRefusedException(string message) : InvalidOperationException(message);

/// <summary>
/// What a proposed link comes to when it is made: the canonical address to carry (empty to unlink), or the reason
/// it is refused.
/// </summary>
public sealed record ProposedIssueLink(string? Url, string? Error);

/// <summary>
/// The provider rules of the link between a work item and an issue (ADR-0046). The link itself lives on the WorkItem
/// Server with the work item; this service decides whether an address may be set, wherever one is set, and makes the
/// work item's pending issue comment proposals stale when the link changes.
/// </summary>
public interface IIssueLinkService
{
    /// <summary>How many issue comment proposals on each of these work items still wait for a person; an item with none is absent.</summary>
    Task<IReadOnlyDictionary<string, int>> PendingCommentsAsync(IReadOnlyCollection<string> workItemIds, CancellationToken ct = default);

    /// <summary>The canonical address for a new work item's link, or null when none is given. Refuses with <see cref="IssueLinkRefusedException"/>.</summary>
    Task<string?> ValidateNewAsync(Guid? repositoryId, string? issueUrl, CancellationToken ct = default);

    /// <summary>
    /// The link to send with a work item update, so the link it leaves is on the provider of the repository the item will
    /// have: the canonical form of a given address, empty to remove it, or null to leave it alone. A given address is checked,
    /// and so is the existing one when the item moves repository. Refuses with <see cref="IssueLinkRefusedException"/>.
    /// </summary>
    Task<string?> CheckUpdateAsync(
        Guid? currentRepositoryId, string? currentUrl, Guid? newRepositoryId, string? issueUrl, CancellationToken ct = default);

    /// <summary>Checks the link an agent proposes now, rather than when a person approves it.</summary>
    Task<ProposedIssueLink> CheckProposedAsync(string? currentUrl, Guid? repositoryId, string issueUrl, CancellationToken ct = default);

    /// <summary>
    /// Why an address a proposal would set is not valid any more on the repository's provider, or null when it still is
    /// (an empty address, which removes the link, always is).
    /// </summary>
    Task<string?> CheckApprovalAsync(Guid? repositoryId, string proposedUrl, CancellationToken ct = default);

    /// <summary>
    /// Makes stale every pending issue comment proposal of the work item that does not target <paramref name="currentUrl"/>
    /// (null: the work item has no link, or is gone).
    /// </summary>
    Task StaleCommentProposalsAsync(string workItemId, string? currentUrl, CancellationToken ct = default);
}
