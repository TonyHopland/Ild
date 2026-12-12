using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;

namespace ILD.Tests.Fakes;

/// <summary>The issue link service of a test that has nothing to do with issues: no work item has a link, and none can be set.</summary>
internal sealed class NoIssueLinks : IIssueLinkService
{
    public static readonly NoIssueLinks Instance = new();

    public Task<IReadOnlyDictionary<string, LinkedIssueState>> StatesAsync(IReadOnlyCollection<string> workItemIds, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyDictionary<string, LinkedIssueState>>(new Dictionary<string, LinkedIssueState>());

    public Task<IReadOnlyDictionary<Guid, WorkItemEditProposalIssueLink>> ProposalLinksAsync(IReadOnlyCollection<Guid> proposalIds, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyDictionary<Guid, WorkItemEditProposalIssueLink>>(new Dictionary<Guid, WorkItemEditProposalIssueLink>());

    public Task<string?> ValidateNewAsync(Guid? repositoryId, string? issueUrl, CancellationToken ct = default)
        => string.IsNullOrWhiteSpace(issueUrl) ? Task.FromResult<string?>(null) : throw new IssueLinkRefusedException("Issue links are not available.");

    public Task<T> UpdateAsync<T>(string workItemId, Guid? newRepositoryId, string? issueUrl, string updatedBy, Func<Task<Guid?>> currentRepository, Func<Task<T>> update, Func<T, bool> applied, CancellationToken ct = default)
        => string.IsNullOrWhiteSpace(issueUrl) ? update() : throw new IssueLinkRefusedException("Issue links are not available.");

    public Task StoreAsync(string workItemId, string? canonicalUrl, string updatedBy, CancellationToken ct = default) => Task.CompletedTask;

    public Task<ProposedIssueLink> CheckProposedAsync(string workItemId, Guid? repositoryId, string issueUrl, CancellationToken ct = default)
        => Task.FromResult(new ProposedIssueLink(null, "Issue links are not available."));

    public async Task<T> RecordProposalAsync<T>(string workItemId, string proposedUrl, Func<Task<T>> createOnServer, Func<T, Guid?> createdProposalId, Func<Guid, Task> markStale, CancellationToken ct = default)
        => await createOnServer();

    public async Task<IssueLinkApproval<T>> ApproveAsync<T>(IssueLinkApprovalRequest request, Func<Task<ApprovedItemState>> readItem, Func<Task<T>> approve, Func<T, bool> applied, CancellationToken ct = default)
        => new(IssueLinkApprovalVerdict.Approved, await approve());

    public Task<T> WithCurrentLinkAsync<T>(string workItemId, Func<string?, Task<T>> action, CancellationToken ct = default) => action(null);

    public Task ForgetAsync(string workItemId, CancellationToken ct = default) => Task.CompletedTask;
}
