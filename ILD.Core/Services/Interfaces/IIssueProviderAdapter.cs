using System.Net.Http;
using ILD.Data.DTOs;
using ILD.Data.Entities;

namespace ILD.Core.Services.Interfaces;

/// <summary>The issues of one type of provider, apart from anything to do with its git repositories.</summary>
public interface IIssueProviderAdapter
{
    string ProviderType { get; }

    /// <summary>Whether a project belongs to an organisation that the provider's login is scoped to.</summary>
    bool HasOrganizations { get; }

    /// <summary>
    /// Whether <paramref name="issueUri"/> is on the server of <paramref name="provider"/>, so its login may go there. On Azure DevOps
    /// the address must also be in the organisation the provider's URL names, if any. <paramref name="home"/> is the project a repository
    /// names on this provider: its organisation is then the only one, and on a Server the address must be in that project's collection,
    /// whatever collection the provider's URL names, so that whatever the repository lists can be read and nothing outside it.
    /// </summary>
    bool Covers(RemoteProvider provider, Uri issueUri, IssueHome? home);

    /// <summary>The issue a URL names on a provider that covers it. Null for any other URL, including a pull request or a page that is not an issue.</summary>
    RemoteIssueRef? TryParseIssueUrl(RemoteProvider provider, Uri issueUri, IssueHome? home);

    /// <summary>The project a person named: <c>owner/repo</c>, or the organisation and project on Azure DevOps. Null when it is neither on this provider.</summary>
    IssueHome? TryParseIssueProject(RemoteProvider provider, string project);

    /// <summary>
    /// Null when the issue exists, is readable and is an issue (not a pull request, and on Azure DevOps a User Story or
    /// Bug); otherwise why not. Throws <see cref="HttpRequestException"/> when the provider is unavailable (a server error, a
    /// rate limit or no answer), which is not an answer about the issue.
    /// </summary>
    Task<string?> CheckIssueAsync(HttpClient http, RemoteProvider provider, RemoteIssueRef issue, CancellationToken ct);

    /// <summary>
    /// The tracker to list: <paramref name="home"/> when <paramref name="scope"/> is null, otherwise another
    /// repository (<c>owner/repo</c>) or, on Azure DevOps, another project of the same organisation. Null when
    /// <paramref name="scope"/> is not a name this provider's trackers have.
    /// </summary>
    RemoteIssueRef? TryResolveIssueScope(IssueHome home, string? scope);

    /// <summary>Read one issue with its comments, using the provider credentials.</summary>
    Task<RemoteIssueResult<RemoteIssue>> GetIssueAsync(HttpClient http, RemoteProvider provider, RemoteIssueRef issue, CancellationToken ct);

    Task<RemoteIssueResult<RemoteIssuePage>> ListIssuesAsync(
        HttpClient http, RemoteProvider provider, RemoteIssueRef scope, RemoteIssueQuery query, CancellationToken ct);

    /// <summary>Post a comment on an issue, using the provider credentials.</summary>
    Task<RemoteIssueCommentResult> CreateIssueCommentAsync(
        HttpClient http, RemoteProvider provider, RemoteIssueRef issue, string body, CancellationToken ct);
}
