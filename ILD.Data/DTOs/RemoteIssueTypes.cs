namespace ILD.Data.DTOs;

/// <summary>
/// A project on a provider that issues are listed in: <paramref name="Owner"/>/<paramref name="Project"/> is owner/repo on GitHub and
/// Forgejo, and the organisation and project on Azure DevOps, where <paramref name="ApiBase"/> is the organisation's address.
/// </summary>
public sealed record IssueHome(string ApiBase, string Owner, string Project);

/// <summary>
/// Where an issue lives on a provider, with the API root to reach it. <paramref name="Owner"/> and <paramref name="Repo"/> name the
/// repository on GitHub and Forgejo; on Azure DevOps <paramref name="Owner"/> is the project, <paramref name="Repo"/> is empty and
/// <paramref name="ApiBase"/> is the organisation. An empty <paramref name="Number"/> names the tracker itself, for listing.
/// </summary>
public sealed record RemoteIssueRef(string ApiBase, string Owner, string Repo, string Number, string WebUrl);

public sealed record RemoteIssueComment(string Id, string? Author, DateTime? CreatedAt, string Body, string? Url);

public sealed record RemoteIssue(
    string Number,
    string Title,
    string? Description,
    string State,
    IReadOnlyList<string> Labels,
    string? Author,
    DateTime? CreatedAt,
    DateTime? UpdatedAt,
    string Url,
    IReadOnlyList<RemoteIssueComment> Comments);

public sealed record RemoteIssueSummary(
    string Number,
    string Title,
    string State,
    IReadOnlyList<string> Labels,
    string? Author,
    DateTime? UpdatedAt,
    string Url,
    int CommentCount);

public sealed record RemoteIssueQuery(string State, IReadOnlyList<string> Labels, string? Text, int Page, int PageSize);

public sealed record RemoteIssuePage(IReadOnlyList<RemoteIssueSummary> Issues, bool HasMore);

/// <summary>What reading an issue came to; a refusal carries the message an agent can act on.</summary>
public sealed record RemoteIssueResult<T>(T? Value, string? Error) where T : class
{
    public bool Ok => Value is not null;
    public static RemoteIssueResult<T> Success(T value) => new(value, null);
    public static RemoteIssueResult<T> Failure(string error) => new(null, error);
}

/// <param name="Url">The posted comment's web address, when the provider named it.</param>
public sealed record RemoteIssueCommentResult(bool Ok, string? Url, string? Message);
