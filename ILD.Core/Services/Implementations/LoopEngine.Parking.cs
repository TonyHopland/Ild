using ILD.Core.Services.Implementations.Executors;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <summary>Parking, completing and checkpointing a run.</summary>
public sealed partial class LoopEngine
{
    /// <summary>
    /// The runaway-graph safety net (ADR-0018), consulted once per node before it
    /// executes: a run may execute at most <c>ai.maxTraversals</c>
    /// <see cref="NodeType.AI"/> nodes between human interactions. Only AI nodes
    /// are counted, because an AI node is the only step that spends a person's
    /// money and can loop without a person noticing, and the count is refilled by
    /// human interaction — an answer a person gives, and a resume or retry a person
    /// triggers (a park at a Human or PR node refills nothing) — so a conversational graph never approaches the cap however long
    /// the conversation runs. The spend itself happens at
    /// <see cref="NodeOutcome.NodeStarting"/>, so a node the provider capacity gate
    /// defers is not charged for work it never did.
    ///
    /// At the cap the run parks for a human and this returns Stop.
    /// </summary>
    private async Task<ParkResult> ParkIfAiBudgetSpentAsync(
        LoopRun run, LoopNode node, ILoopRunStore store, IServiceProvider sp)
    {
        if (node.NodeType != NodeType.AI) return ParkResult.Continue;
        var limit = await sp.GetRequiredService<ISchedulerSettingsService>().GetMaxAiTraversalsAsync();
        if (run.AiTraversalCount < limit) return ParkResult.Continue;

        _logger.LogInformation(
            "Run {RunId}: {Count} AI nodes ran without human input (limit {Limit}); parked at {NodeLabel} for a human",
            run.Id, run.AiTraversalCount, limit, node.Label);

        // Unlike every other halt, this park happens BEFORE the node starts, so
        // there is no live session for Resume to continue — the id on the row
        // belongs to a node that already finished. Clearing it is what makes the
        // resumed node cold-start on its own rendered prompt (with the human's
        // note appended) instead of dropping "Continue where you left off." into
        // an earlier node's conversation. See AINodeExecutor's steering path.
        await ParkForHumanAsync(run, node.Id, node.Label, HaltReason.MaxAiTraversals,
            HumanFeedbackReasons.MaxAiTraversalsReached,
            $"The AI ran {run.AiTraversalCount} steps without human input (limit {limit}). "
                + "Press Resume, with guidance if you like, or Clean up → Backlog.",
            store, sp.GetRequiredService<IWorkItemManager>(), sp.GetService<IEventLogService>(), runNodeId: null,
            alsoSet: r => r.CurrentAiSessionId = null);
        return ParkResult.Stop;
    }

    /// <summary>
    /// A node whose templates use a global variable that does not exist, or is
    /// empty, parks the run for a human before it starts, rather than handing
    /// the agent a prompt with a hole in it or failing the node. Like the AI
    /// traversal cap it parks before the node starts, so Resume re-drives this
    /// check against the values as they are then.
    /// </summary>
    private async Task<ParkResult> ParkIfGlobalVariablesMissingAsync(
        LoopRun run, LoopNode node, ILoopRunStore store, IServiceProvider sp)
    {
        var names = NodePromptTemplates.GlobalVariableNames(node, run);
        if (names.Count == 0) return ParkResult.Continue;
        var missing = NodePromptTemplates.Missing(names, await sp.GetRequiredService<IGlobalVariableStore>().GetAllAsync());
        if (missing.Count == 0) return ParkResult.Continue;

        _logger.LogInformation(
            "Run {RunId}: global variables {Names} used by {NodeLabel} are missing or empty; parked for a human",
            run.Id, string.Join(", ", missing), node.Label);

        // Parked before the node starts, as for the AI traversal cap: the session
        // on the row belongs to a node that already finished.
        await ParkForHumanAsync(run, node.Id, node.Label, HaltReason.GlobalVariableMissing,
            HumanFeedbackReasons.GlobalVariableMissing,
            $"Global variable(s) {string.Join(", ", missing)} used by \"{node.Label}\" are missing or empty. "
                + "Set them under Settings → Global variables (/settings/global-variables), then resume.",
            store, sp.GetRequiredService<IWorkItemManager>(), sp.GetService<IEventLogService>(), runNodeId: null,
            alsoSet: r => r.CurrentAiSessionId = null);
        return ParkResult.Stop;
    }

    /// <summary>
    /// Park a run at a person's feet: <see cref="LoopRunStatus.WaitingHuman"/>
    /// and the work item moved to HumanFeedback, with <paramref name="reason"/>
    /// recorded on the run — or <paramref name="recordedReason"/>, when the full
    /// text is longer than the work item should carry. With a
    /// <paramref name="haltReason"/> it parks exactly as the Halt button does,
    /// <c>IsHalted</c> stamped with it, so <see cref="ResumeFromHaltAsync"/> is the
    /// way out. Without one it is no halt — a node failed with nowhere to go, or
    /// the run loop crashed — and <see cref="RetryFromNodeAsync"/> is the way
    /// out. Startup leaves either alone. The whole park is one write plus its
    /// notifications, which is why it lives here rather than at each caller: a
    /// park missing a notification or the transition is a run nobody is told
    /// about.
    ///
    /// Deliberately does NOT cancel the run's cancellation token — that is
    /// <see cref="HaltRunAsync"/>'s job and exists to kill a live agent process.
    /// Every caller here parks a run with no node in flight. False when the run
    /// was stopped meanwhile and nothing was parked.
    /// </summary>
    private async Task<bool> ParkForHumanAsync(
        LoopRun run, Guid? nodeId, string? nodeLabel, HaltReason? haltReason, string feedbackReason,
        string reason, ILoopRunStore store, IWorkItemManager workItems, IEventLogService? eventLog, Guid? runNodeId,
        string? recordedReason = null, Action<LoopRun>? alsoSet = null, LoopRunStatus? expected = null)
    {
        // A stop accepted since the caller looked holds: nothing is parked, moved or announced.
        var old = expected ?? run.Status;
        if (!await store.TryChangeRunAsync(run, r => r.Status == old, r =>
            {
                r.Status = LoopRunStatus.WaitingHuman;
                r.IsHalted = haltReason is not null;
                r.HaltReason = haltReason;
                r.HumanFeedbackReason = feedbackReason;
                r.ServerWait = null;
                alsoSet?.Invoke(r);
            }))
            return false;
        if (eventLog is not null)
            await TrySafe(run.Id, () => eventLog.AppendAsync(run.Id, EventType.RunParked, recordedReason ?? reason, nodeId, runNodeId));
        await _notifier.RunStateChangedAsync(run.Id, old, LoopRunStatus.WaitingHuman);
        if (haltReason is not null)
            await _notifier.HaltedAsync(run.Id);
        await MoveToNeedsYouAsync(workItems, run, nodeLabel, reason, feedbackReason);
        var node = nodeId is { } id ? (await store.GetNodesForVersionAsync(run.LoopTemplateVersionId)).FirstOrDefault(n => n.Id == id) : null;
        QueueChange(new WorkItemChange(run.WorkItemId, run.Id,
            haltReason is null ? WorkItemChangeKind.Failed : WorkItemChangeKind.Parked, reason,
            nodeLabel, node?.NodeType.ToString(), HaltReason: haltReason?.ToString()));
        return true;
    }

    /// <summary>
    /// Moves the item to Done, and only then ends the run: a run that ended while the WorkItem server is away would leave its
    /// item claimed and unfinished, for another ILD to do again. Without an answer the move is tried again until there is one,
    /// or until the run is stopped, and a run stopped here goes through its Cleanup node again when it is driven next.
    /// </summary>
    private async Task CompleteRunAsync(NodeVisit visit)
    {
        var run = visit.Run;
        if (!await ReloadRunStillCurrentAsync(visit.Store, run, visit.EntryStatus)) return;
        // Delivered before the move to Done: that move ends every follow of the item, and the chats following it are told the run
        // completed first. CleanupRunAsync drives a run that has already ended through here too; only the run's own end is its completion.
        if (IsAlive(visit.EntryStatus))
        {
            QueueChange(new WorkItemChange(run.WorkItemId, run.Id, WorkItemChangeKind.Completed, "Run completed"));
            await FlushPublishedChangesAsync();
        }

        var claim = new RunClaim(visit.Services, run, visit.Token);
        for (var again = false; ; again = true)
        {
            _completing[run.Id] = true;
            try
            {
                if (await MoveToDoneAsync(visit, again))
                {
                    await EndCompletedRunAsync(visit);
                    return;
                }
            }
            catch (Exception ex) when (WorkItemClaims.IsNoAnswer(ex, visit.Token))
            {
                _logger.LogWarning(ex, "Run {RunId} is finished, but the WorkItem server did not answer the move of {WorkItemId} to Done; trying again",
                    run.Id, run.WorkItemId);
                _completing.TryRemove(run.Id, out _);
                // Has the run say that it waits; a move that did get through ends the run from here.
                await claim.IsHeldAsync();
                await claim.WaitAsync();
                continue;
            }
            finally
            {
                _completing.TryRemove(run.Id, out _);
            }

            // Refused. The run is ended here when it lost the item; when it did not, it is finished whatever the item says.
            await claim.WaitUntilHeldAsync();
            _logger.LogWarning("The WorkItem server did not move {WorkItemId} to Done for run {RunId}, which is finished", run.WorkItemId, run.Id);
            await EndCompletedRunAsync(visit);
            return;
        }
    }

    /// <summary>
    /// Completes a run at its Cleanup node whose item is Done already: the answer to its own move was lost, in this process
    /// or before a restart. False for any other run.
    /// </summary>
    private async Task<bool> TryCompleteAtItsEndAsync(Guid runId)
    {
        using var scope = _sp.CreateScope();
        var sp = scope.ServiceProvider;
        var store = sp.GetRequiredService<ILoopRunStore>();
        if (await store.GetByIdAsync(runId) is not { } run) return false;
        var ends = (await store.GetNodesForVersionAsync(run.LoopTemplateVersionId)).Where(n => n.NodeType == NodeType.Cleanup).Select(n => n.Id).ToHashSet();
        if (!await TryEndCompletedAsync(sp, store, run, r => IsAlive(r.Status) && r.CurrentNodeId is { } at && ends.Contains(at))) return false;
        if (_runCts.TryGetValue(runId, out var cts))
        {
            try { cts.Cancel(); } catch { }
        }
        await TrySafe(runId, () => RemoveLocalStateIfEndedAsync(runId));
        return true;
    }

    /// <param name="again">The answer to an earlier try was lost, so the server may have made the move.</param>
    private async Task<bool> MoveToDoneAsync(NodeVisit visit, bool again)
    {
        var run = visit.Run;
        if (again && (await visit.WorkItems.GetWorkItemAsync(run.WorkItemId))?.Status == RemoteWorkItemStatus.Done) return true;
        try
        {
            return await visit.WorkItems.TransitionAsync(RunActor(run.Id, run.WorkItemId), run.WorkItemId, RemoteWorkItemStatus.Done,
                reason: "Run completed", currentLoopRunId: run.Id);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "No WorkItem server to move {WorkItemId} to Done on", run.WorkItemId);
            return true;
        }
    }

    private Task EndCompletedRunAsync(NodeVisit visit)
        => TryEndCompletedAsync(visit.Services, visit.Store, visit.Run, r => r.Status == visit.EntryStatus);

    private async Task<bool> TryEndCompletedAsync(IServiceProvider sp, ILoopRunStore store, LoopRun run, Func<LoopRun, bool> stillValid)
    {
        var old = run.Status;
        if (!await store.TryChangeRunAsync(run, stillValid, r =>
            {
                old = r.Status;
                r.Status = LoopRunStatus.Completed;
                r.CompletedAt = DateTime.UtcNow;
                r.ServerWait = null;
            }))
            return false;
        _progressBuffer.Clear(run.Id);
        if (IsAlive(old) && sp.GetService<IEventLogService>() is { } eventLog)
            await TrySafe(run.Id, () => eventLog.AppendAsync(run.Id, EventType.LoopRunCompleted, "Run completed"));
        await _notifier.RunStateChangedAsync(run.Id, old, LoopRunStatus.Completed);
        // The move to Done woke the scheduler while the run still held its slot.
        sp.GetService<IWorkItemScheduler>()?.Pulse();
        return true;
    }

    /// <summary>
    /// Moves the item of a run that waits for a person to Needs you. When the WorkItem server does not answer, the run waits
    /// all the same, with its question: settling the claims moves the item once the server is back.
    /// </summary>
    private async Task MoveToNeedsYouAsync(
        IWorkItemManager workItems, LoopRun run, string? nodeLabel, string reason, string feedbackReason, string? actions = null, CancellationToken ct = default)
    {
        try
        {
            await workItems.TransitionAsync(RunActor(run.Id, run.WorkItemId, nodeLabel), run.WorkItemId, RemoteWorkItemStatus.HumanFeedback,
                reason: reason, actions: actions, humanFeedbackReason: feedbackReason, currentLoopRunId: run.Id);
        }
        catch (Exception ex) when (WorkItemClaims.IsNoAnswer(ex, ct))
        {
            _logger.LogWarning(ex, "Run {RunId} waits for a person, but the WorkItem server did not answer the move of {WorkItemId}; it is moved when the server is back",
                run.Id, run.WorkItemId);
        }
    }

    /// <summary>
    /// Park a run on a node that failed with nowhere to go, as "Node Failed",
    /// with <paramref name="reason"/> recorded in full. Not a halt: the way on is
    /// <see cref="RetryFromNodeAsync"/> on the failed execution. A run that had already ended before the node ran
    /// (<see cref="CleanupRunAsync"/>) stays ended; parking it would bring it back
    /// to life past the checks a reopen makes.
    /// </summary>
    private async Task ParkOnFailedNodeAsync(
        LoopRun run, string reason, ILoopRunStore store, IServiceProvider sp, LoopNode node, Guid? runNodeId, string humanFeedbackReason = HumanFeedbackReasons.NodeFailed)
    {
        if (!IsAlive(run.Status)) return;
        await ParkForHumanAsync(run, node.Id, node.Label, haltReason: null, humanFeedbackReason,
            reason, store, sp.GetRequiredService<IWorkItemManager>(), sp.GetService<IEventLogService>(), runNodeId);
    }

    /// <summary>
    /// Park a run whose node finished with a result no edge leads on from, as "Dead End".
    /// Only a Cleanup node completes a run, so this is a template wiring error: the run
    /// waits (not halted) with its worktree intact for a person to push the branch and
    /// clean up, and the work item is not moved to Done. There is no retry: the node
    /// itself succeeded.
    /// </summary>
    private async Task ParkOnDeadEndAsync(
        LoopRun run, ILoopRunStore store, IServiceProvider sp, LoopNode node, string outcome, Guid? runNodeId)
    {
        if (!IsAlive(run.Status)) return;
        await ParkForHumanAsync(run, node.Id, node.Label, haltReason: null, HumanFeedbackReasons.DeadEnd,
            $"Dead end: \"{node.Label}\" finished with {outcome}, which has no outgoing edge",
            store, sp.GetRequiredService<IWorkItemManager>(), sp.GetService<IEventLogService>(), runNodeId);
    }

    private static readonly TimeSpan CheckpointTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Keeps the run's worktree outside its pod (ADR-0040) after a node ends and before the run waits for a person, so a pod that is lost while
    /// the run is parked does not take the only copy of the work. Best effort: a run never stops for it. A run that has ended is not
    /// checkpointed: its environment is being removed, and its checkpoint with it.
    /// </summary>
    private async Task CheckpointRunAsync(IServiceProvider sp, Guid runId, Guid? nodeId, Guid? runNodeId)
    {
        if (sp.GetService<IRunLifecycle>() is not { } host) return;
        using (var scope = _sp.CreateScope())
        {
            var status = (await scope.ServiceProvider.GetRequiredService<ILoopRunStore>().GetByIdAsync(runId))?.Status;
            if (status is not { } current || !IsAlive(current)) return;
        }
        using var limit = new CancellationTokenSource(CheckpointTimeout);
        bool? kept = null;
        await TrySafe(runId, async () => kept = await host.CheckpointAsync(runId, limit.Token));
        if (kept == false && sp.GetService<IEventLogService>() is { } eventLog)
            await TrySafe(runId, () => eventLog.AppendAsync(runId, EventType.CheckpointFailed,
                "The run's work could not be backed up. Until a backup succeeds, losing the run's pod loses what the run did since the last one.", nodeId, runNodeId));
    }

    public async Task ParkRunOnLostPodAsync(Guid runId, RunTermination ended)
    {
        var reason = ended.Describe() + " " + RunTermination.LostText("pod");
        Guid? nodeId;
        using (var scope = _sp.CreateScope())
            nodeId = (await scope.ServiceProvider.GetRequiredService<ILoopRunStore>().GetByIdAsync(runId))?.CurrentNodeId;
        await MarkRunCrashedAsync(runId, reason, ended);
        // The driving loop may be waiting on an exec that will never answer: it ends here, and finds the run parked.
        if (_runCts.TryGetValue(runId, out var cts))
        {
            try { cts.Cancel(); } catch { }
        }
        if (_runTasks.TryGetValue(runId, out var task))
            await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(30)));
        // Cutting the loop off marks its node Interrupted; the node failed because the pod was lost, which is what a retry should be told.
        if (nodeId is not { } node) return;
        using var after = _sp.CreateScope();
        var store = after.ServiceProvider.GetRequiredService<ILoopRunStore>();
        if (await store.GetRunNodeAsync(runId, node) is { Status: LoopRunNodeStatus.Interrupted } interrupted)
            await CompleteRunNodeAsync(store, interrupted.Id, LoopRunNodeStatus.Failed, interrupted.Output, Truncate(reason, MaxHumanFeedbackReasonLength));
    }

    /// <summary>
    /// Handler for an unhandled exception in the run loop. Parks the run for a
    /// person on the execution the crash cut short, which is marked Failed so
    /// it can be retried, and moves the work item to HumanFeedback — but only if
    /// the run is still Running: a crash during a transition that already moved
    /// the run to a terminal/parked state must not clobber that state.
    /// </summary>
    private async Task MarkRunCrashedAsync(Guid runId, string reason, RunTermination? ended = null)
    {
        using var scope = _sp.CreateScope();
        var sp = scope.ServiceProvider;
        var store = sp.GetRequiredService<ILoopRunStore>();
        var run = await store.GetByIdAsync(runId);
        if (run is null || run.Status != LoopRunStatus.Running) return;

        // Only an execution the crash cut short is this turn; one that already
        // finished has had its own.
        var crashed = run.CurrentNodeId is Guid currentNodeId
            ? await store.GetRunNodeAsync(run.Id, currentNodeId)
            : null;
        if (crashed?.Status != LoopRunNodeStatus.Running) crashed = null;

        // A flattened inner-exception chain is unbounded: the execution's error
        // and the work item get it clamped, and the park's event keeps the whole.
        var shortReason = Truncate(reason, MaxHumanFeedbackReasonLength);
        if (crashed is not null)
        {
            await CompleteRunNodeAsync(store, crashed.Id, LoopRunNodeStatus.Failed, crashed.Output, shortReason);
            await _notifier.NodeStateChangedAsync(runId, crashed.LoopNodeId, LoopRunNodeStatus.Running, LoopRunNodeStatus.Failed);
            if (ended is not null && sp.GetService<IEventLogService>() is { } log)
                await TrySafe(runId, () => log.AppendAsync(runId, EventType.RunContainerEnded, ended.Describe(), crashed.LoopNodeId, runNodeId: crashed.Id));
        }

        await ParkForHumanAsync(run, crashed?.LoopNodeId, crashed?.NodeLabel, haltReason: null, ended?.HumanFeedbackReason ?? HumanFeedbackReasons.RunCrashed,
            shortReason, store, sp.GetRequiredService<IWorkItemManager>(), sp.GetService<IEventLogService>(), crashed?.Id,
            recordedReason: reason);
    }
}
