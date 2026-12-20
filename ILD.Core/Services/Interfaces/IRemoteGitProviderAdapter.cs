using System.Net.Http;
using ILD.Data.DTOs;
using ILD.Data.Entities;

namespace ILD.Core.Services.Interfaces;

public interface IRemoteGitProviderAdapter
{
    string ProviderType { get; }
    string WebhookRouteSegment { get; }
    /// <summary>The most characters the provider accepts in a pull request description, or null where it documents no maximum.</summary>
    int? MaxPullRequestDescriptionLength => null;
    ResolvedRemoteRepository? TryResolve(RemoteProvider provider, Uri repoUri);
    Task<RemotePrResult> CreatePullRequestAsync(HttpClient http, ResolvedRemoteRepository repo, string sourceBranch, string targetBranch, string title, string body);
    /// <summary>
    /// The open pull request whose head is <paramref name="sourceBranch"/>, or
    /// null when there is none or the forge could not be asked. Best-effort by
    /// design: a caller that gets null goes on to create one, and the forge
    /// refuses a duplicate if the answer was wrong.
    /// </summary>
    Task<RemotePrResult?> FindOpenPullRequestAsync(HttpClient http, ResolvedRemoteRepository repo, string sourceBranch);
    Task<bool> MergePullRequestAsync(HttpClient http, ResolvedRemoteRepository repo, string prNumber, string? expectedHeadSha = null);
    /// <summary>Cancel the auto-merge an earlier version of ILD turned on. True when the provider no longer has it armed.</summary>
    Task<bool> DisablePullRequestAutoMergeAsync(HttpClient http, ResolvedRemoteRepository repo, string prNumber);
    Task RegisterWebhookAsync(HttpClient http, ResolvedRemoteRepository repo, string callbackUrl);
    Task UnregisterWebhookAsync(HttpClient http, ResolvedRemoteRepository repo, string callbackUrl);
    Task<RemotePrStatus> GetPullRequestStatusAsync(HttpClient http, ResolvedRemoteRepository repo, string prNumber);
    Task<RemotePrSnapshot?> GetPullRequestSnapshotAsync(HttpClient http, ResolvedRemoteRepository repo, string prNumber);
    /// <summary>
    /// A window onto one failing check's log, fetched with the provider
    /// credentials the agent does not hold. <paramref name="checkId"/> is the
    /// handle carried on <see cref="RemotePrCheck.CheckId"/>;
    /// <paramref name="tailLines"/> counts back from the end (where the error
    /// is) and <paramref name="offset"/> skips that many lines from the end, so
    /// an agent can walk backwards. Providers whose CI lives outside the forge
    /// return <see cref="RemoteCiLog.Unavailable"/> rather than throwing.
    /// </summary>
    Task<RemoteCiLog> GetCheckLogAsync(HttpClient http, ResolvedRemoteRepository repo, string checkId, int tailLines, int offset);

    /// <summary>
    /// Search the whole log of one check for lines matching <paramref name="pattern"/>,
    /// with <paramref name="context"/> lines either side. Streams the log; an
    /// unavailable log comes back as <see cref="RemoteCiLogSearch.Unavailable"/>.
    /// </summary>
    Task<RemoteCiLogSearch> SearchCheckLogAsync(
        HttpClient http, ResolvedRemoteRepository repo, string checkId, System.Text.RegularExpressions.Regex pattern, int context);

    /// <summary>
    /// <paramref name="lines"/> lines of one check's log around the 1-based <paramref name="line"/>,
    /// wherever it is in the log. Streams the log; unavailable comes back as <see cref="RemoteCiLog.Unavailable"/>.
    /// </summary>
    Task<RemoteCiLog> GetCheckLogAroundAsync(HttpClient http, ResolvedRemoteRepository repo, string checkId, int line, int lines);

    /// <summary>
    /// The whole review ledger for a pull request: every inline comment with the
    /// commit it was written against and its thread's state, every finding a
    /// review body carries without surfacing it as a thread, and every review's
    /// verdict. A forge that cannot be read answers with
    /// <see cref="RemotePrReviewLedger.Unavailable"/>.
    /// </summary>
    Task<RemotePrReviewLedger> GetPullRequestReviewLedgerAsync(HttpClient http, ResolvedRemoteRepository repo, string prNumber);

    /// <summary>Answer one review comment on its own thread, with the provider credentials.</summary>
    Task<RemotePrWriteResult> ReplyToReviewThreadAsync(HttpClient http, ResolvedRemoteRepository repo, string prNumber, string commentId, string body);

    /// <summary>Whether this provider can resolve a review thread at all.</summary>
    bool SupportsThreadResolution { get; }

    /// <summary>
    /// Mark a review thread resolved. Providers whose API has no thread concept
    /// say so rather than claiming success — the same degradation
    /// <see cref="GetCheckLogAsync"/> uses.
    /// </summary>
    Task<RemotePrWriteResult> ResolveReviewThreadAsync(HttpClient http, ResolvedRemoteRepository repo, string prNumber, string threadId);

    Task<bool> DeleteBranchAsync(HttpClient http, ResolvedRemoteRepository repo, string branchName);
    Task<RemotePrWriteResult> CreatePullRequestCommentAsync(HttpClient http, ResolvedRemoteRepository repo, string prNumber, string body);

    /// <summary>
    /// Publish a report with images on the pull request. The adapter hosts <paramref name="images"/> on the provider (never in the
    /// repository), replaces each image's reference in <paramref name="markdown"/> with the URL it got, and publishes the report:
    /// as a pull request artifact where the provider has them, and as a comment. <see cref="RemotePrWriteResult.Ok"/> is
    /// false only when nothing reached the pull request; on success <see cref="RemotePrWriteResult.Message"/> is a warning
    /// (an image that could not be hosted, a preview that is off) or null. <paramref name="headSha"/> is the pushed commit, null when unknown.
    /// </summary>
    Task<RemotePrWriteResult> PublishPullRequestArtifactAsync(
        HttpClient http, ResolvedRemoteRepository repo, string prNumber, string? headSha, string name, string markdown, IReadOnlyList<PrArtifactImage> images);
    /// <summary>
    /// Ask the provider who its API key belongs to, with the same auth every
    /// other call uses, and classify the answer. Transport failures are
    /// answers; only cancellation of <paramref name="ct"/> escapes.
    /// </summary>
    Task<ConnectionTestResult> TestConnectionAsync(HttpClient http, RemoteProvider provider, CancellationToken ct);

    /// <summary>
    /// The issue a URL names, when it is on this adapter's provider: the same host, and on Azure DevOps the same
    /// organisation as <paramref name="home"/>, the repository the work item belongs to. Null for any other URL,
    /// including a pull request or a page that is not an issue.
    /// </summary>
    RemoteIssueRef? TryParseIssueUrl(RemoteProvider provider, Uri issueUri, ResolvedRemoteRepository home);

    /// <summary>
    /// Null when the issue exists, is readable and is an issue (not a pull request, and on Azure DevOps a User Story or
    /// Bug); otherwise why not. Throws <see cref="HttpRequestException"/> when the provider is unavailable (a server error, a
    /// rate limit or no answer), which is not an answer about the issue.
    /// </summary>
    Task<string?> CheckIssueAsync(HttpClient http, RemoteProvider provider, RemoteIssueRef issue, CancellationToken ct);

    /// <summary>
    /// The tracker to list: <paramref name="home"/>'s own when <paramref name="scope"/> is null, otherwise another
    /// repository (<c>owner/repo</c>) or, on Azure DevOps, another project of the same organisation. Null when
    /// <paramref name="scope"/> is not a name this provider's trackers have.
    /// </summary>
    RemoteIssueRef? TryResolveIssueScope(ResolvedRemoteRepository home, string? scope);

    /// <summary>Read one issue with its comments, using the provider credentials.</summary>
    Task<RemoteIssueResult<RemoteIssue>> GetIssueAsync(HttpClient http, RemoteProvider provider, RemoteIssueRef issue, CancellationToken ct);

    Task<RemoteIssueResult<RemoteIssuePage>> ListIssuesAsync(
        HttpClient http, RemoteProvider provider, RemoteIssueRef scope, RemoteIssueQuery query, CancellationToken ct);

    /// <summary>Post a comment on an issue, using the provider credentials.</summary>
    Task<RemoteIssueCommentResult> CreateIssueCommentAsync(
        HttpClient http, RemoteProvider provider, RemoteIssueRef issue, string body, CancellationToken ct);

    bool VerifyWebhookSignature(string body, IReadOnlyDictionary<string, string> headers, string secret);
    WebhookPayload? ParseWebhookPayload(string body, IReadOnlyDictionary<string, string> headers);
}