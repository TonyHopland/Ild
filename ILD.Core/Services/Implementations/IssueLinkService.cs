using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;

namespace ILD.Core.Services.Implementations;

public sealed class IssueLinkService : IIssueLinkService
{
    private readonly IIssueTracker _tracker;
    private readonly IWorkItemIssueLinkStore _links;
    private readonly IIssueCommentProposalStore _commentProposals;
    private readonly IWorkItemNotifier _notifier;
    private readonly WorkItemIssueLinkLocks _locks;

    public IssueLinkService(
        IIssueTracker tracker, IWorkItemIssueLinkStore links, IIssueCommentProposalStore commentProposals,
        IWorkItemNotifier notifier, WorkItemIssueLinkLocks locks)
    {
        _tracker = tracker;
        _links = links;
        _commentProposals = commentProposals;
        _notifier = notifier;
        _locks = locks;
    }

    public async Task<IReadOnlyDictionary<string, LinkedIssueState>> StatesAsync(IReadOnlyCollection<string> workItemIds, CancellationToken ct = default)
    {
        var urls = await _links.GetUrlsAsync(workItemIds, ct);
        var pending = (await _commentProposals.ListPendingForWorkItemsAsync(workItemIds, ct))
            .GroupBy(p => p.WorkItemId).ToDictionary(g => g.Key, g => g.Count());
        return urls.Keys.Concat(pending.Keys).Distinct()
            .ToDictionary(id => id, id => new LinkedIssueState(urls.GetValueOrDefault(id), pending.GetValueOrDefault(id)));
    }

    public Task<IReadOnlyDictionary<Guid, WorkItemEditProposalIssueLink>> ProposalLinksAsync(IReadOnlyCollection<Guid> proposalIds, CancellationToken ct = default)
        => proposalIds.Count == 0
            ? Task.FromResult<IReadOnlyDictionary<Guid, WorkItemEditProposalIssueLink>>(new Dictionary<Guid, WorkItemEditProposalIssueLink>())
            : _links.GetProposalLinksAsync(proposalIds, ct);

    public async Task<string?> ValidateNewAsync(Guid? repositoryId, string? issueUrl, CancellationToken ct = default)
        => string.IsNullOrWhiteSpace(issueUrl) ? null : await RequireValidAsync(repositoryId, issueUrl, ct);

    public async Task<IssueLinkPlan?> PlanUpdateAsync(
        string workItemId, Guid? currentRepositoryId, Guid? newRepositoryId, string? issueUrl, CancellationToken ct = default)
    {
        if (issueUrl is not null)
            return new(await ValidateNewAsync(newRepositoryId ?? currentRepositoryId, issueUrl, ct));

        if (newRepositoryId is null || newRepositoryId == currentRepositoryId) return null;
        if (await _links.GetUrlAsync(workItemId, ct) is { } existing
            && (await _tracker.CheckUrlAsync(newRepositoryId, existing, ct)).Error is { } error)
            throw new IssueLinkRefusedException($"{error} Change or remove the issue link before moving the work item to this repository.");
        return null;
    }

    public async Task StoreAsync(string workItemId, string? canonicalUrl, string updatedBy, CancellationToken ct = default)
    {
        using var held = await _locks.EnterAsync(workItemId, ct);
        await StoreHeldAsync(workItemId, canonicalUrl, updatedBy, ct);
    }

    public async Task<ProposedIssueLink> CheckProposedAsync(string workItemId, Guid? repositoryId, string issueUrl, CancellationToken ct = default)
    {
        var current = await _links.GetUrlAsync(workItemId, ct);
        if (string.IsNullOrWhiteSpace(issueUrl))
            return current is null
                ? new(null, "This work item has no linked issue, so there is nothing to remove.")
                : new(string.Empty, null);

        var check = await _tracker.CheckUrlAsync(repositoryId, issueUrl, ct);
        if (check.Error is { } error) return new(null, error);
        return check.Url == current ? new(null, "This work item is already linked to that issue.") : new(check.Url, null);
    }

    public async Task<T> RecordProposalAsync<T>(
        string workItemId, string proposedUrl, Func<Task<T>> createOnServer, Func<T, Guid?> createdProposalId, CancellationToken ct = default)
    {
        // Read before the proposal exists, so the snapshot is never newer than the item it was made against.
        var snapshot = await _links.GetUrlAsync(workItemId, ct);
        var created = await createOnServer();
        if (createdProposalId(created) is { } proposalId)
            await _links.AddProposalLinkAsync(new WorkItemEditProposalIssueLink
            {
                ProposalId = proposalId,
                WorkItemId = workItemId,
                ProposedIssueUrl = proposedUrl,
                SnapshotIssueUrl = snapshot,
            }, ct);
        return created;
    }

    public async Task<IssueLinkApproval<T>> ApproveAsync<T>(
        IssueLinkApprovalRequest request, Func<Task<T>> approve, Func<T, bool> applied, CancellationToken ct = default)
    {
        using var held = await _locks.EnterAsync(request.WorkItemId, ct);

        var companion = (await _links.GetProposalLinksAsync([request.ProposalId], ct)).GetValueOrDefault(request.ProposalId);
        if (companion is null || await _links.GetUrlAsync(request.WorkItemId, ct) != companion.SnapshotIssueUrl)
            return new(IssueLinkApprovalVerdict.Stale);

        string? canonical = null;
        if (request.ProposedUrl.Length > 0)
        {
            var check = await _tracker.CheckUrlAsync(request.RepositoryId, request.ProposedUrl, ct);
            if (check.Url is null)
                return request.ItemUnchanged ? new(IssueLinkApprovalVerdict.Refused, Error: check.Error) : new(IssueLinkApprovalVerdict.Stale);
            canonical = check.Url;
        }

        var result = await approve();
        if (applied(result)) await StoreHeldAsync(request.WorkItemId, canonical, request.ApprovedBy, ct);
        return new(IssueLinkApprovalVerdict.Approved, result);
    }

    public async Task<T> WithCurrentLinkAsync<T>(string workItemId, Func<string?, Task<T>> action, CancellationToken ct = default)
    {
        using var held = await _locks.EnterAsync(workItemId, ct);
        return await action(await _links.GetUrlAsync(workItemId, ct));
    }

    public async Task ForgetAsync(string workItemId, CancellationToken ct = default)
    {
        using var held = await _locks.EnterAsync(workItemId, ct);
        await _links.RemoveAsync(workItemId, ct);
        await _links.RemoveProposalLinksOfWorkItemAsync(workItemId, ct);
        await StaleProposalsAsync(workItemId, null, ct);
    }

    private async Task<string> RequireValidAsync(Guid? repositoryId, string issueUrl, CancellationToken ct)
    {
        var check = await _tracker.CheckUrlAsync(repositoryId, issueUrl, ct);
        return check.Url ?? throw new IssueLinkRefusedException(check.Error!);
    }

    private async Task StoreHeldAsync(string workItemId, string? canonicalUrl, string updatedBy, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(canonicalUrl))
        {
            if (await _links.RemoveAsync(workItemId, ct)) await StaleProposalsAsync(workItemId, null, ct);
            return;
        }

        if (await _links.SetAsync(workItemId, canonicalUrl, updatedBy, ct)) await StaleProposalsAsync(workItemId, canonicalUrl, ct);
    }

    private async Task StaleProposalsAsync(string workItemId, string? currentUrl, CancellationToken ct)
    {
        if (await _commentProposals.StalePendingExceptForUrlAsync(workItemId, currentUrl, ct) > 0)
            await _notifier.IssueCommentProposalsChangedAsync(workItemId);
    }
}
