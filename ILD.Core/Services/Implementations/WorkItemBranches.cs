using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.Implementations.Executors;
using ILD.Core.Services.Implementations.RemoteProviders;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <summary>The git operations ILD runs on the branch of a work item's run.</summary>
internal sealed class WorkItemBranches
{
    private readonly IRunReclaim _runHost;
    private readonly IProviderStore _providerStore;
    private readonly IRepositoryManager _repoManager;
    private readonly ILogger _logger;
    private readonly WorkItemReader _reader;
    private readonly IWorkItemClaims? _claims;

    public WorkItemBranches(
        IRunReclaim runHost,
        IProviderStore providerStore,
        IRepositoryManager repoManager,
        ILogger logger,
        WorkItemReader reader,
        IWorkItemClaims? claims)
    {
        _claims = claims;
        _runHost = runHost;
        _providerStore = providerStore;
        _repoManager = repoManager;
        _logger = logger;
        _reader = reader;
    }

    private Task RequireClaimAsync(string workItemId, CancellationToken ct)
        => _claims?.RequireAsync(workItemId, ct: ct) ?? Task.CompletedTask;

    /// <summary>
    /// The worktree, branch and repository credentials every orchestrator-run git
    /// operation on a work item's run branch needs. Resolved together because a
    /// caller holding only some of them cannot do anything useful.
    /// </summary>
    private sealed record BranchContext(WorkItemView WorkItem, string WorktreePath, string Branch, GitAuthOptions? Auth);

    /// <summary>
    /// Resolve a work item's <see cref="BranchContext"/>, or the reason it has none.
    /// Exactly one of the two is non-null.
    /// </summary>
    private async Task<(BranchContext? Context, string? Error)> ResolveBranchContextAsync(string workItemId)
    {
        var wi = await _reader.GetWorkItemAsync(workItemId);
        if (wi is null)
            return (null, "Work item not found.");
        if (string.IsNullOrWhiteSpace(wi.WorktreePath) || !await _runHost.DirectoryExistsAsync(wi.WorktreePath))
            return (null, "Work item does not currently have an active worktree.");
        if (wi.RunRepositoryId is null)
            return (null, "Work item has no associated repository.");

        var repo = await _providerStore.GetRepositoryByIdAsync(wi.RunRepositoryId.Value);
        if (repo is null)
            return (null, "Repository not found.");

        var branch = wi.BranchName
            ?? (wi.CurrentLoopRunId is { } runId ? RunWorktreeNaming.BranchFor(wi.Id, runId) : null);
        if (string.IsNullOrEmpty(branch))
            return (null, "Could not resolve the work item's branch.");

        var remoteProvider = await _providerStore.GetRemoteProviderByIdAsync(repo.RemoteProviderId);
        var gitAuth = new GitAuthOptions(repo.CloneUrl, remoteProvider?.ApiKey, remoteProvider?.Type);

        return (new BranchContext(wi, wi.WorktreePath, branch, gitAuth), null);
    }

    public async Task<string?> GetBranchUrlAsync(WorkItemView workItem)
    {
        // No run-id fallback for the branch, unlike ResolveBranchContextAsync:
        // the link must open the branch the Overview names.
        var branch = workItem.BranchName;
        var worktreePath = workItem.WorktreePath;
        if (string.IsNullOrWhiteSpace(branch) || string.IsNullOrWhiteSpace(worktreePath) || workItem.RunRepositoryId is not { } repositoryId)
            return null;

        try
        {
            if (!await _runHost.DirectoryExistsAsync(worktreePath))
                return null;
            var repo = await _providerStore.GetRepositoryByIdAsync(repositoryId);
            if (repo is null)
                return null;
            var remoteProvider = await _providerStore.GetRemoteProviderByIdAsync(repo.RemoteProviderId);
            if (remoteProvider is null)
                return null;
            if (!await _repoManager.RemoteBranchExistsAsync(worktreePath, branch))
                return null;

            return BranchWebUrl.For(remoteProvider.Type, repo.CloneUrl, branch);
        }
        catch (Exception ex) when (RunPodLostException.In(ex) is { } lost)
        {
            workItem.WorktreeProblem = lost.Message;
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not work out the branch link for work item {WorkItemId}", workItem.Id);
            return null;
        }
    }

    public async Task<(bool Success, string? Branch, string? Error)> CommitAndPushBranchAsync(string workItemId)
    {
        var (ctx, contextError) = await ResolveBranchContextAsync(workItemId);
        if (ctx is null)
            return (false, null, contextError);
        await RequireClaimAsync(workItemId, CancellationToken.None);

        // Mirror the PR node's prep: commit only when there is something to
        // commit, then push the branch with the repository's credentials.
        var dirty = await _repoManager.HasUncommittedChangesAsync(ctx.WorktreePath);
        if (dirty && !await _repoManager.CommitAsync(ctx.WorktreePath, ctx.WorkItem.Title))
            return (false, null, "Failed to commit uncommitted changes.");

        var pushResult = await _repoManager.PushAsync(ctx.WorktreePath, ctx.Branch, default,
            ctx.Auth is null ? null : ctx.Auth with { BeforePush = token => RequireClaimAsync(workItemId, token) });
        if (!pushResult.Success)
            return (false, null, $"Failed to push branch '{ctx.Branch}': {pushResult.Error ?? "unknown error"}");

        return (true, ctx.Branch, null);
    }

    public async Task<PullBranchResult> PullBranchAsync(string workItemId, CancellationToken cancellationToken = default)
    {
        var (ctx, contextError) = await ResolveBranchContextAsync(workItemId);
        if (ctx is null)
            return new PullBranchResult(PullBranchOutcome.Failed, null, contextError!, []);

        var upstream = $"origin/{ctx.Branch}";

        // Dirty check first: it is the cheapest, and refusing before the network
        // call keeps the failure fast. Deliberately no auto-stash — a stash that
        // silently swallows an agent's in-flight edits is far worse than a refusal,
        // and CommitAndPushBranchAsync is the one-click way to clear it.
        var dirty = await _repoManager.GetUncommittedFilesAsync(ctx.WorktreePath);
        if (dirty.Count > 0)
            return new PullBranchResult(
                PullBranchOutcome.DirtyWorktree,
                ctx.Branch,
                $"Cannot pull '{ctx.Branch}': the worktree has uncommitted changes to {DescribeFiles(dirty)}. "
                + "Commit or discard them first (the Push branch action commits and pushes everything).",
                dirty);

        await RequireClaimAsync(workItemId, cancellationToken);
        // The rebase below only ever touches local refs, so this fetch is the one
        // step that needs the repository's credentials — which is exactly what the
        // agent cannot supply for itself.
        if (!await _repoManager.FetchAsync(ctx.WorktreePath, cancellationToken, ctx.Auth))
            return new PullBranchResult(
                PullBranchOutcome.Failed,
                ctx.Branch,
                "Failed to fetch origin — run Test on this repository in Settings → Repositories to see why.",
                []);

        if (!await _repoManager.RemoteBranchExistsAsync(ctx.WorktreePath, ctx.Branch))
            return new PullBranchResult(
                PullBranchOutcome.NoRemoteBranch,
                ctx.Branch,
                $"Nothing to pull: '{ctx.Branch}' has not been pushed to origin yet.",
                []);

        var behind = await _repoManager.GetCommitsBehindCountAsync(ctx.WorktreePath, upstream);
        if (behind == 0)
            return new PullBranchResult(
                PullBranchOutcome.AlreadyUpToDate,
                ctx.Branch,
                $"Already up to date with {upstream}.",
                []);

        // Rebase rather than merge, matching what the Start node does with the
        // default branch: the run branch stays a linear series of the run's own
        // commits on top of whatever origin holds.
        var rebase = await _repoManager.RebaseAsync(ctx.WorktreePath, upstream, cancellationToken);
        if (!rebase.Success)
        {
            // Both outcomes leave the branch untouched, but they ask different
            // things of the caller: conflicts are resolved file by file, whereas a
            // refusal (untracked files in the way, a hook, an unusable upstream) has
            // no files to resolve and only the message to act on.
            return rebase.ConflictedFiles.Count > 0
                ? new PullBranchResult(
                    PullBranchOutcome.Conflict,
                    ctx.Branch,
                    $"Rebase onto {upstream} hit conflicts in {DescribeFiles(rebase.ConflictedFiles)} and was aborted; "
                    + "the branch is unchanged. Resolve them by hand, or push this branch and reconcile on the remote.",
                    rebase.ConflictedFiles)
                : new PullBranchResult(
                    PullBranchOutcome.RebaseRefused,
                    ctx.Branch,
                    $"Git refused to rebase onto {upstream} — no conflicts to resolve, and the branch is unchanged: "
                    + (rebase.Error ?? "unknown error"),
                    []);
        }

        return new PullBranchResult(
            PullBranchOutcome.Updated,
            ctx.Branch,
            $"Rebased '{ctx.Branch}' onto {upstream}, picking up {behind} new commit{(behind == 1 ? "" : "s")}.",
            []);
    }

    // Names the files inline up to a point, then counts the rest: the message is
    // read by a human in a dialog and by an agent deciding what to do next, and a
    // rebase can conflict in hundreds of files.
    private static string DescribeFiles(IReadOnlyList<string> files)
    {
        const int shown = 10;
        return files.Count <= shown
            ? string.Join(", ", files)
            : string.Join(", ", files.Take(shown)) + $" (+{files.Count - shown} more)";
    }
}
