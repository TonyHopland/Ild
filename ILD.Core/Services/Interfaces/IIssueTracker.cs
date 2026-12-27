using ILD.Data.DTOs;

namespace ILD.Core.Services.Interfaces;

/// <summary>
/// What a pasted issue URL came to: the address to store, or why it was refused, and whether that is because the provider did not
/// answer. Not <see cref="Covered"/> is an address no provider covers, stored as it was given and never called.
/// </summary>
public sealed record IssueUrlCheck(string? Url, string? Error, bool Unreachable = false, bool Covered = true);

/// <summary>The values of the <c>{{WorkItem.Issue*}}</c> placeholders for a stored issue link; <see cref="Number"/> is empty when no provider can read the link.</summary>
public sealed record IssuePlaceholders(string Url, string Number, string Ref);

/// <summary>Which providers an address may be reached through.</summary>
public enum IssueReach
{
    /// <summary>The repository's issue provider and code provider: an address an agent passes.</summary>
    Repository,

    /// <summary>Any configured provider: an address a person gives, or the one a work item is linked to.</summary>
    Any,
}

/// <summary>
/// Reads and comments on issues with the credentials of the provider that covers them (ADR-0046), so a login only ever
/// goes to its own provider's server. A failed or unreadable provider response is an answer with a message for the
/// agent, not an exception.
/// </summary>
public interface IIssueTracker
{
    /// <summary>
    /// Whether <paramref name="url"/> may be linked, and the canonical address to store for it. An address a provider covers must name
    /// an issue there. Under <see cref="IssueReach.Any"/> one no provider covers is accepted as it is.
    /// </summary>
    Task<IssueUrlCheck> CheckUrlAsync(Guid? repositoryId, string url, IssueReach reach, CancellationToken ct = default);

    /// <param name="runRepositoryId">The calling run's repository, whose providers and organisations the issue must then be on too.</param>
    Task<RemoteIssueResult<RemoteIssue>> GetAsync(
        Guid? repositoryId, string issueUrl, IssueReach reach, Guid? runRepositoryId = null, CancellationToken ct = default);

    /// <summary>The issues of the project the repository keeps them in.</summary>
    /// <param name="scope">Another repository (<c>owner/repo</c>) or Azure DevOps project of the same provider; null for the repository's own.</param>
    /// <param name="runRepositoryId">As on <see cref="GetAsync"/>.</param>
    Task<RemoteIssueResult<RemoteIssuePage>> ListAsync(
        Guid repositoryId, string? scope, RemoteIssueQuery query, Guid? runRepositoryId = null, CancellationToken ct = default);

    /// <summary>
    /// The placeholder values for the issue stored on a work item, read from the stored address and the providers'
    /// configuration only; no provider is called. Null when there is no link.
    /// </summary>
    Task<IssuePlaceholders?> DescribeAsync(Guid? repositoryId, string? issueUrl);

    /// <summary>Why the linked issue cannot be reached through any provider, or null when one covers it. No provider is called.</summary>
    Task<string?> UnreachableReasonAsync(Guid? repositoryId, string issueUrl);

    /// <summary>Comments on the issue a work item is linked to, through any configured provider.</summary>
    Task<RemoteIssueCommentResult> CommentAsync(Guid? repositoryId, string issueUrl, string body, CancellationToken ct = default);

    /// <summary>Why <paramref name="project"/> cannot be where a repository's issues are on the provider, or null when it can.</summary>
    Task<string?> CheckProjectAsync(Guid providerId, string project);
}
