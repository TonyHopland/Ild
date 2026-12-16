using ILD.Data.DTOs;

namespace ILD.Core.Services.Interfaces;

/// <summary>What a pasted issue URL came to: the address to store, or why it was refused, and whether that is because the provider did not answer.</summary>
public sealed record IssueUrlCheck(string? Url, string? Error, bool Unreachable = false);

/// <summary>The values of the <c>{{WorkItem.Issue*}}</c> placeholders for a stored issue link; <see cref="Number"/> and <see cref="Ref"/> are empty when the link can no longer be read.</summary>
public sealed record IssuePlaceholders(string Url, string Number, string Ref);

/// <summary>
/// Reads and comments on issues through the remote provider of a repository, with that provider's
/// credentials (ADR-0046). Every call names the repository whose provider is meant, so an issue is only
/// ever reached through the provider its work item's pull requests use. A failed or unreadable provider
/// response is an answer with a message for the agent, not an exception.
/// </summary>
public interface IIssueTracker
{
    /// <summary>
    /// Whether <paramref name="url"/> names an issue on the repository's provider (the same host and, on Azure DevOps,
    /// the same organisation), and the canonical address to store for it.
    /// </summary>
    Task<IssueUrlCheck> CheckUrlAsync(Guid? repositoryId, string url, CancellationToken ct = default);

    Task<RemoteIssueResult<RemoteIssue>> GetAsync(Guid? repositoryId, string issueUrl, CancellationToken ct = default);

    /// <param name="scope">Another repository (<c>owner/repo</c>) or Azure DevOps project of the same provider; null for the repository's own.</param>
    Task<RemoteIssueResult<RemoteIssuePage>> ListAsync(
        Guid repositoryId, string? scope, RemoteIssueQuery query, CancellationToken ct = default);

    /// <summary>
    /// The placeholder values for the issue stored on a work item, read from the stored address and the repository's
    /// configuration only; the provider is not called. Null when there is no link.
    /// </summary>
    Task<IssuePlaceholders?> DescribeAsync(Guid? repositoryId, string? issueUrl);

    Task<RemoteIssueCommentResult> CommentAsync(Guid? repositoryId, string issueUrl, string body, CancellationToken ct = default);
}
