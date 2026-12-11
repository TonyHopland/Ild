namespace ILD.Data.DTOs;

/// <summary>An issue a provider's tracker holds, found by the URL a person pastes or a number a list gives.</summary>
/// <param name="Scope">What the provider files the issue under: the repository (<c>owner/repo</c>) on GitHub and Forgejo, the project on Azure DevOps.</param>
public sealed record RemoteIssueRef(string Scope, string Number, string WebUrl, string ApiBase, string? Repository = null);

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
