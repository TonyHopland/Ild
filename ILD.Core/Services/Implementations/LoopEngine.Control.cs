using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <summary>What stops a run and lets it go on: pause, resume, stop, cancel, halt and the shutdown drain.</summary>
public sealed partial class LoopEngine
{
    public async Task ResumeRunAsync(Guid runId)
    {
        using var advancing = Advancing(runId);
        using var scope = _sp.CreateScope();
        var loopRunStore = scope.ServiceProvider.GetRequiredService<ILoopRunStore>();
        var workItems = scope.ServiceProvider.GetRequiredService<IWorkItemManager>();
        var run = await loopRunStore.GetByIdAsync(runId);
        if (run is null) return;
        await RequireClaimAsync(scope.ServiceProvider, run);
        // A wait requires a signal; only a pause laid on it is lifted here.
        if (!await loopRunStore.TryChangeRunAsync(run,
                r => r.Status == LoopRunStatus.Running || (r.Status == LoopRunStatus.WaitingHuman && r.IsPaused && !r.IsHalted),
                r => r.IsPaused = false))
            return;
        await _notifier.ResumedAsync(runId);
        if (run.Status == LoopRunStatus.Running)
            _ = LaunchAfterAwaitAsync(runId);
    }

    public async Task PauseRunAsync(Guid runId)
    {
        using var scope = _sp.CreateScope();
        var loopRunStore = scope.ServiceProvider.GetRequiredService<ILoopRunStore>();
        var run = await loopRunStore.GetByIdAsync(runId);
        if (run is null) return;
        // Stopping work on this ILD disturbs no other, so it asks nobody.
        if (!await loopRunStore.TryChangeRunAsync(run, r => IsAlive(r.Status), r => (r.IsPaused, r.ServerWait) = (true, null))) return;
        if (_runCts.TryGetValue(runId, out var cts))
        {
            try { cts.Cancel(); } catch { }
        }
        await _notifier.PausedAsync(runId);
    }

    public Task<string?> StopRunAsync(Guid runId, string reason, Guid? actorChatSessionId = null)
        => EndRunAsync(runId, reason, actorChatSessionId, keepWork: false);

    public async Task EndLostRunAsync(Guid runId, string reason, RemoteWorkItemStatus? itemStatus)
    {
        if (itemStatus == RemoteWorkItemStatus.Done && await TryCompleteAtItsEndAsync(runId)) return;
        await EndRunAsync(runId, reason, actorChatSessionId: null, keepWork: true);
    }

    /// <param name="keepWork">For a run whose item nobody here can speak for: its work stays for the retention time.</param>
    /// <param name="itemToMove">Whether the item is still to be moved, which is remembered with the run's end.</param>
    private async Task<string?> EndRunAsync(Guid runId, string reason, Guid? actorChatSessionId, bool keepWork, bool itemToMove = false)
    {
        using var scope = _sp.CreateScope();
        var loopRunStore = scope.ServiceProvider.GetRequiredService<ILoopRunStore>();
        var run = await loopRunStore.GetByIdAsync(runId);
        if (run is null) return null;

        // Callers read a run in their own scope and stop it here in another, so
        // the engine can finish it in between. A run that has already ended
        // stays as it ended — relabelling a Completed run Cancelled would lose
        // how it actually turned out, and fire a state change that never
        // happened. The work item id still comes back: its slot is free either
        // way, which is all the caller asked.
        var old = run.Status;
        if (!await loopRunStore.TryChangeRunAsync(run, r => IsAlive(r.Status) && !_completing.ContainsKey(runId), r =>
            {
                old = r.Status;
                r.WorkKept = keepWork && !string.IsNullOrEmpty(r.WorktreePath);
                if (r.WorkKept) reason = Truncate(KeptWork.Reason(reason, r), MaxHumanFeedbackReasonLength);
                r.Status = LoopRunStatus.Cancelled;
                r.CompletedAt ??= DateTime.UtcNow;
                r.HumanFeedbackReason = reason;
                r.ItemToMove = itemToMove;
                r.ServerWait = null;
            }))
        {
            await EndAgentTerminalAsync(runId);
            return run.WorkItemId;
        }
        // Before anything of the run's is removed: the terminal saves its session as it closes.
        await EndAgentTerminalAsync(runId);
        await StaleHumanInputRequestsAsync(scope.ServiceProvider, run, runNodeId: null);
        _progressBuffer.Clear(runId);
        if (scope.ServiceProvider.GetService<IEventLogService>() is { } eventLog)
            await TrySafe(runId, () => eventLog.AppendAsync(runId, EventType.LoopRunCancelled, reason));

        // A node executing right now is cut off here; one between nodes stops at
        // its next boundary, where the engine reloads this row and finds it no
        // longer Running.
        if (_runCts.TryGetValue(runId, out var cts))
        {
            try { cts.Cancel(); } catch { }
        }
        // A check the run started is its process too: it ends with the run, before the worktree goes.
        if (scope.ServiceProvider.GetService<IRunChecks>() is { } checks)
            await TrySafe(runId, () => checks.CancelRunAsync(runId));
        await _notifier.RunStateChangedAsync(runId, old, LoopRunStatus.Cancelled);
        QueueChange(new WorkItemChange(run.WorkItemId, run.Id, WorkItemChangeKind.StatusChanged, $"Run cancelled: {reason}", ActorChatSessionId: actorChatSessionId));
        // A parked run is cleaned here; one a loop still drives is cleaned as the loop exits.
        await TrySafe(runId, () => RemoveLocalStateIfEndedAsync(runId));
        return run.WorkItemId;
    }

    private Task EndAgentTerminalAsync(Guid runId)
        => Holds.EndAsync(runId, AgentTerminalHolds.EndLimit);

    public async Task CancelRunAsync(Guid runId)
    {
        var elsewhere = false;
        var claims = false;
        using (var asking = _sp.CreateScope())
        {
            if (asking.ServiceProvider.GetService<IWorkItemClaims>() is { } known
                && await asking.ServiceProvider.GetRequiredService<ILoopRunStore>().GetByIdAsync(runId) is { } asked)
            {
                claims = true;
                elsewhere = await known.IsOfAnotherServerAsync(asked);
            }
        }

        // Take the work item id from EndRunAsync rather than loading the run.
        // A LoopRun tracked in this scope before that call would still say
        // Running afterwards, and TransitionAsync below re-resolves the run
        // through this same scope — EF identity resolution would hand it that
        // stale instance, and UpdateRunAsync writes every column, putting
        // Running back over the cancel we just performed.
        var workItemId = await EndRunAsync(runId, HumanFeedbackReasons.RunCancelled, actorChatSessionId: null,
            keepWork: elsewhere, itemToMove: claims && !elsewhere);
        // The item with this number on the server in use is not the run's.
        if (workItemId is null || elsewhere) return;

        // The disposition half, which is this method's whole difference from
        // StopRunAsync: a cancelled run's item is waiting on a human.
        using var scope = _sp.CreateScope();
        try
        {
            await scope.ServiceProvider.GetRequiredService<IWorkItemManager>().TransitionAsync(
                RunActor(runId, workItemId), workItemId, RemoteWorkItemStatus.HumanFeedback,
                reason: HumanFeedbackReasons.RunCancelled, humanFeedbackReason: HumanFeedbackReasons.RunCancelled,
                currentLoopRunId: runId);
        }
        catch (Exception ex) when (WorkItemClaims.IsNoAnswer(ex, CancellationToken.None))
        {
            // The next heartbeat that is answered moves it (WorkItemClaims).
            _logger.LogWarning(ex, "Run {RunId} is cancelled, but work item {WorkItemId} was not moved yet", runId, workItemId);
            return;
        }
        catch (WorkItemClaimedException ex)
        {
            _logger.LogInformation(ex, "Run {RunId} is cancelled; work item {WorkItemId} is no longer this ILD's to move", runId, workItemId);
        }
        if (claims) await scope.ServiceProvider.GetRequiredService<ILoopRunStore>().SetItemToMoveAsync(runId, false);
    }

    public async Task HaltRunAsync(Guid runId)
    {
        using var scope = _sp.CreateScope();
        var sp = scope.ServiceProvider;
        var loopRunStore = sp.GetRequiredService<ILoopRunStore>();
        var templateStore = sp.GetRequiredService<ILoopTemplateStore>();
        var workItems = sp.GetRequiredService<IWorkItemManager>();
        var run = await loopRunStore.GetByIdAsync(runId);
        if (run is null) return;

        // Halt only applies to a run actively executing an AI node. The
        // status + node-type checks together no-op the race where the node
        // completes (or the engine advances off the AI node) between the user
        // clicking Halt and this handler running.
        if (run.Status != LoopRunStatus.Running || run.CurrentNodeId is null) return;
        var nodes = await templateStore.GetNodesForVersionAsync(run.LoopTemplateVersionId);
        var node = nodes.FirstOrDefault(n => n.Id == run.CurrentNodeId.Value);
        if (node is null || node.NodeType != NodeType.AI) return;
        // Read before the cancel below, which turns the running execution Interrupted.
        var haltedRunNode = await loopRunStore.GetRunNodeAsync(run.Id, node.Id);
        var haltedRunNodeId = haltedRunNode?.Status == LoopRunNodeStatus.Running ? haltedRunNode.Id : (Guid?)null;

        var old = LoopRunStatus.Running;
        if (!await loopRunStore.TryChangeRunAsync(run, r => r.Status == old && r.CurrentNodeId == node.Id, r =>
            {
                r.Status = LoopRunStatus.WaitingHuman;
                r.IsHalted = true;
                r.ServerWait = null;
                r.HumanFeedbackReason = HumanFeedbackReasons.RunHalted;
            }))
            return;

        // Cancel the run's CTS to kill the in-flight agent process now. The
        // executor surfaces the cancellation as a Fail/OperationCanceled the
        // engine's existing cancellation path records as an Interrupted node,
        // without routing or clobbering the WaitingHuman status set above.
        if (_runCts.TryGetValue(runId, out var cts))
        {
            try { cts.Cancel(); } catch { }
        }
        if (sp.GetService<IEventLogService>() is { } eventLog)
        {
            if (haltedRunNodeId is not null)
                await TrySafe(runId, () => eventLog.AppendAsync(runId, EventType.NodeInterrupted,
                    HumanFeedbackReasons.RunHalted, node.Id, haltedRunNodeId));
            await TrySafe(runId, () => eventLog.AppendAsync(runId, EventType.RunParked,
                HumanFeedbackReasons.RunHalted, node.Id, haltedRunNodeId));
        }
        await _notifier.RunStateChangedAsync(runId, old, LoopRunStatus.WaitingHuman);
        await _notifier.HaltedAsync(runId);
        try
        {
            await MoveToNeedsYouAsync(workItems, run, node.Label, HumanFeedbackReasons.RunHalted, HumanFeedbackReasons.RunHalted);
        }
        catch (Exception ex) when (WorkItemClaims.IsNoAnswer(ex, CancellationToken.None) || ex is WorkItemClaimedException)
        {
            _logger.LogWarning(ex, "Run {RunId} is halted, but work item {WorkItemId} was not moved", runId, run.WorkItemId);
        }
    }

    public async Task DrainForShutdownAsync(TimeSpan timeout)
    {
        // Snapshot the owned runs before touching any of them: the cancellations
        // below make each driving loop remove itself from _runCts as it unwinds,
        // so iterating the live keys would race the teardown being driven.
        var owned = _runCts.Keys.ToArray();
        if (owned.Length == 0) return;

        _logger.LogInformation("Shutdown drain: stopping {Count} in-flight run(s)", owned.Length);

        foreach (var runId in owned)
        {
            // A park that failed must not cost the other runs their cancellation
            // — nor leave this one's agent process alive past process exit.
            try { await HaltForShutdownAsync(runId); }
            catch (Exception ex) { _logger.LogError(ex, "Shutdown drain: failed to park run {RunId}", runId); }

            // Cancel whether or not the park applied: a run on a non-AI node is
            // deliberately left Running for ordinary crash recovery, but its
            // in-flight work still has to stop.
            if (_runCts.TryGetValue(runId, out var cts))
            {
                try { cts.Cancel(); } catch { }
            }
        }

        var drivers = owned
            .Select(id => _runTasks.TryGetValue(id, out var t) ? t : null)
            .OfType<Task>()
            .ToArray();
        if (drivers.Length == 0) return;

        // Waiting is the point of the drain, not a courtesy: the park is already
        // written, but each loop still has its interrupted-node bookkeeping to do
        // on the way out, and a process that exited here would leave exactly the
        // half-written state this feature removes.
        var unwound = Task.WhenAll(drivers);
        if (await Task.WhenAny(unwound, Task.Delay(timeout)).ConfigureAwait(false) != unwound)
        {
            _logger.LogWarning(
                "Shutdown drain timed out after {Timeout}: {Count} run(s) were still unwinding and are being abandoned",
                timeout, drivers.Count(d => !d.IsCompleted));
        }
    }

    /// <summary>
    /// <see cref="HaltRunAsync"/> for a host shutdown, differing in exactly three
    /// ways: the halt is stamped <see cref="HaltReason.Shutdown"/> so startup can
    /// tell it from a human's; <c>HumanFeedbackReason</c> is left null, because
    /// that field drives the "human input needed" badge and this park is not
    /// asking anyone for anything; and the work item is not transitioned at all,
    /// since leaving it Running on the server is what lets the startup reconciler
    /// recognise the run as still ours. Same guards and same park-before-cancel
    /// ordering otherwise.
    /// </summary>
    private async Task HaltForShutdownAsync(Guid runId)
    {
        using var scope = _sp.CreateScope();
        var sp = scope.ServiceProvider;
        var loopRunStore = sp.GetRequiredService<ILoopRunStore>();
        var templateStore = sp.GetRequiredService<ILoopTemplateStore>();
        var run = await loopRunStore.GetByIdAsync(runId);
        if (run is null) return;

        if (run.Status != LoopRunStatus.Running || run.CurrentNodeId is null) return;
        var nodes = await templateStore.GetNodesForVersionAsync(run.LoopTemplateVersionId);
        var node = nodes.FirstOrDefault(n => n.Id == run.CurrentNodeId.Value);
        if (node is null || node.NodeType != NodeType.AI) return;

        var old = LoopRunStatus.Running;
        if (!await loopRunStore.TryChangeRunAsync(run, r => r.Status == old && r.CurrentNodeId == node.Id, r =>
            {
                r.Status = LoopRunStatus.WaitingHuman;
                r.IsHalted = true;
                r.HaltReason = HaltReason.Shutdown;
                r.HumanFeedbackReason = null;
                r.ServerWait = null;
            }))
            return;

        _logger.LogInformation(
            "Shutdown drain: parked run {RunId} at AI node {NodeLabel} (session {SessionId})",
            runId, node.Label, run.CurrentAiSessionId ?? "none");

        await _notifier.RunStateChangedAsync(runId, old, LoopRunStatus.WaitingHuman);
        await _notifier.HaltedAsync(runId);
    }

    public async Task ResumeFromHaltAsync(Guid runId, string? note, ResumeTrigger trigger = ResumeTrigger.Person)
    {
        using var advancing = Advancing(runId);
        using var scope = _sp.CreateScope();
        var sp = scope.ServiceProvider;
        var loopRunStore = sp.GetRequiredService<ILoopRunStore>();
        var workItems = sp.GetRequiredService<IWorkItemManager>();
        var run = await loopRunStore.GetByIdAsync(runId);
        if (run is null) return;
        // Only a halted, parked run can be steered/resumed here.
        if (run.Status != LoopRunStatus.WaitingHuman || !run.IsHalted) return;
        if (trigger == ResumeTrigger.Person)
            await RequireClaimAsync(sp, run);
        else if (!await MayActAsync(sp, run))
            return;
        await KillStrayCommandsAsync(sp, runId);
        var old = run.Status;
        // A non-null note (empty allowed) flags the AI node to continue the
        // captured session; the executor consumes and clears it one-shot. Only a
        // missing-global park can sit before another kind of node, which has no
        // agent to steer and would leave the note for a later AI node's prompt;
        // there the note reaches the conversation alone.
        var steering = await ParkedBeforeANodeOtherThanAiAsync(run, sp) ? null : note ?? string.Empty;
        // Asked again: the run may have been cancelled while its commands were being ended.
        if (!await loopRunStore.TryChangeRunAsync(run, r => r.Status == LoopRunStatus.WaitingHuman && r.IsHalted, r =>
            {
                r.SteeringNote = steering;
                r.IsHalted = false;
                if (trigger == ResumeTrigger.ThrottleAuto)
                {
                    // Nobody acted, so neither budget is refilled: the traversal cap
                    // (ADR-0018) keeps counting the unattended stretch this resume
                    // continues, and the automatic resumes spent in that same stretch
                    // grow until the sweeper's bound leaves the run parked for a person.
                    r.ThrottleAutoResumeCount++;
                }
                else if (trigger == ResumeTrigger.Person)
                {
                    // A person just acted, which is what the AI traversal budget counts
                    // the absence of. Not optional for a MaxAiTraversals park: without
                    // it "just continue" would re-trip the cap on the very next node.
                    // A recovery after a restart is ILD's own and leaves the count alone.
                    ResetUnattendedCounters(r);
                }
                // Clear the stamp with the halt: left set, the next halt a human presses
                // would look like a shutdown park and be auto-resumed out from under them.
                r.HaltReason = null;
                r.ThrottleResetAt = null;
                r.HumanFeedbackReason = null;
                r.Status = LoopRunStatus.Running;
            }))
            return;
        // The steering note is the human's words to the run, so it is part of
        // the conversation the prompt and the UI read. An automatic resume's
        // note is ILD's, not a person's.
        if (trigger == ResumeTrigger.Person && !string.IsNullOrWhiteSpace(note) && sp.GetService<IEventLogService>() is { } eventLog)
            await TrySafe(runId, () => eventLog.AppendAsync(runId, EventType.HumanFeedbackReceived, note));
        await SetGoingAgainAsync(run, old, workItems, RunActor(run.Id, run.WorkItemId),
            trigger == ResumeTrigger.ThrottleAuto ? "Run resumed automatically" : "Run resumed");
    }

    /// <summary>
    /// The shared end of a signal, a human answer, a retry and a resume from halt. The run is
    /// already saved as Running,
    /// so it is driven whether or not its work item could be moved.
    /// </summary>
    private async Task SetGoingAgainAsync(LoopRun run, LoopRunStatus old, IWorkItemManager workItems, WorkItemActor movedBy, string reason)
    {
        try
        {
            await workItems.TransitionAsync(movedBy, run.WorkItemId, RemoteWorkItemStatus.Running,
                reason: reason, currentLoopRunId: run.Id);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Run {RunId} is set going again, but work item {WorkItemId} could not be moved to Running",
                run.Id, run.WorkItemId);
        }
        await _notifier.RunStateChangedAsync(run.Id, old, LoopRunStatus.Running);
        _ = LaunchAfterAwaitAsync(run.Id);
    }

    /// <summary>For what a person, a chat or an agent asked for: throws unless the run still has its work item.</summary>
    private static Task RequireClaimAsync(IServiceProvider sp, LoopRun run)
        => sp.GetService<IWorkItemClaims>()?.RequireAsync(run.WorkItemId, run.Id) ?? Task.CompletedTask;

    /// <summary>For what ILD does of its own accord, which is left out when this is false.</summary>
    private static async Task<bool> MayActAsync(IServiceProvider sp, LoopRun run)
        => sp.GetService<IWorkItemClaims>() is not { } claims || await claims.ConfirmAsync(run.WorkItemId, run.Id) is ClaimCheck.Held;

    /// <summary>
    /// Before a node runs again: the run host ends anything still running for the run. A disconnect halts the node
    /// (ADR-0017) but may leave its command alive, and a retry must not start beside it. A host that cannot be
    /// reached never holds the retry up; the attempt then meets what is left, as it did before.
    /// </summary>
    private async Task KillStrayCommandsAsync(IServiceProvider sp, Guid runId)
    {
        try
        {
            if (await sp.GetRunCommands().KillAllAsync(runId) is > 0 and var killed)
                _logger.LogInformation("Ended {Count} command(s) still running for run {RunId} before it resumed", killed, runId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not end the commands still running for run {RunId} before it resumed", runId);
        }
    }

    private static async Task<bool> ParkedBeforeANodeOtherThanAiAsync(LoopRun run, IServiceProvider sp)
    {
        if (run.HaltReason != HaltReason.GlobalVariableMissing || run.CurrentNodeId is not { } nodeId) return false;
        var nodes = await sp.GetRequiredService<ILoopTemplateStore>().GetNodesForVersionAsync(run.LoopTemplateVersionId);
        return nodes.FirstOrDefault(n => n.Id == nodeId)?.NodeType is { } type && type != NodeType.AI;
    }
}
