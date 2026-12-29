using ILD.Core.Services.Implementations.Executors;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <summary>Every move of a work item between statuses, and what a move does to the item's run.</summary>
internal sealed class WorkItemTransitions
{
    private readonly IWorkItemServerClient _server;
    private readonly IWorkItemServerOptionsResolver _options;
    private readonly ILoopRunStore _loopRunStore;
    private readonly IEventLogService _eventLog;
    private readonly IWorkItemNotifier _notifier;
    private readonly IWorkItemChangeFeed _changeFeed;
    private readonly IWorkItemScheduler _scheduler;
    private readonly ILoopEngine _engine;
    private readonly IWorktreePreviewService _previewService;
    private readonly IFinishedRunCleaner _finishedRunCleaner;
    private readonly AgentTerminalHolds _terminals;
    private readonly WorkItemNaming _naming;
    private readonly ILogger _logger;
    private readonly WorkItemReader _reader;
    private readonly WorkItemDependencies _dependencies;
    private readonly IWorkItemClaims? _claims;

    public WorkItemTransitions(
        IWorkItemServerClient server,
        IWorkItemServerOptionsResolver options,
        ILoopRunStore loopRunStore,
        IEventLogService eventLog,
        IWorkItemNotifier notifier,
        IWorkItemChangeFeed changeFeed,
        IWorkItemScheduler scheduler,
        ILoopEngine engine,
        IWorktreePreviewService previewService,
        IFinishedRunCleaner finishedRunCleaner,
        AgentTerminalHolds terminals,
        WorkItemNaming naming,
        ILogger logger,
        WorkItemReader reader,
        WorkItemDependencies dependencies,
        IWorkItemClaims? claims)
    {
        _server = server;
        _options = options;
        _loopRunStore = loopRunStore;
        _eventLog = eventLog;
        _notifier = notifier;
        _changeFeed = changeFeed;
        _scheduler = scheduler;
        _engine = engine;
        _previewService = previewService;
        _finishedRunCleaner = finishedRunCleaner;
        _terminals = terminals;
        _naming = naming;
        _logger = logger;
        _reader = reader;
        _dependencies = dependencies;
        _claims = claims;
    }

    /// <summary>
    /// Finish a run a human has decided is over: stop it, and leave the row
    /// terminal with a completion timestamp. That terminal status is what takes
    /// the work item out of the Active Work Item Set, so the scheduler stops
    /// heartbeating it and gives its concurrency slot back — a run left alive
    /// behind a finished item holds that slot for the lifetime of the process.
    /// The run's worktree, local branch and session snapshots then go
    /// (<see cref="IFinishedRunCleaner"/>); the row stays until retention.
    /// </summary>
    private async Task EndRunAsync(LoopRun run, string reason)
    {
        await StopRunIfActiveAsync(run, reason);

        // Belt and braces, for a best-effort stop that failed: the row has to end terminal and timestamped, or the
        // retention sweeper never sees it and its work item keeps a slot.
        var endedHere = IsAlive(run.Status);
        await _loopRunStore.MarkEndedAsync(run.Id, endedHere ? LoopRunStatus.Cancelled : run.Status,
            run.CompletedAt ?? DateTime.UtcNow, run.HumanFeedbackReason);
        if (endedHere)
            await _eventLog.TryAppendAsync(run.Id, EventType.LoopRunCancelled, reason, _logger);
        await RemoveLocalStateAsync(run);
    }

    private Task RemoveLocalStateAsync(LoopRun run)
        => _finishedRunCleaner.RemoveLocalStateAsync(run.Id, includeKept: run.Status != LoopRunStatus.Failed);

    private static bool IsAlive(LoopRunStatus status)
        => status is LoopRunStatus.Running or LoopRunStatus.WaitingHuman;

    /// <summary>
    /// Stop a still-active run, leaving its work item's status to the caller.
    ///
    /// <see cref="ILoopEngine.StopRunAsync"/> and not <c>CancelRunAsync</c>:
    /// the latter parks the work item in HumanFeedback, and every caller here
    /// is on its way to giving the item a status of its own. Inheriting that
    /// park would pop a needs-attention toast on the card the human just
    /// finished, outliving the status written over it a moment later.
    /// </summary>
    internal async Task StopRunIfActiveAsync(LoopRun run, string reason, Guid? actorChatSessionId = null)
    {
        if (run.Status is not (LoopRunStatus.Running or LoopRunStatus.WaitingHuman))
        {
            // A run that already ended, a Failed one above all, may still have a terminal open. An active run's is
            // ended by StopRunAsync, once the run is Cancelled and nothing waiting for the terminal can advance it.
            await _terminals.EndAsync(run.Id, AgentTerminalHolds.EndLimit);
            return;
        }

        try { await _engine.StopRunAsync(run.Id, reason, actorChatSessionId); } catch { /* best effort */ }
        // StopRunAsync persisted through its own scope; refresh our tracked
        // instance so we don't write stale state back over it.
        try { await _loopRunStore.ReloadAsync(run); } catch { /* row may be gone */ }
    }

    /// <summary>
    /// Best-effort stop of any worktree preview running for the given path so a
    /// finished work item stops hogging its preview ports. No-ops when the path
    /// is empty or no preview is running. Failures are swallowed — preview
    /// teardown must never block a Done transition.
    /// </summary>
    private async Task StopPreviewIfRunningAsync(string workItemId, string? worktreePath)
    {
        if (string.IsNullOrWhiteSpace(worktreePath) || !_previewService.IsPreviewRunning(worktreePath))
            return;

        try
        {
            await _previewService.StopAsync(worktreePath);
            await _notifier.PreviewStateChangedAsync(workItemId);
        }
        catch { /* best effort — never block the Done transition */ }
    }

    /// <summary>
    /// The WorkItem Server promotes a Work Queue item to Ready within the Done
    /// transition of its last open dependency, and announces nothing: say so
    /// for each Ready dependent, so a board shows it Ready without a reload.
    /// Best effort, and it never throws: the transition has already happened,
    /// and whatever fails here leaves only the cards to catch up on the
    /// board's next reload.
    /// </summary>
    private async Task AnnouncePromotedDependentsAsync(WorkItemServerOptions opts, string workItemId)
    {
        try
        {
            var ready = await _server.ListAsync(opts, RemoteWorkItemStatus.Ready, tags: null);
            foreach (var dependent in ready.Where(w => w.Dependencies.Contains(workItemId)))
                await _notifier.WorkItemStateChangedAsync(dependent.Id, RemoteWorkItemStatus.WorkQueue, RemoteWorkItemStatus.Ready);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not announce the Ready dependents of {WorkItemId}", workItemId);
        }
    }

    public Task<ReorderOutcome> ReorderAsync(WorkItemActor actor, string workItemId, string? aboveId, string? belowId)
        => ReorderAsync(actor, workItemId, aboveId, belowId, targetStatus: null, guard: null);

    private async Task<ReorderOutcome> ReorderAsync(
        WorkItemActor actor, string workItemId, string? aboveId, string? belowId, RemoteWorkItemStatus? targetStatus, RunGuard? guard)
    {
        var opts = await _options.ResolveForWorkItemAsync(workItemId);
        var spot = new DropSpot(aboveId, belowId);
        if (targetStatus is { } target && await _server.GetAsync(opts, workItemId) is { } current
            && WorkItemMoveRules.ColumnOf(current.Status) != WorkItemMoveRules.ColumnOf(target))
        {
            // The move to another column runs the transition's own steps, some of
            // which (ending a run on Done) come before the server's write, so a
            // drop spot the server would refuse is refused before any of them.
            if (!await IsDropSpotAsync(opts, workItemId, spot)) return ReorderOutcome.InvalidNeighbour;
            var moved = await MoveCoreAsync(actor, workItemId, target, spot, guard);
            if (spot.Placed is { } placed && placed.Outcome != RemoteReorderOutcome.Moved) return OutcomeOf(placed.Outcome);
            if (!moved) return ReorderOutcome.TransitionRefused;
        }
        else
        {
            spot.Placed = await _server.ReorderAsync(opts, workItemId, new RemoteReorderWorkItemRequest
            {
                AboveId = aboveId,
                BelowId = belowId,
            }, actor);
            ThrowIfClaimed(spot.Placed.ClaimedBy);
            if (spot.Placed.Item is not { } item) return OutcomeOf(spot.Placed.Outcome);
            await _notifier.WorkItemStateChangedAsync(item.Id, item.Status, item.Status);
        }

        if (spot.Placed?.Renumbered == true) await _notifier.WorkItemBoardReorderedAsync(workItemId);
        return ReorderOutcome.Moved;
    }

    public async Task<ReorderOutcome> MoveCardAsync(
        WorkItemActor actor, string workItemId, RemoteWorkItemStatus column, Guid? abandonRunId, string? aboveId, string? belowId)
    {
        var guard = new RunGuard(abandonRunId);
        try
        {
            return abandonRunId is null
                ? await MoveCardKeepingRunsAsync(actor, workItemId, column, guard, aboveId, belowId)
                : await CleanUpCardAsync(actor, workItemId, column, guard, aboveId, belowId);
        }
        catch (RunChangedException)
        {
            return ReorderOutcome.RunChanged;
        }
    }

    private async Task<ReorderOutcome> MoveCardKeepingRunsAsync(
        WorkItemActor actor, string workItemId, RemoteWorkItemStatus column, RunGuard guard, string? aboveId, string? belowId)
    {
        var spot = aboveId is null && belowId is null ? null : new DropSpot(aboveId, belowId);
        // A Running item without a live run goes back to Backlog too, which MoveAsync refuses.
        var strandedRunning = column == RemoteWorkItemStatus.Backlog
            && (await _reader.GetWorkItemAsync(workItemId))?.Status == RemoteWorkItemStatus.Running
            && await _loopRunStore.GetActiveByWorkItemAsync(workItemId) is null;
        if (!strandedRunning)
        {
            if (spot is not null) return await ReorderAsync(actor, workItemId, aboveId, belowId, column, guard);
            return await MoveCoreAsync(actor, workItemId, column, spot: null, guard)
                ? ReorderOutcome.Moved
                : ReorderOutcome.TransitionRefused;
        }

        if (spot is not null && !await IsDropSpotAsync(await _options.ResolveForWorkItemAsync(workItemId), workItemId, spot))
            return ReorderOutcome.InvalidNeighbour;
        var moved = await TransitionAsync(actor, workItemId, RemoteWorkItemStatus.Backlog, spot);
        return await PlacedAsync(workItemId, spot, moved);
    }

    private async Task<ReorderOutcome> CleanUpCardAsync(
        WorkItemActor actor, string workItemId, RemoteWorkItemStatus column, RunGuard guard, string? aboveId, string? belowId)
    {
        var spot = aboveId is null && belowId is null ? null : new DropSpot(aboveId, belowId);
        // Checked before the run ends, which nothing takes back.
        if (spot is not null && !await IsDropSpotAsync(await _options.ResolveForWorkItemAsync(workItemId), workItemId, spot))
            return ReorderOutcome.InvalidNeighbour;
        bool moved;
        try
        {
            moved = column == RemoteWorkItemStatus.Done
                ? await CleanupToDoneAsync(actor, workItemId, spot, guard)
                : await CleanupToBacklogAsync(actor, workItemId, spot, guard);
        }
        catch (WorkItemClaimedException claimed)
        {
            if (await _loopRunStore.GetActiveByWorkItemAsync(workItemId) is not null) throw;
            throw new WorkItemClaimedException($"{RunEndedButNotMoved} {claimed.Message}", claimed.ClaimedBy);
        }
        var outcome = await PlacedAsync(workItemId, spot, moved);
        return outcome == ReorderOutcome.Moved ? outcome : ReorderOutcome.RunEndedNotMoved;
    }

    private async Task<ReorderOutcome> PlacedAsync(string workItemId, DropSpot? spot, bool moved)
    {
        if (spot?.Placed is { } placed && placed.Outcome != RemoteReorderOutcome.Moved) return OutcomeOf(placed.Outcome);
        if (spot?.Placed?.Renumbered == true) await _notifier.WorkItemBoardReorderedAsync(workItemId);
        return moved ? ReorderOutcome.Moved : ReorderOutcome.TransitionRefused;
    }

    /// <summary>Carried by a person's move on the board: the run they agreed to abandon with it, null when it was to end none.</summary>
    private sealed record RunGuard(Guid? RunId);

    private sealed class RunChangedException : Exception;

    /// <summary>
    /// Refuses, before anything is done, a board move that would end a run the person did not agree to. The runs of an item
    /// that another ILD had last are left out: the board does not show them, so it cannot ask about them.
    /// </summary>
    private async Task RequireAgreedRunAsync(RunGuard? guard, string workItemId, LoopRun? run)
    {
        if (guard is null) return;
        if (guard.RunId is { } agreed)
        {
            if (run?.Id != agreed) throw new RunChangedException();
            return;
        }
        if (run is null || !IsAlive(run.Status)) return;
        var item = await _server.GetAsync(await _options.ResolveForWorkItemAsync(workItemId), workItemId);
        if (item?.Claim?.IsElsewhere != true) throw new RunChangedException();
    }

    /// <summary>
    /// Where a dropped card goes, and once the server has placed it, what came of
    /// that. Handed down the transition path, whose server write it replaces.
    /// </summary>
    private sealed class DropSpot(string? aboveId, string? belowId)
    {
        public string? AboveId { get; } = aboveId;
        public string? BelowId { get; } = belowId;
        public RemoteReorderWorkItemResponse? Placed { get; set; }
    }

    private async Task<bool> IsDropSpotAsync(WorkItemServerOptions opts, string workItemId, DropSpot spot)
    {
        if (spot.AboveId is null && spot.BelowId is null) return false;
        foreach (var neighbour in new[] { spot.AboveId, spot.BelowId }.OfType<string>())
        {
            if (neighbour == workItemId || await _server.GetAsync(opts, neighbour) is null) return false;
        }
        return true;
    }

    private static ReorderOutcome OutcomeOf(RemoteReorderOutcome outcome) => outcome switch
    {
        RemoteReorderOutcome.Moved => ReorderOutcome.Moved,
        RemoteReorderOutcome.NotFound => ReorderOutcome.NotFound,
        RemoteReorderOutcome.InvalidNeighbour => ReorderOutcome.InvalidNeighbour,
        _ => ReorderOutcome.TransitionRefused,
    };

    /// <summary>
    /// A move of an item back to Backlog. Backlog is the full reset for
    /// re-planning, so it is reachable from every column an item can sit in
    /// before its run starts, and from Done with <paramref name="reopens"/>, which
    /// only a person's move on the board has.
    ///
    /// An item with a live run behind it is refused here rather than quietly
    /// relabelled: the Active Work Item Set is derived from live runs, so a run
    /// left alive under a Backlog card would keep being heartbeated and hold a
    /// concurrency slot — the same hazard <see cref="TransitionToDoneAsync"/>
    /// guards against. Stopping that run and resetting the item is
    /// <see cref="CleanupToBacklogAsync"/>, which the dialog's button and a
    /// confirmed move on the taskboard reach.
    /// </summary>
    private async Task<bool> TransitionToBacklogAsync(WorkItemActor actor, string workItemId, DropSpot? spot, bool reopens)
    {
        var wi = await _reader.GetWorkItemAsync(workItemId);
        if (wi == null) return false;
        if (wi.Status is not (RemoteWorkItemStatus.WorkQueue
            or RemoteWorkItemStatus.Ready
            or RemoteWorkItemStatus.HumanFeedback)
            && !(reopens && wi.Status == RemoteWorkItemStatus.Done))
            return false;
        if (await _loopRunStore.GetActiveByWorkItemAsync(workItemId) != null) return false;
        return await TransitionAsync(actor, workItemId, RemoteWorkItemStatus.Backlog, spot: spot);
    }

    private async Task<bool> TransitionToWorkQueueAsync(WorkItemActor actor, string workItemId, DropSpot? spot, bool reopens)
    {
        var wi = await _reader.GetWorkItemAsync(workItemId);
        if (wi == null) return false;
        if (wi.Status is not (RemoteWorkItemStatus.Backlog or RemoteWorkItemStatus.HumanFeedback)
            && !(reopens && wi.Status == RemoteWorkItemStatus.Done))
            return false;
        // Queuing gives the claim up, which would end the run; that is what Clean up is for.
        if (await _loopRunStore.GetActiveByWorkItemAsync(workItemId) != null) return false;
        await _naming.RequireLoopAsync(actor, workItemId);

        var queued = await TransitionAsync(actor, workItemId, RemoteWorkItemStatus.WorkQueue, spot: spot);
        // A drop the server could not place leaves the item where it was.
        if (spot is not null && !queued) return false;

        if (await _dependencies.IsReadyAsync(workItemId))
            // The move was allowed above and has been made, so a loop lost since then must not refuse it now.
            await TransitionToReadyAsync(actor, workItemId, spot: null, requireLoop: false);
        return true;
    }

    private async Task<bool> TransitionToReadyAsync(WorkItemActor actor, string workItemId, DropSpot? spot,
        bool requireLoop = true)
    {
        var wi = await _reader.GetWorkItemAsync(workItemId);
        if (wi == null) return false;
        if (!await _dependencies.IsReadyAsync(workItemId)) return false;
        if (wi.Status != RemoteWorkItemStatus.WorkQueue && wi.Status != RemoteWorkItemStatus.Backlog)
            return false;
        if (requireLoop) await _naming.RequireLoopAsync(actor, workItemId);
        return await TransitionAsync(actor, workItemId, RemoteWorkItemStatus.Ready, spot: spot);
    }

    /// <summary>
    /// A human moving the item to HumanFeedback by hand. The reason goes on the
    /// live run when there is one, and is the item's own status reason when
    /// there is not — never onto a run that has already ended.
    /// </summary>
    private async Task<bool> TransitionToHumanFeedbackAsync(WorkItemActor actor, string workItemId, DropSpot? spot, RunGuard? guard)
    {
        var live = await _loopRunStore.GetActiveByWorkItemAsync(workItemId);
        await RequireAgreedRunAsync(guard, workItemId, live);
        if (live is not { } active)
            return await ParkWithoutRunAsync(actor, workItemId, HumanFeedbackReasons.Manual, spot);

        await _eventLog.TryAppendAsync(active.Id, EventType.RunParked, HumanFeedbackReasons.Manual, _logger);
        return await TransitionAsync(actor, workItemId, RemoteWorkItemStatus.HumanFeedback, spot, HumanFeedbackReasons.Manual,
            currentLoopRunId: active.Id,
            humanFeedbackReason: active.Status == LoopRunStatus.WaitingHuman ? active.HumanFeedbackReason : null,
            byRun: true);
    }

    public Task<bool> ParkWithoutRunAsync(WorkItemActor actor, string workItemId, string reason)
        => ParkWithoutRunAsync(actor, workItemId, reason, spot: null, byPerson: false);

    private async Task<bool> ParkWithoutRunAsync(WorkItemActor actor, string workItemId, string reason, DropSpot? spot, bool byPerson = true)
    {
        if (!await TransitionAsync(actor, workItemId, RemoteWorkItemStatus.HumanFeedback, spot, reason, byPerson: byPerson)) return false;
        await _loopRunStore.SetWorkItemStatusReasonAsync(workItemId, reason);
        return true;
    }

    /// <summary>
    /// A human declaring the item finished. A run behind it is finished too, not
    /// just relabelled: the Active Work Item Set is derived from live runs, so a
    /// run left parked at a human gate under a Done card would be heartbeated
    /// and hold a concurrency slot forever. Ended before the transition, as
    /// <see cref="CleanupToDoneAsync"/> does, so nothing observes the item Done
    /// while its run still claims to be alive.
    ///
    /// The engine's own completion path is unaffected — it marks its run
    /// Completed and calls <see cref="TransitionAsync"/> directly.
    /// </summary>
    private async Task<bool> TransitionToDoneAsync(WorkItemActor actor, string workItemId, DropSpot? spot, RunGuard? guard)
    {
        const string reason = "Work item marked Done";
        await RequireNoOtherHolderAsync(workItemId);
        var currentRun = await _loopRunStore.GetLatestByWorkItemAsync(workItemId);
        await RequireAgreedRunAsync(guard, workItemId, currentRun);
        var stopsRun = currentRun is not null && IsAlive(currentRun.Status);
        if (currentRun != null) await EndRunAsync(currentRun, reason);
        return await MovedAfterAsync(stopsRun, () => TransitionAsync(actor, workItemId, RemoteWorkItemStatus.Done, spot, reason,
            currentLoopRunId: currentRun?.Id ?? Guid.Empty));
    }

    private static void ThrowIfClaimed(string? claimedBy)
    {
        if (claimedBy is not null) throw new WorkItemClaimedException(claimedBy);
    }

    private Task RequireNoOtherHolderAsync(string workItemId)
        => _claims?.RequireUnlessGoneAsync(workItemId) ?? Task.CompletedTask;

    /// <summary>
    /// The move that follows the end of the item's run. The run stays ended when the server cannot be reached for it: the
    /// person is told so, and doing the same again then only moves the item.
    /// </summary>
    private static async Task<bool> MovedAfterAsync(bool stoppedRun, Func<Task<bool>> move)
    {
        try
        {
            return await move();
        }
        catch (Exception ex) when (stoppedRun && ex is HttpRequestException or TaskCanceledException)
        {
            throw new WorkItemServerNoAnswerException(StoppedButNotMoved);
        }
    }

    public const string RunEndedButNotMoved = "The run was ended, but the work item was not moved.";

    public const string StoppedButNotMoved = "The run was stopped, but the WorkItem Server did not answer, so the work item was not moved. Try again.";

    public Task<bool> MoveAsync(WorkItemActor actor, string workItemId, RemoteWorkItemStatus targetStatus)
        => MoveCoreAsync(actor, workItemId, targetStatus, spot: null, guard: null);

    private Task<bool> MoveCoreAsync(
        WorkItemActor actor, string workItemId, RemoteWorkItemStatus targetStatus, DropSpot? spot, RunGuard? guard)
        => targetStatus switch
        {
            RemoteWorkItemStatus.Backlog => TransitionToBacklogAsync(actor, workItemId, spot, reopens: guard is not null),
            RemoteWorkItemStatus.WorkQueue => TransitionToWorkQueueAsync(actor, workItemId, spot, reopens: guard is not null),
            RemoteWorkItemStatus.Ready => TransitionToReadyAsync(actor, workItemId, spot),
            RemoteWorkItemStatus.HumanFeedback => TransitionToHumanFeedbackAsync(actor, workItemId, spot, guard),
            RemoteWorkItemStatus.Done => TransitionToDoneAsync(actor, workItemId, spot, guard),
            _ => Task.FromResult(false),
        };

    public Task<bool> TransitionAsync(
        WorkItemActor actor,
        string workItemId,
        RemoteWorkItemStatus targetStatus,
        string? reason = null,
        string? actions = null,
        Guid? currentLoopRunId = null,
        string? humanFeedbackReason = null)
        => TransitionAsync(actor, workItemId, targetStatus, spot: null, reason, actions, currentLoopRunId, humanFeedbackReason, byRun: true, byPerson: false);

    /// <summary>
    /// Every status change goes through here. With a <paramref name="spot"/> the
    /// server write also places the item there, in the same server transaction.
    /// <paramref name="byRun"/> says that the move is made for the run behind the item: the
    /// server then refuses it when the run no longer has the item, and a live run
    /// that lost it is ended. <paramref name="byPerson"/> says that a person or an agent asked for
    /// it, who is told which ILD holds the item: then a refusal over that throws.
    /// </summary>
    private async Task<bool> TransitionAsync(
        WorkItemActor actor,
        string workItemId,
        RemoteWorkItemStatus targetStatus,
        DropSpot? spot,
        string? reason = null,
        string? actions = null,
        Guid? currentLoopRunId = null,
        string? humanFeedbackReason = null,
        bool byRun = false,
        bool byPerson = true)
    {
        var prevWi = await _reader.GetWorkItemAsync(workItemId);
        if (prevWi == null) return false;

        var prev = prevWi.Status;
        var opts = await _options.ResolveForWorkItemAsync(workItemId);
        var live = await _loopRunStore.GetActiveByWorkItemAsync(workItemId);
        // Only an item with a live run goes there, though not every caller names it.
        var mover = !byRun ? null
            : currentLoopRunId is { } moverId && moverId != Guid.Empty ? await _loopRunStore.GetByIdAsync(moverId)
            : targetStatus is RemoteWorkItemStatus.WaitingForIld or RemoteWorkItemStatus.Running ? live : null;
        // A merged pull request also finishes the item of a run that failed or was cancelled, long after it gave its claim up.
        var finishedByMerge = targetStatus == RemoteWorkItemStatus.Done && mover?.Id != live?.Id && mover?.Status != LoopRunStatus.Completed;
        var claimNumber = mover is null || finishedByMerge ? (long?)null : mover.ClaimNumber ?? 0;
        // Needs you keeps the claim only for a run that waits there; without one the item is anybody's again.
        var release = targetStatus == RemoteWorkItemStatus.HumanFeedback && live is null;
        RemoteWorkItemStatus actual;
        if (spot is null)
        {
            var resp = await _server.TransitionAsync(opts, workItemId, new RemoteTransitionRequest
            {
                TargetStatus = targetStatus,
                Actions = actions,
                Reason = reason,
                Release = release,
                ClaimNumber = claimNumber,
                ServerId = mover?.ServerId,
                Branch = mover is null ? null : RunWorktreeNaming.ClaimedBranchOf(mover),
            }, actor);
            if (!resp.Success)
            {
                // The refusal may be that the run lost its item, and confirming then ends it.
                if (_claims is not null && mover is not null && mover.Id == live?.Id)
                    await _claims.ConfirmAsync(workItemId, mover.Id);
                if (byPerson) ThrowIfClaimed(resp.ClaimedBy);
                return false;
            }
            actual = resp.ActualStatus;
        }
        else
        {
            spot.Placed = await _server.ReorderAsync(opts, workItemId, new RemoteReorderWorkItemRequest
            {
                AboveId = spot.AboveId,
                BelowId = spot.BelowId,
                TargetStatus = targetStatus,
                Actions = actions,
                Reason = reason,
                Release = release,
                ClaimNumber = claimNumber,
                ServerId = mover?.ServerId,
                Branch = mover is null ? null : RunWorktreeNaming.ClaimedBranchOf(mover),
            }, actor);
            ThrowIfClaimed(spot.Placed.ClaimedBy);
            if (spot.Placed.Item is not { } placed) return false;
            actual = placed.Status;
        }
        // The item's own reason says why it waits on a person; once it does
        // not, the reason is history.
        if (actual != RemoteWorkItemStatus.HumanFeedback)
            await _loopRunStore.ClearWorkItemStatusReasonAsync(workItemId);

        // Update engine-only fields on the current LoopRun. Only the run the
        // caller names is given a feedback label: one inferred from the work
        // item may be a finished run the reason has nothing to do with.
        var explicitRun = currentLoopRunId.HasValue && currentLoopRunId.Value != Guid.Empty;
        var effectiveRunId = explicitRun
            ? currentLoopRunId
            : (await _loopRunStore.GetLatestByWorkItemAsync(workItemId))?.Id;
        string? runWorktreePath = null;
        if (effectiveRunId.HasValue)
        {
            var run = await _loopRunStore.GetByIdAsync(effectiveRunId.Value);
            if (run != null)
            {
                // Another scope may have stopped the run since this one read it.
                await _loopRunStore.ReloadAsync(run);
                runWorktreePath = run.WorktreePath;
                // A waiting run's reason says what it waits for, and the pull request heartbeat finds it by
                // that: it stays while the run waits, wherever the card is moved.
                var clearsAWait = actual != RemoteWorkItemStatus.HumanFeedback && run.Status == LoopRunStatus.WaitingHuman;
                if (!clearsAWait && (actual != RemoteWorkItemStatus.HumanFeedback || explicitRun))
                    await _loopRunStore.SetHumanFeedbackReasonAsync(run.Id,
                        actual == RemoteWorkItemStatus.HumanFeedback && reason != null
                            // Use the dedicated humanFeedbackReason for UI routing on
                            // the LoopRun. Falls back to reason when not supplied.
                            ? humanFeedbackReason ?? reason
                            : null);
            }
        }

        // A placed item moved on the board even when someone else had already
        // moved it to this status since it was read.
        if (prev != actual || spot is not null)
            await _notifier.WorkItemStateChangedAsync(workItemId, prev, actual);

        if (prev != actual)
            await _changeFeed.PublishAsync(new WorkItemChange(workItemId, explicitRun ? currentLoopRunId : null,
                WorkItemChangeKind.StatusChanged, reason, Status: actual, ActorChatSessionId: actor.ChatSessionId));

        if (actual == RemoteWorkItemStatus.HumanFeedback && reason != null)
            await _notifier.HumanFeedbackRequiredAsync(workItemId, reason);

        // Every path to Done funnels through here (the Cleanup node's
        // completion, a drag to the Done column, Cleanup-Done), so this is the
        // single place that releases the preview's ports — once Done the user
        // can no longer reach the stop control.
        if (actual == RemoteWorkItemStatus.Done)
        {
            await StopPreviewIfRunningAsync(workItemId, runWorktreePath);
            await AnnouncePromotedDependentsAsync(opts, workItemId);
        }

        // Wake the scheduler when a slot may have freed up (Done) or when a
        // run parked waiting for capacity might now be runnable.
        if (actual == RemoteWorkItemStatus.Done
            || actual == RemoteWorkItemStatus.WaitingForIld
            || actual == RemoteWorkItemStatus.Ready)
            _scheduler.Pulse();

        return true;
    }

    public Task<bool> CleanupToDoneAsync(WorkItemActor actor, string workItemId)
        => CleanupToDoneAsync(actor, workItemId, spot: null, guard: null);

    private async Task<bool> CleanupToDoneAsync(WorkItemActor actor, string workItemId, DropSpot? spot, RunGuard? guard)
    {
        await RequireNoOtherHolderAsync(workItemId);
        var currentRun = await _loopRunStore.GetLatestByWorkItemAsync(workItemId);
        var wi = await _reader.GetWorkItemAsync(workItemId);
        if (wi == null) return false;
        await RequireAgreedRunAsync(guard, workItemId, currentRun);

        const string reason = "Work item cleaned up to Done";
        var stopsRun = currentRun is not null && IsAlive(currentRun.Status);
        if (currentRun != null) await EndRunAsync(currentRun, reason);

        // Drive the Done transition through the shared path so it clears the
        // run's feedback reason, notifies clients, and stops the worktree
        // preview — a finished item can no longer be stopped from the UI.
        try
        {
            return await MovedAfterAsync(stopsRun, () => TransitionAsync(
                actor, workItemId, RemoteWorkItemStatus.Done, spot, reason, currentLoopRunId: currentRun?.Id ?? Guid.Empty));
        }
        catch (InvalidOperationException) { /* No remote — local only. */ }

        return true;
    }

    public Task<bool> CleanupToBacklogAsync(WorkItemActor actor, string workItemId)
        => CleanupToBacklogAsync(actor, workItemId, spot: null, guard: null);

    private async Task<bool> CleanupToBacklogAsync(WorkItemActor actor, string workItemId, DropSpot? spot, RunGuard? guard)
    {
        const string reason = "Work item sent back to Backlog";
        await RequireNoOtherHolderAsync(workItemId);
        var currentRun = await _loopRunStore.GetLatestByWorkItemAsync(workItemId);
        await RequireAgreedRunAsync(guard, workItemId, currentRun);
        var stopsRun = currentRun is not null && IsAlive(currentRun.Status);
        var moved = true;

        if (currentRun != null)
            await StopRunIfActiveAsync(currentRun, reason, actor.ChatSessionId);

        try
        {
            moved = await MovedAfterAsync(stopsRun, async () =>
            {
                var prev = (await _reader.GetWorkItemAsync(workItemId))?.Status;
                var opts = await _options.ResolveForWorkItemAsync(workItemId);
                var (success, actual) = await SendToBacklogAsync(opts, actor, workItemId, reason, spot);
                if (success && prev != actual)
                    await _changeFeed.PublishAsync(new WorkItemChange(workItemId, currentRun?.Id, WorkItemChangeKind.StatusChanged, reason,
                        Status: actual, ActorChatSessionId: actor.ChatSessionId));
                return success;
            });
        }
        catch (InvalidOperationException) { /* No remote — local only. */ }

        if (currentRun != null)
        {
            var endedHere = IsAlive(currentRun.Status);
            // Terminal timestamp keeps the row visible to the retention
            // sweeper; without it the run is never deleted.
            await _loopRunStore.MarkEndedAsync(currentRun.Id, LoopRunStatus.Completed,
                currentRun.CompletedAt ?? DateTime.UtcNow, humanFeedbackReason: null);
            if (endedHere)
                await _eventLog.TryAppendAsync(currentRun.Id, EventType.LoopRunCompleted, reason, _logger);
            await RemoveLocalStateAsync(currentRun);
        }

        return moved;
    }

    private async Task<(bool Success, RemoteWorkItemStatus Actual)> SendToBacklogAsync(
        WorkItemServerOptions opts, WorkItemActor actor, string workItemId, string reason, DropSpot? spot)
    {
        if (spot is null)
        {
            var resp = await _server.TransitionAsync(opts, workItemId, new RemoteTransitionRequest
            {
                TargetStatus = RemoteWorkItemStatus.Backlog,
                Reason = reason,
            }, actor);
            ThrowIfClaimed(resp.ClaimedBy);
            return (resp.Success, resp.ActualStatus);
        }

        spot.Placed = await _server.ReorderAsync(opts, workItemId, new RemoteReorderWorkItemRequest
        {
            AboveId = spot.AboveId,
            BelowId = spot.BelowId,
            TargetStatus = RemoteWorkItemStatus.Backlog,
            Reason = reason,
        }, actor);
        ThrowIfClaimed(spot.Placed.ClaimedBy);
        return spot.Placed.Item is { } placed ? (true, placed.Status) : (false, default);
    }
}
