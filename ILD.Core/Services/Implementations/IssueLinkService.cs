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

    public async Task<string?> ValidateNewAsync(Guid? repositoryId, string? issueUrl, bool byPerson = false, CancellationToken ct = default)
        => string.IsNullOrWhiteSpace(issueUrl) ? null : await RequireValidAsync(repositoryId, issueUrl, byPerson, ct);

    public async Task<string?> CheckUpdateAsync(
        Guid? repositoryId, string? currentUrl, string issueUrl, bool byPerson = false, CancellationToken ct = default)
        => issueUrl.Trim() == currentUrl ? null : await ValidateNewAsync(repositoryId, issueUrl, byPerson, ct) ?? string.Empty;

    public async Task<ProposedIssueLink> CheckProposedAsync(string? currentUrl, Guid? repositoryId, string issueUrl, CancellationToken ct = default)
    {
        const string alreadyLinked = "This work item is already linked to that issue.";
        if (string.IsNullOrWhiteSpace(issueUrl))
            return currentUrl is null
                ? new(null, "This work item has no linked issue, so there is nothing to remove.")
                : new(string.Empty, null);
        if (issueUrl.Trim() == currentUrl) return new(null, alreadyLinked);

        var check = await _tracker.CheckUrlAsync(repositoryId, issueUrl, IssueReach.Repository, ct);
        if (check.Error is { } error) return new(null, error);
        return check.Url == currentUrl ? new(null, alreadyLinked) : new(check.Url, null);
    }

    public async Task<string?> CheckApprovalAsync(Guid? repositoryId, string proposedUrl, CancellationToken ct = default)
        => proposedUrl.Length == 0 ? null : (await _tracker.CheckUrlAsync(repositoryId, proposedUrl, IssueReach.Repository, ct)).Error;

    public Task StaleCommentRequestsAsync(string workItemId, string? currentUrl, CancellationToken ct = default)
        => _events.StaleAsync(
            RequestKinds.IssueComment, workItemId,
            r => RequestPayloads.IssueComment.Read(r.Payload).IssueUrl != currentUrl,
            "The work item's linked issue changed.", ct);

    private async Task<string> RequireValidAsync(Guid? repositoryId, string issueUrl, bool byPerson, CancellationToken ct)
    {
        var check = await _tracker.CheckUrlAsync(repositoryId, issueUrl, byPerson ? IssueReach.Any : IssueReach.Repository, ct);
        if (check.Unreachable) throw new IssueProviderUnreachableException(check.Error!);
        return check.Url ?? throw new IssueLinkRefusedException(check.Error!);
    }
}
