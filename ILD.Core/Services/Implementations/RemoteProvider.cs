using ILD.Core.Services.Implementations.RemoteProviders;
using ILD.Data.DTOs;
using ILD.Data.Stores.Interfaces;
using ILD.Core.Services.Interfaces;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <summary>
/// Forgejo / Gitea REST API client. Repo URL is expected to be
/// "https://host/owner/repo" or "https://host/owner/repo.git".
/// </summary>
public class RemoteProviderService : IRemoteProvider
{
    private readonly IProviderStore _providerStore;
    private readonly IReadOnlyList<IRemoteGitProviderAdapter> _adapters;
    private readonly HttpClient _http;
    private readonly ILogger<RemoteProviderService>? _log;

    public RemoteProviderService(
        IProviderStore providerStore,
        IEnumerable<IRemoteGitProviderAdapter> adapters,
        HttpClient http,
        ILogger<RemoteProviderService>? log = null)
    {
        _providerStore = providerStore;
        _adapters = adapters.ToArray();
        _http = http;
        _log = log;
    }

    public async Task<int?> MaxPullRequestDescriptionLengthAsync(string repoUrl)
        => (await ResolveAsync(repoUrl))?.Adapter.MaxPullRequestDescriptionLength;

    public async Task<RemotePrResult> CreatePullRequestAsync(string repoUrl, string sourceBranch, string targetBranch, string title, string body)
    {
        var resolved = await ResolveAsync(repoUrl);
        if (resolved == null) return new RemotePrResult(null, null, RemotePrStatus.Open, "no provider configured");
        try
        {
            return await resolved.Adapter.CreatePullRequestAsync(_http, resolved, sourceBranch, targetBranch, title, body);
        }
        catch (Exception ex)
        {
            return new RemotePrResult(null, null, RemotePrStatus.Open, ex.Message);
        }
    }

    public async Task<RemotePrResult?> FindOpenPullRequestAsync(string repoUrl, string sourceBranch)
    {
        var resolved = await ResolveAsync(repoUrl);
        if (resolved == null) return null;
        try { return await resolved.Adapter.FindOpenPullRequestAsync(_http, resolved, sourceBranch); }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or TaskCanceledException)
        {
            // Null still means "none found" to the caller, which goes on to create one; the log is what tells a
            // failed lookup from an empty one when that create is refused as a duplicate.
            _log?.LogWarning(ex, "Looking up the open pull request for {Branch} failed on {RepoUrl}", sourceBranch, RepositoryManager.WithoutUserInfo(repoUrl));
            return null;
        }
    }

    public async Task<bool> MergePullRequestAsync(string repoUrl, string prNumber, string? expectedHeadSha = null)
    {
        var resolved = await ResolveAsync(repoUrl);
        if (resolved == null) return false;
        try { return await resolved.Adapter.MergePullRequestAsync(_http, resolved, prNumber, expectedHeadSha); }
        catch (RemoteHeadMovedException) { throw; }
        catch (RemoteMergeQueueRequiredException) { throw; }
        catch (RemoteMergeRefusedException) { throw; }
        catch { return false; }
    }

    public async Task<bool> DisablePullRequestAutoMergeAsync(string repoUrl, string prNumber)
    {
        var resolved = await ResolveAsync(repoUrl);
        if (resolved == null) return false;
        try { return await resolved.Adapter.DisablePullRequestAutoMergeAsync(_http, resolved, prNumber); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            _log?.LogWarning(ex, "Cancelling the auto-merge of pull request {PrNumber} failed on {RepoUrl}", prNumber, RepositoryManager.WithoutUserInfo(repoUrl));
            return false;
        }
    }

    public async Task RegisterWebhookAsync(string repoUrl, string callbackUrl)
    {
        var resolved = await ResolveAsync(repoUrl);
        if (resolved == null) return;
        try { await resolved.Adapter.RegisterWebhookAsync(_http, resolved, callbackUrl); }
        catch { }
    }

    public async Task UnregisterWebhookAsync(string repoUrl, string callbackUrl)
    {
        var resolved = await ResolveAsync(repoUrl);
        if (resolved == null) return;

        try { await resolved.Adapter.UnregisterWebhookAsync(_http, resolved, callbackUrl); }
        catch { }
    }

    public async Task<RemotePrStatus> GetPullRequestStatusAsync(string repoUrl, string prNumber)
    {
        var resolved = await ResolveAsync(repoUrl);
        if (resolved == null) return RemotePrStatus.Open;
        try { return await resolved.Adapter.GetPullRequestStatusAsync(_http, resolved, prNumber); }
        catch { return RemotePrStatus.Open; }
    }

    public async Task<RemotePrSnapshot?> GetPullRequestSnapshotAsync(string repoUrl, string prNumber)
    {
        var resolved = await ResolveAsync(repoUrl);
        if (resolved == null) return null;
        try { return await resolved.Adapter.GetPullRequestSnapshotAsync(_http, resolved, prNumber); }
        catch { return null; }
    }

    public async Task<RemoteCiLog> GetCheckLogAsync(string repoUrl, string checkId, int tailLines, int offset)
    {
        var resolved = await ResolveAsync(repoUrl);
        if (resolved == null)
            return RemoteCiLog.Unavailable("No remote provider is configured for this repository.");
        try { return await resolved.Adapter.GetCheckLogAsync(_http, resolved, checkId, tailLines, offset); }
        catch (Exception ex)
        {
            // The message goes to an agent, so it says only what the agent can
            // act on. A transport failure's detail (hosts, URLs, tokens in a
            // message) belongs in the server log, which is also the only place
            // it would otherwise be lost — every other method here swallows.
            _log?.LogWarning(ex, "CI log fetch failed for check {CheckId} on {RepoUrl}", checkId, RepositoryManager.WithoutUserInfo(repoUrl));
            return RemoteCiLog.Unavailable("Could not read the log for this check — the provider request failed.");
        }
    }

    public async Task<RemoteCiLogSearch> SearchCheckLogAsync(string repoUrl, string checkId, System.Text.RegularExpressions.Regex pattern, int context)
    {
        var resolved = await ResolveAsync(repoUrl);
        if (resolved == null)
            return RemoteCiLogSearch.Unavailable("No remote provider is configured for this repository.");
        try { return await resolved.Adapter.SearchCheckLogAsync(_http, resolved, checkId, pattern, context); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            _log?.LogWarning(ex, "CI log search failed for check {CheckId} on {RepoUrl}", checkId, RepositoryManager.WithoutUserInfo(repoUrl));
            return RemoteCiLogSearch.Unavailable("Could not read the log for this check — the provider request failed.");
        }
    }

    public async Task<RemoteCiLog> GetCheckLogAroundAsync(string repoUrl, string checkId, int line, int lines)
    {
        var resolved = await ResolveAsync(repoUrl);
        if (resolved == null)
            return RemoteCiLog.Unavailable("No remote provider is configured for this repository.");
        try { return await resolved.Adapter.GetCheckLogAroundAsync(_http, resolved, checkId, line, lines); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            _log?.LogWarning(ex, "CI log read around line {Line} failed for check {CheckId} on {RepoUrl}", line, checkId, RepositoryManager.WithoutUserInfo(repoUrl));
            return RemoteCiLog.Unavailable("Could not read the log for this check — the provider request failed.");
        }
    }

    public async Task<bool> DeleteBranchAsync(string repoUrl, string branchName)
    {
        var resolved = await ResolveAsync(repoUrl);
        if (resolved == null) return false;
        try { return await resolved.Adapter.DeleteBranchAsync(_http, resolved, branchName); }
        catch { return false; }
    }

    public async Task<RemotePrWriteResult> CreatePullRequestCommentAsync(string repoUrl, string prNumber, string body)
    {
        var resolved = await ResolveAsync(repoUrl);
        if (resolved == null) return NoProvider;
        try { return await resolved.Adapter.CreatePullRequestCommentAsync(_http, resolved, prNumber, body); }
        catch (Exception ex) { return Refused(ex, "PR comment post", repoUrl); }
    }

    public async Task<RemotePrWriteResult> PublishPullRequestArtifactAsync(
        string repoUrl, string prNumber, string? headSha, string name, string markdown, IReadOnlyList<PrArtifactImage> images)
    {
        var resolved = await ResolveAsync(repoUrl);
        if (resolved == null) return NoProvider;
        try { return await resolved.Adapter.PublishPullRequestArtifactAsync(_http, resolved, prNumber, headSha, name, markdown, images); }
        catch (Exception ex) { return Refused(ex, "PR artifact publish", repoUrl); }
    }

    public async Task<RemotePrReviewLedger> GetPullRequestReviewLedgerAsync(string repoUrl, string prNumber)
    {
        var resolved = await ResolveAsync(repoUrl);
        if (resolved == null)
            return RemotePrReviewLedger.Unavailable("No remote provider is configured for this repository.");
        try { return PrReviewBodies.Include(await resolved.Adapter.GetPullRequestReviewLedgerAsync(_http, resolved, prNumber)); }
        catch (Exception ex)
        {
            // As with the CI log: the agent-facing message says only what the
            // agent can act on, and the transport detail goes to the server log,
            // which is otherwise the only place it would be lost.
            _log?.LogWarning(ex, "Review ledger fetch failed for PR {PrNumber} on {RepoUrl}", prNumber, RepositoryManager.WithoutUserInfo(repoUrl));
            return RemotePrReviewLedger.Unavailable("Could not read the review on this pull request — the provider request failed.");
        }
    }

    public async Task<RemotePrWriteResult> ReplyToReviewThreadAsync(string repoUrl, string prNumber, string commentId, string body)
    {
        var resolved = await ResolveAsync(repoUrl);
        if (resolved == null) return NoProvider;
        try { return await resolved.Adapter.ReplyToReviewThreadAsync(_http, resolved, prNumber, commentId, body); }
        catch (Exception ex) { return Refused(ex, "review reply", repoUrl); }
    }

    public async Task<RemotePrWriteResult> ResolveReviewThreadAsync(string repoUrl, string prNumber, string threadId)
    {
        var resolved = await ResolveAsync(repoUrl);
        if (resolved == null) return NoProvider;
        try { return await resolved.Adapter.ResolveReviewThreadAsync(_http, resolved, prNumber, threadId); }
        catch (Exception ex) { return Refused(ex, "thread resolution", repoUrl); }
    }

    public async Task<bool> SupportsThreadResolutionAsync(string repoUrl)
    {
        var resolved = await ResolveAsync(repoUrl);
        return resolved?.Adapter.SupportsThreadResolution ?? false;
    }

    private static readonly RemotePrWriteResult NoProvider =
        new(false, null, "No remote provider is configured for this repository.");

    private RemotePrWriteResult Refused(Exception ex, string what, string repoUrl)
    {
        _log?.LogWarning(ex, "{What} failed on {RepoUrl}", what, RepositoryManager.WithoutUserInfo(repoUrl));
        return new RemotePrWriteResult(false, null, "The provider request failed.");
    }

    private async Task<ResolvedRemoteRepository?> ResolveAsync(string repoUrl)
    {
        if (!Uri.TryCreate(repoUrl, UriKind.Absolute, out var repoUri))
            return null;

        var providers = await _providerStore.GetAllRemoteProvidersAsync();
        foreach (var provider in providers)
        {
            var adapter = _adapters.FirstOrDefault(candidate =>
                candidate.ProviderType.Equals(provider.Type, StringComparison.OrdinalIgnoreCase));
            var resolved = adapter?.TryResolve(provider, repoUri);
            if (resolved != null) return resolved;
        }

        return null;
    }
}
