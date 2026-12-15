using ILD.Data.DTOs;

namespace ILD.Core.Services.Interfaces;

/// <summary>What a pasted issue URL came to: the address to store, or why it was refused, and whether that is because the provider did not answer.</summary>
public sealed record IssueUrlCheck(string? Url, string? Error, bool Unreachable = false);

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

    Task<RemoteIssueCommentResult> CommentAsync(Guid? repositoryId, string issueUrl, string body, CancellationToken ct = default);
}
