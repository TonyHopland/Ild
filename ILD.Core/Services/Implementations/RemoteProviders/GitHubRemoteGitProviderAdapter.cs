using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Entities;

namespace ILD.Core.Services.Implementations.RemoteProviders;

public sealed class GitHubRemoteGitProviderAdapter : RemoteGitProviderAdapterBase
{
    private const string GitHubApiAcceptHeader = "application/vnd.github+json";

    public override string ProviderType => "GitHub";
    public override int? MaxPullRequestDescriptionLength => 65536;
    public override string WebhookRouteSegment => "github";
    protected override string SignatureHeaderName => "X-Hub-Signature-256";

    protected override bool HostMatches(Uri providerUri, Uri repoUri)
        => NormalizeGitHubHost(providerUri.Host).Equals(NormalizeGitHubHost(repoUri.Host), StringComparison.OrdinalIgnoreCase);

    public override async Task<bool> MergePullRequestAsync(HttpClient http, ResolvedRemoteRepository repo, string prNumber, string? expectedHeadSha = null)
    {
        ApplyHeaders(http, repo.Provider);
        // `sha` makes GitHub refuse the merge, with 409, if the head is any other commit.
        object body = expectedHeadSha is null ? new { } : new { sha = expectedHeadSha };
        using var resp = await http.PutAsJsonAsync($"{repo.ApiBase}/repos/{repo.Owner}/{repo.Repo}/pulls/{prNumber}/merge", body);
        if (resp.IsSuccessStatusCode)
            return true;
        if (expectedHeadSha is not null && resp.StatusCode == System.Net.HttpStatusCode.Conflict)
            throw new RemoteHeadMovedException(expectedHeadSha, null);
        // A repository rule that requires the merge queue refuses a direct merge with 405 and says so.
        if (resp.StatusCode == System.Net.HttpStatusCode.MethodNotAllowed
            && await resp.Content.ReadAsStringAsync() is var refusal
            && refusal.Contains("merge queue", StringComparison.OrdinalIgnoreCase))
            throw new RemoteMergeQueueRequiredException(refusal);
        await ThrowIfHeadMovedAsync(http, repo, prNumber, expectedHeadSha);
        return await RefusedMergeAsync(resp);
    }

    public override async Task<bool> DisablePullRequestAutoMergeAsync(HttpClient http, ResolvedRemoteRepository repo, string prNumber)
    {
        ApplyHeaders(http, repo.Provider);

        var pr = await GetObjectAsync(http, $"{repo.ApiBase}/repos/{repo.Owner}/{repo.Repo}/pulls/{prNumber}");
        if (pr is not { } read)
            return false;
        if (AutoMergeOff(read))
            return true;
        if (!read.TryGetProperty("node_id", out var nodeId) || nodeId.ValueKind != JsonValueKind.String)
            return false;

        const string mutation = "mutation($pr: ID!) { disablePullRequestAutoMerge(input: { pullRequestId: $pr }) { clientMutationId } }";
        using var resp = await http.PostAsJsonAsync(
            GraphQlEndpoint(repo.ApiBase),
            new { query = mutation, variables = new { pr = nodeId.GetString() } });
        if (!resp.IsSuccessStatusCode)
            return false;

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        if (!doc.RootElement.TryGetProperty("errors", out var errors)
            || errors.ValueKind != JsonValueKind.Array
            || errors.GetArrayLength() == 0)
            return true;
        // Turned off in the meantime, by a person or the provider.
        return await GetObjectAsync(http, $"{repo.ApiBase}/repos/{repo.Owner}/{repo.Repo}/pulls/{prNumber}") is { } again
            && AutoMergeOff(again);
    }

    private static bool AutoMergeOff(JsonElement pr)
        => pr.TryGetProperty("auto_merge", out var autoMerge) && autoMerge.ValueKind == JsonValueKind.Null;

    private const string GitHubDotComApi = "https://api.github.com";
    private const string UploadsBase = "https://uploads.github.com";
    private const string ArtifactsApiVersion = "2026-03-10";

    /// <summary>
    /// GitHub's pull request artifacts (public preview): the images go to GitHub's own attachment store and the report is
    /// PUT as an artifact on the pull request's head commit. Reviewers who have not turned the preview on cannot see the
    /// Artifacts tab, so the report is always posted as a comment as well. Neither failing fails the publish: a refused
    /// artifact (preview off, token without the permission) leaves the comment, and an image that cannot be uploaded leaves
    /// the text, each with a warning saying why. GitHub Enterprise Server has neither the endpoints nor the store, so it
    /// gets the comment alone.
    /// </summary>
    public override async Task<RemotePrWriteResult> PublishPullRequestArtifactAsync(
        HttpClient http, ResolvedRemoteRepository repo, string prNumber, string? headSha, string name, string markdown,
        IReadOnlyList<PrArtifactImage> images)
    {
        ApplyHeaders(http, repo.Provider);
        // The repository's id is the same for every image, so it is read once.
        var repositoryId = new Lazy<Task<string>>(() => ReadRepositoryIdAsync(http, repo));
        var hosted = await HostImagesAsync(http, repo, prNumber, markdown, images,
            image => UploadImageAsync(http, repo, repositoryId, image));
        var warnings = hosted.Warnings.ToList();
        var artifactLanded = false;

        if (!string.Equals(repo.ApiBase, GitHubDotComApi, StringComparison.OrdinalIgnoreCase))
            warnings.Add("GitHub Enterprise Server has no pull request artifacts.");
        else
        {
            try
            {
                if (await PutArtifactAsync(http, repo, prNumber, headSha, name, hosted.Markdown) is { } refusal)
                    warnings.Add(refusal);
                else
                    artifactLanded = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                warnings.Add($"The pull request artifact could not be published: {ex.Message}");
            }
        }

        var posted = await PostReportCommentAsync(http, repo, prNumber, hosted.Markdown, warnings);
        // The artifact reached the pull request, so the publish did not fail even though the comment was refused (its message is the warning).
        return artifactLanded ? posted with { Ok = true } : posted;
    }

    /// <summary>Publishes the artifact. Null on success, otherwise what to tell the human.</summary>
    private async Task<string?> PutArtifactAsync(
        HttpClient http, ResolvedRemoteRepository repo, string prNumber, string? headSha, string name, string markdown)
    {
        var pull = $"{repo.ApiBase}/repos/{repo.Owner}/{repo.Repo}/pulls/{prNumber}";
        if (string.IsNullOrEmpty(headSha) && await GetObjectAsync(http, pull) is { } pr
            && pr.TryGetProperty("head", out var head) && head.TryGetProperty("sha", out var sha) && sha.ValueKind == JsonValueKind.String)
            headSha = sha.GetString();
        if (string.IsNullOrEmpty(headSha))
            return "The pull request artifact was not published: the pull request's head commit is not known.";

        using var resp = await SendRespectingRetryAfterAsync(http, () =>
        {
            var request = new HttpRequestMessage(HttpMethod.Put, $"{pull}/artifacts/{Uri.EscapeDataString(name)}")
            {
                Content = JsonContent.Create(new { body = markdown, commit_oid = headSha }),
            };
            request.Headers.Add("X-GitHub-Api-Version", ArtifactsApiVersion);
            return request;
        });
        if (resp.IsSuccessStatusCode)
            return null;
        if (resp.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
        {
            var detail = (await resp.Content.ReadAsStringAsync()).Trim();
            if (detail.Length > 300)
                detail = detail[..300] + "…";
            return $"GitHub did not accept the pull request artifact (HTTP 422): {detail}";
        }

        return resp.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound
            ? $"GitHub refused the pull request artifact (HTTP {(int)resp.StatusCode}): turn on Pull Request Artifacts under Feature preview for the account behind ILD's token, and give the token write access to pull requests."
            : $"GitHub refused the pull request artifact (HTTP {(int)resp.StatusCode}).";
    }

    private static async Task<string> ReadRepositoryIdAsync(HttpClient http, ResolvedRemoteRepository repo)
    {
        var info = await GetObjectAsync(http, $"{repo.ApiBase}/repos/{repo.Owner}/{repo.Repo}")
            ?? throw new InvalidOperationException("the repository could not be read");
        if (!info.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number)
            throw new InvalidOperationException("the repository has no id");
        return id.GetRawText();
    }

    private async Task<string> UploadImageAsync(
        HttpClient http, ResolvedRemoteRepository repo, Lazy<Task<string>> repositoryId, PrArtifactImage image)
    {
        if (!string.Equals(repo.ApiBase, GitHubDotComApi, StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("GitHub Enterprise Server cannot host images this way.");

        var url = $"{UploadsBase}/user-attachments/assets?name={Uri.EscapeDataString(image.FileName)}"
            + $"&content_type={Uri.EscapeDataString(image.ContentType)}&repository_id={await repositoryId.Value}";
        using var resp = await SendRespectingRetryAfterAsync(http, () =>
        {
            var content = new ByteArrayContent(image.Content);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            return new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        });
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"GitHub refused the upload (HTTP {(int)resp.StatusCode})");

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("url", out var hosted)
            && hosted.ValueKind == JsonValueKind.String && hosted.GetString() is { Length: > 0 } hostedUrl)
            return hostedUrl;
        throw new InvalidOperationException("GitHub's answer has no url");
    }

    public override async Task RegisterWebhookAsync(HttpClient http, ResolvedRemoteRepository repo, string callbackUrl)
    {
        ApplyHeaders(http, repo.Provider);
        await http.PostAsJsonAsync(
            $"{repo.ApiBase}/repos/{repo.Owner}/{repo.Repo}/hooks",
            new
            {
                name = "web",
                active = true,
                events = new[] { "pull_request", "pull_request_review", "issue_comment" },
                config = new
                {
                    url = callbackUrl,
                    content_type = "json",
                    secret = repo.Provider.WebhookSecret,
                },
            });
    }

    public override async Task<bool> DeleteBranchAsync(HttpClient http, ResolvedRemoteRepository repo, string branchName)
    {
        ApplyHeaders(http, repo.Provider);
        var branchRef = Uri.EscapeDataString(branchName);
        using var resp = await http.DeleteAsync($"{repo.ApiBase}/repos/{repo.Owner}/{repo.Repo}/git/refs/heads/{branchRef}");
        return resp.IsSuccessStatusCode;
    }

    /// <summary>
    /// The plain-text log of one Actions job, fetched with the provider's token
    /// — the credential the agent asking for it does not hold. GitHub answers
    /// the logs endpoint with a redirect to a short-lived signed blob URL, which
    /// the handler follows; a job whose logs have expired or which never ran
    /// under Actions (a third-party check run) is reported as unavailable rather
    /// than as a failure, since there is nothing the caller can do differently.
    /// </summary>
    public override Task<RemoteCiLog> GetCheckLogAsync(
        HttpClient http, ResolvedRemoteRepository repo, string checkId, int tailLines, int offset)
        => OpenLogAsync(http, repo, checkId, RemoteCiLog.Unavailable, stream => WindowAsync(stream, tailLines, offset));

    public override Task<RemoteCiLogSearch> SearchCheckLogAsync(
        HttpClient http, ResolvedRemoteRepository repo, string checkId, System.Text.RegularExpressions.Regex pattern, int context)
        => OpenLogAsync(http, repo, checkId, RemoteCiLogSearch.Unavailable, stream => SearchAsync(stream, pattern, context));

    public override Task<RemoteCiLog> GetCheckLogAroundAsync(
        HttpClient http, ResolvedRemoteRepository repo, string checkId, int line, int lines)
        => OpenLogAsync(http, repo, checkId, RemoteCiLog.Unavailable, stream => WindowAroundAsync(stream, line, lines));

    private async Task<T> OpenLogAsync<T>(
        HttpClient http, ResolvedRemoteRepository repo, string checkId, Func<string, T> unavailable, Func<Stream, Task<T>> read)
    {
        ApplyHeaders(http, repo.Provider);

        var jobId = Uri.EscapeDataString(checkId);
        // Headers-first: the body is a job log, read as a stream line by line
        // rather than buffered whole.
        using var resp = await http.GetAsync(
            $"{repo.ApiBase}/repos/{repo.Owner}/{repo.Repo}/actions/jobs/{jobId}/logs",
            HttpCompletionOption.ResponseHeadersRead);

        if (!resp.IsSuccessStatusCode)
            return unavailable(resp.StatusCode == System.Net.HttpStatusCode.NotFound
                ? "No log for this check — GitHub keeps job logs for a limited time, and checks published by apps other than Actions have none to fetch."
                : $"Could not read the log for this check (HTTP {(int)resp.StatusCode}).");

        await using var stream = await resp.Content.ReadAsStreamAsync();
        return await read(stream);
    }

    public override bool SupportsThreadResolution => true;

    /// <summary>The review ledger is GitHub's REST shape, so this is where it is opted into.</summary>
    public override Task<RemotePrReviewLedger> GetPullRequestReviewLedgerAsync(
        HttpClient http, ResolvedRemoteRepository repo, string prNumber)
        => ReadRestReviewLedgerAsync(http, repo, prNumber);

    public override Task<RemotePrWriteResult> ReplyToReviewThreadAsync(
        HttpClient http, ResolvedRemoteRepository repo, string prNumber, string commentId, string body)
        => PostRestThreadReplyAsync(http, repo, prNumber, commentId, body);

    private const string ReviewThreadsQuery =
        "query($owner: String!, $repo: String!, $number: Int!, $cursor: String) { "
        + "repository(owner: $owner, name: $repo) { pullRequest(number: $number) { "
        + "reviewThreads(first: 100, after: $cursor) { pageInfo { hasNextPage endCursor } "
        + "nodes { id isResolved comments(first: 100) { nodes { fullDatabaseId } } } } } } }";

    /// <summary>
    /// Page ceiling, so a pathological pull request cannot hold the heartbeat
    /// open: 100 threads a page covers far more than any PR a loop opens carries.
    /// </summary>
    private const int MaxReviewThreadPages = 20;

    /// <summary>
    /// Review threads and their resolved state, which REST does not expose at
    /// all — a comment resource says nothing about the thread it sits in. Comment
    /// ids come back as <c>fullDatabaseId</c>, not the deprecated
    /// <c>databaseId</c>: this repository's own review comment ids overflow the
    /// 32-bit Int that field returns.
    ///
    /// Threads are walked to the end; the comments within one thread are not,
    /// and stop at GraphQL's own maximum of 100. Past that the tail of a single
    /// conversation falls back to the root of its reply chain for a thread id
    /// and reports unresolved — those comments are still read and still
    /// delivered, so it costs the reply route on one very long thread, not the
    /// item.
    /// </summary>
    protected override async Task<IReadOnlyList<RemotePrReviewThread>?> GetReviewThreadsAsync(
        HttpClient http, ResolvedRemoteRepository repo, string prNumber)
    {
        if (!int.TryParse(prNumber, out var number))
            return Array.Empty<RemotePrReviewThread>();

        ApplyHeaders(http, repo.Provider);
        var threads = new List<RemotePrReviewThread>();
        string? cursor = null;

        for (var page = 0; page < MaxReviewThreadPages; page++)
        {
            using var resp = await http.PostAsJsonAsync(
                GraphQlEndpoint(repo.ApiBase),
                new
                {
                    query = ReviewThreadsQuery,
                    variables = new { owner = repo.Owner, repo = repo.Repo, number, cursor },
                });
            // Every exit below returns null rather than the pages read so far.
            // A half-read thread list is not a shorter answer, it is a WRONG
            // one: the comments whose threads were on the missing pages come
            // back with a fallback thread id and `resolved: false`, so a
            // resolve is aimed at the wrong handle and an already-settled
            // thread reads as open — all under a ledger reporting success.
            if (!resp.IsSuccessStatusCode)
                return null;

            JsonDocument parsed;
            try { parsed = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()); }
            catch (JsonException) { return null; }
            using var doc = parsed;

            if (!TryGetPath(doc.RootElement, out var reviewThreads,
                    "data", "repository", "pullRequest", "reviewThreads"))
                return null;

            if (reviewThreads.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array)
            {
                foreach (var node in nodes.EnumerateArray())
                {
                    var threadId = node.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                        ? id.GetString()
                        : null;
                    if (threadId is null) continue;
                    threads.Add(new RemotePrReviewThread(
                        threadId,
                        ReadCommentIds(node),
                        node.TryGetProperty("isResolved", out var resolved) && resolved.ValueKind == JsonValueKind.True));
                }
            }

            if (!TryGetPath(reviewThreads, out var pageInfo, "pageInfo"))
                return null;
            if (!pageInfo.TryGetProperty("hasNextPage", out var hasNext) || hasNext.ValueKind != JsonValueKind.True)
                return threads;
            // More to come and no cursor to ask for it with: there is no way to
            // finish the list, so it is unreadable rather than short.
            cursor = pageInfo.TryGetProperty("endCursor", out var end) && end.ValueKind == JsonValueKind.String
                ? end.GetString()
                : null;
            if (cursor is null)
                return null;
        }

        // The ceiling, with GitHub still offering another page.
        return null;
    }

    /// <summary>
    /// Resolving a thread is a GraphQL-only mutation keyed by the thread's global
    /// node id, which is the id <see cref="GetReviewThreadsAsync"/> reports.
    /// </summary>
    public override async Task<RemotePrWriteResult> ResolveReviewThreadAsync(
        HttpClient http, ResolvedRemoteRepository repo, string prNumber, string threadId)
    {
        ApplyHeaders(http, repo.Provider);

        const string mutation = "mutation($thread: ID!) { resolveReviewThread(input: { threadId: $thread }) { thread { isResolved } } }";
        using var resp = await http.PostAsJsonAsync(
            GraphQlEndpoint(repo.ApiBase),
            new { query = mutation, variables = new { thread = threadId } });
        if (!resp.IsSuccessStatusCode)
            return new RemotePrWriteResult(false, null, $"GitHub refused to resolve the thread (HTTP {(int)resp.StatusCode}).");

        // GitHub answers 200 with an "errors" array when the credentials may not
        // resolve threads; that is a refusal, not a success.
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var error = FirstGraphQlError(doc.RootElement);
        return error is null
            ? new RemotePrWriteResult(true, threadId, null)
            : new RemotePrWriteResult(false, null, $"GitHub refused to resolve the thread: {error}");
    }

    private static IReadOnlyList<string> ReadCommentIds(JsonElement thread)
    {
        var ids = new List<string>();
        if (!TryGetPath(thread, out var nodes, "comments", "nodes") || nodes.ValueKind != JsonValueKind.Array)
            return ids;

        foreach (var comment in nodes.EnumerateArray())
        {
            if (!comment.TryGetProperty("fullDatabaseId", out var id)) continue;
            var value = id.ValueKind switch
            {
                JsonValueKind.String => id.GetString(),
                JsonValueKind.Number => id.GetRawText(),
                _ => null,
            };
            if (value is not null) ids.Add(value);
        }

        return ids;
    }

    private static string? FirstGraphQlError(JsonElement root)
    {
        if (!root.TryGetProperty("errors", out var errors)
            || errors.ValueKind != JsonValueKind.Array
            || errors.GetArrayLength() == 0)
            return null;

        var first = errors[0];
        return first.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
            ? message.GetString()
            : "the API reported an error";
    }

    private static bool TryGetPath(JsonElement root, out JsonElement value, params string[] path)
    {
        value = root;
        foreach (var segment in path)
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(segment, out value))
                return false;
        }
        return true;
    }

    public override WebhookPayload? ParseWebhookPayload(string body, IReadOnlyDictionary<string, string> headers)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var repoId = GetRepositoryId(root);
        var eventName = GetHeader(headers, "X-GitHub-Event");

        return eventName?.ToLowerInvariant() switch
        {
            "pull_request" => ParsePullRequestPayload(root, repoId),
            "issue_comment" => ParseIssueCommentPayload(root, repoId),
            "pull_request_review" => ParsePullRequestReviewPayload(root, repoId),
            _ => null,
        };
    }

    protected override void ApplyHeaders(HttpClient http, RemoteProvider provider)
    {
        http.DefaultRequestHeaders.Authorization = null;
        http.DefaultRequestHeaders.Accept.Clear();
        http.DefaultRequestHeaders.UserAgent.Clear();

        if (!string.IsNullOrEmpty(provider.ApiKey))
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", provider.ApiKey);
        }

        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue(GitHubApiAcceptHeader));
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ILD", "1.0"));
    }

    protected override string BuildApiBase(Uri providerUri)
    {
        if (providerUri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase)
            || providerUri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
            return "https://api.github.com";

        var baseUrl = providerUri.ToString().TrimEnd('/');
        if (providerUri.AbsolutePath.TrimEnd('/').EndsWith("/api/v3", StringComparison.OrdinalIgnoreCase))
            return baseUrl;

        return baseUrl + "/api/v3";
    }

    /// <summary>
    /// GitHub's issue list has no text filter, so a search goes through the search API, which also lists
    /// pull requests unless told <c>is:issue</c>.
    /// </summary>
    public override async Task<RemoteIssueResult<RemoteIssuePage>> ListIssuesAsync(
        HttpClient http, RemoteProvider provider, RemoteIssueRef scope, RemoteIssueQuery query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query.Text))
            return await base.ListIssuesAsync(http, provider, scope, query, ct);

        ApplyHeaders(http, provider);
        var terms = new List<string> { $"repo:{scope.Owner}/{scope.Repo}", "is:issue" };
        if (!query.State.Equals("all", StringComparison.OrdinalIgnoreCase))
            terms.Add($"state:{query.State}");
        terms.AddRange(query.Labels.Select(l => $"label:\"{l.Replace("\"", string.Empty)}\""));
        terms.Add(query.Text.Trim());
        using var resp = await http.GetAsync(
            $"{scope.ApiBase}/search/issues?q={Uri.EscapeDataString(string.Join(' ', terms))}&per_page={query.PageSize}&page={query.Page}", ct);
        if (!resp.IsSuccessStatusCode)
            return RemoteIssueResult<RemoteIssuePage>.Failure(ReadRefusal(resp.StatusCode));

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return RemoteIssueResult<RemoteIssuePage>.Success(
            doc.RootElement.TryGetProperty("items", out var items) ? ReadIssuePage(items, query, NextPageOffered(resp)) : new RemoteIssuePage([], false));
    }

    // The GraphQL endpoint sits beside the REST base: github.com →
    // https://api.github.com/graphql; GitHub Enterprise → .../api/graphql.
    private static string GraphQlEndpoint(string apiBase)
        => apiBase.EndsWith("/api/v3", StringComparison.OrdinalIgnoreCase)
            ? apiBase[..^"/api/v3".Length].TrimEnd('/') + "/api/graphql"
            : apiBase.TrimEnd('/') + "/graphql";

    private static string NormalizeGitHubHost(string host)
        => host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase) ? "github.com" : host;

    private static WebhookPayload? ParsePullRequestPayload(JsonElement root, string repoId)
    {
        var pr = root.GetProperty("pull_request");
        var action = root.GetProperty("action").GetString();
        if (!string.Equals(action, "closed", StringComparison.OrdinalIgnoreCase))
            return null;

        var merged = pr.TryGetProperty("merged", out var mergedValue) && mergedValue.GetBoolean();
        return new WebhookPayload(
            merged ? "pull_request.merged" : "pull_request.rejected",
            repoId,
            ReadValueText(pr, "number"),
            ReadValueText(pr, "html_url") ?? ReadValueText(pr, "url"),
            null,
            merged ? "merged" : "closed");
    }

    private static WebhookPayload? ParseIssueCommentPayload(JsonElement root, string repoId)
    {
        if (!root.TryGetProperty("issue", out var issue)
            || !issue.TryGetProperty("pull_request", out _)
            || !root.TryGetProperty("comment", out var comment))
            return null;

        return new WebhookPayload(
            "pull_request.comment",
            repoId,
            ReadValueText(issue, "number"),
            ReadValueText(issue, "html_url"),
            ReadValueText(comment, "body"),
            null);
    }

    private static WebhookPayload? ParsePullRequestReviewPayload(JsonElement root, string repoId)
    {
        if (!root.TryGetProperty("pull_request", out var pr)
            || !root.TryGetProperty("review", out var review))
            return null;

        var state = ReadValueText(review, "state");
        if (string.Equals(state, "changes_requested", StringComparison.OrdinalIgnoreCase))
        {
            return new WebhookPayload(
                "pull_request.rejected",
                repoId,
                ReadValueText(pr, "number"),
                ReadValueText(pr, "html_url") ?? ReadValueText(pr, "url"),
                ReadValueText(review, "body"),
                "changes_requested");
        }

        var comment = ReadValueText(review, "body");
        if (string.IsNullOrWhiteSpace(comment))
            return null;

        return new WebhookPayload(
            "pull_request.review",
            repoId,
            ReadValueText(pr, "number"),
            ReadValueText(pr, "html_url") ?? ReadValueText(pr, "url"),
            comment,
            null);
    }

    private static string GetRepositoryId(JsonElement root)
        => root.TryGetProperty("repository", out var repository)
            ? ReadValueText(repository, "id") ?? ReadValueText(repository, "full_name") ?? ReadValueText(repository, "name") ?? "unknown"
            : "unknown";

    /// <summary>
    /// A property's text whatever its JSON type, which is what a webhook payload
    /// needs: <c>number</c> and <c>id</c> arrive unquoted and would otherwise
    /// read as absent. Deliberately not the base class's <c>ReadString</c>,
    /// which answers null for anything but a string — sharing a name with it
    /// while disagreeing about numbers is how a caller picks the wrong one.
    /// </summary>
    private static string? ReadValueText(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value))
            return null;

        return value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
    }
}
