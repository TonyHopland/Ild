using ILD.Tests.Fakes;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Executors;
using ILD.Core.Services.Implementations.RemoteProviders;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.DTOs;
using ILD.Data.Entities;

namespace ILD.Tests;

public class RemoteProviderServiceTests
{
    private static RemoteProviderService CreateService(TestDb db, HttpMessageHandler handler)
        => new(
            db.Providers,
            new IRemoteGitProviderAdapter[]
            {
                new ForgejoRemoteGitProviderAdapter(),
                new GitHubRemoteGitProviderAdapter(),
                new AzureDevOpsRemoteGitProviderAdapter(),
            },
            new HttpClient(handler));

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(Clone(request));
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"url\":\"https://example.test/api/pr/1\",\"html_url\":\"https://example.test/pr/1\"}", Encoding.UTF8, "application/json"),
            };

            return Task.FromResult(response);
        }

        private static HttpRequestMessage Clone(HttpRequestMessage request)
        {
            var clone = new HttpRequestMessage(request.Method, request.RequestUri);
            foreach (var header in request.Headers)
                clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
            return clone;
        }
    }

    private static void AddGitHub(TestDb db)
    {
        db.Context.RemoteProviders.Add(new RemoteProvider
        {
            Id = Guid.NewGuid(),
            Name = "github",
            Type = "GitHub",
            Url = "https://github.com",
            ApiKey = "k",
        });
        db.Context.SaveChanges();
    }

    [Fact]
    public async Task GetPullRequestSnapshotAsync_aggregates_pr_reviews_ci_and_conversation()
    {
        using var db = new TestDb();
        AddGitHub(db);

        var handler = new RoutingHttpHandler()
            .Map(u => u.Contains("/pulls/7/reviews"), () =>
                "[{\"user\":{\"login\":\"alice\"},\"state\":\"APPROVED\",\"body\":\"lgtm\",\"submitted_at\":\"2026-01-01T00:00:00Z\"}]")
            .Map(u => u.Contains("/pulls/7/comments"), () =>
                "[{\"user\":{\"login\":\"carol\"},\"body\":\"inline\",\"created_at\":\"2026-01-03T00:00:00Z\"}]")
            .Map(u => u.Contains("/issues/7/comments"), () =>
                "[{\"user\":{\"login\":\"bob\"},\"body\":\"hi\",\"created_at\":\"2026-01-02T00:00:00Z\"}]")
            .Map(u => u.Contains("/check-runs"), () =>
                "{\"check_runs\":[{\"status\":\"completed\",\"conclusion\":\"failure\"}]}")
            .Map(u => u.Contains("/commits/abc/status"), () => "{\"state\":\"success\",\"statuses\":[]}")
            .Map(u => u.EndsWith("/pulls/7", StringComparison.Ordinal), () =>
                "{\"title\":\"My PR\",\"body\":\"desc\",\"state\":\"open\",\"merged\":false,\"mergeable\":true,\"mergeable_state\":\"clean\",\"head\":{\"sha\":\"abc\"}}");

        var snapshot = await CreateService(db, handler)
            .GetPullRequestSnapshotAsync("https://github.com/team/repo", "7");

        Assert.NotNull(snapshot);
        Assert.Equal("My PR", snapshot!.Title);
        Assert.Equal("open", snapshot.State);
        Assert.False(snapshot.Merged);
        Assert.True(snapshot.Mergeable);
        Assert.True(snapshot.Approved);
        Assert.False(snapshot.ChangesRequested);
        Assert.Equal(RemotePrCiStatus.Failed, snapshot.Ci);
        // review (Jan 1) < issue comment (Jan 2) < review comment (Jan 3).
        Assert.Equal(3, snapshot.Conversation.Count);
        Assert.Equal("review", snapshot.Conversation[0].Kind);
        Assert.Equal("comment", snapshot.Conversation[1].Kind);
        Assert.Equal("review_comment", snapshot.Conversation[2].Kind);
        Assert.Equal("abc", snapshot.HeadSha);
    }

    /// <summary>
    /// Whether ILD's AutoMerge fallback may merge rests on these two: GitHub
    /// says a missing required review or branch protection through
    /// mergeable_state, and anything it has not called mergeable means wait.
    /// A conflict is not a block — it has its own reading.
    /// </summary>
    [Theory]
    [InlineData("false", "clean", false, false)]
    [InlineData("true", "draft", true, true)]
    [InlineData("false", "blocked", false, true)]
    [InlineData("false", "BLOCKED", false, true)]
    [InlineData("false", "behind", false, true)]
    [InlineData("false", "unknown", false, true)]
    [InlineData("false", "unstable", false, false)]
    [InlineData("false", "dirty", false, false)]
    public async Task GetPullRequestSnapshotAsync_github_reads_draft_and_whether_the_merge_is_blocked(
        string draft, string mergeableState, bool expectedDraft, bool expectedBlocked)
    {
        using var db = new TestDb();
        AddGitHub(db);

        var handler = new RoutingHttpHandler()
            .Map(u => u.Contains("/reviews") || u.Contains("/comments"), () => "[]")
            .Map(u => u.Contains("/check-runs"), () => "{\"check_runs\":[{\"status\":\"completed\",\"conclusion\":\"success\"}]}")
            .Map(u => u.Contains("/commits/abc/status"), () => "{\"state\":\"success\",\"statuses\":[]}")
            .Map(u => u.EndsWith("/pulls/7", StringComparison.Ordinal), () =>
                "{\"state\":\"open\",\"merged\":false,\"draft\":" + draft + ",\"mergeable\":true,"
                + "\"mergeable_state\":\"" + mergeableState + "\",\"head\":{\"sha\":\"abc\"}}");

        var snapshot = await CreateService(db, handler)
            .GetPullRequestSnapshotAsync("https://github.com/team/repo", "7");

        Assert.Equal(expectedDraft, snapshot!.Draft);
        Assert.Equal(expectedBlocked, snapshot.MergeBlocked);
    }

    private const string GreenPull = "{\"state\":\"open\",\"merged\":false,\"mergeable\":true,\"mergeable_state\":\"clean\",\"head\":{\"sha\":\"abc\"},\"base\":{\"ref\":\"release/1.0\"}}";
    private const string GreenRun = "{\"status\":\"completed\",\"conclusion\":\"success\"}";

    /// <summary>One page of a list served the way a forge does: what was asked for, and a Link to the next page while there is one.</summary>
    private static HttpResponseMessage PageOf(string url, IReadOnlyList<string> items, string? property = null)
    {
        var query = new Uri(url).Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=')).ToDictionary(p => p[0], p => p[1]);
        var size = query.TryGetValue("per_page", out var asked) ? int.Parse(asked) : 30;
        var page = query.TryGetValue("page", out var number) ? int.Parse(number) : 1;
        var list = "[" + string.Join(",", items.Skip((page - 1) * size).Take(size)) + "]";
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(property is null ? list : "{\"" + property + "\":" + list + "}", Encoding.UTF8, "application/json"),
        };
        if (page * size < items.Count)
            response.Headers.TryAddWithoutValidation("Link", "<https://example.test/x>; rel=\"next\"");
        return response;
    }

    private static RoutingHttpHandler GreenGitHubPull() => new RoutingHttpHandler()
        .Map(u => u.Contains("/reviews") || u.Contains("/comments"), () => "[]")
        .Map(u => u.Contains("/check-runs"), () => "{\"check_runs\":[" + GreenRun + "]}")
        .Map(u => u.Contains("/commits/abc/status"), () => "{\"state\":\"success\",\"statuses\":[]}")
        .Map(u => u.EndsWith("/pulls/7", StringComparison.Ordinal), () => GreenPull);

    private static async Task<RemotePrSnapshot> GitHubSnapshotAsync(RoutingHttpHandler handler)
    {
        using var db = new TestDb();
        AddGitHub(db);
        return (await CreateService(db, handler).GetPullRequestSnapshotAsync("https://github.com/team/repo", "7"))!;
    }

    [Theory]
    [InlineData(30)]
    [InlineData(150)]
    public async Task GetPullRequestSnapshotAsync_sees_a_rejection_that_comes_after_many_reviews(int earlier)
    {
        var reviews = Enumerable.Repeat("{\"user\":{\"login\":\"bot\"},\"state\":\"COMMENTED\",\"body\":\"\",\"submitted_at\":\"2026-01-01T00:00:00Z\"}", earlier)
            .Append("{\"user\":{\"login\":\"alice\"},\"state\":\"CHANGES_REQUESTED\",\"body\":\"no\",\"submitted_at\":\"2026-01-02T00:00:00Z\"}").ToList();

        var snapshot = await GitHubSnapshotAsync(GreenGitHubPull().MapUrl(u => u.Contains("/pulls/7/reviews"), u => PageOf(u, reviews)));

        Assert.True(snapshot.ChangesRequested);
        Assert.False(PrMergeGate.MayMerge(snapshot));
    }

    [Theory]
    [InlineData(30)]
    [InlineData(150)]
    public async Task GetPullRequestSnapshotAsync_sees_a_failed_check_that_comes_after_many_passed_ones(int earlier)
    {
        var runs = Enumerable.Repeat(GreenRun, earlier).Append("{\"name\":\"e2e\",\"status\":\"completed\",\"conclusion\":\"failure\"}").ToList();

        var snapshot = await GitHubSnapshotAsync(GreenGitHubPull().MapUrl(u => u.Contains("/check-runs"), u => PageOf(u, runs, "check_runs")));

        Assert.Equal(RemotePrCiStatus.Failed, snapshot.Ci);
        Assert.Equal("e2e", Assert.Single(snapshot.FailedChecks).Name);
    }

    [Theory]
    [InlineData("/pulls/7/reviews", "reviews")]
    [InlineData("/check-runs", "CI checks")]
    [InlineData("/commits/abc/status", "CI checks")]
    public async Task GetPullRequestSnapshotAsync_that_cannot_read_everything_a_merge_rests_on_does_not_allow_one(string path, string missing)
    {
        Assert.True(PrMergeGate.MayMerge(await GitHubSnapshotAsync(GreenGitHubPull())));

        var snapshot = await GitHubSnapshotAsync(GreenGitHubPull().MapUrl(u => u.Contains(path), _ => new HttpResponseMessage(HttpStatusCode.BadGateway)));

        Assert.Equal(missing, snapshot.Unreadable);
        Assert.False(PrMergeGate.MayMerge(snapshot));
    }

    private static string ForgejoApproval(string login, bool official = true, bool dismissed = false)
        => "{\"user\":{\"login\":\"" + login + "\"},\"state\":\"APPROVED\",\"official\":" + (official ? "true" : "false")
            + ",\"dismissed\":" + (dismissed ? "true" : "false") + ",\"submitted_at\":\"2026-01-01T00:00:00Z\"}";

    private static async Task<RemotePrSnapshot> ForgejoSnapshotAsync(Func<HttpResponseMessage> branch, params string[] reviews)
    {
        using var db = new TestDb();
        db.Context.RemoteProviders.Add(new RemoteProvider { Id = Guid.NewGuid(), Name = "forgejo", Type = "Forgejo", Url = "https://forge.example", ApiKey = "k" });
        db.Context.SaveChanges();
        var handler = new RoutingHttpHandler()
            .MapUrl(u => u.Contains("/check-runs"), _ => new HttpResponseMessage(HttpStatusCode.NotFound))
            .MapUrl(u => u.EndsWith("/branches/release/1.0", StringComparison.Ordinal), _ => branch())
            .Map(u => u.Contains("/reviews"), () => "[" + string.Join(",", reviews) + "]")
            .Map(u => u.Contains("/comments"), () => "[]")
            .Map(u => u.Contains("/commits/abc/status"), () => "{\"state\":\"success\",\"statuses\":[{\"context\":\"ci/woodpecker\",\"status\":\"success\"}]}")
            .Map(u => u.EndsWith("/pulls/7", StringComparison.Ordinal), () => GreenPull.Replace("\"mergeable_state\":\"clean\",", "\"draft\":false,"));
        return (await CreateService(db, handler).GetPullRequestSnapshotAsync("https://forge.example/team/repo", "7"))!;
    }

    [Fact]
    public async Task GetPullRequestSnapshotAsync_forgejo_sees_a_rejection_past_a_capped_page_that_sends_only_a_total()
    {
        using var db = new TestDb();
        db.Context.RemoteProviders.Add(new RemoteProvider { Id = Guid.NewGuid(), Name = "forgejo", Type = "Forgejo", Url = "https://forge.example", ApiKey = "k" });
        db.Context.SaveChanges();
        var reviews = Enumerable.Repeat("{\"user\":{\"login\":\"bot\"},\"state\":\"COMMENT\",\"body\":\"\",\"submitted_at\":\"2026-01-01T00:00:00Z\"}", 50)
            .Append("{\"user\":{\"login\":\"alice\"},\"state\":\"REQUEST_CHANGES\",\"body\":\"no\",\"submitted_at\":\"2026-01-02T00:00:00Z\"}").ToList();
        var handler = new RoutingHttpHandler()
            .MapUrl(u => u.Contains("/pulls/7/reviews"), u =>
            {
                var response = PageOf(u.Replace("per_page=100", "per_page=50"), reviews);
                response.Headers.Remove("Link");
                response.Headers.Add("X-Total-Count", reviews.Count.ToString());
                return response;
            })
            .Map(u => u.Contains("/comments"), () => "[]")
            .Map(u => u.Contains("/commits/abc/status"), () => "{\"state\":\"success\",\"statuses\":[{\"context\":\"ci\",\"status\":\"success\"}]}")
            .Map(u => u.EndsWith("/pulls/7", StringComparison.Ordinal), () => GreenPull);

        var snapshot = await CreateService(db, handler).GetPullRequestSnapshotAsync("https://forge.example/team/repo", "7");

        Assert.True(snapshot!.ChangesRequested);
        Assert.False(PrMergeGate.MayMerge(snapshot));
    }

    private static HttpResponseMessage BranchRequiring(int approvals)
        => new(HttpStatusCode.OK) { Content = new StringContent("{\"name\":\"release/1.0\",\"protected\":true,\"required_approvals\":" + approvals + "}", Encoding.UTF8, "application/json") };

    [Fact]
    public async Task GetPullRequestSnapshotAsync_forgejo_holds_the_merge_until_the_required_approvals_are_in()
    {
        Assert.True(PrMergeGate.MayMerge(await ForgejoSnapshotAsync(() => BranchRequiring(0))));
        Assert.True((await ForgejoSnapshotAsync(() => BranchRequiring(1))).MergeBlocked);
        Assert.True((await ForgejoSnapshotAsync(() => BranchRequiring(2), ForgejoApproval("alice"))).MergeBlocked);
        Assert.True((await ForgejoSnapshotAsync(() => BranchRequiring(1), ForgejoApproval("guest", official: false))).MergeBlocked);
        Assert.True((await ForgejoSnapshotAsync(() => BranchRequiring(1), ForgejoApproval("alice", dismissed: true))).MergeBlocked);
        Assert.True(PrMergeGate.MayMerge(await ForgejoSnapshotAsync(() => BranchRequiring(2), ForgejoApproval("alice"), ForgejoApproval("bob"))));
    }

    [Fact]
    public async Task GetPullRequestSnapshotAsync_forgejo_waits_when_the_branch_cannot_be_read_but_not_when_it_may_not_be()
    {
        Assert.Equal("branch protection", (await ForgejoSnapshotAsync(() => new HttpResponseMessage(HttpStatusCode.BadGateway))).Unreadable);
        Assert.True(PrMergeGate.MayMerge(await ForgejoSnapshotAsync(() => new HttpResponseMessage(HttpStatusCode.Forbidden))));
    }

    [Fact]
    public async Task GetPullRequestSnapshotAsync_keeps_approval_when_a_later_comment_review_follows()
    {
        // A reviewer APPROVES, then later posts a COMMENTED review. GitHub keeps
        // the approval as the reviewer's decision; a comment must not drop it.
        using var db = new TestDb();
        AddGitHub(db);

        var handler = new RoutingHttpHandler()
            .Map(u => u.Contains("/pulls/7/reviews"), () =>
                "[{\"user\":{\"login\":\"alice\"},\"state\":\"APPROVED\",\"body\":\"lgtm\",\"submitted_at\":\"2026-01-01T00:00:00Z\"},"
                + "{\"user\":{\"login\":\"alice\"},\"state\":\"COMMENTED\",\"body\":\"nit\",\"submitted_at\":\"2026-01-02T00:00:00Z\"}]")
            .Map(u => u.Contains("/comments") || u.Contains("/check-runs") || u.Contains("/status"), () => "[]")
            .Map(u => u.EndsWith("/pulls/7", StringComparison.Ordinal), () =>
                "{\"state\":\"open\",\"merged\":false,\"mergeable\":true,\"head\":{\"sha\":\"abc\"}}");

        var snapshot = await CreateService(db, handler)
            .GetPullRequestSnapshotAsync("https://github.com/team/repo", "7");

        Assert.NotNull(snapshot);
        Assert.True(snapshot!.Approved);
        Assert.False(snapshot.ChangesRequested);
    }

    [Fact]
    public async Task GetPullRequestSnapshotAsync_drops_approval_once_dismissed()
    {
        // A reviewer APPROVES, then that review is DISMISSED: approval no longer counts.
        using var db = new TestDb();
        AddGitHub(db);

        var handler = new RoutingHttpHandler()
            .Map(u => u.Contains("/pulls/7/reviews"), () =>
                "[{\"user\":{\"login\":\"alice\"},\"state\":\"APPROVED\",\"body\":\"\",\"submitted_at\":\"2026-01-01T00:00:00Z\"},"
                + "{\"user\":{\"login\":\"alice\"},\"state\":\"DISMISSED\",\"body\":\"\",\"submitted_at\":\"2026-01-02T00:00:00Z\"}]")
            .Map(u => u.Contains("/comments") || u.Contains("/check-runs") || u.Contains("/status"), () => "[]")
            .Map(u => u.EndsWith("/pulls/7", StringComparison.Ordinal), () =>
                "{\"state\":\"open\",\"merged\":false,\"mergeable\":true,\"head\":{\"sha\":\"abc\"}}");

        var snapshot = await CreateService(db, handler)
            .GetPullRequestSnapshotAsync("https://github.com/team/repo", "7");

        Assert.NotNull(snapshot);
        Assert.False(snapshot!.Approved);
    }

    [Fact]
    public async Task GetPullRequestSnapshotAsync_retries_while_mergeable_unknown()
    {
        using var db = new TestDb();
        AddGitHub(db);

        var prCalls = 0;
        var handler = new RoutingHttpHandler()
            .Map(u => u.Contains("/reviews") || u.Contains("/comments") || u.Contains("/check-runs") || u.Contains("/status"),
                () => "[]")
            .Map(u => u.EndsWith("/pulls/7", StringComparison.Ordinal), () =>
            {
                prCalls++;
                // First fetch: GitHub still computing mergeability → null.
                return prCalls == 1
                    ? "{\"state\":\"open\",\"merged\":false,\"mergeable\":null,\"head\":{\"sha\":\"abc\"}}"
                    : "{\"state\":\"open\",\"merged\":false,\"mergeable\":true,\"head\":{\"sha\":\"abc\"}}";
            });

        var snapshot = await CreateService(db, handler)
            .GetPullRequestSnapshotAsync("https://github.com/team/repo", "7");

        Assert.NotNull(snapshot);
        Assert.True(snapshot!.Mergeable);
        Assert.True(prCalls >= 2, $"expected a retry while mergeable was unknown; PR fetched {prCalls} time(s)");
    }

    [Fact]
    public async Task GetPullRequestSnapshotAsync_keeps_the_failing_checks_behind_a_red_verdict()
    {
        // The Failed enum alone leaves a fix-it loop guessing. Everything kept
        // here comes out of the two CI responses already fetched — no extra
        // round-trip, and no job-log fetch: details_url is the link to the rest.
        using var db = new TestDb();
        AddGitHub(db);

        var handler = new RoutingHttpHandler()
            .Map(u => u.Contains("/reviews") || u.Contains("/comments"), () => "[]")
            .Map(u => u.Contains("/check-runs"), () =>
                "{\"check_runs\":["
                + "{\"name\":\"build\",\"status\":\"completed\",\"conclusion\":\"failure\",\"details_url\":\"https://ci/build\","
                + "\"output\":{\"title\":\"Build failed\",\"summary\":\"tsc: 3 errors\",\"text\":\"src/a.ts(4,1): TS2345\"}},"
                + "{\"name\":\"lint\",\"status\":\"completed\",\"conclusion\":\"success\"}]}")
            .Map(u => u.Contains("/commits/abc/status"), () =>
                "{\"state\":\"failure\",\"statuses\":[{\"context\":\"coverage\",\"state\":\"failure\","
                + "\"description\":\"dropped 4%\",\"target_url\":\"https://ci/coverage\"}]}")
            .Map(u => u.EndsWith("/pulls/7", StringComparison.Ordinal), () =>
                "{\"state\":\"open\",\"merged\":false,\"mergeable\":true,\"head\":{\"sha\":\"abc\"}}");

        var snapshot = await CreateService(db, handler)
            .GetPullRequestSnapshotAsync("https://github.com/team/repo", "7");

        Assert.NotNull(snapshot);
        Assert.Equal(RemotePrCiStatus.Failed, snapshot!.Ci);

        // Only the failing ones — the green check run is not detail about a failure.
        Assert.Equal(2, snapshot.FailedChecks.Count);
        var build = snapshot.FailedChecks[0];
        Assert.Equal("build", build.Name);
        Assert.Equal("failure", build.Conclusion);
        Assert.Equal("https://ci/build", build.Url);
        Assert.Contains("tsc: 3 errors", build.Summary);
        Assert.Contains("TS2345", build.Summary);

        var coverage = snapshot.FailedChecks[1];
        Assert.Equal("coverage", coverage.Name);
        Assert.Equal("https://ci/coverage", coverage.Url);
        Assert.Equal("dropped 4%", coverage.Summary);
    }

    [Fact]
    public async Task GetPullRequestSnapshotAsync_takes_the_job_id_from_details_url_as_the_log_handle()
    {
        // get_ci_log keys on the Actions *job* id, which is not the check-run id
        // and appears only in details_url. Capturing the wrong number would give
        // the agent a handle that always answers "no log".
        using var db = new TestDb();
        AddGitHub(db);

        var handler = new RoutingHttpHandler()
            .Map(u => u.Contains("/reviews") || u.Contains("/comments") || u.Contains("/status"), () => "[]")
            .Map(u => u.Contains("/check-runs"), () =>
                "{\"check_runs\":["
                + "{\"id\":111,\"name\":\"build\",\"status\":\"completed\",\"conclusion\":\"failure\","
                + "\"details_url\":\"https://github.com/team/repo/actions/runs/500/job/67890\"},"
                + "{\"id\":222,\"name\":\"scan\",\"status\":\"completed\",\"conclusion\":\"failure\","
                + "\"details_url\":\"https://scanner.example/report/9\"}]}")
            .Map(u => u.EndsWith("/pulls/7", StringComparison.Ordinal), () =>
                "{\"state\":\"open\",\"merged\":false,\"mergeable\":true,\"head\":{\"sha\":\"abc\"}}");

        var snapshot = await CreateService(db, handler)
            .GetPullRequestSnapshotAsync("https://github.com/team/repo", "7");

        Assert.Equal("67890", snapshot!.FailedChecks[0].CheckId);
        // A third-party check run has no job: its own id is the only handle to
        // offer, and the log fetch will say there is nothing behind it.
        Assert.Equal("222", snapshot.FailedChecks[1].CheckId);
    }

    [Fact]
    public async Task GetCheckLogAsync_returns_the_tail_of_a_github_job_log()
    {
        using var db = new TestDb();
        AddGitHub(db);

        var log = string.Join("\n", Enumerable.Range(1, 500).Select(i => $"line {i}"));
        var handler = new RoutingHttpHandler()
            .Map(u => u.Contains("/actions/jobs/67890/logs"), () => log);

        var window = await CreateService(db, handler)
            .GetCheckLogAsync("https://github.com/team/repo", "67890", tailLines: 3, offset: 0);

        Assert.True(window.Available);
        Assert.Equal("line 498\nline 499\nline 500", window.Text);
        Assert.Equal(3, window.Lines);
        Assert.Equal(500, window.TotalLines);
        Assert.False(window.Truncated);
    }

    [Fact]
    public async Task GetCheckLogAsync_walks_backwards_with_offset()
    {
        using var db = new TestDb();
        AddGitHub(db);

        var log = string.Join("\n", Enumerable.Range(1, 500).Select(i => $"line {i}"));
        var handler = new RoutingHttpHandler()
            .Map(u => u.Contains("/actions/jobs/67890/logs"), () => log);

        var window = await CreateService(db, handler)
            .GetCheckLogAsync("https://github.com/team/repo", "67890", tailLines: 2, offset: 3);

        Assert.Equal("line 496\nline 497", window.Text);
        Assert.Equal(3, window.Offset);
    }

    [Fact]
    public async Task GetCheckLogAsync_caps_one_response_and_says_it_truncated()
    {
        // A CI log runs to megabytes; one call returns a readable window and
        // tells the agent there is more, so it pages instead of assuming it saw
        // the whole thing.
        using var db = new TestDb();
        AddGitHub(db);

        var log = string.Join("\n", Enumerable.Range(1, 5000).Select(i => $"line {i} {new string('x', 200)}"));
        var handler = new RoutingHttpHandler()
            .Map(u => u.Contains("/actions/jobs/67890/logs"), () => log);

        var window = await CreateService(db, handler)
            .GetCheckLogAsync("https://github.com/team/repo", "67890", tailLines: 2000, offset: 0);

        Assert.True(window.Truncated);
        Assert.True(window.Text!.Length <= 16_000, $"response was {window.Text.Length} chars");
        // The cap keeps the END of the window — that is where the error is.
        Assert.EndsWith("line 5000 " + new string('x', 200), window.Text);
        Assert.Equal(5000, window.TotalLines);
    }

    [Fact]
    public async Task GetCheckLogAsync_says_so_when_the_offset_is_past_the_start_of_the_log()
    {
        using var db = new TestDb();
        AddGitHub(db);

        var log = string.Join("\n", Enumerable.Range(1, 20).Select(i => $"line {i}"));
        var handler = new RoutingHttpHandler().Map(u => u.Contains("/actions/jobs/67890/logs"), () => log);

        var window = await CreateService(db, handler)
            .GetCheckLogAsync("https://github.com/team/repo", "67890", tailLines: 5, offset: 500);

        Assert.Equal(string.Empty, window.Text);
        Assert.True(window.Truncated);
        Assert.Contains("20 lines", window.Message);
    }

    [Fact]
    public async Task GetCheckLogAsync_keeps_one_absurd_line_from_filling_the_window()
    {
        // Minified bundles and base64 blobs arrive as a single line; one of them
        // must not crowd out the lines around the actual error.
        using var db = new TestDb();
        AddGitHub(db);

        var log = "before\n" + new string('x', 500_000) + "\nafter";
        var handler = new RoutingHttpHandler().Map(u => u.Contains("/actions/jobs/67890/logs"), () => log);

        var window = await CreateService(db, handler)
            .GetCheckLogAsync("https://github.com/team/repo", "67890", tailLines: 3, offset: 0);

        Assert.Equal(3, window.TotalLines);
        Assert.StartsWith("before", window.Text);
        Assert.EndsWith("after", window.Text);
        Assert.True(window.Text!.Length < 20_000, $"one line contributed {window.Text.Length} chars");
    }

    [Fact]
    public async Task GetCheckLogAsync_reports_a_transport_failure_without_echoing_its_internals()
    {
        // The message reaches an agent. What it can act on is "the request
        // failed"; hosts and URLs from an exception belong in the server log.
        using var db = new TestDb();
        AddGitHub(db);

        var window = await CreateService(db, new ThrowingHandler("connect to 10.1.2.3:443 failed"))
            .GetCheckLogAsync("https://github.com/team/repo", "67890", tailLines: 10, offset: 0);

        Assert.False(window.Available);
        Assert.DoesNotContain("10.1.2.3", window.Message);
    }

    /// <summary>Serves a large log from a generator, so the fixture never holds it either.</summary>
    private sealed class StreamingLogHandler(int lineCount, int lineLength) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var padding = new string('.', Math.Max(0, lineLength - 20));
            var lines = Enumerable.Range(1, lineCount).Select(i => Encoding.UTF8.GetBytes($"{padding} line {i}\n"));

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new EnumerableStream(lines)),
            });
        }
    }

    /// <summary>A forward-only stream over lazily generated chunks.</summary>
    private sealed class EnumerableStream(IEnumerable<byte[]> chunks) : Stream
    {
        private readonly IEnumerator<byte[]> _chunks = chunks.GetEnumerator();
        private byte[] _chunk = [];
        private int _at;

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = 0;
            while (read < count)
            {
                if (_at == _chunk.Length)
                {
                    if (!_chunks.MoveNext()) break;
                    (_chunk, _at) = (_chunks.Current, 0);
                }
                var copied = Math.Min(count - read, _chunk.Length - _at);
                Array.Copy(_chunk, _at, buffer, offset + read, copied);
                _at += copied;
                read += copied;
            }
            return read;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task GetCheckLogAsync_reports_an_expired_or_foreign_check_as_unavailable_not_an_error()
    {
        using var db = new TestDb();
        AddGitHub(db);

        // RoutingHttpHandler 404s anything unmapped — GitHub's answer for a job whose
        // logs have aged out, or a check run that never was an Actions job.
        var window = await CreateService(db, new RoutingHttpHandler())
            .GetCheckLogAsync("https://github.com/team/repo", "222", tailLines: 100, offset: 0);

        Assert.False(window.Available);
        Assert.Null(window.Text);
        Assert.NotNull(window.Message);
    }

    [Fact]
    public async Task GetCheckLogAsync_on_forgejo_says_its_ci_lives_elsewhere()
    {
        // Decided with the human: Forgejo commit statuses come from an external
        // CI this server may hold no credentials for, so the tool answers rather
        // than errors, and the caller falls back to the URL.
        using var db = new TestDb();
        db.Context.RemoteProviders.Add(new RemoteProvider
        {
            Id = Guid.NewGuid(),
            Name = "forgejo",
            Type = "Forgejo",
            Url = "https://forge.example",
            ApiKey = "k",
        });
        db.Context.SaveChanges();

        var window = await CreateService(db, new RoutingHttpHandler())
            .GetCheckLogAsync("https://forge.example/team/repo", "44", tailLines: 100, offset: 0);

        Assert.False(window.Available);
        Assert.Contains("Forgejo", window.Message);
    }

    [Fact]
    public async Task GetCheckLogAsync_without_a_configured_provider_is_an_answer_not_a_throw()
    {
        using var db = new TestDb();
        var window = await CreateService(db, new RoutingHttpHandler())
            .GetCheckLogAsync("https://unknown.example/team/repo", "1", tailLines: 100, offset: 0);

        Assert.False(window.Available);
        Assert.NotNull(window.Message);
    }

    [Fact]
    public async Task GetPullRequestSnapshotAsync_captures_forgejo_commit_status_detail()
    {
        // Forgejo/Gitea has no check-runs endpoint, so commit statuses are its
        // only CI signal — and it names an individual context's verdict
        // "status", keeping "state" for the combined rollup. Reading only
        // GitHub's spelling left this provider with the verdict and no detail
        // behind it (ADR-0009: the two must behave alike).
        using var db = new TestDb();
        db.Context.RemoteProviders.Add(new RemoteProvider
        {
            Id = Guid.NewGuid(),
            Name = "forgejo",
            Type = "Forgejo",
            Url = "https://forge.example",
            ApiKey = "k",
        });
        db.Context.SaveChanges();

        var handler = new RoutingHttpHandler()
            .Map(u => u.Contains("/reviews") || u.Contains("/comments") || u.Contains("/check-runs"), () => "[]")
            .Map(u => u.Contains("/commits/abc/status"), () =>
                "{\"state\":\"failure\",\"statuses\":["
                + "{\"context\":\"ci/woodpecker\",\"status\":\"failure\",\"description\":\"pipeline failed\","
                + "\"target_url\":\"https://forge.example/ci/9\"},"
                + "{\"context\":\"ci/lint\",\"status\":\"success\"}]}")
            .Map(u => u.EndsWith("/pulls/7", StringComparison.Ordinal), () =>
                "{\"state\":\"open\",\"merged\":false,\"mergeable\":true,\"head\":{\"sha\":\"abc\"}}");

        var snapshot = await CreateService(db, handler)
            .GetPullRequestSnapshotAsync("https://forge.example/team/repo", "7");

        Assert.Equal(RemotePrCiStatus.Failed, snapshot!.Ci);
        var check = Assert.Single(snapshot.FailedChecks);
        Assert.Equal("ci/woodpecker", check.Name);
        Assert.Equal("failure", check.Conclusion);
        Assert.Equal("https://forge.example/ci/9", check.Url);
        Assert.Equal("pipeline failed", check.Summary);
    }

    [Fact]
    public async Task GetPullRequestSnapshotAsync_reports_a_red_rollup_with_no_failing_context()
    {
        // A provider that publishes only the aggregate state still has to route
        // on_ci_failed, and still has to say something rather than nothing.
        using var db = new TestDb();
        AddGitHub(db);

        var handler = new RoutingHttpHandler()
            .Map(u => u.Contains("/reviews") || u.Contains("/comments") || u.Contains("/check-runs"), () => "[]")
            .Map(u => u.Contains("/commits/abc/status"), () =>
                "{\"state\":\"error\",\"statuses\":[{\"context\":\"ci\",\"state\":\"pending\"}]}")
            .Map(u => u.EndsWith("/pulls/7", StringComparison.Ordinal), () =>
                "{\"state\":\"open\",\"merged\":false,\"mergeable\":true,\"head\":{\"sha\":\"abc\"}}");

        var snapshot = await CreateService(db, handler)
            .GetPullRequestSnapshotAsync("https://github.com/team/repo", "7");

        Assert.Equal(RemotePrCiStatus.Failed, snapshot!.Ci);
        Assert.Equal("error", Assert.Single(snapshot.FailedChecks).Conclusion);
    }

    [Fact]
    public async Task GetPullRequestSnapshotAsync_truncates_a_huge_check_output()
    {
        // CI output has no upper bound and the snapshot is persisted on every
        // heartbeat tick, so one check cannot contribute unbounded text.
        using var db = new TestDb();
        AddGitHub(db);

        var handler = new RoutingHttpHandler()
            .Map(u => u.Contains("/reviews") || u.Contains("/comments") || u.Contains("/status"), () => "[]")
            .Map(u => u.Contains("/check-runs"), () =>
                "{\"check_runs\":[{\"name\":\"build\",\"status\":\"completed\",\"conclusion\":\"failure\","
                + "\"output\":{\"summary\":\"" + new string('x', 50_000) + "\"}}]}")
            .Map(u => u.EndsWith("/pulls/7", StringComparison.Ordinal), () =>
                "{\"state\":\"open\",\"merged\":false,\"mergeable\":true,\"head\":{\"sha\":\"abc\"}}");

        var snapshot = await CreateService(db, handler)
            .GetPullRequestSnapshotAsync("https://github.com/team/repo", "7");

        var summary = Assert.Single(snapshot!.FailedChecks).Summary;
        Assert.True(summary!.Length < 1100, $"check output kept unbounded ({summary.Length} chars)");
    }

    [Fact]
    public async Task CreatePullRequestAsync_sends_provider_api_key_in_auth_header()
    {
        using var db = new TestDb();
        db.Context.RemoteProviders.Add(new RemoteProvider
        {
            Id = Guid.NewGuid(),
            Name = "gitea",
            Type = "Forgejo",
            Url = "https://gitea.example",
            ApiKey = "provider-key",
        });
        db.Context.SaveChanges();

        var handler = new RecordingHandler();
        var service = CreateService(db, handler);

        var result = await service.CreatePullRequestAsync(
            "https://gitea.example/team/repo.git",
            "ild/test",
            "main",
            "title",
            "body");

        Assert.Null(result.Error);
        Assert.Single(handler.Requests);
        Assert.Equal(new AuthenticationHeaderValue("token", "provider-key"), handler.Requests[0].Headers.Authorization);
    }

    [Fact]
    public async Task CreatePullRequestAsync_uses_matching_provider_api_key_for_each_request()
    {
        using var db = new TestDb();
        db.Context.RemoteProviders.AddRange(
            new RemoteProvider
            {
                Id = Guid.NewGuid(),
                Name = "gitea",
                Type = "Forgejo",
                Url = "https://gitea.example",
                ApiKey = "gitea-key",
            },
            new RemoteProvider
            {
                Id = Guid.NewGuid(),
                Name = "forgejo",
                Type = "Forgejo",
                Url = "https://forge.example",
                ApiKey = "forge-key",
            });
        db.Context.SaveChanges();

        var handler = new RecordingHandler();
        var service = CreateService(db, handler);

        await service.CreatePullRequestAsync("https://gitea.example/team/repo.git", "ild/one", "main", "title", "body");
        await service.CreatePullRequestAsync("https://forge.example/team/repo.git", "ild/two", "main", "title", "body");

        Assert.Equal(2, handler.Requests.Count());
        Assert.Equal(new AuthenticationHeaderValue("token", "gitea-key"), handler.Requests[0].Headers.Authorization);
        Assert.Equal(new AuthenticationHeaderValue("token", "forge-key"), handler.Requests[1].Headers.Authorization);
    }

    [Fact]
    public async Task CreatePullRequestAsync_uses_github_api_base_and_headers()
    {
        using var db = new TestDb();
        db.Context.RemoteProviders.Add(new RemoteProvider
        {
            Id = Guid.NewGuid(),
            Name = "github",
            Type = "GitHub",
            Url = "https://github.com",
            ApiKey = "github-key",
        });
        db.Context.SaveChanges();

        var handler = new RecordingHandler();
        var service = CreateService(db, handler);

        var result = await service.CreatePullRequestAsync(
            "https://github.com/team/repo.git",
            "ild/test",
            "main",
            "title",
            "body");

        Assert.Null(result.Error);
        Assert.Single(handler.Requests);
        Assert.Equal("https://api.github.com/repos/team/repo/pulls", handler.Requests[0].RequestUri?.ToString());
        Assert.Equal(new AuthenticationHeaderValue("Bearer", "github-key"), handler.Requests[0].Headers.Authorization);
        Assert.Contains(handler.Requests[0].Headers.Accept, h => h.MediaType == "application/vnd.github+json");
        Assert.Contains(handler.Requests[0].Headers.UserAgent, h => h.Product?.Name == "ILD");
    }

    private async Task<string?> GitHubCreateErrorAsync(HttpStatusCode status, string body, TimeSpan? retryAfter = null)
    {
        using var db = new TestDb();
        db.Context.RemoteProviders.Add(new RemoteProvider
        {
            Id = Guid.NewGuid(), Name = "github", Type = "GitHub", Url = "https://github.com", ApiKey = "github-key",
        });
        db.Context.SaveChanges();
        var handler = new AutoMergeHandler(_ =>
        {
            var resp = new HttpResponseMessage(status) { Content = new StringContent(body) };
            if (retryAfter is { } after)
                resp.Headers.RetryAfter = new RetryConditionHeaderValue(after);
            return resp;
        });

        var result = await CreateService(db, handler).CreatePullRequestAsync(
            "https://github.com/team/repo.git", "ild/test", "main", "title", "body");
        return result.Error;
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, 30)]
    [InlineData(HttpStatusCode.TooManyRequests, 30)]
    public async Task A_rate_limited_create_reports_an_error_the_node_retries_after_the_stated_delay(HttpStatusCode status, int seconds)
    {
        var error = await GitHubCreateErrorAsync(
            status, """{"message":"You have exceeded a secondary rate limit"}""", TimeSpan.FromSeconds(seconds));

        Assert.True(RemoteFailureClassifier.IsTransient(error));
        Assert.Equal(TimeSpan.FromSeconds(seconds), RemoteFailureClassifier.RetryAfter(error));
    }

    [Fact]
    public async Task A_403_refusal_that_is_not_a_rate_limit_is_permanent()
    {
        var error = await GitHubCreateErrorAsync(HttpStatusCode.Forbidden, """{"message":"Resource not accessible by integration"}""");

        Assert.Contains("Resource not accessible", error);
        Assert.False(RemoteFailureClassifier.IsTransient(error));
        Assert.Null(RemoteFailureClassifier.RetryAfter(error));
    }

    [Fact]
    public async Task A_5xx_create_error_stays_the_bare_status_and_is_transient()
    {
        var error = await GitHubCreateErrorAsync(HttpStatusCode.InternalServerError, """{"message":"boom"}""");

        Assert.Equal("HTTP 500", error);
        Assert.True(RemoteFailureClassifier.IsTransient(error));
    }

    // Records each request's method, URL and body, returning a caller-supplied
    // response per request — used to inspect the multi-call auto-merge flows.
    private sealed class AutoMergeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<(HttpMethod Method, string Url, string Body)> Calls { get; } = new();

        public AutoMergeHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync();
            Calls.Add((request.Method, request.RequestUri!.ToString(), body));
            return _responder(request);
        }
    }

    private static HttpResponseMessage Json(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Status(HttpStatusCode status) => new(status) { Content = new StringContent("") };

    private static void AddForgejo(TestDb db)
    {
        db.Context.RemoteProviders.Add(new RemoteProvider
        {
            Id = Guid.NewGuid(), Name = "gitea", Type = "Forgejo", Url = "https://gitea.example", ApiKey = "provider-key",
        });
        db.Context.SaveChanges();
    }

    [Theory]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task DisablePullRequestAutoMergeAsync_forgejo_cancels_the_scheduled_merge_or_finds_none_on_a_readable_pull_request(HttpStatusCode cancel)
    {
        using var db = new TestDb();
        AddForgejo(db);
        var handler = new AutoMergeHandler(req => req.Method == HttpMethod.Get ? Json("{\"number\":5}") : Status(cancel));

        Assert.True(await CreateService(db, handler).DisablePullRequestAutoMergeAsync("https://gitea.example/team/repo.git", "5"));
        Assert.Equal(
            [(HttpMethod.Get, "https://gitea.example/api/v1/repos/team/repo/pulls/5"), (HttpMethod.Delete, "https://gitea.example/api/v1/repos/team/repo/pulls/5/merge")],
            handler.Calls.Select(c => (c.Method, c.Url)));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task DisablePullRequestAutoMergeAsync_forgejo_fails_on_a_pull_request_it_cannot_read(HttpStatusCode read)
    {
        using var db = new TestDb();
        AddForgejo(db);
        var handler = new AutoMergeHandler(req => req.Method == HttpMethod.Get ? Status(read) : Status(HttpStatusCode.NotFound));

        Assert.False(await CreateService(db, handler).DisablePullRequestAutoMergeAsync("https://gitea.example/team/repo.git", "5"));
        Assert.DoesNotContain(handler.Calls, c => c.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task DisablePullRequestAutoMergeAsync_forgejo_fails_when_the_cancel_is_refused()
    {
        using var db = new TestDb();
        AddForgejo(db);
        var handler = new AutoMergeHandler(req => req.Method == HttpMethod.Get ? Json("{\"number\":5}") : Status(HttpStatusCode.Forbidden));

        Assert.False(await CreateService(db, handler).DisablePullRequestAutoMergeAsync("https://gitea.example/team/repo.git", "5"));
    }

    [Fact]
    public async Task DisablePullRequestAutoMergeAsync_github_cancels_via_graphql_using_node_id()
    {
        using var db = new TestDb();
        AddGitHub(db);

        var handler = new AutoMergeHandler(req => req.Method == HttpMethod.Get
            ? Json("{\"node_id\":\"PR_node_1\",\"auto_merge\":{\"merge_method\":\"merge\"}}")
            : Json("{\"data\":{\"disablePullRequestAutoMerge\":{\"clientMutationId\":null}}}"));
        var service = CreateService(db, handler);

        Assert.True(await service.DisablePullRequestAutoMergeAsync("https://github.com/team/repo.git", "11"));
        Assert.Equal(2, handler.Calls.Count);
        Assert.Equal("https://api.github.com/graphql", handler.Calls[1].Url);
        Assert.Contains("disablePullRequestAutoMerge", handler.Calls[1].Body);
        Assert.Contains("PR_node_1", handler.Calls[1].Body);
    }

    [Fact]
    public async Task DisablePullRequestAutoMergeAsync_github_succeeds_without_a_cancel_when_the_pull_request_has_no_auto_merge()
    {
        using var db = new TestDb();
        AddGitHub(db);
        var handler = new AutoMergeHandler(req => req.Method == HttpMethod.Get
            ? Json("{\"node_id\":\"PR_node_1\",\"auto_merge\":null}")
            : Json("{\"errors\":[{\"message\":\"Pull request is not in auto-merge state\"}]}"));

        Assert.True(await CreateService(db, handler).DisablePullRequestAutoMergeAsync("https://github.com/team/repo.git", "11"));
        Assert.Equal(HttpMethod.Get, Assert.Single(handler.Calls).Method);
    }

    [Fact]
    public async Task DisablePullRequestAutoMergeAsync_github_succeeds_when_the_auto_merge_was_turned_off_while_cancelling()
    {
        using var db = new TestDb();
        AddGitHub(db);
        var reads = 0;
        var handler = new AutoMergeHandler(req => req.Method == HttpMethod.Get
            ? Json(++reads == 1 ? "{\"node_id\":\"PR_node_1\",\"auto_merge\":{}}" : "{\"node_id\":\"PR_node_1\",\"auto_merge\":null}")
            : Json("{\"errors\":[{\"message\":\"Pull request is not in auto-merge state\"}]}"));

        Assert.True(await CreateService(db, handler).DisablePullRequestAutoMergeAsync("https://github.com/team/repo.git", "11"));
    }

    [Fact]
    public async Task DisablePullRequestAutoMergeAsync_github_returns_false_when_the_mutation_errors_and_the_auto_merge_stays_on()
    {
        using var db = new TestDb();
        AddGitHub(db);

        var handler = new AutoMergeHandler(req => req.Method == HttpMethod.Get
            ? Json("{\"node_id\":\"PR_node_1\",\"auto_merge\":{}}")
            : Json("{\"errors\":[{\"message\":\"Resource not accessible by integration\"}]}"));

        Assert.False(await CreateService(db, handler).DisablePullRequestAutoMergeAsync("https://github.com/team/repo.git", "11"));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task DisablePullRequestAutoMergeAsync_github_fails_on_a_pull_request_it_cannot_read(HttpStatusCode read)
    {
        using var db = new TestDb();
        AddGitHub(db);
        var handler = new AutoMergeHandler(req => req.Method == HttpMethod.Get
            ? Status(read)
            : Json("{\"data\":{\"disablePullRequestAutoMerge\":{\"clientMutationId\":null}}}"));

        Assert.False(await CreateService(db, handler).DisablePullRequestAutoMergeAsync("https://github.com/team/repo.git", "11"));
        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task CreatePullRequestAsync_matches_github_repo_urls_when_provider_uses_api_host()
    {
        using var db = new TestDb();
        db.Context.RemoteProviders.Add(new RemoteProvider
        {
            Id = Guid.NewGuid(),
            Name = "github",
            Type = "GitHub",
            Url = "https://api.github.com",
            ApiKey = "github-key",
        });
        db.Context.SaveChanges();

        var handler = new RecordingHandler();
        var service = CreateService(db, handler);

        var result = await service.CreatePullRequestAsync(
            "https://github.com/team/repo.git",
            "ild/test",
            "main",
            "title",
            "body");

        Assert.Null(result.Error);
        Assert.Single(handler.Requests);
        Assert.Equal("https://api.github.com/repos/team/repo/pulls", handler.Requests[0].RequestUri?.ToString());
    }
    private const string AzureOrganizationUrl = "https://dev.azure.com/contoso";
    private const string AzureRepoUrl = "https://dev.azure.com/contoso/widgets/_git/app";
    private const string AzureGitApi = "https://dev.azure.com/contoso/widgets/_apis/git/repositories/app";

    private static void AddAzureDevOps(TestDb db, string url = AzureOrganizationUrl, string apiKey = "pat-token")
    {
        db.Context.RemoteProviders.Add(new RemoteProvider
        {
            Id = Guid.NewGuid(),
            Name = "azure",
            Type = "AzureDevOps",
            Url = url,
            ApiKey = apiKey,
        });
        db.Context.SaveChanges();
    }

    // Records every request's method, URL, auth header and body, and answers
    // from rules matched in declared order so a more specific path can be
    // declared before the PR resource it hangs off.
    private sealed class AzureHandler : HttpMessageHandler
    {
        private readonly List<(Func<string, bool> Match, Func<HttpRequestMessage, HttpResponseMessage> Respond)> _rules = new();
        public List<(HttpMethod Method, string Url, string? Auth, string Body)> Calls { get; } = new();

        /// <summary>Unless set, policy evaluations are one page: whatever follows it is empty.</summary>
        public bool PagesEvaluations { get; init; }

        public AzureHandler On(Func<string, bool> match, string body)
            => OnRequest(match, _ => Json(body));

        public AzureHandler OnRequest(Func<string, bool> match, Func<HttpRequestMessage, HttpResponseMessage> respond)
        {
            _rules.Add((match, respond));
            return this;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Calls.Add((request.Method, url, request.Headers.Authorization?.ToString(), body));

            if (!PagesEvaluations && url.Contains("/policy/evaluations") && !url.EndsWith("$skip=0", StringComparison.Ordinal))
                return Json("{\"value\":[]}");

            foreach (var (match, respond) in _rules)
            {
                if (match(url))
                    return respond(request);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private static string ExpectedAzureBasicAuth(string pat)
        => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($":{pat}"));

    [Fact]
    public async Task CreatePullRequestAsync_uses_the_azure_devops_project_scoped_api_and_basic_pat_auth()
    {
        using var db = new TestDb();
        AddAzureDevOps(db);

        var handler = new AzureHandler().On(_ => true, "{\"pullRequestId\":42}");
        var result = await CreateService(db, handler)
            .CreatePullRequestAsync(AzureRepoUrl, "ild/test", "main", "title", "body");

        Assert.Null(result.Error);
        var call = Assert.Single(handler.Calls);
        Assert.Equal(HttpMethod.Post, call.Method);
        Assert.Equal($"{AzureGitApi}/pullrequests?api-version=7.1", call.Url);
        Assert.Equal(ExpectedAzureBasicAuth("pat-token"), call.Auth);
        Assert.Contains("refs/heads/ild/test", call.Body);
        Assert.Contains("refs/heads/main", call.Body);
        Assert.Equal($"{AzureRepoUrl}/pullrequest/42", result.HtmlUrl);
    }

    [Fact]
    public async Task CreatePullRequestAsync_resolves_a_legacy_visualstudio_com_repository()
    {
        using var db = new TestDb();
        AddAzureDevOps(db, url: "https://contoso.visualstudio.com");

        var handler = new AzureHandler().On(_ => true, "{\"pullRequestId\":42}");
        var result = await CreateService(db, handler)
            .CreatePullRequestAsync("https://contoso.visualstudio.com/widgets/_git/app", "ild/test", "main", "t", "b");

        Assert.Null(result.Error);
        // The organisation is the hostname there, so the path starts at the project.
        Assert.Equal(
            "https://contoso.visualstudio.com/widgets/_apis/git/repositories/app/pullrequests?api-version=7.1",
            Assert.Single(handler.Calls).Url);
    }

    [Theory]
    // Another organisation on the shared host: PATs are organisation-scoped.
    [InlineData("https://dev.azure.com/fabrikam/widgets/_git/app")]
    // No _git segment at all, and the GitHub-shaped owner/repo form.
    [InlineData("https://dev.azure.com/contoso/widgets/app")]
    [InlineData("https://dev.azure.com/contoso/_git")]
    // A foreign host the Azure adapter must not claim.
    [InlineData("https://github.com/team/repo")]
    public async Task CreatePullRequestAsync_refuses_a_url_the_azure_provider_does_not_serve(string repoUrl)
    {
        using var db = new TestDb();
        AddAzureDevOps(db);

        var handler = new AzureHandler().On(_ => true, "{\"pullRequestId\":42}");
        var result = await CreateService(db, handler)
            .CreatePullRequestAsync(repoUrl, "ild/test", "main", "t", "b");

        Assert.Equal("no provider configured", result.Error);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task DisablePullRequestAutoMergeAsync_azure_devops_clears_auto_complete()
    {
        using var db = new TestDb();
        AddAzureDevOps(db);

        var handler = new AutoMergeHandler(req => req.Method == HttpMethod.Get
            ? Json("{\"pullRequestId\":11,\"autoCompleteSetBy\":{\"id\":\"6a1c0b52-0000-0000-0000-000000000001\"}}")
            : Json("{}"));

        Assert.True(await CreateService(db, handler).DisablePullRequestAutoMergeAsync(AzureRepoUrl, "11"));
        var call = handler.Calls[^1];
        Assert.Equal(HttpMethod.Patch, call.Method);
        Assert.Contains("autoCompleteSetBy", call.Body);
        Assert.Contains("00000000-0000-0000-0000-000000000000", call.Body);
    }

    [Fact]
    public async Task DisablePullRequestAutoMergeAsync_azure_devops_succeeds_without_a_patch_when_auto_complete_is_off()
    {
        using var db = new TestDb();
        AddAzureDevOps(db);
        var handler = new AutoMergeHandler(req => req.Method == HttpMethod.Get ? Json("{\"pullRequestId\":11}") : Status(HttpStatusCode.BadRequest));

        Assert.True(await CreateService(db, handler).DisablePullRequestAutoMergeAsync(AzureRepoUrl, "11"));
        Assert.Equal(HttpMethod.Get, Assert.Single(handler.Calls).Method);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisablePullRequestAutoMergeAsync_azure_devops_fails_on_an_unreadable_pull_request_or_a_refused_patch(bool readable)
    {
        using var db = new TestDb();
        AddAzureDevOps(db);
        var handler = new AutoMergeHandler(req => req.Method == HttpMethod.Get
            ? readable ? Json("{\"pullRequestId\":11,\"autoCompleteSetBy\":{\"id\":\"6a1c0b52-0000-0000-0000-000000000001\"}}") : Status(HttpStatusCode.NotFound)
            : Status(HttpStatusCode.Forbidden));

        Assert.False(await CreateService(db, handler).DisablePullRequestAutoMergeAsync(AzureRepoUrl, "11"));
    }

    [Fact]
    public async Task GetPullRequestSnapshotAsync_azure_devops_aggregates_votes_threads_and_build_policies()
    {
        using var db = new TestDb();
        AddAzureDevOps(db);

        var handler = new AzureHandler()
            .On(u => u.Contains("/pullrequests/7/threads"), """
                {"value":[
                  {"id":1,"comments":[
                     {"id":1,"content":"hi","commentType":"text","author":{"displayName":"bob"},"publishedDate":"2026-01-02T00:00:00Z"},
                     {"id":2,"content":"updated the source branch","commentType":"system","author":{"displayName":"azure"},"publishedDate":"2026-01-01T00:00:00Z"}]},
                  {"id":2,"threadContext":{"filePath":"/src/a.ts"},"comments":[
                     {"id":1,"content":"inline","commentType":"text","author":{"displayName":"carol"},"publishedDate":"2026-01-03T00:00:00Z"}]}]}
                """)
            .On(u => u.Contains("/pullrequests/7/statuses"), "{\"value\":[]}")
            .On(u => u.Contains("/_apis/policy/evaluations"), """
                {"value":[
                  {"status":"rejected","configuration":{"type":{"id":"0609b952-1397-4640-95ec-e00a01b2c241"},"settings":{"displayName":"CI build"}},"context":{"buildId":4242}},
                  {"status":"rejected","configuration":{"type":{"id":"fa4e907d-c16b-4a4c-9dfa-4906e5d171dd"}}}]}
                """)
            .On(u => u.Contains("/pullrequests/7?"), """
                {"pullRequestId":7,"title":"My PR","description":"desc","status":"active","mergeStatus":"succeeded",
                 "repository":{"id":"repo-guid","name":"app","project":{"id":"proj-guid"}},
                 "reviewers":[{"displayName":"alice","vote":10},{"displayName":"dan","vote":0}]}
                """);

        var snapshot = await CreateService(db, handler).GetPullRequestSnapshotAsync(AzureRepoUrl, "7");

        Assert.NotNull(snapshot);
        Assert.Equal("My PR", snapshot!.Title);
        Assert.Equal("desc", snapshot.Body);
        Assert.Equal("open", snapshot.State);
        Assert.False(snapshot.Merged);
        Assert.True(snapshot.Mergeable);
        Assert.True(snapshot.Approved);
        Assert.False(snapshot.ChangesRequested);

        // Only the build policy is CI; a minimum-reviewers policy is not.
        Assert.Equal(RemotePrCiStatus.Failed, snapshot.Ci);
        var check = Assert.Single(snapshot.FailedChecks);
        Assert.Equal("CI build", check.Name);
        Assert.Equal("4242", check.CheckId);
        Assert.Contains("_build/results?buildId=4242", check.Url);

        // The vote (undated) then the two human comments; the system comment is dropped.
        Assert.Equal(3, snapshot.Conversation.Count);
        Assert.Equal("review", snapshot.Conversation[0].Kind);
        Assert.Equal("APPROVED", snapshot.Conversation[0].State);
        Assert.Equal("comment", snapshot.Conversation[1].Kind);
        Assert.Equal("review_comment", snapshot.Conversation[2].Kind);
        Assert.Equal("carol", snapshot.Conversation[2].Author);
    }

    [Fact]
    public async Task GetPullRequestSnapshotAsync_azure_devops_reports_a_conflict_and_a_negative_vote()
    {
        using var db = new TestDb();
        AddAzureDevOps(db);

        var handler = new AzureHandler()
            .On(u => u.Contains("/threads") || u.Contains("/statuses") || u.Contains("/evaluations"), "{\"value\":[]}")
            .On(u => u.Contains("/pullrequests/7?"), """
                {"status":"active","mergeStatus":"conflicts",
                 "repository":{"project":{"id":"proj-guid"}},
                 "reviewers":[{"displayName":"alice","vote":-10}]}
                """);

        var snapshot = await CreateService(db, handler).GetPullRequestSnapshotAsync(AzureRepoUrl, "7");

        Assert.NotNull(snapshot);
        Assert.False(snapshot!.Mergeable);
        // The conflict edge keys on GitHub's word for it.
        Assert.Equal("dirty", snapshot.MergeableState);
        Assert.True(snapshot.ChangesRequested);
        Assert.Equal(RemotePrCiStatus.None, snapshot.Ci);
    }

    private const string MinimumReviewersPolicyTypeId = "fa4e907d-c16b-4a4c-9dfa-4906e5d171dd";
    private const string BuildPolicyTypeIdForTests = "0609b952-1397-4640-95ec-e00a01b2c241";

    private static string Evaluation(string typeId, bool isBlocking, string status)
        => "{\"status\":\"" + status + "\",\"configuration\":{\"isBlocking\":" + (isBlocking ? "true" : "false")
            + ",\"isEnabled\":true,\"type\":{\"id\":\"" + typeId + "\"},\"settings\":{\"displayName\":\"p\"}}}";

    /// <summary>
    /// Azure DevOps says a missing required review through its branch policies:
    /// a blocking policy that is not a build (CI decides those) and has not
    /// approved blocks the merge, and so does a merge status rejected by policy.
    /// </summary>
    [Theory]
    [InlineData("none", "succeeded", false)]
    [InlineData("blocking reviewers rejected", "succeeded", true)]
    [InlineData("blocking reviewers queued", "succeeded", true)]
    [InlineData("optional reviewers rejected", "succeeded", false)]
    [InlineData("blocking reviewers approved", "succeeded", false)]
    [InlineData("blocking reviewers not applicable", "succeeded", false)]
    [InlineData("blocking build rejected", "succeeded", false)]
    [InlineData("none", "rejectedByPolicy", true)]
    public async Task GetPullRequestSnapshotAsync_azure_devops_reports_a_merge_its_policies_block(
        string policy, string mergeStatus, bool expectedBlocked)
    {
        using var db = new TestDb();
        AddAzureDevOps(db);
        var evaluation = policy switch
        {
            "none" => null,
            "blocking reviewers rejected" => Evaluation(MinimumReviewersPolicyTypeId, true, "rejected"),
            "blocking reviewers queued" => Evaluation(MinimumReviewersPolicyTypeId, true, "queued"),
            "optional reviewers rejected" => Evaluation(MinimumReviewersPolicyTypeId, false, "rejected"),
            "blocking reviewers approved" => Evaluation(MinimumReviewersPolicyTypeId, true, "approved"),
            "blocking reviewers not applicable" => Evaluation(MinimumReviewersPolicyTypeId, true, "notApplicable"),
            "blocking build rejected" => Evaluation(BuildPolicyTypeIdForTests, true, "rejected"),
            _ => throw new ArgumentOutOfRangeException(nameof(policy)),
        };

        var handler = new AzureHandler()
            .On(u => u.Contains("/threads") || u.Contains("/statuses"), "{\"value\":[]}")
            .On(u => u.Contains("/_apis/policy/evaluations"), "{\"value\":[" + evaluation + "]}")
            .On(u => u.Contains("/pullrequests/7?"), "{\"status\":\"active\",\"isDraft\":false,\"mergeStatus\":\"" + mergeStatus + "\","
                + "\"repository\":{\"project\":{\"id\":\"proj-guid\"}},\"reviewers\":[]}");

        var snapshot = await CreateService(db, handler).GetPullRequestSnapshotAsync(AzureRepoUrl, "7");

        Assert.Equal(expectedBlocked, snapshot!.MergeBlocked);
        Assert.False(snapshot.Draft);
    }

    [Theory]
    [InlineData("/_apis/policy/evaluations", "branch policies")]
    [InlineData("/pullrequests/7/statuses", "CI checks")]
    [InlineData("/pullrequests/7/iterations", "CI checks")]
    public async Task GetPullRequestSnapshotAsync_azure_devops_lets_nothing_merge_on_a_read_that_failed(string refused, string unread)
    {
        using var db = new TestDb();
        AddAzureDevOps(db);

        // Green on whatever is served.
        var handler = new AzureHandler()
            .OnRequest(u => u.Contains(refused), _ => new HttpResponseMessage(HttpStatusCode.InternalServerError))
            .On(u => u.Contains("/statuses"), "{\"value\":[{\"state\":\"succeeded\",\"iterationId\":1}]}")
            .On(u => u.Contains("/iterations"), "{\"value\":[{\"id\":1}]}")
            .On(u => u.Contains("/evaluations"), "{\"value\":[" + Evaluation(BuildPolicyTypeIdForTests, true, "approved") + "]}")
            .On(u => u.Contains("/threads"), "{\"value\":[]}")
            .On(u => u.Contains("/pullrequests/7?"), "{\"status\":\"active\",\"mergeStatus\":\"succeeded\",\"lastMergeSourceCommit\":{\"commitId\":\"az-head\"},"
                + "\"repository\":{\"project\":{\"id\":\"proj-guid\"}}}");

        var snapshot = await CreateService(db, handler).GetPullRequestSnapshotAsync(AzureRepoUrl, "7");

        Assert.Equal(unread, snapshot!.Unreadable);
        Assert.Contains(unread, PrMergeGate.Refusal(snapshot));
        Assert.NotEqual(RemotePrCiStatus.Passed, snapshot.Ci);
    }

    [Theory]
    // A success posted for the push before the newest says nothing about the newest.
    [InlineData("""{"id":1,"state":"succeeded","iterationId":1,"context":{"name":"build"}}""", RemotePrCiStatus.None)]
    // The latest of a context speaks for it, here one for the pull request as a whole, and an older push's failure does not.
    [InlineData("""
        {"id":1,"state":"pending","iterationId":2,"context":{"name":"build"}},
        {"id":2,"state":"succeeded","context":{"name":"build"}},
        {"id":3,"state":"failed","iterationId":1,"context":{"name":"lint"}}
        """, RemotePrCiStatus.Passed)]
    public async Task GetPullRequestSnapshotAsync_azure_devops_counts_only_the_statuses_of_the_newest_push(
        string statuses, RemotePrCiStatus expected)
    {
        using var db = new TestDb();
        AddAzureDevOps(db);

        var handler = new AzureHandler()
            .On(u => u.Contains("/statuses"), "{\"value\":[" + statuses + "]}")
            .On(u => u.Contains("/iterations"), "{\"value\":[{\"id\":1},{\"id\":2}]}")
            .On(u => u.Contains("/threads") || u.Contains("/evaluations"), "{\"value\":[]}")
            .On(u => u.Contains("/pullrequests/7?"), "{\"status\":\"active\",\"mergeStatus\":\"succeeded\",\"repository\":{\"project\":{\"id\":\"proj-guid\"}}}");

        var snapshot = await CreateService(db, handler).GetPullRequestSnapshotAsync(AzureRepoUrl, "7");

        Assert.Equal(expected, snapshot!.Ci);
        Assert.Null(snapshot.Unreadable);
    }

    [Fact]
    public async Task GetPullRequestSnapshotAsync_azure_devops_reads_every_page_of_policy_evaluations()
    {
        using var db = new TestDb();
        AddAzureDevOps(db);

        var handler = new AzureHandler { PagesEvaluations = true }
            .On(u => u.Contains("$skip=0"), "{\"value\":[" + Evaluation(BuildPolicyTypeIdForTests, true, "approved") + "]}")
            .On(u => u.Contains("$skip=1"), "{\"value\":[" + Evaluation(MinimumReviewersPolicyTypeId, true, "rejected") + "]}")
            .On(u => u.Contains("/threads") || u.Contains("/statuses") || u.Contains("/evaluations"), "{\"value\":[]}")
            .On(u => u.Contains("/pullrequests/7?"), "{\"status\":\"active\",\"mergeStatus\":\"succeeded\",\"repository\":{\"project\":{\"id\":\"proj-guid\"}}}");

        var snapshot = await CreateService(db, handler).GetPullRequestSnapshotAsync(AzureRepoUrl, "7");

        Assert.True(snapshot!.MergeBlocked);
        Assert.Null(snapshot.Unreadable);
    }

    [Fact]
    public async Task GetPullRequestSnapshotAsync_azure_devops_reads_a_draft()
    {
        using var db = new TestDb();
        AddAzureDevOps(db);

        var handler = new AzureHandler()
            .On(u => u.Contains("/threads") || u.Contains("/statuses") || u.Contains("/evaluations"), "{\"value\":[]}")
            .On(u => u.Contains("/pullrequests/7?"), "{\"status\":\"active\",\"isDraft\":true,\"mergeStatus\":\"succeeded\",\"lastMergeSourceCommit\":{\"commitId\":\"az-head\"}}");

        var snapshot = await CreateService(db, handler).GetPullRequestSnapshotAsync(AzureRepoUrl, "7");

        Assert.True(snapshot!.Draft);
        Assert.False(snapshot.MergeBlocked);
        Assert.Equal("az-head", snapshot.HeadSha);
    }

    [Fact]
    public async Task GetPullRequestSnapshotAsync_azure_devops_reports_a_completed_pull_request_as_merged()
    {
        using var db = new TestDb();
        AddAzureDevOps(db);

        var handler = new AzureHandler()
            .On(u => u.Contains("/threads") || u.Contains("/statuses") || u.Contains("/evaluations"), "{\"value\":[]}")
            .On(u => u.Contains("/pullrequests/7?"), "{\"status\":\"completed\",\"mergeStatus\":\"succeeded\"}");

        var snapshot = await CreateService(db, handler).GetPullRequestSnapshotAsync(AzureRepoUrl, "7");

        Assert.Equal("closed", snapshot!.State);
        Assert.True(snapshot.Merged);
    }

    [Fact]
    public async Task GetCheckLogAsync_azure_devops_returns_the_tail_of_the_step_that_failed()
    {
        using var db = new TestDb();
        AddAzureDevOps(db);

        var log = string.Join("\n", Enumerable.Range(1, 500).Select(i => $"line {i}"));
        var handler = new AzureHandler()
            .On(u => u.Contains("/builds/4242/timeline"),
                "{\"records\":[{\"result\":\"succeeded\",\"log\":{\"id\":1}},{\"result\":\"failed\",\"log\":{\"id\":9}}]}")
            .On(u => u.Contains("/builds/4242/logs/9"), log);

        var window = await CreateService(db, handler)
            .GetCheckLogAsync(AzureRepoUrl, "4242", tailLines: 3, offset: 0);

        Assert.True(window.Available);
        Assert.Equal("line 498\nline 499\nline 500", window.Text);
        Assert.Equal(500, window.TotalLines);
    }

    private static System.Text.RegularExpressions.Regex Pattern(string p, bool regex = false)
        => new(regex ? p : System.Text.RegularExpressions.Regex.Escape(p),
            System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));

    /// <summary>A log whose failure sits well beyond what the tail window can reach.</summary>
    private static string LogWithFailureFar()
    {
        var lines = Enumerable.Range(1, 1000).Select(i => $"setup {i}").ToList();
        lines.Add("Failed MyTests.Does_the_thing [12 ms]");
        lines.Add("  Error Message: expected 1 but was 2");
        lines.AddRange(Enumerable.Range(1, 30_000).Select(i => $"server noise {i} " + new string('.', 60)));
        return string.Join("\n", lines);
    }

    [Fact]
    public async Task SearchCheckLogAsync_finds_a_failure_two_megabytes_from_the_end_on_github()
    {
        using var db = new TestDb();
        AddGitHub(db);
        var log = LogWithFailureFar();
        Assert.True(log.Length > 2_000_000);
        var handler = new RoutingHttpHandler().Map(u => u.Contains("/actions/jobs/67890/logs"), () => log);

        var result = await CreateService(db, handler)
            .SearchCheckLogAsync("https://github.com/team/repo", "67890", Pattern("failed"), context: 2);

        AssertFailureFound(result, log);
    }

    [Fact]
    public async Task SearchCheckLogAsync_finds_a_failure_two_megabytes_from_the_end_on_azure_devops()
    {
        using var db = new TestDb();
        AddAzureDevOps(db);
        var log = LogWithFailureFar();
        var handler = new AzureHandler()
            .On(u => u.Contains("/builds/4242/timeline"), "{\"records\":[{\"result\":\"failed\",\"log\":{\"id\":9}}]}")
            .On(u => u.Contains("/builds/4242/logs/9"), log);

        var result = await CreateService(db, handler)
            .SearchCheckLogAsync(AzureRepoUrl, "4242", Pattern("failed"), context: 2);

        AssertFailureFound(result, log);
    }

    private static void AssertFailureFound(RemoteCiLogSearch result, string log)
    {
        var totalLines = log.Count(c => c == '\n') + 1;
        Assert.True(result.Available);
        Assert.Equal(1, result.TotalMatches);
        Assert.Equal(0, result.Omitted);
        Assert.Equal(totalLines, result.TotalLines);
        var match = Assert.Single(result.Matches);
        Assert.Equal(1001, match.Line);
        Assert.Equal(totalLines - 1001, match.Offset);
        Assert.Equal(
            "999: setup 999\n1000: setup 1000\n1001: Failed MyTests.Does_the_thing [12 ms]\n1002:   Error Message: expected 1 but was 2\n1003: server noise 1 " + new string('.', 60),
            match.Text);

    }

    [Fact]
    public async Task SearchCheckLogAsync_bounds_the_answer_when_many_lines_match_and_says_what_it_left_out()
    {
        using var db = new TestDb();
        AddGitHub(db);
        var log = string.Join("\n", Enumerable.Range(1, 1000).Select(i => i % 10 == 0 ? $"error {i}" : $"ok {i}"));
        var handler = new RoutingHttpHandler().Map(u => u.Contains("/actions/jobs/67890/logs"), () => log);

        var result = await CreateService(db, handler)
            .SearchCheckLogAsync("https://github.com/team/repo", "67890", Pattern("error"), context: 1);

        Assert.Equal(100, result.TotalMatches);
        Assert.Equal(50, result.TotalMatches - result.Omitted);
        Assert.Equal(50, result.Omitted);
        Assert.Equal(50, result.Matches.Count);
        Assert.Equal(10, result.Matches[0].Line);
        Assert.Contains("left out", result.Message);
        Assert.Contains("aroundLine", result.Message);
        Assert.True(result.Matches.Sum(m => m.Text.Length) <= 16_000);
    }

    [Fact]
    public async Task SearchCheckLogAsync_keeps_very_long_lines_under_the_character_bound()
    {
        using var db = new TestDb();
        AddGitHub(db);
        var log = string.Join("\n", Enumerable.Range(1, 40).Select(i => $"error {i} " + new string('x', 100_000)));
        var handler = new RoutingHttpHandler().Map(u => u.Contains("/actions/jobs/67890/logs"), () => log);

        var result = await CreateService(db, handler)
            .SearchCheckLogAsync("https://github.com/team/repo", "67890", Pattern("error"), context: 3);

        Assert.Equal(40, result.TotalMatches);
        Assert.True(result.Omitted > 0);
        Assert.NotEmpty(result.Matches);
        Assert.True(result.Matches.Sum(m => m.Text.Length) <= 16_000, "answer exceeded the character bound");
    }

    [Fact]
    public async Task SearchCheckLogAsync_merges_blocks_whose_context_overlaps()
    {
        using var db = new TestDb();
        AddGitHub(db);
        var log = string.Join("\n", Enumerable.Range(1, 30).Select(i => i is 10 or 12 or 25 ? $"boom {i}" : $"ok {i}"));
        var handler = new RoutingHttpHandler().Map(u => u.Contains("/actions/jobs/67890/logs"), () => log);

        var result = await CreateService(db, handler)
            .SearchCheckLogAsync("https://github.com/team/repo", "67890", Pattern("boom"), context: 2);

        Assert.Equal(3, result.TotalMatches);
        Assert.Equal(2, result.Matches.Count);
        Assert.Equal(10, result.Matches[0].Line);
        Assert.Equal("8: ok 8\n9: ok 9\n10: boom 10\n11: ok 11\n12: boom 12\n13: ok 13\n14: ok 14", result.Matches[0].Text);
        Assert.Equal(25, result.Matches[1].Line);
        Assert.Equal(5, result.Matches[1].Offset);
    }

    [Fact]
    public async Task GetCheckLogAroundAsync_reads_around_a_match_the_tail_window_cannot_reach()
    {
        using var db = new TestDb();
        AddGitHub(db);
        var log = LogWithFailureFar();
        var handler = new RoutingHttpHandler().Map(u => u.Contains("/actions/jobs/67890/logs"), () => log);
        var service = CreateService(db, handler);

        var match = Assert.Single((await service.SearchCheckLogAsync(
            "https://github.com/team/repo", "67890", Pattern("failed"), context: 0)).Matches);
        var tail = await service.GetCheckLogAsync("https://github.com/team/repo", "67890", tailLines: 5, offset: match.Offset);
        Assert.Equal(string.Empty, tail.Text);

        var around = await service.GetCheckLogAroundAsync("https://github.com/team/repo", "67890", match.Line, lines: 4);

        Assert.True(around.Available);
        Assert.Equal(
            "setup 999\nsetup 1000\nFailed MyTests.Does_the_thing [12 ms]\n  Error Message: expected 1 but was 2",
            around.Text);
        Assert.Equal(4, around.Lines);
        Assert.Equal(match.Offset - 1, around.Offset);
        Assert.Equal(31_002, around.TotalLines);
    }

    [Fact]
    public async Task GetCheckLogAroundAsync_keeps_to_the_character_limit_around_the_requested_line()
    {
        using var db = new TestDb();
        AddGitHub(db);
        // 40 lines of ~3,000 characters: far more than 16,000 requested around line 20.
        var log = string.Join("\n", Enumerable.Range(1, 40).Select(i => $"L{i} " + new string('x', 3_000)));
        var handler = new RoutingHttpHandler().Map(u => u.Contains("/actions/jobs/67890/logs"), () => log);

        var around = await CreateService(db, handler)
            .GetCheckLogAroundAsync("https://github.com/team/repo", "67890", line: 20, lines: 40);

        var text = around.Text!;
        Assert.True(text.Length <= 16_000, $"answer was {text.Length} characters");
        var returned = text.Split('\n');
        Assert.Contains(returned, l => l.StartsWith("L20 "));
        Assert.Equal(returned.Length, around.Lines);
        var firstLine = int.Parse(returned[0].Split(' ')[0][1..]);
        var lastLine = int.Parse(returned[^1].Split(' ')[0][1..]);
        Assert.Equal(lastLine - firstLine + 1, returned.Length);
        Assert.Equal(40 - lastLine, around.Offset);
        Assert.Equal(40, around.TotalLines);
        Assert.True(around.Truncated);
        Assert.Equal($"Lines {firstLine}-{lastLine} of 40.", around.Message);
    }

    [Fact]
    public async Task GetCheckLogAroundAsync_says_so_when_the_line_is_past_the_end()
    {
        using var db = new TestDb();
        AddGitHub(db);
        var handler = new RoutingHttpHandler().Map(u => u.Contains("/actions/jobs/67890/logs"), () => "a\nb\nc");

        var around = await CreateService(db, handler)
            .GetCheckLogAroundAsync("https://github.com/team/repo", "67890", 99, lines: 5);

        Assert.True(around.Available);
        Assert.Contains("past its end", around.Message);
    }

    [Fact]
    public async Task SearchCheckLogAsync_never_returns_a_block_without_its_match_when_the_character_bound_is_hit()
    {
        using var db = new TestDb();
        AddGitHub(db);
        // ~1,000-character lines, matches far apart: the bound lands inside a block's context.
        var log = string.Join("\n", Enumerable.Range(1, 400).Select(i =>
            (i % 40 == 0 ? $"error {i} " : $"ok {i} ") + new string('x', 1000)));
        var handler = new RoutingHttpHandler().Map(u => u.Contains("/actions/jobs/67890/logs"), () => log);

        var result = await CreateService(db, handler)
            .SearchCheckLogAsync("https://github.com/team/repo", "67890", Pattern("error"), context: 3);

        Assert.Equal(10, result.TotalMatches);
        Assert.True(result.Omitted > 0);
        Assert.Equal(result.TotalMatches - result.Omitted, result.Matches.Count);
        Assert.All(result.Matches, m => Assert.Contains($"{m.Line}: error", m.Text));
        Assert.True(result.Matches.Sum(m => m.Text.Length) <= 16_000);
    }

    [Fact]
    public async Task SearchCheckLogAsync_reports_no_match_as_an_answer()
    {
        using var db = new TestDb();
        AddGitHub(db);
        var handler = new RoutingHttpHandler().Map(u => u.Contains("/actions/jobs/67890/logs"), () => "a\nb\nc");

        var result = await CreateService(db, handler)
            .SearchCheckLogAsync("https://github.com/team/repo", "67890", Pattern("zzz"), context: 3);

        Assert.True(result.Available);
        Assert.Empty(result.Matches);
        Assert.Equal(0, result.TotalMatches);
        Assert.Equal(3, result.TotalLines);
    }

    [Fact]
    public async Task SearchCheckLogAsync_refuses_a_pattern_that_backtracks_endlessly()
    {
        using var db = new TestDb();
        AddGitHub(db);
        var log = "ok\n" + new string('a', 40) + "!\nok";
        var handler = new RoutingHttpHandler().Map(u => u.Contains("/actions/jobs/67890/logs"), () => log);

        var result = await CreateService(db, handler)
            .SearchCheckLogAsync("https://github.com/team/repo", "67890", Pattern("^(a+)+$", regex: true), context: 3);

        Assert.True(result.Refused);
        Assert.Contains("too slow", result.Message);
    }

    [Fact]
    public async Task SearchCheckLogAsync_on_forgejo_says_its_ci_lives_elsewhere()
    {
        using var db = new TestDb();
        db.Context.RemoteProviders.Add(new RemoteProvider
        {
            Id = Guid.NewGuid(), Name = "forgejo", Type = "Forgejo", Url = "https://forge.example", ApiKey = "k",
        });
        db.Context.SaveChanges();

        var result = await CreateService(db, new RoutingHttpHandler())
            .SearchCheckLogAsync("https://forge.example/team/repo", "44", Pattern("failed"), context: 3);

        Assert.False(result.Available);
        Assert.Contains("Forgejo", result.Message);
    }

    [Fact]
    public async Task SearchCheckLogAsync_without_a_configured_provider_is_an_answer_not_a_throw()
    {
        using var db = new TestDb();
        var result = await CreateService(db, new RoutingHttpHandler())
            .SearchCheckLogAsync("https://unknown.example/team/repo", "1", Pattern("failed"), context: 3);

        Assert.False(result.Available);
        Assert.NotNull(result.Message);
    }

    [Fact]
    public async Task SearchCheckLogAsync_reports_a_transport_failure_without_echoing_its_internals()
    {
        using var db = new TestDb();
        AddGitHub(db);

        var result = await CreateService(db, new ThrowingHandler("connect to 10.1.2.3:443 failed"))
            .SearchCheckLogAsync("https://github.com/team/repo", "67890", Pattern("failed"), context: 3);

        Assert.False(result.Available);
        Assert.DoesNotContain("10.1.2.3", result.Message);
    }

    [Fact]
    public async Task GetCheckLogAsync_azure_devops_says_so_when_the_build_kept_no_logs()
    {
        using var db = new TestDb();
        AddAzureDevOps(db);

        var handler = new AzureHandler()
            .On(u => u.Contains("/builds/4242/timeline"), "{\"records\":[]}")
            .On(u => u.Contains("/builds/4242/logs"), "{\"value\":[]}");

        var window = await CreateService(db, handler)
            .GetCheckLogAsync(AzureRepoUrl, "4242", tailLines: 3, offset: 0);

        Assert.False(window.Available);
        Assert.Contains("No log for this check", window.Message);
    }

    [Fact]
    public async Task CreatePullRequestCommentAsync_azure_devops_opens_a_thread()
    {
        using var db = new TestDb();
        AddAzureDevOps(db);

        var handler = new AzureHandler().On(_ => true, "{}");

        Assert.True((await CreateService(db, handler).CreatePullRequestCommentAsync(AzureRepoUrl, "7", "well spotted")).Ok);
        var call = Assert.Single(handler.Calls);
        Assert.Equal($"{AzureGitApi}/pullrequests/7/threads?api-version=7.1", call.Url);
        Assert.Contains("well spotted", call.Body);
    }

    [Fact]
    public async Task DeleteBranchAsync_azure_devops_updates_the_ref_to_the_null_object_id()
    {
        using var db = new TestDb();
        AddAzureDevOps(db);

        var handler = new AzureHandler()
            .On(u => u.Contains("/refs?filter="), "{\"value\":[{\"name\":\"refs/heads/ild/wi-1\",\"objectId\":\"cafe\"}]}")
            .On(_ => true, "{}");

        Assert.True(await CreateService(db, handler).DeleteBranchAsync(AzureRepoUrl, "ild/wi-1"));
        Assert.Equal(2, handler.Calls.Count);
        Assert.Contains("cafe", handler.Calls[1].Body);
        Assert.Contains("0000000000000000000000000000000000000000", handler.Calls[1].Body);
    }

    [Fact]
    public void ExtractRepoUrl_reads_an_azure_devops_pull_request_url()
    {
        Assert.Equal("7", RemotePrUrl.ExtractPrNumber($"{AzureRepoUrl}/pullrequest/7"));
        Assert.Equal(AzureRepoUrl, RemotePrUrl.ExtractRepoUrl($"{AzureRepoUrl}/pullrequest/7"));
    }

    [Fact]
    public async Task RegisterWebhookAsync_azure_devops_subscribes_with_the_secret_as_the_basic_password()
    {
        using var db = new TestDb();
        db.Context.RemoteProviders.Add(new RemoteProvider
        {
            Id = Guid.NewGuid(),
            Name = "azure",
            Type = "AzureDevOps",
            Url = AzureOrganizationUrl,
            ApiKey = "pat-token",
            WebhookSecret = "hook-secret",
        });
        db.Context.SaveChanges();

        var handler = new AzureHandler()
            .On(u => u.EndsWith("/repositories/app?api-version=7.1", StringComparison.Ordinal),
                "{\"id\":\"repo-guid\",\"project\":{\"id\":\"proj-guid\"}}")
            .On(_ => true, "{}");

        await CreateService(db, handler).RegisterWebhookAsync(AzureRepoUrl, "https://ild.example/api/v1/webhooks/azuredevops");

        var subscriptions = handler.Calls.Where(c => c.Url.Contains("/_apis/hooks/subscriptions")).ToList();
        Assert.Equal(3, subscriptions.Count);
        Assert.All(subscriptions, s => Assert.Contains("\"basicAuthPassword\":\"hook-secret\"", s.Body));
        Assert.All(subscriptions, s => Assert.Contains("repo-guid", s.Body));
        Assert.Contains(subscriptions, s => s.Body.Contains("git.pullrequest.merged"));
    }

    [Fact]
    public async Task RegisterWebhookAsync_azure_devops_registers_nothing_without_a_secret_to_verify_against()
    {
        // The Basic password is the whole verification; a subscription created
        // without one could only ever deliver requests the controller rejects.
        using var db = new TestDb();
        AddAzureDevOps(db);

        var handler = new AzureHandler().On(_ => true, "{}");
        await CreateService(db, handler).RegisterWebhookAsync(AzureRepoUrl, "https://ild.example/api/v1/webhooks/azuredevops");

        Assert.Empty(handler.Calls);
    }

    [Theory]
    // Server, with a virtual directory in front of the collection.
    [InlineData(
        "https://tfs.contoso.com/tfs",
        "https://tfs.contoso.com/tfs/DefaultCollection/widgets/_git/app",
        "https://tfs.contoso.com/tfs/DefaultCollection/widgets/_apis/git/repositories/app/pullrequests?api-version=7.1")]
    // Server, collection straight off the host root.
    [InlineData(
        "https://tfs.contoso.com",
        "https://tfs.contoso.com/DefaultCollection/widgets/_git/app",
        "https://tfs.contoso.com/DefaultCollection/widgets/_apis/git/repositories/app/pullrequests?api-version=7.1")]
    // Legacy host with a collection above the project.
    [InlineData(
        "https://contoso.visualstudio.com",
        "https://contoso.visualstudio.com/DefaultCollection/widgets/_git/app",
        "https://contoso.visualstudio.com/DefaultCollection/widgets/_apis/git/repositories/app/pullrequests?api-version=7.1")]
    public async Task CreatePullRequestAsync_resolves_a_self_hosted_azure_devops_server_repository(
        string providerUrl, string repoUrl, string expectedApiUrl)
    {
        using var db = new TestDb();
        AddAzureDevOps(db, url: providerUrl);

        var handler = new AzureHandler().On(_ => true, "{\"pullRequestId\":42}");
        var result = await CreateService(db, handler).CreatePullRequestAsync(repoUrl, "ild/test", "main", "t", "b");

        Assert.Null(result.Error);
        Assert.Equal(expectedApiUrl, Assert.Single(handler.Calls).Url);
        Assert.Equal($"{repoUrl}/pullrequest/42", result.HtmlUrl);
    }

    [Fact]
    public async Task RegisterWebhookAsync_azure_devops_server_subscribes_at_the_collection_root()
    {
        // Service hooks live above the project, which on Server is the
        // collection — past any virtual directory the host serves it under.
        using var db = new TestDb();
        db.Context.RemoteProviders.Add(new RemoteProvider
        {
            Id = Guid.NewGuid(),
            Name = "azure",
            Type = "AzureDevOps",
            Url = "https://tfs.contoso.com/tfs",
            ApiKey = "pat-token",
            WebhookSecret = "hook-secret",
        });
        db.Context.SaveChanges();

        var handler = new AzureHandler()
            .On(u => u.EndsWith("/repositories/app?api-version=7.1", StringComparison.Ordinal),
                "{\"id\":\"repo-guid\",\"project\":{\"id\":\"proj-guid\"}}")
            .On(_ => true, "{}");

        await CreateService(db, handler).RegisterWebhookAsync(
            "https://tfs.contoso.com/tfs/DefaultCollection/widgets/_git/app", "https://ild.example/hook");

        Assert.All(
            handler.Calls.Where(c => c.Url.Contains("/hooks/subscriptions")),
            s => Assert.StartsWith("https://tfs.contoso.com/tfs/DefaultCollection/_apis/hooks/subscriptions", s.Url));
    }

    [Fact]
    public async Task GetPullRequestSnapshotAsync_azure_devops_retries_while_the_merge_status_is_still_queued()
    {
        // Azure DevOps computes mergeability after a push; reporting the first
        // "queued" verbatim would persist a stale unknown for a whole heartbeat.
        using var db = new TestDb();
        AddAzureDevOps(db);

        var prCalls = 0;
        var handler = new AzureHandler()
            .On(u => u.Contains("/threads") || u.Contains("/statuses") || u.Contains("/evaluations"), "{\"value\":[]}")
            .OnRequest(u => u.Contains("/pullrequests/7?"), _ =>
            {
                prCalls++;
                return Json(prCalls == 1
                    ? "{\"status\":\"active\",\"mergeStatus\":\"queued\"}"
                    : "{\"status\":\"active\",\"mergeStatus\":\"succeeded\"}");
            });

        var snapshot = await CreateService(db, handler).GetPullRequestSnapshotAsync(AzureRepoUrl, "7");

        Assert.True(snapshot!.Mergeable);
        Assert.True(prCalls >= 2, $"expected a retry while the merge status was queued; PR fetched {prCalls} time(s)");
    }

    /// <summary>
    /// What the log reader holds is measured as process-wide memory, so whatever
    /// another test allocates while this one runs counts as retained here. Nested
    /// to reach the helpers above, and in its own non-parallel collection so the
    /// measurement is about the reader rather than about the rest of the suite.
    /// </summary>
    [Collection("LogWindowMemory")]
    public class LogWindowMemory
    {
        [Fact]
        public async Task GetCheckLogAsync_holds_only_the_window_of_a_huge_log_not_the_log()
        {
            // A CI log runs to tens of megabytes. Reducing it to a 16k window must
            // not cost several times its size in strings first, so the reader
            // streams and keeps only the lines the window could still need.
            using var db = new TestDb();
            AddGitHub(db);

            // ~24 MB of log, streamed from a generator so the test itself does not
            // hold it either — anything the reader retains shows up as growth here.
            var handler = new StreamingLogHandler(lineCount: 200_000, lineLength: 120);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            var before = GC.GetTotalMemory(true);

            var window = await CreateService(db, handler)
                .GetCheckLogAsync("https://github.com/team/repo", "67890", tailLines: 10, offset: 0);

            var retained = GC.GetTotalMemory(true) - before;

            Assert.True(window.Available);
            Assert.Equal(200_000, window.TotalLines);
            Assert.Equal(10, window.Lines);
            Assert.EndsWith("line 200000", window.Text!.TrimEnd());
            // Buffering the body would leave tens of MB live at this point.
            Assert.True(retained < 8_000_000, $"reading the log retained {retained / 1_000_000.0:F1} MB");
        }
    }
}
