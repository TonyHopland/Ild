using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Entities;

namespace ILD.Core.Services.Implementations.RemoteProviders;

/// <summary>
/// Azure DevOps Services (<c>dev.azure.com</c>, the legacy
/// <c>{org}.visualstudio.com</c>) and self-hosted Azure DevOps Server, which is
/// served by whatever host the provider is configured with. Shares only the
/// scaffolding of <see cref="RemoteGitProviderAdapterBase"/> — every REST call,
/// the auth scheme and the webhook check are its own, because Azure DevOps is
/// not Gitea-shaped: repositories live under an organisation (a collection, on
/// Server) *and* a project, the API is versioned per request, PR conversation is
/// threads rather than issue comments, and its service hooks carry no signature
/// at all.
/// </summary>
public sealed partial class AzureDevOpsRemoteGitProviderAdapter : RemoteGitProviderAdapterBase
{
    /// <summary>
    /// Every Azure DevOps request must name an API version or the service
    /// answers 400; one constant so the whole adapter moves together.
    /// </summary>
    private const string ApiVersion = "7.1";

    /// <summary>Policy evaluations are a preview API, which the service serves only under a preview version.</summary>
    private const string PolicyEvaluationsApiVersion = "7.1-preview.1";
    private const int PolicyEvaluationPageSize = 100;
    private const int MaxPolicyEvaluationPages = 20;

    private const string GitPathSegment = "_git";
    private const string LegacyHostSuffix = ".visualstudio.com";
    private const string SharedHost = "dev.azure.com";
    private const string DeletedObjectId = "0000000000000000000000000000000000000000";

    /// <summary>The field Azure DevOps wraps a collection response in.</summary>
    private const string CollectionProperty = "value";

    /// <summary>
    /// Azure DevOps identifies the branch-policy build by a fixed type id;
    /// its display name is localised and cannot be matched on.
    /// </summary>
    private const string BuildPolicyTypeId = "0609b952-1397-4640-95ec-e00a01b2c241";

    /// <summary>
    /// The username half of the Basic credential a service hook is registered
    /// with. Azure DevOps has no per-subscription identity, so only the password
    /// half is a secret and only it is verified.
    /// </summary>
    private const string WebhookBasicAuthUsername = "ild";

    private static readonly string[] SubscribedEventTypes =
    {
        "git.pullrequest.merged",
        "git.pullrequest.updated",
        "ms.vss-code.git-pullrequest-comment-event",
    };

    public override string ProviderType => "AzureDevOps";
    public override int? MaxPullRequestDescriptionLength => 4000;
    public override string WebhookRouteSegment => "azuredevops";
    protected override string SignatureHeaderName => "Authorization";

    /// <summary>
    /// The configured host and nothing else, as Forgejo and GitHub Enterprise
    /// already do — a self-hosted Azure DevOps Server answers on whatever host
    /// its operator gave it, so there is no set of hostnames to allow. What
    /// makes a URL this provider's is the <c>_git</c> segment, which
    /// <see cref="TryResolve"/> requires.
    /// </summary>
    protected override bool HostMatches(Uri providerUri, Uri repoUri)
        => providerUri.Host.Equals(repoUri.Host, StringComparison.OrdinalIgnoreCase)
            && providerUri.Scheme.Equals(repoUri.Scheme, StringComparison.OrdinalIgnoreCase)
            && providerUri.Port == repoUri.Port;

    protected override string BuildApiBase(Uri providerUri)
        => $"{providerUri.Scheme}://{providerUri.Authority}";

    /// <summary>
    /// Azure DevOps repository URLs put a variable number of segments above the
    /// project: <c>dev.azure.com/{org}/{project}/_git/{repo}</c>,
    /// <c>{org}.visualstudio.com/{project}/_git/{repo}</c> (organisation in the
    /// hostname), and on Server <c>{host}/[{virtualDir}/]{collection}/{project}/_git/{repo}</c>.
    /// What every form shares is the <c>_git</c> marker, so the parse is
    /// "everything before it scopes the project, the segment after it is the
    /// repository" rather than a fixed segment count. The base class's
    /// owner/repo split cannot express that, so the whole scope is folded into
    /// <see cref="ResolvedRemoteRepository.ApiBase"/>, which becomes the
    /// project-rooted API root every call here hangs off; <c>Owner</c> is the
    /// organisation (the collection, on Server) and <c>Repo</c> the repository.
    /// </summary>
    public override ResolvedRemoteRepository? TryResolve(RemoteProvider provider, Uri repoUri)
    {
        if (!string.Equals(provider.Type, ProviderType, StringComparison.OrdinalIgnoreCase))
            return null;

        if (!Uri.TryCreate(provider.Url, UriKind.Absolute, out var providerUri))
            return null;

        if (!HostMatches(providerUri, repoUri))
            return null;

        var path = repoUri.AbsolutePath.Trim('/');
        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            path = path[..^4];

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var gitAt = Array.FindIndex(segments, s => s.Equals(GitPathSegment, StringComparison.OrdinalIgnoreCase));
        if (gitAt < 0 || gitAt == segments.Length - 1)
            return null;

        var scope = segments[..gitAt];
        var legacyOrganization = LegacyOrganization(repoUri.Host);
        if (scope.Length < (legacyOrganization is null ? 2 : 1))
            return null;

        // Everywhere but the legacy host, the organisation is whatever sits
        // directly above the project — the organisation on dev.azure.com, the
        // collection on Server, past any virtual directory in front of it.
        var organization = legacyOrganization ?? Uri.UnescapeDataString(scope[^2]);
        if (!OrganizationAllowed(providerUri, repoUri, organization))
            return null;

        return new ResolvedRemoteRepository(
            provider,
            ProviderType,
            $"{repoUri.Scheme}://{repoUri.Authority}/{string.Join('/', scope)}",
            organization,
            Uri.UnescapeDataString(segments[gitAt + 1]),
            this);
    }

    public override async Task<RemotePrResult> CreatePullRequestAsync(
        HttpClient http, ResolvedRemoteRepository repo, string sourceBranch, string targetBranch, string title, string body)
    {
        ApplyHeaders(http, repo.Provider);

        using var resp = await http.PostAsJsonAsync(
            Versioned($"{GitApi(repo)}/pullrequests"),
            new
            {
                sourceRefName = RefName(sourceBranch),
                targetRefName = RefName(targetBranch),
                title,
                description = body,
            });

        if (!resp.IsSuccessStatusCode)
            return new RemotePrResult(null, null, RemotePrStatus.Open, $"HTTP {(int)resp.StatusCode}");

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var prNumber = ReadScalar(doc.RootElement, "pullRequestId");
        if (prNumber is null)
            return new RemotePrResult(null, null, RemotePrStatus.Open, "the created pull request carried no id");

        return new RemotePrResult(PrApi(repo, prNumber), WebUrl(repo, prNumber), RemotePrStatus.Open, null);
    }

    public override async Task<RemotePrResult?> FindOpenPullRequestAsync(
        HttpClient http, ResolvedRemoteRepository repo, string sourceBranch)
    {
        ApplyHeaders(http, repo.Provider);

        // Filtered by the source ref on the server, so the one page is the answer.
        var active = await GetArrayAsync(http, Versioned(
            $"{GitApi(repo)}/pullrequests",
            $"searchCriteria.status=active&searchCriteria.sourceRefName={Uri.EscapeDataString(RefName(sourceBranch))}"),
            CollectionProperty);
        var found = active.FirstOrDefault(pr => ReadScalar(pr, "pullRequestId") is not null);
        if (found.ValueKind == JsonValueKind.Undefined)
            return null;

        var number = ReadScalar(found, "pullRequestId")!;
        var target = ReadString(found, "targetRefName");
        return new RemotePrResult(
            PrApi(repo, number), WebUrl(repo, number), RemotePrStatus.Open, null,
            target?.StartsWith("refs/heads/", StringComparison.Ordinal) == true ? target["refs/heads/".Length..] : target);
    }

    protected override async Task<string?> ReadHeadShaAsync(HttpClient http, ResolvedRemoteRepository repo, string prNumber)
    {
        var pr = await GetObjectAsync(http, Versioned(PrApi(repo, prNumber)));
        return ReadString(Child(pr, "lastMergeSourceCommit"), "commitId");
    }

    public override async Task<bool> MergePullRequestAsync(HttpClient http, ResolvedRemoteRepository repo, string prNumber, string? expectedHeadSha = null)
    {
        ApplyHeaders(http, repo.Provider);

        // Completing a PR echoes back the source commit the caller last saw, so
        // Azure DevOps refuses a completion that would race a fresh push. A caller that
        // checked a particular commit names it; otherwise the current one is read here.
        var lastCommit = expectedHeadSha ?? await ReadHeadShaAsync(http, repo, prNumber);
        if (lastCommit is null)
            return false;

        using var resp = await http.PatchAsJsonAsync(
            Versioned(PrApi(repo, prNumber)),
            new { status = "completed", lastMergeSourceCommit = new { commitId = lastCommit } });
        if (resp.IsSuccessStatusCode)
            return true;
        await ThrowIfHeadMovedAsync(http, repo, prNumber, expectedHeadSha);
        return await RefusedMergeAsync(resp);
    }

    /// <summary>Azure DevOps clears auto-complete when the PR is patched with an empty identity.</summary>
    public override async Task<bool> DisablePullRequestAutoMergeAsync(HttpClient http, ResolvedRemoteRepository repo, string prNumber)
    {
        ApplyHeaders(http, repo.Provider);

        var pr = await GetObjectAsync(http, Versioned(PrApi(repo, prNumber)));
        if (pr is null)
            return false;
        if (Child(pr, "autoCompleteSetBy") is not { ValueKind: JsonValueKind.Object })
            return true;

        using var resp = await http.PatchAsJsonAsync(
            Versioned(PrApi(repo, prNumber)),
            new { autoCompleteSetBy = new { id = "00000000-0000-0000-0000-000000000000" } });
        return resp.IsSuccessStatusCode;
    }

    /// <summary>Azure DevOps keeps an image as an attachment of the pull request, which goes with it.</summary>
    protected override async Task<string> UploadArtifactImageAsync(
        HttpClient http, ResolvedRemoteRepository repo, string prNumber, PrArtifactImage image)
    {
        ApplyHeaders(http, repo.Provider);
        using var resp = await SendRespectingRetryAfterAsync(http, () =>
        {
            var content = new ByteArrayContent(image.Content);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            return new HttpRequestMessage(HttpMethod.Post,
                Versioned($"{PrApi(repo, prNumber)}/attachments/{Uri.EscapeDataString(image.FileName)}"))
            {
                Content = content,
            };
        });
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Azure DevOps refused the upload (HTTP {(int)resp.StatusCode})");

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("url", out var url)
            && url.ValueKind == JsonValueKind.String && url.GetString() is { Length: > 0 } hosted)
            return hosted;
        throw new InvalidOperationException("Azure DevOps' answer has no url");
    }

    public override async Task<RemotePrWriteResult> CreatePullRequestCommentAsync(
        HttpClient http, ResolvedRemoteRepository repo, string prNumber, string body)
    {
        ApplyHeaders(http, repo.Provider);

        // A standalone PR comment is a new thread with one comment in it; there
        // is no comment endpoint of the shape PrCommentHelper posts to.
        using var resp = await http.PostAsJsonAsync(
            Versioned($"{PrApi(repo, prNumber)}/threads"),
            new
            {
                comments = new[] { new { parentCommentId = 0, content = body, commentType = "text" } },
                status = "active",
            });
        if (!resp.IsSuccessStatusCode)
            return new RemotePrWriteResult(false, null, $"The comment was refused (HTTP {(int)resp.StatusCode}).");

        // The response is the thread. Its bare id is not what the ledger keys a
        // comment on — that is <thread>-<comment> — so recording it would quietly
        // retire the recorded-id half of the self-trigger guard, leaving only the
        // marker. Qualify it the way the ledger does, or hand back nothing.
        return new RemotePrWriteResult(true, await ReadCreatedThreadCommentIdAsync(resp), null);
    }

    /// <summary>
    /// The collection in the response at <paramref name="url"/>, or null if it could not be read. Not
    /// <c>GetArrayAsync</c>, whose empty answer to a failure reads here as no comments, no policy in the way, or no CI.
    /// One request: the whole list for threads and statuses, which are not paged, and one page of a paged collection.
    /// </summary>
    private static async Task<IReadOnlyList<JsonElement>?> TryReadCollectionAsync(HttpClient http, string url)
    {
        try
        {
            using var resp = await http.GetAsync(url);
            if (!resp.IsSuccessStatusCode)
                return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty(CollectionProperty, out var value)
                || value.ValueKind != JsonValueKind.Array)
                return null;
            return value.EnumerateArray().Select(e => e.Clone()).ToList();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The <c>&lt;thread&gt;-&lt;comment&gt;</c> id of the comment a just-created
    /// thread holds — the same shape
    /// <see cref="GetPullRequestReviewLedgerAsync"/> reports.
    /// </summary>
    private static async Task<string?> ReadCreatedThreadCommentIdAsync(HttpResponseMessage resp)
    {
        try
        {
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var threadId = ReadScalar(doc.RootElement, "id");
            if (threadId is null
                || !doc.RootElement.TryGetProperty("comments", out var comments)
                || comments.ValueKind != JsonValueKind.Array
                || comments.GetArrayLength() == 0)
                return null;

            var commentId = ReadScalar(comments[0], "id");
            return commentId is null ? null : $"{threadId}-{commentId}";
        }
        catch (JsonException) { return null; }
    }

    public override bool SupportsThreadResolution => true;

    /// <summary>Thread statuses Azure DevOps treats as closed; anything else leaves the thread open.</summary>
    private static readonly HashSet<string> ResolvedThreadStatuses =
        new(StringComparer.OrdinalIgnoreCase) { "fixed", "closed", "wontFix", "byDesign" };

    /// <summary>
    /// Azure DevOps keeps the whole review in one place —
    /// <c>pullRequests/{id}/threads</c> carries the thread id, its comments, the
    /// file and line it is anchored to and its status — so the ledger is a
    /// single request and needs no second API. A thread anchored to a file is an
    /// inline comment; one that is not is the pull request's own discussion.
    /// System comments ("updated the source branch") are events, not review, and
    /// are dropped as they are everywhere else this payload is read.
    ///
    /// There are no reviews in the GitHub sense to enumerate, and no review body
    /// to hide findings in, so the reviews list is empty and nothing is
    /// suppressed. The iteration the thread was left on stands in for the commit
    /// a comment was written against, which is what the per-head repeat
    /// suppression keys on.
    /// </summary>
    public override async Task<RemotePrReviewLedger> GetPullRequestReviewLedgerAsync(
        HttpClient http, ResolvedRemoteRepository repo, string prNumber)
    {
        ApplyHeaders(http, repo.Provider);

        var pr = await GetObjectAsync(http, Versioned(PrApi(repo, prNumber)));
        if (pr is null)
            return RemotePrReviewLedger.Unavailable(
                $"Could not read pull request {prNumber} from Azure DevOps.");
        var headSha = ReadString(Child(pr, "lastMergeSourceCommit"), "commitId");

        // A transient error must not look like a valid, empty ledger: on a run's first watch that
        // silently records the entire existing review as history it has already seen.
        var threads = await TryReadCollectionAsync(http, Versioned($"{PrApi(repo, prNumber)}/threads"));
        if (threads is null)
            return RemotePrReviewLedger.Unavailable(
                $"Could not read the comment threads on pull request {prNumber} from Azure DevOps.");

        var items = new List<RemotePrReviewItem>();
        foreach (var thread in threads)
        {
            var threadId = ReadScalar(thread, "id");
            if (threadId is null) continue;

            var context = Child(thread, "threadContext");
            var path = ReadString(context, "filePath");
            var line = ReadScalar(Child(context, "rightFileStart"), "line")
                ?? ReadScalar(Child(context, "leftFileStart"), "line");
            var resolved = ResolvedThreadStatuses.Contains(ReadString(thread, "status") ?? string.Empty);
            var commit = ReadScalar(Child(Child(thread, "pullRequestThreadContext"), "iterationContext"), "secondComparingIteration")
                ?? headSha;

            if (!thread.TryGetProperty("comments", out var comments) || comments.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var comment in comments.EnumerateArray())
            {
                var content = ReadString(comment, "content");
                if (string.IsNullOrWhiteSpace(content)
                    || string.Equals(ReadString(comment, "commentType"), "system", StringComparison.OrdinalIgnoreCase)
                    || (comment.TryGetProperty("isDeleted", out var deleted) && deleted.ValueKind == JsonValueKind.True))
                    continue;

                items.Add(new RemotePrReviewItem(
                    path is null ? "issue" : "review",
                    // Comment ids restart per thread, so they are qualified by it.
                    $"{threadId}-{ReadScalar(comment, "id") ?? "0"}",
                    path is null ? null : threadId,
                    ReviewId: null,
                    path,
                    int.TryParse(line, out var lineNumber) ? lineNumber : null,
                    Truncate(content, MaxReviewItemLength) ?? string.Empty,
                    ReadString(Child(comment, "author"), "displayName") ?? string.Empty,
                    commit,
                    ReadDate(comment, "publishedDate") ?? DateTime.MinValue,
                    resolved,
                    PrCommentMarker.IsStamped(content)));
            }
        }

        return new RemotePrReviewLedger(Array.Empty<RemotePrReviewSummary>(), items, headSha, null);
    }

    /// <summary>
    /// An answer on the thread the comment sits in: Azure DevOps replies are
    /// comments on the same thread, keyed to the comment they answer by
    /// <c>parentCommentId</c>. The ledger qualifies a comment id by its thread,
    /// so both halves are already in hand.
    /// </summary>
    public override async Task<RemotePrWriteResult> ReplyToReviewThreadAsync(
        HttpClient http, ResolvedRemoteRepository repo, string prNumber, string commentId, string body)
    {
        var (threadId, parentId) = SplitQualifiedCommentId(commentId);
        if (threadId is null)
            return new RemotePrWriteResult(false, null,
                $"'{commentId}' is not an Azure DevOps comment id — the ledger reports them as <thread>-<comment>.");

        ApplyHeaders(http, repo.Provider);
        using var resp = await http.PostAsJsonAsync(
            Versioned($"{PrApi(repo, prNumber)}/threads/{Uri.EscapeDataString(threadId)}/comments"),
            new { parentCommentId = parentId, content = body, commentType = "text" });
        if (!resp.IsSuccessStatusCode)
            return new RemotePrWriteResult(false, null, $"The reply was refused by Azure DevOps (HTTP {(int)resp.StatusCode}).");

        var created = await PrCommentHelper.ReadCreatedIdAsync(resp);
        return new RemotePrWriteResult(true, created is null ? null : $"{threadId}-{created}", null);
    }

    /// <summary>
    /// Resolving is a thread status change rather than a mutation of its own:
    /// PATCH the thread to <c>fixed</c>, which is what the web UI's "Resolve"
    /// does.
    /// </summary>
    public override async Task<RemotePrWriteResult> ResolveReviewThreadAsync(
        HttpClient http, ResolvedRemoteRepository repo, string prNumber, string threadId)
    {
        ApplyHeaders(http, repo.Provider);
        using var request = new HttpRequestMessage(
            HttpMethod.Patch, Versioned($"{PrApi(repo, prNumber)}/threads/{Uri.EscapeDataString(threadId)}"))
        {
            Content = JsonContent.Create(new { status = "fixed" }),
        };
        using var resp = await http.SendAsync(request);
        return resp.IsSuccessStatusCode
            ? new RemotePrWriteResult(true, threadId, null)
            : new RemotePrWriteResult(false, null, $"Azure DevOps refused to resolve the thread (HTTP {(int)resp.StatusCode}).");
    }

    /// <summary>The <c>&lt;thread&gt;-&lt;comment&gt;</c> pair the ledger qualifies an Azure comment id with.</summary>
    private static (string? ThreadId, int ParentId) SplitQualifiedCommentId(string commentId)
    {
        var separator = commentId.LastIndexOf('-');
        if (separator <= 0 || !int.TryParse(commentId[(separator + 1)..], out var parentId))
            return (null, 0);
        return (commentId[..separator], parentId);
    }

    public override async Task<RemotePrStatus> GetPullRequestStatusAsync(
        HttpClient http, ResolvedRemoteRepository repo, string prNumber)
    {
        ApplyHeaders(http, repo.Provider);
        var pr = await GetObjectAsync(http, Versioned(PrApi(repo, prNumber)));
        if (pr is null)
            return RemotePrStatus.Open;

        return (ReadString(pr, "status") ?? string.Empty).ToLowerInvariant() switch
        {
            "completed" => RemotePrStatus.Merged,
            "abandoned" => RemotePrStatus.Closed,
            _ => RemotePrStatus.Open,
        };
    }

    public override async Task<RemotePrSnapshot?> GetPullRequestSnapshotAsync(
        HttpClient http, ResolvedRemoteRepository repo, string prNumber)
    {
        ApplyHeaders(http, repo.Provider);

        var attempts = Math.Max(1, MergeableRetryAttempts);
        JsonElement pr;
        string status;
        string mergeStatus;
        for (var attempt = 0; ; attempt++)
        {
            var fetched = await GetObjectAsync(http, Versioned(PrApi(repo, prNumber)));
            if (fetched is null)
                return null;

            pr = fetched.Value;
            status = (ReadString(pr, "status") ?? "active").ToLowerInvariant();
            mergeStatus = (ReadString(pr, "mergeStatus") ?? string.Empty).ToLowerInvariant();

            // Azure DevOps computes mergeability after a push and reports
            // "queued" until it has, exactly as GitHub reports a null mergeable.
            var stillComputing = mergeStatus is "" or "queued" or "notset";
            if (!stillComputing || status is "completed" or "abandoned" || attempt == attempts - 1)
                break;
            await Task.Delay(MergeableRetryDelay);
        }

        var merged = status == "completed";
        var closed = merged || status == "abandoned";
        bool? mergeable = mergeStatus switch
        {
            "succeeded" => true,
            // "rejectedByPolicy" is deliberately not false: a policy the PR has
            // not satisfied is not the branch conflict that reading holds.
            "conflicts" or "failure" => false,
            _ => null,
        };

        var (approved, changesRequested, reviews) = ReadReviewers(pr);
        var conversation = await ReadConversationAsync(http, repo, prNumber, reviews);
        var evaluations = await ReadPolicyEvaluationsAsync(http, repo, pr, prNumber);
        var (statuses, statusesRead) = await ReadCurrentStatusesAsync(http, repo, prNumber);
        var (ci, failedChecks) = ReadCiStatus(repo, evaluations ?? [], statuses);
        // What was not read may hold a check, so anything short of a failure is not finished.
        if ((evaluations is null || !statusesRead) && ci != RemotePrCiStatus.Failed)
            ci = RemotePrCiStatus.Pending;

        return new RemotePrSnapshot(
            ReadString(pr, "title"),
            ReadString(pr, "description"),
            closed ? "closed" : "open",
            merged,
            mergeable,
            // The conflict edge keys on GitHub's vocabulary, so the one Azure
            // DevOps merge status that means the same thing is spelled its way.
            mergeStatus == "conflicts" ? "dirty" : (mergeStatus.Length == 0 ? null : mergeStatus),
            ci,
            failedChecks,
            approved,
            changesRequested,
            conversation,
            DateTime.UtcNow)
        {
            Draft = pr.TryGetProperty("isDraft", out var draft) && draft.ValueKind == JsonValueKind.True,
            MergeBlocked = mergeStatus == "rejectedbypolicy" || evaluations?.Any(BlocksMerge) == true,
            Unreadable = evaluations is null ? "branch policies" : !statusesRead ? "CI checks" : null,
            HeadSha = ReadString(Child(pr, "lastMergeSourceCommit"), "commitId"),
        };
    }

    /// <summary>
    /// A blocking branch policy that has not passed, other than a build — CI
    /// decides those. This is where a required reviewer count, a linked work
    /// item or a comment-resolution policy keeps the pull request from merging.
    /// </summary>
    private static bool BlocksMerge(JsonElement evaluation)
    {
        var configuration = Child(evaluation, "configuration");
        if (Child(configuration, "isBlocking")?.ValueKind != JsonValueKind.True
            || string.Equals(ReadString(Child(configuration, "type"), "id"), BuildPolicyTypeId, StringComparison.OrdinalIgnoreCase))
            return false;
        return (ReadString(evaluation, "status") ?? string.Empty).ToLowerInvariant() is not ("approved" or "notapplicable");
    }

    /// <summary>
    /// The branch-policy evaluations on the pull request, or null when they could not be read, which includes a
    /// response that does not name the project they are asked for under.
    /// </summary>
    private static async Task<IReadOnlyList<JsonElement>?> ReadPolicyEvaluationsAsync(
        HttpClient http, ResolvedRemoteRepository repo, JsonElement pr, string prNumber)
    {
        var projectId = ReadString(Child(Child(pr, "repository"), "project"), "id");
        if (projectId is null)
            return null;

        var artifactId = $"vstfs:///CodeReview/CodeReviewId/{projectId}/{prNumber}";
        var url = $"{repo.ApiBase}/_apis/policy/evaluations?artifactId={Uri.EscapeDataString(artifactId)}&api-version={PolicyEvaluationsApiVersion}";
        var evaluations = new List<JsonElement>();
        // Only an empty page ends the list: the service may answer fewer than asked for and still have more.
        for (var page = 0; page < MaxPolicyEvaluationPages; page++)
        {
            var batch = await TryReadCollectionAsync(http, $"{url}&$top={PolicyEvaluationPageSize}&$skip={evaluations.Count}");
            if (batch is null)
                return null;
            if (batch.Count == 0)
                return evaluations;
            evaluations.AddRange(batch);
        }
        return null;
    }

    /// <summary>
    /// The statuses that speak for the newest push: of each context the latest, among those posted for the pull request
    /// as a whole or for its newest iteration. Not read when the statuses could not be, or when one names an iteration
    /// and the newest cannot be read; only those for the pull request as a whole are returned then.
    /// </summary>
    private static async Task<(IReadOnlyList<JsonElement> Statuses, bool Read)> ReadCurrentStatusesAsync(
        HttpClient http, ResolvedRemoteRepository repo, string prNumber)
    {
        var statuses = await TryReadCollectionAsync(http, Versioned($"{PrApi(repo, prNumber)}/statuses"));
        if (statuses is null)
            return ([], false);

        int? newest = null;
        var read = true;
        if (statuses.Any(s => ReadNumber(s, "iterationId") > 0))
        {
            var iterations = await TryReadCollectionAsync(http, Versioned($"{PrApi(repo, prNumber)}/iterations"));
            newest = iterations?.Max(i => ReadNumber(i, "id"));
            read = newest is not null;
        }

        var current = statuses
            .Where(s => ReadNumber(s, "iterationId") is not > 0 || ReadNumber(s, "iterationId") >= newest)
            .GroupBy(s => (ReadString(Child(s, "context"), "genre"), ReadString(Child(s, "context"), "name")))
            .Select(context => context.MaxBy(s => ReadNumber(s, "id")))
            .ToList();
        return (current, read);
    }

    /// <summary>
    /// The log of the build behind a failing branch policy. Azure DevOps keeps a
    /// build's output as one log per timeline step rather than a single stream,
    /// so this picks the log of the step that actually failed — the last one —
    /// and falls back to the build's final log when the timeline says nothing.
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

        var build = $"{repo.ApiBase}/_apis/build/builds/{Uri.EscapeDataString(checkId)}";
        var logId = await ResolveFailedLogIdAsync(http, build);
        if (logId is null)
            return unavailable(
                "No log for this check — Azure DevOps keeps build logs for a limited time, and a check published by something other than Azure Pipelines has none to fetch.");

        using var resp = await http.GetAsync(
            Versioned($"{build}/logs/{logId}"),
            HttpCompletionOption.ResponseHeadersRead);

        if (!resp.IsSuccessStatusCode)
            return unavailable($"Could not read the log for this check (HTTP {(int)resp.StatusCode}).");

        await using var stream = await resp.Content.ReadAsStreamAsync();
        return await read(stream);
    }

    public override async Task RegisterWebhookAsync(HttpClient http, ResolvedRemoteRepository repo, string callbackUrl)
    {
        // The Basic password IS the verification, so a subscription registered
        // without a secret is one whose deliveries can never be admitted.
        if (string.IsNullOrEmpty(repo.Provider.WebhookSecret))
            return;

        ApplyHeaders(http, repo.Provider);

        // Service-hook subscriptions are keyed by the repository's and project's
        // ids, not their names, and are created at organisation scope.
        var git = await GetObjectAsync(http, Versioned(GitApi(repo)));
        var repositoryId = ReadString(git, "id");
        var projectId = ReadString(Child(git, "project"), "id");
        if (repositoryId is null || projectId is null)
            return;

        foreach (var eventType in SubscribedEventTypes)
        {
            using var response = await http.PostAsJsonAsync(
                Versioned($"{OrganizationApi(repo)}/_apis/hooks/subscriptions"),
                new
                {
                    publisherId = "tfs",
                    eventType,
                    resourceVersion = "1.0",
                    consumerId = "webHooks",
                    consumerActionId = "httpRequest",
                    publisherInputs = new { projectId, repository = repositoryId },
                    consumerInputs = new
                    {
                        url = callbackUrl,
                        basicAuthUsername = WebhookBasicAuthUsername,
                        basicAuthPassword = repo.Provider.WebhookSecret,
                    },
                });
        }
    }

    public override async Task<bool> DeleteBranchAsync(HttpClient http, ResolvedRemoteRepository repo, string branchName)
    {
        ApplyHeaders(http, repo.Provider);

        // A ref is deleted by updating it to the null object id, which means the
        // caller has to know what it currently points at.
        var refName = RefName(branchName);
        var refs = await GetArrayAsync(http, Versioned(
            $"{GitApi(repo)}/refs", $"filter={Uri.EscapeDataString(refName["refs/".Length..])}"), CollectionProperty);
        var objectId = refs
            .Where(r => string.Equals(ReadString(r, "name"), refName, StringComparison.Ordinal))
            .Select(r => ReadString(r, "objectId"))
            .FirstOrDefault(id => id is not null);
        if (objectId is null)
            return false;

        using var resp = await http.PostAsJsonAsync(
            Versioned($"{GitApi(repo)}/refs"),
            new[] { new { name = refName, oldObjectId = objectId, newObjectId = DeletedObjectId } });
        return resp.IsSuccessStatusCode;
    }

    /// <summary>
    /// Azure DevOps service hooks carry no signature of any kind; a subscription
    /// authenticates itself with the Basic credential it was registered with, so
    /// that credential's password half <b>is</b> the webhook secret. Absent
    /// header, non-Basic header, undecodable credential or unset secret all fail
    /// closed, and the comparison is fixed-time exactly as the HMAC path is.
    /// </summary>
    public override bool VerifyWebhookSignature(string body, IReadOnlyDictionary<string, string> headers, string secret)
    {
        if (string.IsNullOrEmpty(secret))
            return false;

        var header = GetHeader(headers, SignatureHeaderName);
        if (header is null || !header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
            return false;

        string credential;
        try
        {
            credential = Encoding.UTF8.GetString(Convert.FromBase64String(header["Basic ".Length..].Trim()));
        }
        catch (FormatException)
        {
            return false;
        }

        var separator = credential.IndexOf(':');
        if (separator < 0)
            return false;

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(credential[(separator + 1)..]),
            Encoding.UTF8.GetBytes(secret));
    }

    public override WebhookPayload? ParseWebhookPayload(string body, IReadOnlyDictionary<string, string> headers)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var eventType = ReadString(root, "eventType") ?? string.Empty;
        var resource = Child(root, "resource");
        if (resource is null)
            return null;

        // The comment event nests the pull request; the lifecycle events are the
        // pull request.
        var isComment = eventType.Contains("pullrequest-comment", StringComparison.OrdinalIgnoreCase);
        var pr = isComment ? Child(resource.Value, "pullRequest") : resource;
        if (pr is null)
            return null;

        var repositoryId = ReadString(Child(pr.Value, "repository"), "id")
            ?? ReadString(Child(pr.Value, "repository"), "name")
            ?? "unknown";
        var prNumber = ReadScalar(pr.Value, "pullRequestId");
        var prUrl = WebUrlFromPayload(pr.Value, prNumber);

        if (isComment)
        {
            var content = ReadString(Child(resource.Value, "comment"), "content");
            return string.IsNullOrWhiteSpace(content)
                ? null
                : new WebhookPayload("pull_request.comment", repositoryId, prNumber, prUrl, content, null);
        }

        var status = (ReadString(pr.Value, "status") ?? string.Empty).ToLowerInvariant();
        if (status == "completed")
            return new WebhookPayload("pull_request.merged", repositoryId, prNumber, prUrl, null, "merged");
        if (status == "abandoned")
            return new WebhookPayload("pull_request.rejected", repositoryId, prNumber, prUrl, null, "closed");

        // An open PR only reaches an edge through a reviewer having voted it
        // down; every other update is a refresh the poller already covers.
        var (_, changesRequested, _) = ReadReviewers(pr.Value);
        return changesRequested
            ? new WebhookPayload("pull_request.rejected", repositoryId, prNumber, prUrl, null, "changes_requested")
            : null;
    }

    /// <summary>
    /// Azure DevOps authenticates a PAT as Basic with an empty username and the
    /// token as the password — not as a bearer token, which it rejects.
    /// </summary>
    protected override void ApplyHeaders(HttpClient http, RemoteProvider provider)
    {
        http.DefaultRequestHeaders.Authorization = null;
        http.DefaultRequestHeaders.Accept.Clear();
        http.DefaultRequestHeaders.UserAgent.Clear();

        if (!string.IsNullOrEmpty(provider.ApiKey))
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($":{provider.ApiKey}")));
        }

        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ILD", "1.0"));
    }

    protected override string IdentityUrl(Uri providerUri)
        => Versioned($"{providerUri.ToString().TrimEnd('/')}/_apis/connectionData");

    protected override string? ReadIdentity(JsonElement root)
        => ReadString(Child(root, "authenticatedUser"), "providerDisplayName");

    /// <summary>
    /// A rejected PAT is answered with 203 and the sign-in page rather than 401.
    /// </summary>
    protected override bool RejectsCredentials(HttpStatusCode status)
        => status is HttpStatusCode.Unauthorized or HttpStatusCode.NonAuthoritativeInformation;

    /// <summary>The key travels base64-encoded inside Basic credentials.</summary>
    protected override bool SendsApiKeyAsTyped => false;

    private static string? LegacyOrganization(string host)
        => host.EndsWith(LegacyHostSuffix, StringComparison.OrdinalIgnoreCase)
            ? host[..^LegacyHostSuffix.Length]
            : null;

    /// <summary>
    /// dev.azure.com serves every organisation from the one host, so a provider
    /// URL that names one (<c>https://dev.azure.com/contoso</c>) is read as an
    /// organisation constraint — PATs are organisation-scoped, so two
    /// organisations are two configured providers rather than one. Only that
    /// shared host needs the check: anywhere else the hostname already picks out
    /// the one server, whose provider URL may carry a virtual directory rather
    /// than an organisation in its first segment.
    /// </summary>
    private static bool OrganizationAllowed(Uri providerUri, Uri repoUri, string organization)
    {
        if (!repoUri.Host.Equals(SharedHost, StringComparison.OrdinalIgnoreCase))
            return true;

        var configured = providerUri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return configured.Length == 0
            || Uri.UnescapeDataString(configured[0]).Equals(organization, StringComparison.OrdinalIgnoreCase);
    }

    private static string GitApi(ResolvedRemoteRepository repo)
        => $"{repo.ApiBase}/_apis/git/repositories/{Uri.EscapeDataString(repo.Repo)}";

    private static string PrApi(ResolvedRemoteRepository repo, string prNumber)
        => $"{GitApi(repo)}/pullrequests/{Uri.EscapeDataString(prNumber)}";

    /// <summary>The organisation (or, on a legacy collection URL, the collection) root above the project.</summary>
    private static string OrganizationApi(ResolvedRemoteRepository repo)
        => repo.ApiBase[..repo.ApiBase.LastIndexOf('/')];

    private static string WebUrl(ResolvedRemoteRepository repo, string prNumber)
        => $"{repo.ApiBase}/_git/{Uri.EscapeDataString(repo.Repo)}/pullrequest/{prNumber}";

    private static string Versioned(string url, string? query = null)
        => query is null ? $"{url}?api-version={ApiVersion}" : $"{url}?{query}&api-version={ApiVersion}";

    private static string RefName(string branch)
        => branch.StartsWith("refs/", StringComparison.Ordinal) ? branch : $"refs/heads/{branch}";

    private static string? WebUrlFromPayload(JsonElement pr, string? prNumber)
    {
        var repoWebUrl = ReadString(Child(pr, "repository"), "webUrl");
        if (repoWebUrl is not null && prNumber is not null)
            return $"{repoWebUrl.TrimEnd('/')}/pullrequest/{prNumber}";

        return ReadString(Child(Child(pr, "_links"), "web"), "href") ?? ReadString(pr, "url");
    }

    /// <summary>
    /// A reviewer's stance is their vote: Azure DevOps scores approval positive
    /// (10 approved, 5 approved with suggestions) and rejection negative (-5
    /// waiting for the author, -10 rejected), with 0 meaning no opinion yet.
    /// Votes carry no body or timestamp, so the conversation entries exist to
    /// show that a verdict happened, not to say anything about it.
    /// </summary>
    private static (bool Approved, bool ChangesRequested, List<RemotePrConversationEntry> Reviews) ReadReviewers(JsonElement pr)
    {
        var entries = new List<RemotePrConversationEntry>();
        var approved = false;
        var changesRequested = false;

        if (!pr.TryGetProperty("reviewers", out var reviewers) || reviewers.ValueKind != JsonValueKind.Array)
            return (approved, changesRequested, entries);

        foreach (var reviewer in reviewers.EnumerateArray())
        {
            if (!reviewer.TryGetProperty("vote", out var voteElement) || voteElement.ValueKind != JsonValueKind.Number)
                continue;

            var vote = voteElement.GetDouble();
            if (vote == 0)
                continue;

            approved |= vote > 0;
            changesRequested |= vote < 0;
            entries.Add(new RemotePrConversationEntry(
                "review",
                ReadString(reviewer, "displayName") ?? string.Empty,
                string.Empty,
                DateTime.MinValue,
                vote > 0 ? "APPROVED" : "CHANGES_REQUESTED"));
        }

        return (approved, changesRequested, entries);
    }

    private async Task<IReadOnlyList<RemotePrConversationEntry>> ReadConversationAsync(
        HttpClient http, ResolvedRemoteRepository repo, string prNumber, List<RemotePrConversationEntry> reviews)
    {
        var conversation = new List<RemotePrConversationEntry>(reviews);
        foreach (var comment in await ReadThreadCommentsAsync(http, repo, prNumber))
            conversation.Add(new RemotePrConversationEntry(comment.Kind, comment.Author, comment.Body, comment.At, null));

        return conversation.OrderBy(e => e.CreatedAt).ToList();
    }

    private sealed record ThreadComment(string Kind, string Id, string Author, string Body, DateTime At);

    /// <summary>
    /// Every human comment on a PR, flattened out of the thread structure Azure
    /// DevOps keeps them in — the one place that knows that wire shape, since
    /// both the comment list and the snapshot's conversation are drawn from it.
    /// Comments Azure DevOps writes itself ("updated the source branch", "set
    /// auto-complete") are events rather than anything a person said, and are
    /// dropped; a thread anchored to a file is an inline diff comment, one that
    /// is not is the PR-level discussion. Comment ids restart per thread, so the
    /// id carried out is qualified by the thread's.
    /// </summary>
    private async Task<IReadOnlyList<ThreadComment>> ReadThreadCommentsAsync(
        HttpClient http, ResolvedRemoteRepository repo, string prNumber)
    {
        var flattened = new List<ThreadComment>();

        foreach (var thread in await GetArrayAsync(http, Versioned($"{PrApi(repo, prNumber)}/threads"), CollectionProperty))
        {
            var threadId = ReadScalar(thread, "id") ?? "0";
            var kind = ReadString(Child(thread, "threadContext"), "filePath") is null ? "comment" : "review_comment";
            if (!thread.TryGetProperty("comments", out var comments) || comments.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var comment in comments.EnumerateArray())
            {
                var content = ReadString(comment, "content");
                if (string.IsNullOrWhiteSpace(content)
                    || string.Equals(ReadString(comment, "commentType"), "system", StringComparison.OrdinalIgnoreCase)
                    || (comment.TryGetProperty("isDeleted", out var deleted) && deleted.ValueKind == JsonValueKind.True))
                    continue;

                flattened.Add(new ThreadComment(
                    kind,
                    $"{threadId}-{ReadScalar(comment, "id") ?? "0"}",
                    ReadString(Child(comment, "author"), "displayName") ?? string.Empty,
                    content,
                    ReadDate(comment, "publishedDate") ?? DateTime.MinValue));
            }
        }

        return flattened;
    }

    /// <summary>
    /// The PR's CI verdict, from both places Azure DevOps reports one: the
    /// branch-policy evaluations (where an Azure Pipelines build lands, carrying
    /// the build id <c>get_ci_log</c> needs) and the PR statuses an external CI
    /// posts. Non-build policies — reviewer counts, linked work items — are not
    /// CI and are left out of the verdict.
    /// </summary>
    private static (RemotePrCiStatus Status, IReadOnlyList<RemotePrCheck> FailedChecks) ReadCiStatus(
        ResolvedRemoteRepository repo, IReadOnlyList<JsonElement> evaluations, IReadOnlyList<JsonElement> statuses)
    {
        var anyPresent = false;
        var anyPending = false;
        var failed = new List<RemotePrCheck>();

        foreach (var evaluation in evaluations)
        {
            var configuration = Child(evaluation, "configuration");
            if (!string.Equals(ReadString(Child(configuration, "type"), "id"), BuildPolicyTypeId, StringComparison.OrdinalIgnoreCase))
                continue;

            var status = (ReadString(evaluation, "status") ?? string.Empty).ToLowerInvariant();
            if (status is "notapplicable")
                continue;

            anyPresent = true;
            if (status is "queued" or "running")
                anyPending = true;
            else if (status is "rejected" or "broken")
            {
                var buildId = ReadScalar(Child(evaluation, "context"), "buildId");
                failed.Add(new RemotePrCheck(
                    ReadString(Child(configuration, "settings"), "displayName") ?? "Build",
                    status,
                    buildId is null ? null : $"{repo.ApiBase}/_build/results?buildId={buildId}",
                    null,
                    buildId));
            }
        }

        foreach (var status in statuses)
        {
            var state = (ReadString(status, "state") ?? string.Empty).ToLowerInvariant();
            if (state is "" or "notset" or "notapplicable")
                continue;

            anyPresent = true;
            if (state == "pending")
                anyPending = true;
            else if (state is "failed" or "error")
                failed.Add(new RemotePrCheck(
                    ReadString(Child(status, "context"), "name") ?? "status",
                    state,
                    ReadString(status, "targetUrl"),
                    Truncate(ReadString(status, "description"), MaxCheckSummaryLength),
                    null));
        }

        if (failed.Count > 0) return (RemotePrCiStatus.Failed, failed);
        if (!anyPresent) return (RemotePrCiStatus.None, Array.Empty<RemotePrCheck>());
        return (anyPending ? RemotePrCiStatus.Pending : RemotePrCiStatus.Passed, Array.Empty<RemotePrCheck>());
    }

    private async Task<string?> ResolveFailedLogIdAsync(HttpClient http, string buildApi)
    {
        var records = await GetArrayAsync(http, Versioned($"{buildApi}/timeline"), "records");
        var failedLog = records
            .Where(r => (ReadString(r, "result") ?? string.Empty).ToLowerInvariant() is "failed" or "canceled")
            .Select(r => ReadScalar(Child(r, "log"), "id"))
            .LastOrDefault(id => id is not null);
        if (failedLog is not null)
            return failedLog;

        return (await GetArrayAsync(http, Versioned($"{buildApi}/logs"), CollectionProperty))
            .Select(l => ReadScalar(l, "id"))
            .LastOrDefault(id => id is not null);
    }

    private static JsonElement? Child(JsonElement? element, string property)
        => element is { ValueKind: JsonValueKind.Object } && element.Value.TryGetProperty(property, out var value)
            ? value
            : null;

    private static string? ReadString(JsonElement? element, string property)
    {
        var value = Child(element, property);
        return value?.ValueKind == JsonValueKind.String ? value.Value.GetString() : null;
    }

    /// <summary>An id-like field as a string, whether the service sends it as a number or a string.</summary>
    private static string? ReadScalar(JsonElement? element, string property)
    {
        var value = Child(element, property);
        return value?.ValueKind switch
        {
            JsonValueKind.Number => value.Value.GetRawText(),
            JsonValueKind.String => value.Value.GetString(),
            _ => null,
        };
    }

    private static int? ReadNumber(JsonElement? element, string property)
    {
        var value = Child(element, property);
        return value?.ValueKind == JsonValueKind.Number && value.Value.TryGetInt32(out var number) ? number : null;
    }

    private static DateTime? ReadDate(JsonElement? element, string property)
    {
        var value = Child(element, property);
        return value?.ValueKind == JsonValueKind.String && value.Value.TryGetDateTime(out var parsed) ? parsed : null;
    }
}
