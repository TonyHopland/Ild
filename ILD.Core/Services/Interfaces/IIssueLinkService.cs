namespace ILD.Core.Services.Interfaces;

/// <summary>A link change that was refused: the message says why and is safe to show a person or an agent.</summary>
public class IssueLinkRefusedException(string message) : InvalidOperationException(message);

/// <summary>A link that could not be checked because the provider did not answer: nothing is refused for good, and asking again may succeed.</summary>
public sealed class IssueProviderUnreachableException(string message) : IssueLinkRefusedException(message);

/// <summary>
/// What a proposed link comes to when it is made: the canonical address to carry (empty to unlink), or the reason
/// it is refused.
/// </summary>
public sealed record ProposedIssueLink(string? Url, string? Error);

/// <summary>
/// The provider rules of the link between a work item and an issue (ADR-0046). The link itself lives on the WorkItem
/// Server with the work item; this service decides whether an address may be set, wherever one is set, and makes the
/// work item's pending issue comment proposals stale when the link changes. An agent may link only issues on the
/// providers of the item's repository; <c>byPerson</c> says a person set the address, who may link any.
/// </summary>
public interface IIssueLinkService
{
    /// <summary>The canonical address for a new work item's link, or null when none is given. Refuses with <see cref="IssueLinkRefusedException"/>.</summary>
    Task<string?> ValidateNewAsync(Guid? repositoryId, string? issueUrl, bool byPerson = false, CancellationToken ct = default);

    /// <summary>
    /// The link to send with a work item update that gives an address: its canonical form, empty to remove the link, or null to leave
    /// it alone because it is the address the item already has. Refuses with <see cref="IssueLinkRefusedException"/>.
    /// </summary>
    Task<string?> CheckUpdateAsync(
        Guid? repositoryId, string? currentUrl, string issueUrl, bool byPerson = false, CancellationToken ct = default);

    /// <summary>Checks the link an agent proposes now, rather than when a person approves it.</summary>
    Task<ProposedIssueLink> CheckProposedAsync(string? currentUrl, Guid? repositoryId, string issueUrl, CancellationToken ct = default);

    /// <summary>
    /// Why an address an agent's proposal would set is not valid any more, or null when it still is
    /// (an empty address, which removes the link, always is).
    /// </summary>
    Task<string?> CheckApprovalAsync(Guid? repositoryId, string proposedUrl, CancellationToken ct = default);

    /// <summary>
    /// Makes stale every pending issue comment request of the work item that does not target <paramref name="currentUrl"/>
    /// (null: the work item has no link, or is gone).
    /// </summary>
    Task StaleCommentRequestsAsync(string workItemId, string? currentUrl, CancellationToken ct = default);
}
