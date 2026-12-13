using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;

namespace ILD.Core.Services.Implementations;

public sealed class IssueLinkService : IIssueLinkService
{
    private readonly IIssueTracker _tracker;
    private readonly IRequestStore _requests;
    private readonly IRequestEvents _events;

    public IssueLinkService(IIssueTracker tracker, IRequestStore requests, IRequestEvents events)
    {
        _tracker = tracker;
        _requests = requests;
        _events = events;
    }

    public Task<IReadOnlyDictionary<string, int>> PendingCommentsAsync(IReadOnlyCollection<string> workItemIds, CancellationToken ct = default)
        => _requests.PendingCountsAsync(workItemIds, RequestKinds.IssueComment, ct);

    public async Task<string?> ValidateNewAsync(Guid? repositoryId, string? issueUrl, CancellationToken ct = default)
        => string.IsNullOrWhiteSpace(issueUrl) ? null : await RequireValidAsync(repositoryId, issueUrl, ct);

    public async Task<string?> CheckUpdateAsync(
        Guid? currentRepositoryId, string? currentUrl, Guid? newRepositoryId, string? issueUrl, CancellationToken ct = default)
    {
        if (issueUrl is not null)
            return await ValidateNewAsync(newRepositoryId ?? currentRepositoryId, issueUrl, ct) ?? string.Empty;

        if (newRepositoryId is null || newRepositoryId == currentRepositoryId) return null;
        if (currentUrl is not null && (await _tracker.CheckUrlAsync(newRepositoryId, currentUrl, ct)).Error is { } error)
            throw new IssueLinkRefusedException($"{error} Change or remove the issue link before moving the work item to this repository.");
        return null;
    }

    public async Task<ProposedIssueLink> CheckProposedAsync(string? currentUrl, Guid? repositoryId, string issueUrl, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(issueUrl))
            return currentUrl is null
                ? new(null, "This work item has no linked issue, so there is nothing to remove.")
                : new(string.Empty, null);

        var check = await _tracker.CheckUrlAsync(repositoryId, issueUrl, ct);
        if (check.Error is { } error) return new(null, error);
        return check.Url == currentUrl ? new(null, "This work item is already linked to that issue.") : new(check.Url, null);
    }

    public async Task<string?> CheckApprovalAsync(Guid? repositoryId, string proposedUrl, CancellationToken ct = default)
        => proposedUrl.Length == 0 ? null : (await _tracker.CheckUrlAsync(repositoryId, proposedUrl, ct)).Error;

    public Task StaleCommentRequestsAsync(string workItemId, string? currentUrl, CancellationToken ct = default)
        => _events.StaleAsync(
            RequestKinds.IssueComment, workItemId,
            r => RequestPayloads.IssueComment.Read(r.Payload).IssueUrl != currentUrl,
            "The work item's linked issue changed.", ct);

    private async Task<string> RequireValidAsync(Guid? repositoryId, string issueUrl, CancellationToken ct)
    {
        var check = await _tracker.CheckUrlAsync(repositoryId, issueUrl, ct);
        return check.Url ?? throw new IssueLinkRefusedException(check.Error!);
    }
}
