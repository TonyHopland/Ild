using ILD.Core.Services.Interfaces;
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

    public Task<string?> GetAsync(string workItemId, CancellationToken ct = default) => _links.GetUrlAsync(workItemId, ct);

    public Task<IssueUrlCheck> ValidateAsync(Guid? repositoryId, string url, CancellationToken ct = default)
        => _tracker.CheckUrlAsync(repositoryId, url, ct);

    public Task<IDisposable> LockAsync(string workItemId, CancellationToken ct = default) => _locks.EnterAsync(workItemId, ct);

    public async Task<IssueLinkResult> SetAsync(
        string workItemId, Guid? repositoryId, string? url, string updatedBy, CancellationToken ct = default)
    {
        using var held = await LockAsync(workItemId, ct);
        return await SetLockedAsync(workItemId, repositoryId, url, updatedBy, ct);
    }

    public async Task<IssueLinkResult> SetLockedAsync(
        string workItemId, Guid? repositoryId, string? url, string updatedBy, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            var removed = await _links.RemoveAsync(workItemId, ct);
            if (removed) await StaleProposalsAsync(workItemId, null, ct);
            return new(null, removed, null);
        }

        var check = await _tracker.CheckUrlAsync(repositoryId, url, ct);
        if (check.Url is not { } canonical) return new(await _links.GetUrlAsync(workItemId, ct), false, check.Error);

        var changed = await _links.SetAsync(workItemId, canonical, updatedBy, ct);
        if (changed) await StaleProposalsAsync(workItemId, canonical, ct);
        return new(canonical, changed, null);
    }

    public async Task ForgetAsync(string workItemId, CancellationToken ct = default)
    {
        using var held = await LockAsync(workItemId, ct);
        await _links.RemoveAsync(workItemId, ct);
        await _links.RemoveProposalLinksOfWorkItemAsync(workItemId, ct);
        await StaleProposalsAsync(workItemId, null, ct);
    }

    private async Task StaleProposalsAsync(string workItemId, string? currentUrl, CancellationToken ct)
    {
        if (await _commentProposals.StalePendingExceptForUrlAsync(workItemId, currentUrl, ct) > 0)
            await _notifier.IssueCommentProposalsChangedAsync(workItemId);
    }
}
