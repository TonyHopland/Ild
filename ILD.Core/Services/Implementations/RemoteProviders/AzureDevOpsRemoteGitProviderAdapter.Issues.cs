using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Entities;

namespace ILD.Core.Services.Implementations.RemoteProviders;

/// <summary>
/// Issues on Azure DevOps are the User Story and Bug work items of a project. The tracker is addressed as
/// <c>{organisation}/{project}</c>: <see cref="RemoteIssueRef.ApiBase"/> is the organisation and
/// <see cref="RemoteIssueRef.Owner"/> the project.
/// </summary>
public sealed partial class AzureDevOpsRemoteGitProviderAdapter
{
    private const string WorkItemsPathSegment = "_workitems";

    /// <summary>The comments API is still a preview in 7.1.</summary>
    private const string CommentsApiVersion = "7.1-preview.4";

    private const int MaxCommentPages = 5;
    private const int CommentPageSize = 200;
    private const int MaxWiqlResults = 5000;
    private static readonly string[] ClosedStates = ["Closed", "Done", "Removed", "Completed"];
    private static readonly string[] IssueTypes = ["User Story", "Bug"];
    private static readonly string[] ListedFields =
    [
        "System.Title", "System.State", "System.Tags", "System.CreatedBy", "System.ChangedDate", "System.CommentCount",
    ];

    [GeneratedRegex("<(br|/p|/div|/li|/h[1-6]|/tr)\\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex LineBreakingTag();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex AnyTag();

    public override bool HasOrganizations => true;

    public override IssueHome IssueHomeOf(ResolvedRemoteRepository repository)
    {
        var apiBase = new Uri(repository.ApiBase);
        var segments = apiBase.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var organizationRoot = apiBase.GetLeftPart(UriPartial.Authority)
            + (segments.Length > 1 ? "/" + string.Join('/', segments[..^1]) : string.Empty);
        return new IssueHome(organizationRoot, repository.Owner, Uri.UnescapeDataString(segments[^1]));
    }

    public override IssueHome? TryParseIssueProject(RemoteProvider provider, string project)
    {
        var parts = project.Split('/', StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || parts.Any(p => p.Length == 0 || p is "." or ".." || p.Contains('\\'))
            || !Uri.TryCreate(provider.Url, UriKind.Absolute, out var providerUri))
            return null;

        var organization = parts[0];
        var configured = providerUri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var server = providerUri.GetLeftPart(UriPartial.Authority);
        if (LegacyOrganization(providerUri.Host) is { } legacy)
            return legacy.Equals(organization, StringComparison.OrdinalIgnoreCase) ? new IssueHome(server, legacy, parts[1]) : null;
        if (!OrganizationAllowed(providerUri, providerUri, organization))
            return null;
        // The shared host has nothing above the organisation, whatever else the provider's URL names.
        if (IsShared(providerUri))
            return new IssueHome($"{server}/{Uri.EscapeDataString(organization)}", organization, parts[1]);

        // A Server's address may be configured with or without the collection.
        var above = configured.Length > 0 && Uri.UnescapeDataString(configured[^1]).Equals(organization, StringComparison.OrdinalIgnoreCase)
            ? configured[..^1]
            : configured;
        var root = string.Join('/', above.Append(Uri.EscapeDataString(organization)).Prepend(server));
        return new IssueHome(root, organization, parts[1]);
    }

    public override bool Covers(RemoteProvider provider, Uri issueUri, IssueHome? home)
    {
        if (!base.Covers(provider, issueUri, home)) return false;
        var providerUri = new Uri(provider.Url);
        // On a Server a login is for a path: the repository's collection, or else what the provider's URL names.
        var server = !IsShared(issueUri) && LegacyOrganization(issueUri.Host) is null;
        var root = home is null ? providerUri : new Uri(home.ApiBase);
        if (server && !IsBelow(root, issueUri))
            return false;
        // Only a page below a project says which collection it is in on a Server.
        if (UrlOrganization(issueUri) is not { } named) return true;
        // The repository's collection is followed by the project and the page, or the address is in another one.
        if (server && home is not null && PageAt(issueUri) != Segments(root).Length + 1)
            return false;
        return OrganizationAllowed(providerUri, issueUri, named)
            && (home is null || home.Owner.Equals(named, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsShared(Uri uri) => uri.Host.Equals(SharedHost, StringComparison.OrdinalIgnoreCase);

    private static string[] Segments(Uri uri)
        => uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();

    private static bool IsBelow(Uri root, Uri issueUri)
    {
        var above = Segments(root);
        return Segments(issueUri).Take(above.Length).SequenceEqual(above, StringComparer.OrdinalIgnoreCase);
    }

    private static string? UrlOrganization(Uri uri)
    {
        if (LegacyOrganization(uri.Host) is { } legacy) return legacy;
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (IsShared(uri))
            return segments.Length > 0 ? Uri.UnescapeDataString(segments[0]) : null;
        var at = PageAt(uri);
        return at >= 2 ? Uri.UnescapeDataString(segments[at - 2]) : null;
    }

    /// <summary>Where the path turns from the project to a page below it, or -1.</summary>
    private static int PageAt(Uri uri)
        => Array.FindIndex(uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries), s
            => s.Equals(WorkItemsPathSegment, StringComparison.OrdinalIgnoreCase) || s.Equals(GitPathSegment, StringComparison.OrdinalIgnoreCase));

    public override RemoteIssueRef? TryParseIssueUrl(RemoteProvider provider, Uri issueUri, IssueHome? home)
    {
        if (!Covers(provider, issueUri, home))
            return null;

        var segments = issueUri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var at = Array.FindIndex(segments, s => s.Equals(WorkItemsPathSegment, StringComparison.OrdinalIgnoreCase));
        if (at < 0 || at + 2 >= segments.Length
            || !segments[at + 1].Equals("edit", StringComparison.OrdinalIgnoreCase)
            || segments[at + 2].Length == 0 || !segments[at + 2].All(char.IsAsciiDigit))
            return null;

        var scope = segments[..at];
        if (scope.Length < (LegacyOrganization(issueUri.Host) is null ? 2 : 1)
            // Exactly organisation and project, so the organisation checked is the one called.
            || (IsShared(issueUri) && scope.Length != 2)
            || Segments(issueUri).Any(s => s is "." or ".." || s.Contains('/') || s.Contains('\\')))
            return null;

        var organizationRoot = $"{issueUri.Scheme}://{issueUri.Authority}"
            + (scope.Length > 1 ? "/" + string.Join('/', scope[..^1]) : string.Empty);
        var project = Uri.UnescapeDataString(scope[^1]);
        var number = segments[at + 2];
        return new RemoteIssueRef(organizationRoot, project, string.Empty, number, WebUrl(organizationRoot, project, number));
    }

    public override RemoteIssueRef? TryResolveIssueScope(IssueHome home, string? scope)
    {
        var project = string.IsNullOrWhiteSpace(scope) ? home.Project : scope.Trim();
        if (project.Contains('/') || project.Contains('\\')) return null;
        return new RemoteIssueRef(home.ApiBase, project, string.Empty, string.Empty, string.Empty);
    }

    public override async Task<RemoteIssueResult<RemoteIssue>> GetIssueAsync(
        HttpClient http, RemoteProvider provider, RemoteIssueRef issue, CancellationToken ct)
    {
        ApplyHeaders(http, provider);
        var workItemApi = WorkItemApi(issue);
        using var resp = await http.GetAsync(Versioned(workItemApi), ct);
        if (!Answered(resp))
            return RemoteIssueResult<RemoteIssue>.Failure(ReadRefusal(resp.StatusCode));

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var fields = Obj(doc.RootElement, "fields");
        if (NotAnIssue(fields) is { } notAnIssue)
            return RemoteIssueResult<RemoteIssue>.Failure(notAnIssue);
        var comments = new List<RemoteIssueComment>();
        string? continuation = null;
        for (var page = 0; page < MaxCommentPages; page++)
        {
            var url = $"{workItemApi}/comments?$top={CommentPageSize}&api-version={CommentsApiVersion}"
                + (continuation is null ? string.Empty : $"&continuationToken={Uri.EscapeDataString(continuation)}");
            using var commentsResp = await http.GetAsync(url, ct);
            if (!Answered(commentsResp))
                return RemoteIssueResult<RemoteIssue>.Failure(ReadRefusal(commentsResp.StatusCode));
            using var commentsDoc = JsonDocument.Parse(await commentsResp.Content.ReadAsStringAsync(ct));
            if (commentsDoc.RootElement.TryGetProperty("comments", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in list.EnumerateArray())
                    comments.Add(new RemoteIssueComment(
                        c.TryGetProperty("id", out var id) ? id.GetRawText() : string.Empty,
                        ReadString(Obj(c, "createdBy"), "displayName"),
                        IssueDate(c, "createdDate"),
                        HtmlToText(ReadString(c, "text") ?? string.Empty),
                        null));
            }
            continuation = ReadString(commentsDoc.RootElement, "continuationToken") ?? ReadString(commentsDoc.RootElement, "nextPageToken");
            if (string.IsNullOrEmpty(continuation)) break;
        }

        return RemoteIssueResult<RemoteIssue>.Success(new RemoteIssue(
            issue.Number,
            ReadString(fields, "System.Title") ?? string.Empty,
            ReadString(fields, "System.Description") is { } description ? HtmlToText(description) : null,
            ReadString(fields, "System.State") ?? string.Empty,
            Tags(fields),
            ReadString(Obj(fields, "System.CreatedBy"), "displayName"),
            IssueDate(fields, "System.CreatedDate"),
            IssueDate(fields, "System.ChangedDate"),
            issue.WebUrl,
            comments));
    }

    public override async Task<RemoteIssueResult<RemoteIssuePage>> ListIssuesAsync(
        HttpClient http, RemoteProvider provider, RemoteIssueRef scope, RemoteIssueQuery query, CancellationToken ct)
    {
        ApplyHeaders(http, provider);
        var skip = (query.Page - 1) * query.PageSize;
        var top = Math.Min(skip + query.PageSize + 1, MaxWiqlResults);
        var project = Uri.EscapeDataString(scope.Owner);
        using var wiqlResp = await http.PostAsJsonAsync(
            Versioned($"{scope.ApiBase}/{project}/_apis/wit/wiql", $"$top={top}"), new { query = Wiql(scope, query) }, ct);
        if (!Answered(wiqlResp))
            return RemoteIssueResult<RemoteIssuePage>.Failure(ReadRefusal(wiqlResp.StatusCode));

        using var wiqlDoc = JsonDocument.Parse(await wiqlResp.Content.ReadAsStringAsync(ct));
        var ids = wiqlDoc.RootElement.TryGetProperty("workItems", out var found) && found.ValueKind == JsonValueKind.Array
            ? found.EnumerateArray().Select(w => ReadWorkItemId(w)).Where(id => id > 0).ToList()
            : [];
        var pageIds = ids.Skip(skip).Take(query.PageSize).ToList();
        var hasMore = ids.Count > skip + query.PageSize;
        if (pageIds.Count == 0) return RemoteIssueResult<RemoteIssuePage>.Success(new RemoteIssuePage([], false));

        using var batchResp = await http.PostAsJsonAsync(
            Versioned($"{scope.ApiBase}/{project}/_apis/wit/workitemsbatch"), new { ids = pageIds, fields = ListedFields }, ct);
        if (!Answered(batchResp))
            return RemoteIssueResult<RemoteIssuePage>.Failure(ReadRefusal(batchResp.StatusCode));

        using var batchDoc = JsonDocument.Parse(await batchResp.Content.ReadAsStringAsync(ct));
        var rows = batchDoc.RootElement.TryGetProperty(CollectionProperty, out var items) && items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray()
                .Where(item => ReadWorkItemId(item) > 0)
                .Select(item =>
                {
                    var id = ReadWorkItemId(item);
                    var fields = Obj(item, "fields");
                    return (Id: id, Row: new RemoteIssueSummary(
                        id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ReadString(fields, "System.Title") ?? string.Empty,
                        ReadString(fields, "System.State") ?? string.Empty,
                        Tags(fields),
                        ReadString(Obj(fields, "System.CreatedBy"), "displayName"),
                        IssueDate(fields, "System.ChangedDate"),
                        WebUrl(scope.ApiBase, scope.Owner, id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                        fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty("System.CommentCount", out var count) && count.ValueKind == JsonValueKind.Number
                            ? count.GetInt32()
                            : 0));
                })
                .OrderBy(r => pageIds.IndexOf(r.Id))
                .Select(r => r.Row)
                .ToList()
            : [];
        return RemoteIssueResult<RemoteIssuePage>.Success(new RemoteIssuePage(rows, hasMore));
    }

    public override async Task<RemoteIssueCommentResult> CreateIssueCommentAsync(
        HttpClient http, RemoteProvider provider, RemoteIssueRef issue, string body, CancellationToken ct)
    {
        ApplyHeaders(http, provider);
        using var resp = await http.PostAsJsonAsync(
            $"{WorkItemApi(issue)}/comments?api-version={CommentsApiVersion}", new { text = TextToHtml(body) }, ct);
        return Answered(resp)
            ? new RemoteIssueCommentResult(true, issue.WebUrl, null)
            : new RemoteIssueCommentResult(false, null, $"The comment was refused (HTTP {(int)resp.StatusCode}).");
    }

    public override async Task<string?> CheckIssueAsync(
        HttpClient http, RemoteProvider provider, RemoteIssueRef issue, CancellationToken ct)
    {
        ApplyHeaders(http, provider);
        using var resp = await http.GetAsync(Versioned(WorkItemApi(issue), "fields=System.WorkItemType"), ct);
        ThrowIfUnavailable(resp);
        if (!Answered(resp))
            return ReadRefusal(resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return NotAnIssue(Obj(doc.RootElement, "fields"));
    }

    /// <summary>A rejected token is answered 203 with the sign-in page, which is not an answer.</summary>
    private bool Answered(HttpResponseMessage resp) => resp.IsSuccessStatusCode && !RejectsCredentials(resp.StatusCode);

    private static string? NotAnIssue(JsonElement fields)
        => ReadString(fields, "System.WorkItemType") is { } type && IssueTypes.Contains(type, StringComparer.OrdinalIgnoreCase)
            ? null
            : "That work item is not a User Story or a Bug.";

    private static int ReadWorkItemId(JsonElement element)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out var value)
            ? value
            : 0;

    private static JsonElement Obj(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var child) ? child : default;

    private static string WorkItemApi(RemoteIssueRef issue)
        => $"{issue.ApiBase}/{Uri.EscapeDataString(issue.Owner)}/_apis/wit/workItems/{issue.Number}";

    private static string WebUrl(string organizationRoot, string project, string number)
        => $"{organizationRoot}/{Uri.EscapeDataString(project)}/{WorkItemsPathSegment}/edit/{number}";

    private static IReadOnlyList<string> Tags(JsonElement fields)
        => (ReadString(fields, "System.Tags") ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Wiql(RemoteIssueRef scope, RemoteIssueQuery query)
    {
        static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
        var clauses = new List<string>
        {
            $"[System.TeamProject] = {Quote(scope.Owner)}",
            $"[System.WorkItemType] IN ({string.Join(", ", IssueTypes.Select(Quote))})",
        };
        var closed = string.Join(", ", ClosedStates.Select(Quote));
        if (query.State.Equals("open", StringComparison.OrdinalIgnoreCase)) clauses.Add($"[System.State] NOT IN ({closed})");
        else if (query.State.Equals("closed", StringComparison.OrdinalIgnoreCase)) clauses.Add($"[System.State] IN ({closed})");
        clauses.AddRange(query.Labels.Select(l => $"[System.Tags] CONTAINS {Quote(l)}"));
        if (!string.IsNullOrWhiteSpace(query.Text))
            clauses.Add($"([System.Title] CONTAINS {Quote(query.Text.Trim())} OR [System.Description] CONTAINS {Quote(query.Text.Trim())})");
        return $"SELECT [System.Id] FROM WorkItems WHERE {string.Join(" AND ", clauses)} ORDER BY [System.ChangedDate] DESC";
    }

    private static string HtmlToText(string html)
        => WebUtility.HtmlDecode(AnyTag().Replace(LineBreakingTag().Replace(html, "\n"), string.Empty)).Trim();

    private static string TextToHtml(string text)
        => WebUtility.HtmlEncode(text).Replace("\r\n", "\n").Replace("\n", "<br>");
}
