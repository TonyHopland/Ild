using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Entities;

namespace ILD.Core.Services.Implementations.RemoteProviders;

/// <summary>
/// Shared scaffolding for HTTP-API remote git providers.
/// GitHub and Forgejo expose the same REST shapes for the bulk of operations —
/// PR creation, comment/status reads, HMAC webhook verification — and only
/// diverge on auth headers, host/api-base resolution, the merge/branch/webhook
/// endpoints, and webhook payload parsing. The identical parts (notably the
/// security-sensitive HMAC check) live here so they cannot drift between
/// providers; the divergent parts are abstract hooks. A provider shaped nothing
/// like Gitea (Azure DevOps) overrides the virtual members wholesale rather than
/// bending its REST surface into this one.
/// </summary>
public abstract partial class RemoteGitProviderAdapterBase : IRemoteGitProviderAdapter
{
    public abstract string ProviderType { get; }
    public virtual int? MaxPullRequestDescriptionLength => null;
    public abstract string WebhookRouteSegment { get; }

    /// <summary>
    /// Header carrying this provider's webhook credential. HMAC-SHA256 for the
    /// providers that keep the default <see cref="VerifyWebhookSignature"/>.
    /// </summary>
    protected abstract string SignatureHeaderName { get; }

    /// <summary>Apply auth/accept/user-agent headers for this provider's API.</summary>
    protected abstract void ApplyHeaders(HttpClient http, RemoteProvider provider);

    /// <summary>Whether a configured provider URL serves the given repo URL.</summary>
    protected abstract bool HostMatches(Uri providerUri, Uri repoUri);

    /// <summary>Build the REST API base URL for a provider instance.</summary>
    protected abstract string BuildApiBase(Uri providerUri);

    public virtual ResolvedRemoteRepository? TryResolve(RemoteProvider provider, Uri repoUri)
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

        var parts = path.Split('/', 2);
        if (parts.Length < 2)
            return null;

        return new ResolvedRemoteRepository(provider, ProviderType, BuildApiBase(providerUri), parts[0], parts[1], this);
    }

    public virtual async Task<RemotePrResult> CreatePullRequestAsync(HttpClient http, ResolvedRemoteRepository repo, string sourceBranch, string targetBranch, string title, string body)
    {
        ApplyHeaders(http, repo.Provider);

        using var resp = await http.PostAsJsonAsync(
            $"{repo.ApiBase}/repos/{repo.Owner}/{repo.Repo}/pulls",
            new { title, body, head = sourceBranch, @base = targetBranch });

        if (!resp.IsSuccessStatusCode)
            return new RemotePrResult(null, null, RemotePrStatus.Open, await DescribeFailureAsync(resp));

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return new RemotePrResult(
            doc.RootElement.GetProperty("url").GetString(),
            doc.RootElement.TryGetProperty("html_url", out var htmlUrl) ? htmlUrl.GetString() : null,
            RemotePrStatus.Open,
            null);
    }

    public virtual async Task<RemotePrResult?> FindOpenPullRequestAsync(HttpClient http, ResolvedRemoteRepository repo, string sourceBranch)
    {
        ApplyHeaders(http, repo.Provider);

        // GitHub narrows by `head=owner:branch`; Gitea-family forges ignore it, so the head is checked on what
        // comes back either way, and the open pull requests are read page by page until the branch turns up.
        for (var page = 1; page <= MaxOpenPullRequestPages; page++)
        {
            using var resp = await http.GetAsync(
                $"{repo.ApiBase}/repos/{repo.Owner}/{repo.Repo}/pulls?state=open&per_page={OpenPullRequestPageSize}"
                + $"&limit={OpenPullRequestPageSize}&page={page}&head={Uri.EscapeDataString($"{repo.Owner}:{sourceBranch}")}");
            if (!resp.IsSuccessStatusCode)
                return null;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return null;
            foreach (var pr in doc.RootElement.EnumerateArray())
            {
                if (!pr.TryGetProperty("head", out var head)
                    || !head.TryGetProperty("ref", out var headRef)
                    || headRef.GetString() != sourceBranch
                    || !pr.TryGetProperty("url", out var url))
                    continue;
                return new RemotePrResult(
                    url.GetString(),
                    pr.TryGetProperty("html_url", out var htmlUrl) ? htmlUrl.GetString() : null,
                    RemotePrStatus.Open,
                    null,
                    pr.TryGetProperty("base", out var target) && target.TryGetProperty("ref", out var targetRef)
                        ? targetRef.GetString()
                        : null);
            }

            if (doc.RootElement.GetArrayLength() < OpenPullRequestPageSize)
                break;
        }
        return null;
    }

    private const int OpenPullRequestPageSize = 50;
    private const int MaxOpenPullRequestPages = 20;

    /// <summary>
    /// "HTTP {code}", plus the forge's message and <c>Retry-After</c> for 429 and
    /// 403: those are the answers that can be rate limits, and a rate limit is
    /// only told from a refusal by that detail.
    /// </summary>
    private static async Task<string> DescribeFailureAsync(HttpResponseMessage resp)
    {
        var code = (int)resp.StatusCode;
        var text = $"HTTP {code}";
        if (code is not (429 or 403))
            return text;

        if (resp.Headers.RetryAfter?.Delta is { } delta)
            text += $" (Retry-After: {(int)Math.Ceiling(delta.TotalSeconds)}s)";
        try
        {
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            if (doc.RootElement.TryGetProperty("message", out var message) && message.GetString() is { Length: > 0 } m)
                text += $": {m}";
        }
        catch (JsonException) { }
        return text;
    }

    public virtual async Task<RemotePrStatus> GetPullRequestStatusAsync(HttpClient http, ResolvedRemoteRepository repo, string prNumber)
    {
        ApplyHeaders(http, repo.Provider);
        using var resp = await http.GetAsync($"{repo.ApiBase}/repos/{repo.Owner}/{repo.Repo}/pulls/{prNumber}");
        if (!resp.IsSuccessStatusCode)
            return RemotePrStatus.Open;

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        if (doc.RootElement.TryGetProperty("merged", out var merged) && merged.GetBoolean())
            return RemotePrStatus.Merged;

        var state = doc.RootElement.GetProperty("state").GetString();
        return state == "closed" ? RemotePrStatus.Closed : RemotePrStatus.Open;
    }

    /// <summary>
    /// How many times <see cref="GetPullRequestSnapshotAsync"/> re-fetches the PR
    /// while its <c>mergeable</c> field is still null. GitHub computes
    /// mergeability asynchronously after a push and reports null in the meantime.
    /// </summary>
    protected virtual int MergeableRetryAttempts => 3;

    /// <summary>Delay between mergeable-unknown retries.</summary>
    protected virtual TimeSpan MergeableRetryDelay => TimeSpan.FromMilliseconds(750);

    /// <summary>
    /// Normalise a provider's review-state string to GitHub's vocabulary
    /// (<c>APPROVED</c>, <c>CHANGES_REQUESTED</c>, <c>DISMISSED</c>, …). GitHub
    /// already uses these; other providers override.
    /// </summary>
    protected virtual string NormalizeReviewState(string? state)
        => (state ?? string.Empty).ToUpperInvariant();

    /// <summary>
    /// Whether the provider says the pull request may not be merged yet for a
    /// reason other than a conflict. GitHub reports it in
    /// <c>mergeable_state</c>: <c>blocked</c> (a required review or check,
    /// branch protection), <c>behind</c>, <c>draft</c>, and <c>unknown</c>
    /// while it is still working mergeability out.
    /// </summary>
    /// <returns>The answer, or null when the provider would not say.</returns>
    protected virtual Task<bool?> IsMergeBlockedAsync(
        HttpClient http, string apiRepo, JsonElement pr, IReadOnlyList<JsonElement> reviews)
        => Task.FromResult<bool?>(ReadString(pr, "mergeable_state")?.ToLowerInvariant() is "blocked" or "behind" or "draft" or "unknown");

    public virtual async Task<RemotePrSnapshot?> GetPullRequestSnapshotAsync(HttpClient http, ResolvedRemoteRepository repo, string prNumber)
    {
        ApplyHeaders(http, repo.Provider);
        var apiRepo = $"{repo.ApiBase}/repos/{repo.Owner}/{repo.Repo}";

        JsonElement pr = default;
        var gotPr = false;
        for (var attempt = 0; attempt < Math.Max(1, MergeableRetryAttempts); attempt++)
        {
            using var resp = await http.GetAsync($"{apiRepo}/pulls/{prNumber}");
            if (!resp.IsSuccessStatusCode)
                return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            pr = doc.RootElement.Clone();
            gotPr = true;

            var closed = string.Equals(ReadString(pr, "state"), "closed", StringComparison.OrdinalIgnoreCase);
            var mergeableKnown = pr.TryGetProperty("mergeable", out var m) && m.ValueKind != JsonValueKind.Null;
            if (closed || mergeableKnown || attempt == Math.Max(1, MergeableRetryAttempts) - 1)
                break;
            await Task.Delay(MergeableRetryDelay);
        }
        if (!gotPr)
            return null;

        var state = ReadString(pr, "state") ?? "open";
        var merged = pr.TryGetProperty("merged", out var mergedEl) && mergedEl.ValueKind == JsonValueKind.True;
        bool? mergeable = pr.TryGetProperty("mergeable", out var mergeableEl)
            ? mergeableEl.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => (bool?)null,
            }
            : null;
        var mergeableState = ReadString(pr, "mergeable_state");
        var headSha = pr.TryGetProperty("head", out var head) ? ReadString(head, "sha") : null;

        var reviews = await ReadAllPagesAsync(http, $"{apiRepo}/pulls/{prNumber}/reviews");
        var (approved, changesRequested, reviewEntries) = ReadReviews(reviews ?? []);
        var (ci, failedChecks, checksRead) = headSha is null
            ? (RemotePrCiStatus.None, Array.Empty<RemotePrCheck>(), true)
            : await ReadCiStatusAsync(http, apiRepo, headSha);
        var mergeBlocked = await IsMergeBlockedAsync(http, apiRepo, pr, reviews ?? []);
        var conversation = await ReadConversationAsync(http, apiRepo, prNumber, reviewEntries);

        return new RemotePrSnapshot(
            ReadString(pr, "title"),
            ReadString(pr, "body"),
            state,
            merged,
            mergeable,
            mergeableState,
            ci,
            failedChecks,
            approved,
            changesRequested,
            conversation,
            DateTime.UtcNow)
        {
            Draft = pr.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True,
            MergeBlocked = mergeBlocked ?? false,
            Unreadable = reviews is null ? "reviews" : !checksRead ? "CI checks" : mergeBlocked is null ? "branch protection" : null,
            HeadSha = headSha,
        };
    }

    private (bool Approved, bool ChangesRequested, List<RemotePrConversationEntry> Reviews) ReadReviews(
        IReadOnlyList<JsonElement> reviews)
    {
        var entries = new List<RemotePrConversationEntry>();
        // A reviewer's stance is their latest *decisive* review (APPROVED /
        // CHANGES_REQUESTED / DISMISSED). COMMENTED and PENDING reviews never
        // change the decision — a comment posted after an approval must NOT drop
        // that approval — and a since-DISMISSED approval no longer counts.
        var latestByUser = new Dictionary<string, (DateTime At, string State)>(StringComparer.OrdinalIgnoreCase);
        foreach (var review in reviews)
        {
            var author = ReadUserLogin(review);
            var normalized = NormalizeReviewState(ReadString(review, "state"));
            var at = ReadDate(review, "submitted_at") ?? DateTime.MinValue;
            if (normalized is "APPROVED" or "CHANGES_REQUESTED" or "DISMISSED"
                && (!latestByUser.TryGetValue(author, out var existing) || at >= existing.At))
                latestByUser[author] = (at, normalized);

            var body = ReadString(review, "body") ?? string.Empty;
            // Keep verdict reviews even when empty so the UI shows approve/reject
            // events; drop content-free "commented" reviews.
            if (!string.IsNullOrWhiteSpace(body) || normalized is "APPROVED" or "CHANGES_REQUESTED")
                entries.Add(new RemotePrConversationEntry("review", author, body, at, normalized));
        }

        var approved = latestByUser.Values.Any(v => v.State == "APPROVED");
        var changesRequested = latestByUser.Values.Any(v => v.State == "CHANGES_REQUESTED");
        return (approved, changesRequested, entries);
    }

    /// <summary>
    /// How much of one check's own output is kept on the snapshot. CI output is
    /// unbounded (a full job log can be megabytes) and every heartbeat tick
    /// persists the snapshot, so each check contributes at most this much; the
    /// link to the check is what takes a reader to the rest. One budget for
    /// every provider, so a snapshot costs the same whoever produced it.
    /// </summary>
    protected const int MaxCheckSummaryLength = 1000;

    /// <summary>
    /// The head commit's CI verdict together with the detail behind a red one:
    /// every failing check run and commit status, flattened into
    /// <see cref="RemotePrCheck"/>. Both are read from the two resources this
    /// already fetches — deliberately no fetch of full job logs, which the
    /// <c>details_url</c> links to instead. <c>Read</c> is false when either
    /// could not be read to its end, and the verdict is then never a pass: a
    /// failed check may be among what is missing.
    /// </summary>
    private async Task<(RemotePrCiStatus Status, IReadOnlyList<RemotePrCheck> FailedChecks, bool Read)> ReadCiStatusAsync(
        HttpClient http, string apiRepo, string headSha)
    {
        var sha = Uri.EscapeDataString(headSha);
        var anyPresent = false;
        var anyPending = false;
        var failed = new List<RemotePrCheck>();

        // Forgejo has no check-runs endpoint and answers 404, which says there are none.
        var (checkRuns, checkRunsFailure) = await ReadPagesAsync(http, $"{apiRepo}/commits/{sha}/check-runs", "check_runs");
        var read = checkRuns is not null || checkRunsFailure == HttpStatusCode.NotFound;

        foreach (var run in checkRuns ?? [])
        {
            anyPresent = true;
            var status = (ReadString(run, "status") ?? string.Empty).ToLowerInvariant();
            var conclusion = (ReadString(run, "conclusion") ?? string.Empty).ToLowerInvariant();
            if (status != "completed")
                anyPending = true;
            else if (conclusion is "failure" or "timed_out" or "cancelled")
            {
                var detailsUrl = ReadString(run, "details_url") ?? ReadString(run, "html_url");
                failed.Add(new RemotePrCheck(
                    ReadString(run, "name") ?? "check",
                    conclusion,
                    detailsUrl,
                    ReadCheckOutput(run),
                    ReadCheckLogId(run, detailsUrl)));
            }
            else if (conclusion is not ("success" or "neutral" or "skipped"))
                anyPending = true;
        }

        // Combined commit status (the legacy statuses API): state is the rollup
        // of all contexts (success | pending | failure | error), and the
        // individual contexts carry the detail for the failing ones.
        var (combined, combinedFailure) = await ReadObjectAsync(http, $"{apiRepo}/commits/{sha}/status");
        read &= combined is not null || combinedFailure == HttpStatusCode.NotFound;
        if (combined.HasValue
            && combined.Value.TryGetProperty("statuses", out var statuses)
            && statuses.ValueKind == JsonValueKind.Array
            && statuses.GetArrayLength() > 0)
        {
            anyPresent = true;
            var rollup = (ReadString(combined.Value, "state") ?? string.Empty).ToLowerInvariant();
            if (rollup is "failure" or "error")
            {
                foreach (var status in statuses.EnumerateArray())
                {
                    // GitHub names an individual context's verdict "state";
                    // Gitea/Forgejo name it "status" and keep "state" for the
                    // combined rollup only. Forgejo has no check-runs endpoint,
                    // so reading just one of the two would leave that provider
                    // with no attributable CI detail at all.
                    var state = (ReadString(status, "state") ?? ReadString(status, "status") ?? string.Empty)
                        .ToLowerInvariant();
                    if (state is "failure" or "error")
                        failed.Add(new RemotePrCheck(
                            ReadString(status, "context") ?? "status",
                            state,
                            ReadString(status, "target_url"),
                            Truncate(ReadString(status, "description"), MaxCheckSummaryLength),
                            ReadId(status)));
                }

                // The rollup is red but no single context claims it (a provider
                // that reports only the aggregate): still a failure, just an
                // unattributed one.
                if (failed.Count == 0)
                    failed.Add(new RemotePrCheck("commit status", rollup, null, null, null));
            }
            else if (rollup == "pending")
                anyPending = true;
        }

        if (failed.Count > 0) return (RemotePrCiStatus.Failed, failed, read);
        if (!read) return (RemotePrCiStatus.Pending, Array.Empty<RemotePrCheck>(), false);
        if (!anyPresent) return (RemotePrCiStatus.None, Array.Empty<RemotePrCheck>(), true);
        return (anyPending ? RemotePrCiStatus.Pending : RemotePrCiStatus.Passed, Array.Empty<RemotePrCheck>(), true);
    }

    /// <summary>
    /// The handle <c>get_ci_log</c> takes for this check. For a GitHub Actions
    /// check run that is the <b>job</b> id, which the logs endpoint keys on and
    /// which is not the check-run id — it is only in the <c>details_url</c>
    /// (<c>…/actions/runs/{run}/job/{job}</c>). Anything else falls back to the
    /// resource's own id, which either works or comes back as "no log here";
    /// null when there is no id at all to offer.
    /// </summary>
    private static string? ReadCheckLogId(JsonElement run, string? detailsUrl)
    {
        if (detailsUrl is not null)
        {
            var marker = detailsUrl.LastIndexOf("/job/", StringComparison.OrdinalIgnoreCase);
            if (marker >= 0)
            {
                var jobId = detailsUrl[(marker + "/job/".Length)..].TrimEnd('/');
                if (jobId.Length > 0 && jobId.All(char.IsAsciiDigit))
                    return jobId;
            }
        }
        return ReadId(run);
    }

    /// <summary>An id field as a string, whether the provider sends it as a number or a string.</summary>
    protected static string? ReadId(JsonElement element, string property = "id")
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var id))
            return null;
        return id.ValueKind switch
        {
            JsonValueKind.Number => id.GetRawText(),
            JsonValueKind.String => id.GetString(),
            _ => null,
        };
    }

    protected static int? ReadInt(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var number)
                ? number
                : null;

    /// <summary>
    /// No log to fetch by default: a provider whose checks are commit statuses
    /// published by an external CI (Woodpecker, Drone, Jenkins) holds neither
    /// the logs nor credentials for the system that does. Saying so plainly is
    /// the answer; GitHub overrides with a real fetch.
    /// </summary>
    public virtual Task<RemoteCiLog> GetCheckLogAsync(
        HttpClient http, ResolvedRemoteRepository repo, string checkId, int tailLines, int offset)
        => Task.FromResult(RemoteCiLog.Unavailable(
            NoExternalLogMessage()));

    private string NoExternalLogMessage()
        => $"No logs available for {ProviderType} — its checks are published by an external CI system this server has no credentials for.";

    /// <summary>No searchable log by default, for the same reason as <see cref="GetCheckLogAsync"/>.</summary>
    public virtual Task<RemoteCiLogSearch> SearchCheckLogAsync(
        HttpClient http, ResolvedRemoteRepository repo, string checkId, Regex pattern, int context)
        => Task.FromResult(RemoteCiLogSearch.Unavailable(
            NoExternalLogMessage()));

    /// <summary>No log to read around a line by default, for the same reason as <see cref="GetCheckLogAsync"/>.</summary>
    public virtual Task<RemoteCiLog> GetCheckLogAroundAsync(
        HttpClient http, ResolvedRemoteRepository repo, string checkId, int line, int lines)
        => Task.FromResult(RemoteCiLog.Unavailable(NoExternalLogMessage()));

    /// <summary>Most matches one search answer reports; the rest are only counted.</summary>
    protected const int MaxSearchMatches = 50;

    /// <summary>
    /// Search a log being streamed, line by line, for <paramref name="pattern"/>.
    /// Holds only the <paramref name="context"/> lines before the current line and
    /// the answer being built, so memory stays bounded however large the log is.
    /// Matches whose context touches or overlaps share one block. The answer stops
    /// growing at <see cref="MaxSearchMatches"/> matches or <see cref="MaxLogChars"/>
    /// characters; matching goes on to the end of the log so the total is exact.
    /// A line that outruns the pattern's match timeout refuses the search.
    /// </summary>
    protected static async Task<RemoteCiLogSearch> SearchAsync(Stream log, Regex pattern, int context)
    {
        context = Math.Max(0, context);

        var blocks = new List<(int Line, StringBuilder Text)>();
        var before = new Queue<(int N, string Text)>();
        StringBuilder? current = null;
        var lastEmitted = 0;
        var pendingAfter = 0;
        var chars = 0;
        var included = 0;
        var totalMatches = 0;
        var full = false;
        var total = 0;

        bool Append(int n, string text)
        {
            var piece = $"{n}: {text}";
            if (chars + piece.Length + 1 > MaxLogChars)
            {
                // Always show something for the first block rather than nothing.
                var room = MaxLogChars - chars - 1;
                if (chars > 0 || room < 16) return false;
                piece = piece[..room];
            }
            if (current!.Length > 0) current.Append('\n');
            current.Append(piece);
            chars += piece.Length + 1;
            lastEmitted = n;
            return true;
        }

        using var reader = new StreamReader(log);
        while (await reader.ReadLineAsync() is { } line)
        {
            total++;
            if (line.Length > MaxLineChars)
                line = line[..MaxLineChars] + "…";

            bool isMatch;
            try { isMatch = pattern.IsMatch(line); }
            catch (RegexMatchTimeoutException)
            {
                return RemoteCiLogSearch.Refuse("pattern too slow — simplify it or use regex=false");
            }

            if (isMatch) totalMatches++;

            if (!full)
            {
                if (isMatch && included >= MaxSearchMatches)
                {
                    full = true;
                    pendingAfter = 0;
                }
                else if (isMatch)
                {
                    // Context lines this match shares with the open block are
                    // already in it; a gap starts a new block. Nothing is added
                    // until the match and its context are known to fit, so a
                    // block never holds context without its match.
                    var fresh = before.Where(b => b.N > lastEmitted).ToList();
                    var need = fresh.Sum(b => b.N.ToString().Length + b.Text.Length + 3) + total.ToString().Length + line.Length + 3;
                    if (chars + need > MaxLogChars)
                    {
                        // The first block still shows its match, without context, rather than nothing.
                        if (chars > 0) { full = true; pendingAfter = 0; continue; }
                        fresh.Clear();
                    }
                    var firstBefore = fresh.Count > 0 ? fresh[0].N : total;
                    if (current is null || firstBefore > lastEmitted + 1)
                    {
                        current = new StringBuilder();
                        blocks.Add((total, current));
                    }
                    foreach (var (n, text) in fresh)
                        Append(n, text);
                    if (Append(total, line))
                    {
                        included++;
                        pendingAfter = context;
                    }
                    else
                    {
                        full = true;
                        pendingAfter = 0;
                    }
                }
                else if (pendingAfter > 0)
                {
                    pendingAfter--;
                    if (!Append(total, line)) { full = true; pendingAfter = 0; }
                }
            }

            if (!full && context > 0)
            {
                before.Enqueue((total, line));
                if (before.Count > context) before.Dequeue();
            }
        }

        if (total == 0)
            return RemoteCiLogSearch.Unavailable("The log for this check is empty.");

        var matches = blocks
            .Select(b => new RemoteCiLogMatch(b.Line, total - b.Line, b.Text.ToString()))
            .ToList();
        var omitted = totalMatches - included;
        return new RemoteCiLogSearch(true, matches, totalMatches, omitted, total, false,
            totalMatches == 0
                ? "No line matches."
                : omitted > 0
                    ? $"{omitted} more match(es) left out — narrow the pattern, or read around a match by passing its line as aroundLine."
                    : null);
    }

    /// <summary>
    /// <paramref name="lines"/> lines of a log being streamed, centred on the 1-based
    /// <paramref name="line"/> and capped at <see cref="MaxLogChars"/> characters. Unlike
    /// <see cref="WindowAsync"/> it is not bound to the end of the log, so any line of
    /// any log is reachable. Memory stays bounded: at most about
    /// <see cref="MaxLogChars"/> characters are held on each side of the requested line
    /// (older lines before it are dropped as they go past, lines after it are not kept
    /// once enough are held), however many lines were asked for.
    /// <see cref="RemoteCiLog.Offset"/> is the distance of the window's last line from the end.
    /// </summary>
    protected static async Task<RemoteCiLog> WindowAroundAsync(Stream log, int line, int lines)
    {
        line = Math.Max(1, line);
        lines = Math.Max(1, lines);
        var first = Math.Max(1, line - lines / 2);
        var last = first + lines - 1;

        var before = new LinkedList<(int N, string Text)>();
        var beforeChars = 0;
        var after = new List<(int N, string Text)>();
        var afterChars = 0;
        var total = 0;
        using var reader = new StreamReader(log);
        while (await reader.ReadLineAsync() is { } text)
        {
            total++;
            if (total < first || total > last) continue;
            if (text.Length > MaxLineChars) text = text[..MaxLineChars] + "…";

            if (total < line)
            {
                before.AddLast((total, text));
                beforeChars += text.Length + 1;
                while (beforeChars > MaxLogChars && before.Count > 1)
                {
                    beforeChars -= before.First!.Value.Text.Length + 1;
                    before.RemoveFirst();
                }
            }
            else if (afterChars <= MaxLogChars)
            {
                after.Add((total, text));
                afterChars += text.Length + 1;
            }
        }

        if (total == 0)
            return EmptyLog();

        var window = before.Concat(after).ToList();
        if (window.Count == 0)
            return new RemoteCiLog(true, string.Empty, 0, 0, total, false,
                $"The log has {total} lines; line {line} is past its end.");

        // Over the character cap, keep the lines nearest the requested one.
        var from = 0;
        var to = window.Count - 1;
        var chars = window.Sum(w => w.Text.Length + 1);
        var centre = Math.Clamp(window.FindIndex(w => w.N >= line), 0, to);
        while (chars > MaxLogChars && from < to)
        {
            if (centre - from >= to - centre) chars -= window[from++].Text.Length + 1;
            else chars -= window[to--].Text.Length + 1;
        }

        var kept = window.Skip(from).Take(to - from + 1).ToArray();
        var startLine = kept[0].N;
        var endLine = kept[^1].N;
        return new RemoteCiLog(true, string.Join("\n", kept.Select(k => k.Text)), kept.Length, total - endLine, total,
            Truncated: startLine > 1 || endLine < total,
            Message: $"Lines {startLine}-{endLine} of {total}.");
    }

    private static RemoteCiLog EmptyLog() => RemoteCiLog.Unavailable("The log for this check is empty.");

    /// <summary>
    /// The requested window of a log being streamed: <paramref name="tailLines"/>
    /// lines ending <paramref name="offset"/> lines from the end, capped at
    /// <see cref="MaxLogChars"/> characters. The cap drops from the front of the
    /// window — the error is at the end — and is reported as
    /// <see cref="RemoteCiLog.Truncated"/> so a caller pages rather than assumes
    /// it saw everything.
    ///
    /// Reads line by line and holds only the lines the window could still need,
    /// never the whole log: a CI log runs to tens of megabytes, and buffering
    /// one to hand back 16k of it costs several times its size in strings. The
    /// whole body is still read — the tail is the point, so there is no stopping
    /// early — but memory stays bounded by
    /// <see cref="MaxRetainedChars"/> however large the log is.
    /// </summary>
    protected static async Task<RemoteCiLog> WindowAsync(Stream log, int tailLines, int offset)
    {
        tailLines = Math.Max(1, tailLines);
        offset = Math.Max(0, offset);

        // The last (tailLines + offset) lines are all the window can be drawn
        // from; anything older is counted and dropped as it goes past.
        var keep = (long)tailLines + offset;
        var retained = new Queue<string>();
        var retainedChars = 0L;
        var total = 0;
        var dropped = false;

        using var reader = new StreamReader(log);
        while (await reader.ReadLineAsync() is { } line)
        {
            total++;
            if (line.Length > MaxLineChars)
                line = line[..MaxLineChars] + "…";

            retained.Enqueue(line);
            retainedChars += line.Length + 1;
            while (retained.Count > keep || retainedChars > MaxRetainedChars)
            {
                retainedChars -= retained.Dequeue().Length + 1;
                dropped = true;
            }
        }

        if (total == 0)
            return EmptyLog();

        // Retained holds the last N lines. Drop the offset region off the end,
        // then the window is what remains (its most recent tailLines).
        var window = retained.ToArray();
        var end = Math.Max(0, window.Length - offset);
        var start = Math.Max(0, end - tailLines);
        window = window[start..end];

        if (window.Length == 0)
            return new RemoteCiLog(true, string.Empty, 0, offset, total,
                Truncated: dropped || offset > 0,
                Message: offset >= total
                    ? $"The log has {total} lines; an offset of {offset} is past its start."
                    : "That far back is beyond what one call can hold — lower the offset.");

        var text = string.Join("\n", window);
        var truncated = text.Length > MaxLogChars;
        if (truncated)
        {
            text = text[^MaxLogChars..];
            // Drop the partial first line so the window starts on a line boundary.
            var firstBreak = text.IndexOf('\n');
            if (firstBreak >= 0) text = text[(firstBreak + 1)..];
        }

        return new RemoteCiLog(
            Available: true,
            Text: text,
            Lines: truncated ? text.Count(c => c == '\n') + 1 : window.Length,
            Offset: offset,
            TotalLines: total,
            // Dropping older lines to stay inside the retention budget means the
            // window starts higher than asked for — the same "there is more, ask
            // again" the character cap reports.
            Truncated: truncated || (dropped && start == 0 && window.Length < tailLines),
            Message: null);
    }

    /// <summary>
    /// Upper bound on one <c>get_ci_log</c> response. A CI log runs to
    /// megabytes; this is a window an agent can read in one turn, and paging
    /// backwards with <c>offset</c> is how it gets the rest.
    /// </summary>
    protected const int MaxLogChars = 16_000;

    /// <summary>
    /// Ceiling on what one read holds in memory while looking for the tail.
    /// Generous enough to page a long way back, small enough that a pathological
    /// log cannot be turned into a memory spike by asking for it.
    /// </summary>
    private const int MaxRetainedChars = 1_000_000;

    /// <summary>
    /// Longest single retained line. Build logs embed minified bundles and
    /// base64 blobs on one line, which would otherwise fill the retention
    /// budget by themselves.
    /// </summary>
    private const int MaxLineChars = 4_000;

    /// <summary>A check run's own report: its output summary, then its longer text.</summary>
    private static string? ReadCheckOutput(JsonElement run)
    {
        if (!run.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Object)
            return null;

        var parts = new[] { ReadString(output, "summary"), ReadString(output, "text") }
            .Where(p => !string.IsNullOrWhiteSpace(p));
        return Truncate(string.Join("\n\n", parts), MaxCheckSummaryLength);
    }

    /// <summary>Trim to <paramref name="max"/> characters, marking the cut; null for anything blank.</summary>
    protected static string? Truncate(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max] + "…";
    }

    private async Task<IReadOnlyList<RemotePrConversationEntry>> ReadConversationAsync(
        HttpClient http, string apiRepo, string prNumber, List<RemotePrConversationEntry> reviews)
    {
        var conversation = new List<RemotePrConversationEntry>(reviews);

        foreach (var c in await GetArrayAsync(http, $"{apiRepo}/issues/{prNumber}/comments"))
            conversation.Add(new RemotePrConversationEntry(
                "comment", ReadUserLogin(c), ReadString(c, "body") ?? string.Empty, ReadDate(c, "created_at") ?? DateTime.MinValue, null));

        foreach (var c in await GetArrayAsync(http, $"{apiRepo}/pulls/{prNumber}/comments"))
            conversation.Add(new RemotePrConversationEntry(
                "review_comment", ReadUserLogin(c), ReadString(c, "body") ?? string.Empty, ReadDate(c, "created_at") ?? DateTime.MinValue, null));

        return conversation.OrderBy(e => e.CreatedAt).ToList();
    }

    /// <summary>
    /// GET a JSON array, returning cloned elements; empty on any failure (404,
    /// non-array). <paramref name="property"/> names the field the array is
    /// wrapped in, for the providers that wrap it (<c>check_runs</c>,
    /// <c>value</c>, <c>records</c>).
    /// </summary>
    protected static async Task<IReadOnlyList<JsonElement>> GetArrayAsync(HttpClient http, string url, string? property = null)
    {
        try
        {
            using var resp = await http.GetAsync(url);
            if (!resp.IsSuccessStatusCode)
                return Array.Empty<JsonElement>();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            if (property is not null)
            {
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(property, out root))
                    return Array.Empty<JsonElement>();
            }
            if (root.ValueKind != JsonValueKind.Array)
                return Array.Empty<JsonElement>();
            return root.EnumerateArray().Select(e => e.Clone()).ToList();
        }
        catch
        {
            return Array.Empty<JsonElement>();
        }
    }

    /// <summary>GET a JSON object, or null with the status the provider answered instead of serving it.</summary>
    protected static async Task<(JsonElement? Value, HttpStatusCode Status)> ReadObjectAsync(HttpClient http, string url)
    {
        using var resp = await http.GetAsync(url);
        if (!resp.IsSuccessStatusCode)
            return (null, resp.StatusCode);
        try
        {
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            return (doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null, resp.StatusCode);
        }
        catch (JsonException)
        {
            return (null, resp.StatusCode);
        }
    }

    /// <summary>GET a JSON object, returning a cloned element; null on any failure.</summary>
    protected static async Task<JsonElement?> GetObjectAsync(HttpClient http, string url)
    {
        try
        {
            using var resp = await http.GetAsync(url);
            if (!resp.IsSuccessStatusCode)
                return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch
        {
            return null;
        }
    }

    protected static string ReadUserLogin(JsonElement element)
        => element.TryGetProperty("user", out var user) ? ReadString(user, "login") ?? string.Empty : string.Empty;

    protected static DateTime? ReadDate(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && value.TryGetDateTime(out var dt)
            ? dt
            : null;

    protected static string? ReadString(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value))
            return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    /// <summary>
    /// How much of one review item's prose the ledger carries. A suppressed
    /// finding runs to several hundred characters and a review can hold a dozen
    /// of them; the same budget a check's own output gets, for the same reason.
    /// </summary>
    protected const int MaxReviewItemLength = MaxCheckSummaryLength;

    /// <summary>
    /// No review ledger by default. The shape it is assembled from is GitHub's,
    /// not this base class's "GitHub and Gitea agree" middle ground: a Forgejo
    /// 9.0.3 (Gitea 1.22.0 API) instance has no
    /// <c>pulls/{index}/comments</c> collection at all — its review comments
    /// hang off <c>pulls/{index}/reviews/{id}/comments</c>, one request per
    /// review — and no reply route. Inheriting the GitHub read there would 404
    /// on every tick and report an outage for something simply not implemented,
    /// so the honest answer is that the ledger is not supported, the same
    /// degradation <see cref="GetCheckLogAsync"/> and
    /// <see cref="ResolveReviewThreadAsync"/> already give.
    /// </summary>
    public virtual Task<RemotePrReviewLedger> GetPullRequestReviewLedgerAsync(
        HttpClient http, ResolvedRemoteRepository repo, string prNumber)
        => Task.FromResult(RemotePrReviewLedger.Unavailable(
            $"Reading a pull request's review is not supported for {ProviderType} — its API has no pull-request review-comment collection to read one from."));

    /// <summary>
    /// The ledger as GitHub's REST API serves it, for adapters whose API is that
    /// shape: the submitted reviews (whose bodies also carry the findings that
    /// never became threads), the inline review comments, and the comments on
    /// the pull request itself. Inline comments take <c>original_commit_id</c>
    /// and <c>original_line</c> — the commit and line the reviewer wrote against
    /// — because <c>commit_id</c>/<c>line</c> drift as the branch moves, and the
    /// per-head repeat suppression keys on what was reviewed.
    /// </summary>
    protected async Task<RemotePrReviewLedger> ReadRestReviewLedgerAsync(
        HttpClient http, ResolvedRemoteRepository repo, string prNumber)
    {
        ApplyHeaders(http, repo.Provider);
        var apiRepo = $"{repo.ApiBase}/repos/{repo.Owner}/{repo.Repo}";

        // Deliberately not GetObjectAsync: a forge that will not answer at all
        // must reach the caller as "could not read", not as an empty review.
        using var prResp = await http.GetAsync($"{apiRepo}/pulls/{prNumber}");
        if (!prResp.IsSuccessStatusCode)
            return RemotePrReviewLedger.Unavailable(
                $"Could not read pull request #{prNumber} from {ProviderType} (HTTP {(int)prResp.StatusCode}).");
        using var prDoc = JsonDocument.Parse(await prResp.Content.ReadAsStringAsync());
        var headSha = prDoc.RootElement.TryGetProperty("head", out var head) ? ReadString(head, "sha") : null;

        // Every one of these is paged. A forge serves 30 per page by default,
        // oldest first, so on a busy pull request the NEWEST comments are the
        // ones that fall off page one — which is this feature's founding bug in
        // a new form: they would never enter the ledger, never be delivered, and
        // never fire the edge.
        var reviewPages = await ReadAllPagesAsync(http, $"{apiRepo}/pulls/{prNumber}/reviews");
        if (reviewPages is null)
            return RemotePrReviewLedger.Unavailable(
                $"Could not read the reviews on pull request #{prNumber} from {ProviderType}.");

        var reviews = new List<RemotePrReviewSummary>();
        var items = new List<RemotePrReviewItem>();
        foreach (var review in reviewPages)
        {
            var body = ReadString(review, "body");
            var summary = new RemotePrReviewSummary(
                ReadId(review) ?? string.Empty,
                NormalizeReviewState(ReadString(review, "state")),
                body,
                ReadString(review, "commit_id"),
                ReadDate(review, "submitted_at") ?? DateTime.MinValue,
                ReadUserLogin(review),
                PrReviewBodyParser.IsIncomplete(body));
            reviews.Add(summary);
            foreach (var suppressed in PrReviewBodyParser.Suppressed(summary))
                items.Add(suppressed with { Body = Truncate(suppressed.Body, MaxReviewItemLength) ?? suppressed.Body });
        }

        var comments = await ReadAllPagesAsync(http, $"{apiRepo}/pulls/{prNumber}/comments");
        if (comments is null)
            return RemotePrReviewLedger.Unavailable(
                $"Could not read the review comments on pull request #{prNumber} from {ProviderType}.");

        var threads = await GetReviewThreadsAsync(http, repo, prNumber);
        if (threads is null)
            return RemotePrReviewLedger.Unavailable(
                $"Could not read the review threads on pull request #{prNumber} from {ProviderType}.");

        var threadByComment = new Dictionary<string, RemotePrReviewThread>(StringComparer.Ordinal);
        foreach (var thread in threads)
            foreach (var commentId in thread.CommentIds)
                threadByComment[commentId] = thread;
        var replyRoots = ReplyRoots(comments);

        foreach (var comment in comments)
        {
            var id = ReadId(comment);
            if (id is null) continue;
            var thread = threadByComment.GetValueOrDefault(id);
            items.Add(new RemotePrReviewItem(
                "review",
                id,
                thread?.ThreadId ?? replyRoots.GetValueOrDefault(id, id),
                ReadId(comment, "pull_request_review_id"),
                ReadString(comment, "path"),
                ReadInt(comment, "original_line") ?? ReadInt(comment, "line"),
                Truncate(ReadString(comment, "body"), MaxReviewItemLength) ?? string.Empty,
                ReadUserLogin(comment),
                ReadString(comment, "original_commit_id") ?? ReadString(comment, "commit_id"),
                ReadDate(comment, "created_at") ?? DateTime.MinValue,
                thread?.Resolved ?? false,
                PrCommentMarker.IsStamped(ReadString(comment, "body"))));
        }

        var issueComments = await ReadAllPagesAsync(http, $"{apiRepo}/issues/{prNumber}/comments");
        if (issueComments is null)
            return RemotePrReviewLedger.Unavailable(
                $"Could not read the comments on pull request #{prNumber} from {ProviderType}.");

        foreach (var comment in issueComments)
        {
            var id = ReadId(comment);
            if (id is null) continue;
            items.Add(new RemotePrReviewItem(
                "issue",
                id,
                ThreadId: null,
                ReviewId: null,
                Path: null,
                Line: null,
                Truncate(ReadString(comment, "body"), MaxReviewItemLength) ?? string.Empty,
                ReadUserLogin(comment),
                headSha,
                ReadDate(comment, "created_at") ?? DateTime.MinValue,
                Resolved: false,
                PrCommentMarker.IsStamped(ReadString(comment, "body"))));
        }

        return new RemotePrReviewLedger(reviews, items, headSha, null);
    }

    /// <summary>Items asked for per page — GitHub's maximum, and what Gitea honours as <c>limit</c>.</summary>
    private const int ListPageSize = 100;

    /// <summary>
    /// Ceiling on the page walk, so a pathological pull request cannot hold the
    /// heartbeat open. Far more items than any reviewed pull request carries.
    /// </summary>
    private const int MaxListPages = 20;

    /// <summary>
    /// Every page of a paged REST collection, or null when the forge would not
    /// serve one. Deliberately not <see cref="GetArrayAsync"/>: that swallows a
    /// failure into an empty array, which here is indistinguishable from "the
    /// last page", and a ledger silently missing its tail is the very failure
    /// this feature exists to stop. A null instead reaches the caller as
    /// "could not read", and an unreadable ledger changes no delivery state.
    ///
    /// Both spellings of the size go out — GitHub reads <c>per_page</c>,
    /// Gitea/Forgejo read <c>limit</c>, and each ignores the other's — but a
    /// short page is NOT taken as the end on its own, because a forge is free to
    /// cap what it was asked for: Gitea clamps to its <c>MAX_RESPONSE_ITEMS</c>,
    /// 50 by default, so "shorter than the 100 I wanted" is its every page. The
    /// walk follows the <c>Link</c> header's <c>rel="next"</c> where there is
    /// one. Forgejo's review list caps its pages and sends no <c>Link</c>, only
    /// <c>X-Total-Count</c>, so without a <c>Link</c> the walk goes on until
    /// that many are read; a short page decides only when neither is sent.
    /// </summary>
    protected static async Task<IReadOnlyList<JsonElement>?> ReadAllPagesAsync(HttpClient http, string url)
        => (await ReadPagesAsync(http, url)).Items;

    /// <summary>
    /// <see cref="ReadAllPagesAsync"/>, for a collection wrapped in <paramref name="property"/>
    /// and for a caller that must tell "there is no such collection" from "it could not be read":
    /// when the items are null, the status is what the page that failed answered.
    /// </summary>
    private static async Task<(IReadOnlyList<JsonElement>? Items, HttpStatusCode Status)> ReadPagesAsync(
        HttpClient http, string url, string? property = null)
    {
        var status = HttpStatusCode.OK;
        var all = new List<JsonElement>();
        var separator = url.Contains('?', StringComparison.Ordinal) ? '&' : '?';

        for (var page = 1; page <= MaxListPages; page++)
        {
            using var resp = await http.GetAsync($"{url}{separator}per_page={ListPageSize}&limit={ListPageSize}&page={page}");
            status = resp.StatusCode;
            if (!resp.IsSuccessStatusCode)
                return (null, status);

            List<JsonElement> batch;
            try
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                var items = doc.RootElement;
                if (property is not null && (items.ValueKind != JsonValueKind.Object || !items.TryGetProperty(property, out items)))
                    return (null, status);
                if (items.ValueKind != JsonValueKind.Array)
                    return (null, status);
                batch = items.EnumerateArray().Select(e => e.Clone()).ToList();
            }
            catch (JsonException)
            {
                return (null, status);
            }

            all.AddRange(batch);
            if (batch.Count == 0)
                return (all, status);

            var link = resp.Headers.TryGetValues("Link", out var values) ? string.Join(",", values) : null;
            if (link is not null)
            {
                if (!HasNextPage(link)) return (all, status);
            }
            else if (TotalCount(resp) is { } total ? all.Count >= total : batch.Count < ListPageSize)
            {
                return (all, status);
            }
        }

        // Falling out of the loop means the forge was still offering a next page
        // at the ceiling. Returning what we have would be the founding bug with
        // a bigger number on it: the tail a forge serves last is the NEWEST
        // comments, so a pull request past 2,000 entries would report a valid
        // ledger that can never deliver its most recent review. "Could not read"
        // is the honest answer, and it changes no delivery state.
        return (null, status);
    }

    private static int? TotalCount(HttpResponseMessage response)
        => response.Headers.TryGetValues("X-Total-Count", out var values) && int.TryParse(values.FirstOrDefault(), out var total) ? total : null;

    /// <summary>Whether a <c>Link</c> header offers a next page (RFC 5988, as both forge families send it).</summary>
    private static bool HasNextPage(string link)
        => link.Contains("rel=\"next\"", StringComparison.OrdinalIgnoreCase)
            || link.Contains("rel=next", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The provider's own review threads, when it has a thread concept to report
    /// (GitHub, over GraphQL). Empty by default, which leaves every comment keyed
    /// by the root of its reply chain and no thread reported as resolved — that
    /// is a provider with nothing to say, and it is not the same answer as null,
    /// which means the provider HAS threads and they could not be read.
    /// </summary>
    protected virtual Task<IReadOnlyList<RemotePrReviewThread>?> GetReviewThreadsAsync(
        HttpClient http, ResolvedRemoteRepository repo, string prNumber)
        => Task.FromResult<IReadOnlyList<RemotePrReviewThread>?>(Array.Empty<RemotePrReviewThread>());

    /// <summary>Each inline comment's root comment, walking <c>in_reply_to_id</c> back up the chain.</summary>
    private static Dictionary<string, string> ReplyRoots(IReadOnlyList<JsonElement> comments)
    {
        var parents = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var comment in comments)
        {
            var id = ReadId(comment);
            var parent = ReadId(comment, "in_reply_to_id");
            if (id is not null && parent is not null)
                parents[id] = parent;
        }

        var roots = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in parents.Keys)
        {
            var root = id;
            // Bounded by the chain's length; a provider that ever reported a
            // cycle would otherwise hang the heartbeat.
            for (var hops = 0; hops < parents.Count && parents.TryGetValue(root, out var parent); hops++)
                root = parent;
            roots[id] = root;
        }

        return roots;
    }

    /// <summary>
    /// No thread reply by default, for the same reason as the ledger: the
    /// <c>comments/{id}/replies</c> route is GitHub's, and a Gitea-family API
    /// has nothing of the shape. Saying so beats posting into a 404.
    /// </summary>
    public virtual Task<RemotePrWriteResult> ReplyToReviewThreadAsync(
        HttpClient http, ResolvedRemoteRepository repo, string prNumber, string commentId, string body)
        => Task.FromResult(new RemotePrWriteResult(
            false, null, $"Replying to a review thread is not supported for {ProviderType} — its API has no reply route on a review comment."));

    /// <summary>A reply as GitHub's REST API takes one, for adapters of that shape.</summary>
    protected async Task<RemotePrWriteResult> PostRestThreadReplyAsync(
        HttpClient http, ResolvedRemoteRepository repo, string prNumber, string commentId, string body)
    {
        ApplyHeaders(http, repo.Provider);
        using var resp = await http.PostAsJsonAsync(
            $"{repo.ApiBase}/repos/{repo.Owner}/{repo.Repo}/pulls/{prNumber}/comments/{Uri.EscapeDataString(commentId)}/replies",
            new { body });
        if (!resp.IsSuccessStatusCode)
            return new RemotePrWriteResult(false, null, $"The reply was refused by {ProviderType} (HTTP {(int)resp.StatusCode}).");

        return new RemotePrWriteResult(true, await PrCommentHelper.ReadCreatedIdAsync(resp), null);
    }

    /// <summary>
    /// Whether this provider can mark a review thread resolved at all. Asked
    /// before an agent queues a resolve, so it is told "not supported" there and
    /// then rather than being answered "queued" for something that can never
    /// happen.
    /// </summary>
    public virtual bool SupportsThreadResolution => false;

    /// <summary>
    /// No thread resolution by default: outside GitHub's GraphQL API a review
    /// thread is not a resolvable object, so saying so is the answer — the same
    /// degradation <see cref="GetCheckLogAsync"/> uses.
    /// </summary>
    public virtual Task<RemotePrWriteResult> ResolveReviewThreadAsync(
        HttpClient http, ResolvedRemoteRepository repo, string prNumber, string threadId)
        => Task.FromResult(new RemotePrWriteResult(
            false, null, $"Resolving review threads is not supported by {ProviderType} — its API has no thread to resolve."));

    public Task UnregisterWebhookAsync(HttpClient http, ResolvedRemoteRepository repo, string callbackUrl)
        => Task.CompletedTask;

    public virtual Task<RemotePrWriteResult> CreatePullRequestCommentAsync(HttpClient http, ResolvedRemoteRepository repo, string prNumber, string body)
        => PrCommentHelper.CreatePullRequestCommentAsync(http, repo, prNumber, body, ApplyHeaders);

    public async Task<ConnectionTestResult> TestConnectionAsync(HttpClient http, RemoteProvider provider, CancellationToken ct)
    {
        if (!Uri.TryCreate(provider.Url, UriKind.Absolute, out var providerUri)
            || (providerUri.Scheme != Uri.UriSchemeHttp && providerUri.Scheme != Uri.UriSchemeHttps))
            return new ConnectionTestResult(
                ConnectionTestOutcome.Misconfigured,
                $"The base URL '{provider.Url}' is not an absolute http(s) URL.",
                null);

        if (SendsApiKeyAsTyped && FirstUnsendable(provider.ApiKey) is { } unsendable)
            return new ConnectionTestResult(
                ConnectionTestOutcome.Misconfigured,
                "The API key contains a character that cannot be sent in a request header — a line break or a non-ASCII character such as a non-breaking space or a curly quote. Enter it again.",
                $"The key contains U+{(int)unsendable:X4}.");

        var host = providerUri.Authority;
        HttpStatusCode status;
        string body;
        try
        {
            ApplyHeaders(http, provider);
            using var resp = await http.GetAsync(IdentityUrl(providerUri), ct);
            status = resp.StatusCode;
            // Decoded as UTF-8 whatever charset the forge claims: an unknown
            // charset makes ReadAsStringAsync throw, and this is only evidence.
            body = Encoding.UTF8.GetString(await resp.Content.ReadAsByteArrayAsync(ct));
        }
        catch (HttpRequestException ex)
        {
            return new ConnectionTestResult(ConnectionTestOutcome.Unreachable, $"Could not reach {host}.", MessageChain(ex));
        }

        var evidence = $"HTTP {(int)status} {status}\n{body}";
        if (string.IsNullOrEmpty(provider.ApiKey)
            && ((int)status is >= 200 and < 300 || status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
            return new ConnectionTestResult(ConnectionTestOutcome.MissingApiKey, $"Reached {host}, but no API key is set.", evidence);

        if (RejectsCredentials(status))
            return new ConnectionTestResult(ConnectionTestOutcome.InvalidApiKey, $"{host} rejected the API key.", evidence);

        switch (status)
        {
            case HttpStatusCode.Forbidden:
                return new ConnectionTestResult(
                    ConnectionTestOutcome.AccessDenied,
                    $"{host} accepted the API key but refused the request — check its scopes, SSO authorisation or rate limit.",
                    evidence);
            case HttpStatusCode.NotFound:
                return new ConnectionTestResult(
                    ConnectionTestOutcome.NotFound,
                    $"There is no {ProviderType} API at {provider.Url} — check the URL and the provider type.",
                    evidence);
        }

        if ((int)status is < 200 or >= 300)
            return new ConnectionTestResult(ConnectionTestOutcome.Error, $"{host} answered with HTTP {(int)status}.", evidence);

        var identity = ReadIdentityOrNull(body);
        return string.IsNullOrWhiteSpace(identity)
            ? new ConnectionTestResult(ConnectionTestOutcome.Error, $"{host} answered, but did not name a {ProviderType} account.", evidence)
            : new ConnectionTestResult(ConnectionTestOutcome.Ok, $"Signed in to {host} as {identity}.", null);
    }

    /// <summary>The "who am I" endpoint for a provider instance.</summary>
    protected virtual string IdentityUrl(Uri providerUri) => BuildApiBase(providerUri) + "/user";

    /// <summary>The account name in the <see cref="IdentityUrl"/> response.</summary>
    protected virtual string? ReadIdentity(JsonElement root) => ReadString(root, "login");

    /// <summary>Whether this status means the forge refused the credentials themselves.</summary>
    protected virtual bool RejectsCredentials(HttpStatusCode status) => status == HttpStatusCode.Unauthorized;

    /// <summary>
    /// Whether <see cref="ApplyHeaders"/> puts the API key into the Authorization
    /// header as typed, so .NET refuses to send one it cannot carry.
    /// </summary>
    protected virtual bool SendsApiKeyAsTyped => true;

    /// <summary>
    /// The first character .NET refuses in a header value: CR, LF and NUL are
    /// rejected when the header is built, anything outside ASCII when it is sent.
    /// </summary>
    private static char? FirstUnsendable(string? key)
    {
        foreach (var c in key ?? string.Empty)
            if (c is '\r' or '\n' or '\0' || c > '\u007F')
                return c;
        return null;
    }

    private string? ReadIdentityOrNull(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return ReadIdentity(doc.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string MessageChain(Exception ex)
    {
        var messages = new List<string>();
        for (var e = ex; e is not null; e = e.InnerException)
            messages.Add(e.Message);
        return string.Join(" → ", messages.Distinct());
    }

    public virtual bool VerifyWebhookSignature(string body, IReadOnlyDictionary<string, string> headers, string secret)
        => VerifyHmacSha256(body, GetHeader(headers, SignatureHeaderName), secret);

    public abstract Task<bool> MergePullRequestAsync(HttpClient http, ResolvedRemoteRepository repo, string prNumber, string? expectedHeadSha = null);

    /// <summary>The commit the pull request's head is at right now, or null if it cannot be read.</summary>
    protected virtual async Task<string?> ReadHeadShaAsync(HttpClient http, ResolvedRemoteRepository repo, string prNumber)
    {
        var pr = await GetObjectAsync(http, $"{repo.ApiBase}/repos/{repo.Owner}/{repo.Repo}/pulls/{prNumber}");
        return pr is { } p && p.TryGetProperty("head", out var head) ? ReadString(head, "sha") : null;
    }

    /// <summary>
    /// After a refused merge that named <paramref name="expected"/>: throws if the head has moved on,
    /// so the refusal is not mistaken for a merge the forge could not do.
    /// </summary>
    protected async Task ThrowIfHeadMovedAsync(HttpClient http, ResolvedRemoteRepository repo, string prNumber, string? expected)
    {
        if (expected is null)
            return;
        var current = await ReadHeadShaAsync(http, repo, prNumber);
        if (current is not null && !string.Equals(current, expected, StringComparison.OrdinalIgnoreCase))
            throw new RemoteHeadMovedException(expected, current);
    }

    /// <summary>A refused merge: <see cref="RemoteMergeRefusedException"/> with the forge's own words when it gave any, else false.</summary>
    protected static async Task<bool> RefusedMergeAsync(HttpResponseMessage resp)
        => await ReadRefusalAsync(resp) is { } refusal ? throw new RemoteMergeRefusedException(refusal) : false;

    /// <summary>The <c>message</c> of a JSON error answer, or null when the forge gave none.</summary>
    protected static async Task<string?> ReadRefusalAsync(HttpResponseMessage resp)
    {
        try
        {
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var message = ReadString(doc.RootElement, "message")?.Trim();
            if (string.IsNullOrEmpty(message))
                return null;
            return message.Length <= MaxRefusalLength ? message : message[..MaxRefusalLength];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private const int MaxRefusalLength = 500;

    /// <summary>
    /// Cancel the auto-merge an earlier version of ILD turned on. True when the provider no longer has it armed, including
    /// when it was already off; false when that could not be learned.
    /// </summary>
    public abstract Task<bool> DisablePullRequestAutoMergeAsync(HttpClient http, ResolvedRemoteRepository repo, string prNumber);
    public abstract Task RegisterWebhookAsync(HttpClient http, ResolvedRemoteRepository repo, string callbackUrl);
    public abstract Task<bool> DeleteBranchAsync(HttpClient http, ResolvedRemoteRepository repo, string branchName);
    public abstract WebhookPayload? ParseWebhookPayload(string body, IReadOnlyDictionary<string, string> headers);

    protected static string? GetHeader(IReadOnlyDictionary<string, string> headers, string name)
        => headers.TryGetValue(name, out var value) ? value : null;

    protected static bool VerifyHmacSha256(string body, string? signature, string? secret)
    {
        if (string.IsNullOrEmpty(signature) || string.IsNullOrEmpty(secret))
            return false;

        var normalized = signature.StartsWith("sha256=", StringComparison.OrdinalIgnoreCase)
            ? signature["sha256=".Length..]
            : signature;

        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var expected = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(body))).ToLowerInvariant();
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(normalized.ToLowerInvariant()),
            Encoding.UTF8.GetBytes(expected));
    }
}
