using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Entities;

namespace ILD.Core.Services.Implementations.RemoteProviders;

/// <summary>Issue access for the Gitea-shaped REST surface GitHub and Forgejo share.</summary>
public abstract partial class RemoteGitProviderAdapterBase
{
    private const string IssuesPathSegment = "issues";

    [GeneratedRegex(@"^(?!\.+/)[A-Za-z0-9_.-]+/(?!\.+$)[A-Za-z0-9_.-]+$")]
    private static partial Regex RepositoryScope();

    public virtual bool HasOrganizations => false;

    public virtual IssueHome IssueHomeOf(ResolvedRemoteRepository repository)
        => new(repository.ApiBase, repository.Owner, repository.Repo);

    public virtual IssueHome? TryParseIssueProject(RemoteProvider provider, string project)
    {
        if (!Uri.TryCreate(provider.Url, UriKind.Absolute, out var providerUri) || !RepositoryScope().IsMatch(project.Trim()))
            return null;
        var parts = project.Trim().Split('/');
        return new IssueHome(BuildApiBase(providerUri), parts[0], parts[1]);
    }

    public virtual bool Covers(RemoteProvider provider, Uri issueUri, IssueHome? home)
        => string.Equals(provider.Type, ProviderType, StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(provider.Url, UriKind.Absolute, out var providerUri)
            && HostMatches(providerUri, issueUri);

    public virtual RemoteIssueRef? TryParseIssueUrl(RemoteProvider provider, Uri issueUri, IssueHome? home)
    {
        if (!Covers(provider, issueUri, home))
            return null;

        var segments = issueUri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 4
            || !segments[2].Equals(IssuesPathSegment, StringComparison.OrdinalIgnoreCase)
            || segments[3].Length == 0 || !segments[3].All(char.IsAsciiDigit))
            return null;

        return new RemoteIssueRef(
            BuildApiBase(new Uri(provider.Url)), segments[0], segments[1], segments[3],
            $"{issueUri.GetLeftPart(UriPartial.Authority)}/{segments[0]}/{segments[1]}/{IssuesPathSegment}/{segments[3]}");
    }

    public virtual RemoteIssueRef? TryResolveIssueScope(IssueHome home, string? scope)
    {
        if (string.IsNullOrWhiteSpace(scope))
            return new RemoteIssueRef(home.ApiBase, home.Owner, home.Project, string.Empty, string.Empty);
        var trimmed = scope.Trim();
        if (!RepositoryScope().IsMatch(trimmed)) return null;
        var parts = trimmed.Split('/');
        return new RemoteIssueRef(home.ApiBase, parts[0], parts[1], string.Empty, string.Empty);
    }

    public virtual async Task<RemoteIssueResult<RemoteIssue>> GetIssueAsync(
        HttpClient http, RemoteProvider provider, RemoteIssueRef issue, CancellationToken ct)
    {
        ApplyHeaders(http, provider);
        var issueApi = IssueApi(issue);
        using var resp = await http.GetAsync(issueApi, ct);
        if (!resp.IsSuccessStatusCode)
            return RemoteIssueResult<RemoteIssue>.Failure(ReadRefusal(resp.StatusCode));

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        if (root.TryGetProperty("pull_request", out var pull) && pull.ValueKind == JsonValueKind.Object)
            return RemoteIssueResult<RemoteIssue>.Failure(PullRequestRefusal);

        var commentItems = await ReadAllPagesAsync(http, $"{issueApi}/comments");
        if (commentItems is null)
            return RemoteIssueResult<RemoteIssue>.Failure("The issue's comments could not be read in full.");
        var comments = commentItems
            .Select(c => new RemoteIssueComment(
                IssueId(c), IssueLogin(c, "user"), IssueDate(c, "created_at"), ReadString(c, "body") ?? string.Empty, ReadString(c, "html_url")))
            .ToList();

        return RemoteIssueResult<RemoteIssue>.Success(new RemoteIssue(
            issue.Number,
            ReadString(root, "title") ?? string.Empty,
            ReadString(root, "body"),
            ReadString(root, "state") ?? "open",
            IssueLabels(root),
            IssueLogin(root, "user"),
            IssueDate(root, "created_at"),
            IssueDate(root, "updated_at"),
            ReadString(root, "html_url") ?? issue.WebUrl,
            comments));
    }

    public virtual async Task<RemoteIssueResult<RemoteIssuePage>> ListIssuesAsync(
        HttpClient http, RemoteProvider provider, RemoteIssueRef scope, RemoteIssueQuery query, CancellationToken ct)
    {
        ApplyHeaders(http, provider);
        using var resp = await http.GetAsync(
            $"{scope.ApiBase}/repos/{scope.Owner}/{scope.Repo}/{IssuesPathSegment}?{IssueListQuery(query)}", ct);
        if (!resp.IsSuccessStatusCode)
            return RemoteIssueResult<RemoteIssuePage>.Failure(ReadRefusal(resp.StatusCode));

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return RemoteIssueResult<RemoteIssuePage>.Success(ReadIssuePage(doc.RootElement, query, NextPageOffered(resp)));
    }

    public virtual async Task<RemoteIssueCommentResult> CreateIssueCommentAsync(
        HttpClient http, RemoteProvider provider, RemoteIssueRef issue, string body, CancellationToken ct)
    {
        ApplyHeaders(http, provider);
        using var resp = await http.PostAsJsonAsync($"{IssueApi(issue)}/comments", new { body }, ct);
        if (!resp.IsSuccessStatusCode)
            return new RemoteIssueCommentResult(false, null, $"The comment was refused (HTTP {(int)resp.StatusCode}).");
        try
        {
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            return new RemoteIssueCommentResult(true, ReadString(doc.RootElement, "html_url"), null);
        }
        catch (JsonException)
        {
            return new RemoteIssueCommentResult(true, null, null);
        }
    }

    public virtual async Task<string?> CheckIssueAsync(
        HttpClient http, RemoteProvider provider, RemoteIssueRef issue, CancellationToken ct)
    {
        ApplyHeaders(http, provider);
        using var resp = await http.GetAsync(IssueApi(issue), ct);
        ThrowIfUnavailable(resp);
        if (!resp.IsSuccessStatusCode)
            return ReadRefusal(resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return doc.RootElement.TryGetProperty("pull_request", out var pull) && pull.ValueKind == JsonValueKind.Object
            ? PullRequestRefusal
            : null;
    }

    protected const string PullRequestRefusal = "That is a pull request, not an issue.";

    /// <summary>Whether the forge says another page follows, by its <c>Link</c> header when it sends one.</summary>
    protected static bool? NextPageOffered(HttpResponseMessage resp)
        => resp.Headers.TryGetValues("Link", out var values) ? HasNextPage(string.Join(",", values)) : null;

    /// <summary>The query string that lists a tracker's issues in <paramref name="query"/>'s page.</summary>
    protected virtual string IssueListQuery(RemoteIssueQuery query)
    {
        var parts = new List<string>
        {
            $"state={query.State}",
            $"per_page={query.PageSize}",
            $"page={query.Page}",
        };
        if (query.Labels.Count > 0)
            parts.Add($"labels={Uri.EscapeDataString(string.Join(',', query.Labels))}");
        return string.Join('&', parts);
    }

    /// <summary>
    /// Rows from an array of issues. A pull request the forge lists beside the issues is not one, so it is left out.
    /// </summary>
    protected static RemoteIssuePage ReadIssuePage(JsonElement issues, RemoteIssueQuery query, bool? nextPageOffered = null)
    {
        var rows = new List<RemoteIssueSummary>();
        var count = 0;
        if (issues.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in issues.EnumerateArray())
            {
                count++;
                if (item.TryGetProperty("pull_request", out var pull) && pull.ValueKind == JsonValueKind.Object) continue;
                rows.Add(new RemoteIssueSummary(
                    item.TryGetProperty("number", out var n) && n.ValueKind == JsonValueKind.Number ? n.GetRawText() : string.Empty,
                    ReadString(item, "title") ?? string.Empty,
                    ReadString(item, "state") ?? "open",
                    IssueLabels(item),
                    IssueLogin(item, "user"),
                    IssueDate(item, "updated_at"),
                    ReadString(item, "html_url") ?? string.Empty,
                    item.TryGetProperty("comments", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 0));
            }
        }
        return new RemoteIssuePage(rows, nextPageOffered ?? count >= query.PageSize);
    }

    protected static string IssueApi(RemoteIssueRef issue)
        => $"{issue.ApiBase}/repos/{issue.Owner}/{issue.Repo}/{IssuesPathSegment}/{issue.Number}";

    /// <summary>A server error or a rate limit is the provider being unavailable, not an answer about the issue.</summary>
    protected static void ThrowIfUnavailable(HttpResponseMessage resp)
    {
        if ((int)resp.StatusCode >= 500 || resp.StatusCode == HttpStatusCode.TooManyRequests)
            throw new HttpRequestException($"The provider is unavailable (HTTP {(int)resp.StatusCode}).", null, resp.StatusCode);
    }

    protected static string ReadRefusal(HttpStatusCode status)
        => status == HttpStatusCode.NotFound
            ? "The issue was not found, or the provider's credentials cannot read it."
            : $"The provider refused to read the issue (HTTP {(int)status}).";

    private static string IssueId(JsonElement element)
        => element.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number ? id.GetRawText() : string.Empty;

    private static string? IssueLogin(JsonElement element, string property)
        => element.TryGetProperty(property, out var user) && user.ValueKind == JsonValueKind.Object ? ReadString(user, "login") : null;

    private static IReadOnlyList<string> IssueLabels(JsonElement element)
        => element.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Array
            ? labels.EnumerateArray().Select(l => ReadString(l, "name")).OfType<string>().ToList()
            : [];

    protected static DateTime? IssueDate(JsonElement element, string property)
        => ReadString(element, property) is { } text
            && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed)
                ? parsed
                : null;
}
