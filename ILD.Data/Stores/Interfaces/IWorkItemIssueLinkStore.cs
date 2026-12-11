using ILD.Data.Entities;

namespace ILD.Data.Stores.Interfaces;

/// <summary>
/// The issue each work item is linked to, and the link half of the edit
/// proposals that change it (ADR-0046). Keyed by work item id, on this instance.
/// </summary>
public interface IWorkItemIssueLinkStore
{
    Task<string?> GetUrlAsync(string workItemId, CancellationToken ct = default);

    /// <summary>The links of these work items; an item with none is absent.</summary>
    Task<IReadOnlyDictionary<string, string>> GetUrlsAsync(IReadOnlyCollection<string> workItemIds, CancellationToken ct = default);

    /// <summary>Link the work item to the URL, replacing its link. True when it changed anything.</summary>
    Task<bool> SetAsync(string workItemId, string issueUrl, string? updatedBy, CancellationToken ct = default);

    /// <summary>Unlink the work item. True when it had a link.</summary>
    Task<bool> RemoveAsync(string workItemId, CancellationToken ct = default);

    Task AddProposalLinkAsync(WorkItemEditProposalIssueLink link, CancellationToken ct = default);

    Task<IReadOnlyDictionary<Guid, WorkItemEditProposalIssueLink>> GetProposalLinksAsync(
        IReadOnlyCollection<Guid> proposalIds, CancellationToken ct = default);

    Task RemoveProposalLinksOfWorkItemAsync(string workItemId, CancellationToken ct = default);
}
