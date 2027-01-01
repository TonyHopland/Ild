using ILD.Core.Services.Interfaces;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <inheritdoc cref="IBranchNameOverrideService"/>
public sealed class BranchNameOverrideService : IBranchNameOverrideService
{
    private readonly ILoopRunStore _runs;
    private readonly IProviderStore _providers;
    private readonly IRepositoryManager _git;
    private readonly IConfiguration? _config;
    private readonly ILogger<BranchNameOverrideService>? _log;

    public BranchNameOverrideService(
        ILoopRunStore runs,
        IProviderStore providers,
        IRepositoryManager git,
        IConfiguration? config = null,
        ILogger<BranchNameOverrideService>? log = null)
    {
        _runs = runs;
        _providers = providers;
        _git = git;
        _config = config;
        _log = log;
    }

    public async Task<BranchNameVerdict> InspectAsync(
        string? branchName,
        Guid? repositoryId,
        string? workItemId,
        string? baseBranchOverride,
        CancellationToken cancellationToken = default)
    {
        var name = BranchNameRules.Normalize(branchName);
        if (name is null || BranchNameRules.Validate(name) is not null)
            return new BranchNameVerdict(BranchNameRules.Validate(name), null);

        var repo = repositoryId is { } id ? await _providers.GetRepositoryByIdAsync(id) : null;
        if (BranchNameRules.RefuseReservedBranch(name, baseBranchOverride, repo?.DefaultBranch) is { } reserved)
            return new BranchNameVerdict(reserved, null);
        if (await HeldByRunAsync(name, repositoryId, workItemId, excludeRunId: null) is { } held)
            return held;
        if (repo is null)
            return BranchNameVerdict.Usable with
            {
                UnknownReason = repositoryId is null
                    ? "The work item has no repository attached."
                    : $"Repository not found: {repositoryId}",
            };

        var auth = await ResolveAuthAsync(repo);
        switch (await _git.RemoteHasBranchAsync(repo.CloneUrl, name, cancellationToken, auth))
        {
            case true:
                // The stored default can be empty or out of date, and continuing the real one would push to it.
                var remote = await _git.InspectRemoteAsync(repo.CloneUrl, cancellationToken, auth);
                if (remote is null)
                    return BranchNameVerdict.Usable;
                // A HEAD that names no branch says nothing: the stored default, checked above, stands.
                return remote.DefaultBranch is { } live && BranchNameRules.RefuseReservedBranch(name, null, live) is { } liveDefault
                    ? new BranchNameVerdict(liveDefault, null)
                    : new BranchNameVerdict(null, null, RemoteBranchState.Existing);
            case false:
                return await LeftoverLocalBranchAsync(name, repo) ?? new BranchNameVerdict(null, null, RemoteBranchState.New);
            default:
                return BranchNameVerdict.Usable;
        }
    }

    public async Task<BranchNameVerdict> InspectForRunAsync(
        string? branchName,
        Guid? repositoryId,
        string? workItemId,
        Guid excludeRunId,
        CancellationToken cancellationToken = default)
    {
        var name = BranchNameRules.Normalize(branchName);
        if (name is null || BranchNameRules.Validate(name) is not null)
            return new BranchNameVerdict(BranchNameRules.Validate(name), null);

        if (await HeldByRunAsync(name, repositoryId, workItemId, excludeRunId) is { } held)
            return held;
        var repo = repositoryId is { } id ? await _providers.GetRepositoryByIdAsync(id) : null;
        if (repo is null)
            return BranchNameVerdict.Usable;
        if (await LeftoverLocalBranchAsync(name, repo) is { } leftover)
            return leftover;

        var onOrigin = await _git.RemoteHasBranchAsync(repo.CloneUrl, name, cancellationToken, await ResolveAuthAsync(repo));
        if (onOrigin == true)
            return Conflict(
                $"Branch `{name}` already exists on origin. " +
                "ILD never deletes remote branches — remove it yourself, or give this work item a different branch name.");
        if (onOrigin is null)
            _log?.LogWarning(
                "Could not ask origin whether branch '{Branch}' exists for repository {RepositoryId}; treating it as free",
                name, repo.Id);

        return BranchNameVerdict.Usable;
    }

    private async Task<BranchNameVerdict?> HeldByRunAsync(string name, Guid? repositoryId, string? workItemId, Guid? excludeRunId)
    {
        // A run row is the strongest local claim and the most useful one to
        // report: it names who is holding the branch and how to let go of it.
        //
        // Scoped to the repository: a branch name only clashes within one
        // repository, and each repository's worktrees live in a folder of
        // their own (RepositoryManager.CreateWorktreeAsync), so the same name
        // can be held in two repositories at once.
        var holder = await _runs.GetByBranchNameAsync(name, repositoryId);
        if (holder is null || holder.Id == excludeRunId)
            return null;

        var whose = string.Equals(holder.WorkItemId, workItemId, StringComparison.Ordinal)
            ? "this work item"
            : $"work item {holder.WorkItemId}";
        // Clean up refuses any unfinished run and Delete refuses a running one,
        // so the advice names only what the holder's status accepts.
        var howToFree = holder.Status switch
        {
            LoopRunStatus.Running => "That run is still active. Let it finish, or choose Cancel run under Run actions on that work item's Runs tab. The branch is free once the run has ended. A pinned run, or one that ends as failed, keeps it until you then choose Clean up worktree (keeps its history) or Delete run in that menu",
            LoopRunStatus.WaitingHuman => "That run is waiting for you. Open that work item's Runs tab and end it with Abandon run under Run actions (Clean up → Backlog if the run is halted), or remove it with Delete run. A pinned run keeps the branch after it is abandoned: then choose Clean up worktree (keeps its history) or Delete run",
            _ => "Open that work item's Runs tab and, under Run actions, choose Clean up worktree (keeps its history) or Delete run",
        };
        return Conflict(
            $"Branch `{name}` is already used locally by run {holder.Id} of {whose}. " +
            $"{howToFree}, or give this work item a different branch name.");
    }

    private async Task<BranchNameVerdict?> LeftoverLocalBranchAsync(string name, ILD.Data.Entities.Repository repo)
    {
        // The base clone may not be on disk yet (the Start node clones on
        // demand), in which case there are no local branches to collide with.
        var basePath = BaseRepoPath.Existing(repo.Id, _config);
        return basePath is not null && await _git.LocalBranchExistsAsync(basePath, name)
            ? Conflict(
                $"Branch `{name}` already exists locally in the repository. " +
                "Delete it, or give this work item a different branch name.")
            : null;
    }

    private static BranchNameVerdict Conflict(string message) => new(null, message);

    private async Task<GitAuthOptions?> ResolveAuthAsync(ILD.Data.Entities.Repository repo)
    {
        try
        {
            var provider = await _providers.GetRemoteProviderByIdAsync(repo.RemoteProviderId);
            return provider is null ? null : new GitAuthOptions(repo.CloneUrl, provider.ApiKey, provider.Type);
        }
        catch (Exception ex)
        {
            // Without credentials a private remote does not answer, which is
            // handled like any unreachable origin.
            _log?.LogDebug(ex, "Could not resolve git credentials for repository {RepositoryId}", repo.Id);
            return null;
        }
    }
}
