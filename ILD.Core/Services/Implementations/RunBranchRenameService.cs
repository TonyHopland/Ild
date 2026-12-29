using ILD.Core.Services.Implementations.Executors;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Core.Services.RunHosts;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <inheritdoc cref="IRunBranchRenameService"/>
public sealed class RunBranchRenameService : IRunBranchRenameService
{
    private readonly ILoopRunStore _runs;
    private readonly IProviderStore _providers;
    private readonly IRepositoryManager _git;
    private readonly IBranchNameOverrideService _names;
    private readonly IEventLogService _events;
    private readonly ILoopEngine _engine;
    private readonly IRunLifecycle _host;
    private readonly IWorkItemManager _workItems;
    private readonly WorkItemActor _actor;
    private readonly ILogger<RunBranchRenameService>? _log;
    private readonly IWorkItemClaims? _claims;

    public RunBranchRenameService(
        ILoopRunStore runs,
        IProviderStore providers,
        IRepositoryManager git,
        IBranchNameOverrideService names,
        IEventLogService events,
        ILoopEngine engine,
        IRunLifecycle host,
        IWorkItemManager workItems,
        BootstrapCredentials instance,
        ILogger<RunBranchRenameService>? log = null,
        IWorkItemClaims? claims = null)
    {
        _claims = claims;
        _runs = runs;
        _providers = providers;
        _git = git;
        _names = names;
        _events = events;
        _engine = engine;
        _host = host;
        _workItems = workItems;
        _actor = WorkItemActor.System(instance.Username, "branch rename dropped");
        _log = log;
    }

    public async Task<BranchRenameState?> StateAsync(Guid runId, CancellationToken ct = default)
    {
        if (await _runs.GetByIdAsync(runId) is not { } run) return null;
        return new BranchRenameState(await LockOfAsync(run, ct), run.PendingBranchName, run.BranchRenameNote);
    }

    public async Task<BranchRenameResult> RequestAsync(Guid runId, string? branchName, WorkItemActor actor, CancellationToken ct = default)
    {
        if (await _runs.GetByIdAsync(runId) is not { } run)
            return new(BranchRenameOutcome.NotFound, "Run not found.");
        if (await LockOfAsync(run, ct) is { } locked)
            return new(BranchRenameOutcome.NotEligible, locked.Message);
        if (_claims is not null) await _claims.RequireAsync(run.WorkItemId, run.Id, ct);

        // Blank is a deliberate "go back to the generated name".
        var target = BranchNameRules.Normalize(branchName) ?? RunWorktreeNaming.BranchFor(run.WorkItemId, run.Id);
        if (BranchNameRules.Validate(target) is { } invalid)
            return new(BranchRenameOutcome.Invalid, invalid);

        if (string.Equals(target, run.BranchName, StringComparison.Ordinal))
        {
            if (await NameItemAsync(actor, run, target) is { } refused) return refused;
            if (run.PendingBranchName is not null)
                await _runs.SetPendingBranchNameAsync(run.Id, null);
            return new(BranchRenameOutcome.Unchanged, null, run.BranchName);
        }

        var verdict = await _names.InspectForRunAsync(target, run.RepositoryId, run.WorkItemId, run.Id, ct);
        if (verdict.ValidationError is { } illegal)
            return new(BranchRenameOutcome.Invalid, illegal);
        if (verdict.Conflict is { } conflict)
            return new(BranchRenameOutcome.Taken, conflict);

        if (await NameItemAsync(actor, run, target) is { } inUse) return inUse;
        await _runs.SetPendingBranchNameAsync(run.Id, target);

        // A parked run has no agent to disturb, so it is not left waiting for a boundary it may never reach. When a driver
        // owns the run the engine declines, and the driver applies the request before its next node.
        if (run.Status == LoopRunStatus.WaitingHuman && await _engine.ApplyPendingBranchRenameAsync(run.Id))
        {
            var after = await _runs.GetByIdAsync(run.Id);
            if (after is not null)
                await _runs.ReloadAsync(after);
            return string.Equals(after?.BranchName, target, StringComparison.Ordinal)
                ? new(BranchRenameOutcome.Applied, after!.BranchRenameNote, target)
                : string.Equals(after?.PendingBranchName, target, StringComparison.Ordinal) ? new(BranchRenameOutcome.Pending, null, target)
                : new(BranchRenameOutcome.Dropped, after?.BranchRenameNote ?? "The rename was not applied.", target);
        }
        return new(BranchRenameOutcome.Pending, null, target);
    }

    public async Task ApplyPendingAsync(Guid runId, CancellationToken ct = default)
    {
        if (await _runs.GetByIdAsync(runId) is not { } first || first.PendingBranchName is null) return;
        if (first.RepositoryId is not { } repositoryId)
        {
            await DropAsync(first, "the run has no repository");
            return;
        }

        using var held = await BaseRepoClone.LockAsync(repositoryId, ct);

        var run = await _runs.GetByIdAsync(runId);
        if (run is null) return;
        await _runs.ReloadAsync(run);
        if (run.PendingBranchName is not { } target) return;

        if (await LockOfAsync(run, ct) is { } locked)
        {
            await DropAsync(run, locked.Message);
            return;
        }

        var current = run.BranchName!;
        if (string.Equals(target, current, StringComparison.Ordinal))
        {
            await _runs.SetPendingBranchNameAsync(run.Id, null);
            return;
        }
        var problem = BranchNameRules.Validate(target)
            ?? (await _names.InspectForRunAsync(target, run.RepositoryId, run.WorkItemId, run.Id, ct)).Problem;
        if (problem is not null)
        {
            await DropAsync(run, problem);
            return;
        }

        string? failure = null;
        async Task<bool> RenameNowAsync()
        {
            // From the git rename on, a pause or a cancel of the drive does not cut the steps off: stopped halfway, the run would keep the
            // old name for a branch git no longer has. They finish, or fail and rename back. A stop asked for before this point is honoured.
            ct.ThrowIfCancellationRequested();
            failure = await RenameAsync(run, current, target);
            return failure is null;
        }

        if (_claims is null) await RenameNowAsync();
        // Not dropped: the run asks again at its next step, or is ended.
        else if (await _claims.RenameBranchAsync(run, target, RenameNowAsync, ct) is not ClaimCheck.Held claim) return;
        else if (claim.BranchInUse) failure = $"another claimed work item works on {target}";
        if (failure is not null) await DropAsync(run, failure);
    }

    public async Task FreeCustomNameAsync(Guid runId, CancellationToken ct = default)
    {
        if (await _runs.GetByIdAsync(runId) is not { WorkKept: true, RepositoryId: { } repositoryId } run) return;

        using var held = await BaseRepoClone.LockAsync(repositoryId, ct);
        await _runs.ReloadAsync(run);
        if (string.IsNullOrEmpty(run.WorktreePath) || RunWorktreeNaming.CustomBranchOf(run) is not { } custom) return;

        if (await RenameAsync(run, custom, RunWorktreeNaming.BranchFor(run.WorkItemId, run.Id)) is { } failure)
            _log?.LogWarning("Run {RunId}, whose work is kept, still has branch {Branch}: {Reason}", run.Id, custom, failure);
    }

    /// <summary>Renames the branch in git, in the run's host and on its row, or leaves all three as they were and says why.</summary>
    private async Task<string?> RenameAsync(LoopRun run, string current, string target)
    {
        var renamed = await _git.RenameBranchAsync(run.WorktreePath!, current, target, CancellationToken.None);
        if (!renamed.Success) return $"git could not rename the branch: {renamed.Error}";

        try
        {
            await _host.RenameBranchAsync(run.Id, target, CancellationToken.None);
        }
        catch (Exception ex)
        {
            await RenameBackAsync(run, current, target, hostMoved: false);
            return $"the run host could not follow the rename: {ex.Message}";
        }

        var note = $"Branch renamed `{current}` → `{target}`";
        try
        {
            await _runs.RecordBranchRenameAsync(run.Id, target, note);
        }
        catch (Exception ex)
        {
            _log?.LogError(ex, "Could not record the rename of run {RunId}'s branch {Old} to {New}; renaming it back", run.Id, current, target);
            await RenameBackAsync(run, current, target, hostMoved: true);
            return "the run could not be updated";
        }
        await LogAsync(run.Id, EventType.BranchRenamed, note);
        return null;
    }

    /// <summary>Gives the work item the name its run is to have, or says that another claimed item works on it.</summary>
    private async Task<BranchRenameResult?> NameItemAsync(WorkItemActor actor, LoopRun run, string branch)
    {
        try
        {
            await SetItemNameAsync(actor, run, branch);
            return null;
        }
        catch (WorkItemBranchInUseException inUse)
        {
            return new(BranchRenameOutcome.Taken, inUse.Message);
        }
    }

    // Only the branch name is written, so an edit to another field made meanwhile is not overwritten with what was read here.
    private async Task SetItemNameAsync(WorkItemActor actor, LoopRun run, string branch, string? insteadOf = null)
    {
        var name = OverrideFor(run, branch);
        if (await _workItems.GetWorkItemAsync(run.WorkItemId) is not { } item) return;
        var now = item.BranchNameOverride ?? string.Empty;
        if (now == name || (insteadOf is not null && now != OverrideFor(run, insteadOf))) return;
        await _workItems.UpdateAsync(actor, run.WorkItemId, branchNameOverride: name);
    }

    private static string OverrideFor(LoopRun run, string branch)
        => branch == RunWorktreeNaming.BranchFor(run.WorkItemId, run.Id) ? string.Empty : branch;

    /// <summary>What stops the run's branch being renamed now, or null. Asks origin: a branch that is there is pushed, and one that cannot be asked about is not guessed at.</summary>
    private async Task<BranchRenameLock?> LockOfAsync(LoopRun run, CancellationToken ct)
    {
        if (run.Status is not (LoopRunStatus.Running or LoopRunStatus.WaitingHuman))
            return new(BranchRenameLock.Ended, "The run has ended, so its branch is fixed.");
        if (string.IsNullOrEmpty(run.WorktreePath) || string.IsNullOrEmpty(run.BranchName))
            return new(BranchRenameLock.NoWorktree, "The run has no branch yet: its Start node has not made the worktree.");
        if (run.PrUrl is not null)
            return new(BranchRenameLock.PrOpen, "A pull request is open for the branch, so its name is locked.");
        if (run.UseExistingBranch)
            return new(BranchRenameLock.ExistingBranch, "The run continues an existing branch, whose name is not ILD's to change.");
        if (run.RepositoryId is not { } repositoryId || await _providers.GetRepositoryByIdAsync(repositoryId) is not { } repo)
            return new(BranchRenameLock.OriginUnreachable, "The run's repository is unknown, so origin cannot be asked whether the branch is pushed.");

        GitAuthOptions? auth = null;
        try
        {
            if (await _providers.GetRemoteProviderByIdAsync(repo.RemoteProviderId) is { } provider)
                auth = new GitAuthOptions(repo.CloneUrl, provider.ApiKey, provider.Type);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.LogDebug(ex, "Could not resolve git credentials for repository {RepositoryId}", repo.Id);
        }

        return await _git.RemoteHasBranchAsync(repo.CloneUrl, run.BranchName, ct, auth) switch
        {
            true => new BranchRenameLock(BranchRenameLock.Pushed, "The branch is already pushed to origin, so its name is locked."),
            null => new BranchRenameLock(BranchRenameLock.OriginUnreachable, "Origin could not be reached to check that the branch is not pushed, so it is not renamed on a guess."),
            false => null,
        };
    }

    private async Task RenameBackAsync(LoopRun run, string original, string renamed, bool hostMoved)
    {
        try
        {
            if (hostMoved)
                await _host.RenameBranchAsync(run.Id, original, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _log?.LogError(ex, "Could not put run {RunId}'s branch back to {Old} in its host after a failed rename", run.Id, original);
        }
        var back = await _git.RenameBranchAsync(run.WorktreePath!, renamed, original, CancellationToken.None);
        if (!back.Success)
            _log?.LogError("Could not rename run {RunId}'s branch {New} back to {Old}: {Error}", run.Id, renamed, original, back.Error);
    }

    private async Task DropAsync(LoopRun run, string reason)
    {
        var requested = run.PendingBranchName;
        if (requested is not null && run.BranchName is { Length: > 0 } kept && run.Status is LoopRunStatus.Running or LoopRunStatus.WaitingHuman)
        {
            try
            {
                await SetItemNameAsync(_actor, run, kept, insteadOf: requested);
            }
            catch (Exception ex) when (WorkItemClaims.IsNoAnswer(ex, CancellationToken.None))
            {
                _log?.LogWarning(ex, "The rename of run {RunId}'s branch cannot be dropped before the work item has its old name back; trying again at its next step", run.Id);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log?.LogWarning(ex, "Could not give work item {WorkItemId} back the branch name of run {RunId}", run.WorkItemId, run.Id);
            }
        }
        try
        {
            await _runs.RecordBranchRenameAsync(run.Id, null, BranchRenameNotes.Dropped(reason));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.LogError(ex, "Could not clear the dropped rename of run {RunId}", run.Id);
        }
        await LogAsync(run.Id, EventType.BranchRenameDropped, $"Branch rename to `{requested}` dropped: {reason}");
    }

    private async Task LogAsync(Guid runId, EventType type, string message)
    {
        try
        {
            await _events.AppendAsync(runId, type, message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.LogWarning(ex, "Could not log '{Message}' for run {RunId}", message, runId);
        }
    }
}
