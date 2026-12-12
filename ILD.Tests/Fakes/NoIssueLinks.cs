using ILD.Core.Services.Interfaces;

namespace ILD.Tests.Fakes;

/// <summary>The issue link service of a test that has nothing to do with issues: no address is accepted, and nothing is pending.</summary>
internal sealed class NoIssueLinks : IIssueLinkService
{
    public static readonly NoIssueLinks Instance = new();

    public Task<IReadOnlyDictionary<string, int>> PendingCommentsAsync(IReadOnlyCollection<string> workItemIds, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyDictionary<string, int>>(new Dictionary<string, int>());

    public Task<string?> ValidateNewAsync(Guid? repositoryId, string? issueUrl, CancellationToken ct = default)
        => string.IsNullOrWhiteSpace(issueUrl) ? Task.FromResult<string?>(null) : throw new IssueLinkRefusedException("Issue links are not available.");

    public Task<string?> CheckUpdateAsync(Guid? currentRepositoryId, string? currentUrl, Guid? newRepositoryId, string? issueUrl, CancellationToken ct = default)
        => string.IsNullOrWhiteSpace(issueUrl) ? Task.FromResult<string?>(issueUrl) : throw new IssueLinkRefusedException("Issue links are not available.");

    public Task<ProposedIssueLink> CheckProposedAsync(string? currentUrl, Guid? repositoryId, string issueUrl, CancellationToken ct = default)
        => Task.FromResult(new ProposedIssueLink(null, "Issue links are not available."));

    public Task<string?> CheckApprovalAsync(Guid? repositoryId, string proposedUrl, CancellationToken ct = default) => Task.FromResult<string?>(null);

    public Task StaleCommentProposalsAsync(string workItemId, string? currentUrl, CancellationToken ct = default) => Task.CompletedTask;
}
