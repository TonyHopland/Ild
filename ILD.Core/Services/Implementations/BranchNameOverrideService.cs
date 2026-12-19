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

    public Task<BranchNameVerdict> InspectAsync(
        string? branchName,
        Guid? repositoryId,
        string? workItemId,
        CancellationToken cancellationToken = default)
        => InspectAsync(branchName, repositoryId, workItemId, useExisting: false, excludeRunId: null, cancellationToken);

    public Task<BranchNameVerdict> InspectForRunAsync(
        string? branchName,
        Guid? repositoryId,
        string? workItemId,
        Guid excludeRunId,
        CancellationToken cancellationToken = default)
        => InspectAsync(branchName, repositoryId, workItemId, useExisting: false, excludeRunId, cancellationToken);

    public Task<BranchNameVerdict> InspectExistingAsync(
        string? branchName,
        Guid? repositoryId,
        string? workItemId,
        CancellationToken cancellationToken = default)
        => InspectAsync(branchName, repositoryId, workItemId, useExisting: true, excludeRunId: null, cancellationToken);

    private async Task<BranchNameVerdict> InspectAsync(
        string? branchName,
        Guid? repositoryId,
        string? workItemId,
        bool useExisting,
        Guid? excludeRunId,
        CancellationToken cancellationToken)
    {
        var name = BranchNameRules.Normalize(branchName);
        if (name is null)
            return new BranchNameVerdict("Branch name cannot be empty.", null);

        var validationError = BranchNameRules.Validate(name);
        if (validationError is not null)
            return new BranchNameVerdict(validationError, null);

        // A run row is the strongest local claim and the most useful one to
        // report: it names who is holding the branch and how to let go of it.
        //
        // Scoped to the repository: a branch name only clashes within one
        // repository, and each repository's worktrees live in a folder of
        // their own (RepositoryManager.CreateWorktreeAsync), so the same name
        // can be held in two repositories at once.
        var holder = await _runs.GetByBranchNameAsync(name, repositoryId);
        if (holder is not null && holder.Id != excludeRunId)
        {
            var whose = string.Equals(holder.WorkItemId, workItemId, StringComparison.Ordinal)
                ? "this work item"
                : $"work item {holder.WorkItemId}";
            // Neither way of freeing the branch will accept a run that is still
            // going, so an active holder is told to end it first rather than
            // sent to an action that would refuse it.
            var howToFree = holder.Status is LoopRunStatus.Running or LoopRunStatus.WaitingHuman
                ? "That run is still active — let it finish or cancel it first, then clean it up (which keeps its history) or delete it"
                : "Clean up that run to free the branch while keeping its history, or delete it outright";
            return Conflict(
                $"Branch `{name}` is already used locally by run {holder.Id} of {whose}. " +
                $"{howToFree}, or give this work item a different branch name.");
        }

        if (repositoryId is null)
            return BranchNameVerdict.Usable;
        var repo = await _providers.GetRepositoryByIdAsync(repositoryId.Value);
        if (repo is null)
            return BranchNameVerdict.Usable;

        // The base clone may not be on disk yet (the Start node clones on
        // demand), in which case there are no local branches to collide with.
        var basePath = BaseRepoPath.Existing(repo, _config);
        if (!useExisting && basePath is not null && await _git.LocalBranchExistsAsync(basePath, name))
            return Conflict(
                $"Branch `{name}` already exists locally in the repository. " +
                "Delete it, or give this work item a different branch name.");

        var auth = await ResolveAuthAsync(repo);
        var onOrigin = await _git.RemoteHasBranchAsync(repo.CloneUrl, name, cancellationToken, auth);
        if (useExisting)
        {
            if (onOrigin == false)
                return Conflict(
                    $"Branch `{name}` does not exist on origin — push it, or clear 'use existing branch' on this work item.");
        }
        else if (onOrigin == true)
            return Conflict(
                $"Branch `{name}` already exists on origin. " +
                "ILD never deletes remote branches — remove it yourself, or give this work item a different branch name.");
        if (onOrigin is null)
            _log?.LogWarning(
                "Could not ask origin whether branch '{Branch}' exists for repository {RepositoryId}; treating it as free",
                name, repo.Id);

        return BranchNameVerdict.Usable;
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
            // Without credentials a private remote does not answer, so the
            // upstream half of the check goes unanswered and — like any
            // unreachable origin — is not counted as a conflict, letting the run
            // proceed to the Start node, which fails it on the same fetch.
            _log?.LogDebug(ex, "Could not resolve git credentials for repository {RepositoryId}", repo.Id);
            return null;
        }
    }
}
