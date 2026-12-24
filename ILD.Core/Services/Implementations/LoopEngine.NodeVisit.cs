using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <summary>Executing one node and interpreting the outcomes its executor yields.</summary>
public sealed partial class LoopEngine
{
    /// <summary>ANSI SGR sequence (bold cyan) that wraps the <c>[Ild: &lt;label&gt;]</c>
    /// node transition marker so the xterm live view renders node hand-offs in a
    /// distinct colour from ordinary output, making node changes easy to spot.</summary>
    private const string NodeMarkerColor = "\u001b[1;36m";

    /// <summary>ANSI SGR reset, closing <see cref="NodeMarkerColor"/> so only the
    /// marker itself is coloured and the following output stays default-styled.</summary>
    private const string AnsiReset = "\u001b[0m";

    private async Task<ParkResult> ExecuteSingleNodeAsync(
        LoopRun run, LoopNode node, IServiceProvider sp, CancellationToken ct)
    {
        var loopRunStore = sp.GetRequiredService<ILoopRunStore>();
        var templateStore = sp.GetRequiredService<ILoopTemplateStore>();
        var workItems = sp.GetRequiredService<IWorkItemManager>();
        var eventLog = sp.GetService<IEventLogService>();
        var executor = _registry.Get(node.NodeType);
        // Status at entry: Running for the normal loop, but CleanupRunAsync
        // drives this method against already-terminal runs too. The reload
        // guard below bails when the status *changed* underneath us.
        var entryStatus = run.Status;
        // On re-entry after signal (ExternalActionResult set), reuse the existing
        // WaitingHuman run node so CompleteRunNodeAsync updates it instead of
        // silently skipping (runNodeId == null).
        Guid? runNodeId = null;
        if (run.ExternalActionResult is not null)
        {
            runNodeId = ParkedNode.WaitingVisit(await loopRunStore.GetRunNodesAsync(run.Id), node.Id)?.Id;
        }

        // Capture the complete live stream into the per-run buffer (which both
        // backs the mid-run replay and assigns the sequence number) before
        // broadcasting each chunk, so the live and backlog views stay in sync.
        // The first chunk a node emits is preceded by an `[Ild: <label>]`
        // transition marker, wrapped in an ANSI colour (see NodeMarkerColor) so
        // the live view renders node hand-offs in a distinct colour and the
        // change between nodes is easy to spot.
        var headerEmitted = 0;
        var ctx = new NodeExecutionContext(run, node, sp, ct,
            async line =>
            {
                if (Interlocked.Exchange(ref headerEmitted, 1) == 0)
                {
                    var header = $"\n{NodeMarkerColor}[Ild: {NodeDisplayName(node)}]{AnsiReset}\n";
                    var headerSeq = _progressBuffer.Append(run.Id, header);
                    await _notifier.NodeProgressAsync(run.Id, node.Id, header, headerSeq);
                }
                var seq = _progressBuffer.Append(run.Id, line);
                await _notifier.NodeProgressAsync(run.Id, node.Id, line, seq);
            },
            async tasks =>
            {
                _progressBuffer.SetBackgroundTasks(run.Id, tasks);
                await _notifier.BackgroundTasksChangedAsync(run.Id, node.Id, tasks);
            });

        async Task EndNodeAsync(LoopRunNodeStatus status, string? output, string? error, ILD.Data.DTOs.TokenUsage? usage = null)
        {
            await CompleteRunNodeAsync(loopRunStore, runNodeId, status, output, error, usage);
            await CheckpointRunAsync(sp, run.Id, node.Id, runNodeId);
        }

        if (entryStatus == LoopRunStatus.Running)
            await LostRunEnvironment.RestoreAsync(sp.GetService<IRunLifecycle>(), eventLog, _logger, run, node.Id, ct);

        IAsyncEnumerator<NodeOutcome>? enumerator = null;
        try
        {
            enumerator = executor.ExecuteAsync(ctx).GetAsyncEnumerator(ct);
            while (true)
            {
                NodeOutcome outcome;
                try
                {
                    if (!await enumerator.MoveNextAsync()) break;
                    outcome = enumerator.Current;
                }
                catch (OperationCanceledException)
                {
                    // Cancellation (e.g. the run was stopped while a process-based
                    // node was executing) is not a node failure. Mark the in-flight
                    // node as interrupted and let the cancellation propagate up to
                    // LaunchAsync, which swallows it cleanly.
                    if (runNodeId is not null)
                    {
                        await EndNodeAsync(LoopRunNodeStatus.Interrupted, null, "Run cancelled");
                        await _notifier.NodeStateChangedAsync(run.Id, node.Id, LoopRunNodeStatus.Running, LoopRunNodeStatus.Interrupted);
                    }
                    throw;
                }
                catch (Exception ex)
                {
                    outcome = new NodeOutcome.Fail(EdgeType.OnFailure, ex.Message);
                }

                // Writing the variables is the node's whole purpose, so a write
                // that fails fails the node rather than being logged and dropped.
                if (outcome is NodeOutcome.VariablesAssigned assigned)
                {
                    if (await TryAssignVariablesAsync(loopRunStore, eventLog, run.Id, node.Id, runNodeId, assigned) is not { } writeFailure)
                        continue;
                    outcome = writeFailure;
                }

                switch (outcome)
                {
                    case NodeOutcome.NodeStarting ns:
                    {
                        if (!await ReloadRunStillCurrentAsync(loopRunStore, run, entryStatus))
                            return ParkResult.Stop;
                        var rn = new LoopRunNode
                        {
                            Id = Guid.NewGuid(),
                            LoopRunId = run.Id,
                            LoopNodeId = node.Id,
                            NodeLabel = node.Label,
                            Status = LoopRunNodeStatus.Running,
                            StartedAt = DateTime.UtcNow,
                            EffectiveInput = ns.EffectiveInput,
                            PreviousNodeId = await FindPreviousRunNodeIdAsync(loopRunStore, run.Id),
                            IncomingEdgeId = run.IncomingEdgeId,
                        };
                        await loopRunStore.CreateRunNodeAsync(rn);
                        runNodeId = rn.Id;
                        run.CurrentNodeId = node.Id;
                        run.IncomingEdgeId = null;
                        run.NodeExecutionCount++;
                        // The AI budget is spent here rather than at the gate that
                        // reads it, so a node the provider capacity gate defers
                        // (WaitingIld, yielded before this point) costs nothing:
                        // it never ran, and the scheduler will re-drive it.
                        if (node.NodeType == NodeType.AI) run.AiTraversalCount++;
                        await loopRunStore.UpdateRunAsync(run);
                        await _notifier.NodeStateChangedAsync(run.Id, node.Id, LoopRunNodeStatus.Pending, LoopRunNodeStatus.Running);
                        // The work item's current step just changed; nudge the
                        // taskboard (which listens on the work-item hub, not the
                        // per-run hub) to refresh the card. Best-effort.
                        await TrySafe(run.Id, () => _workItemNotifier.RunProgressedAsync(run.WorkItemId));
                        if (eventLog is not null)
                            await TrySafe(run.Id, () => eventLog.AppendAsync(run.Id, EventType.NodeStarted, ns.EffectiveInput ?? string.Empty, node.Id, runNodeId: rn.Id));
                        break;
                    }
                    case NodeOutcome.Success ok:
                    {
                        // Reload before persisting: the node may have run for
                        // hours and the user may have paused/cancelled/pinned
                        // the run meanwhile — a stale full-entity write would
                        // silently revert those. Record the node's result
                        // either way (the work happened), but stop without
                        // routing when the run state changed underneath us.
                        var stillCurrent = await ReloadRunStillCurrentAsync(loopRunStore, run, entryStatus);
                        await EndNodeAsync(LoopRunNodeStatus.Succeeded, ok.Output, null, ok.Usage);
                        await _notifier.NodeStateChangedAsync(run.Id, node.Id, LoopRunNodeStatus.Running, LoopRunNodeStatus.Succeeded);
                        if (eventLog is not null && runNodeId is Guid id)
                            await TrySafe(run.Id, () => eventLog.AppendAsync(run.Id, EventType.NodeCompleted, ok.Output ?? string.Empty, node.Id, runNodeId: id));
                        if (!stillCurrent)
                            return ParkResult.Stop;
                        run.PreviousNodeOutput = ok.Output;
                        run.ExternalActionResult = null;
                        run.ExternalActionResultType = ExternalActionResultType.Success;
                        run.ExternalActionEdgeName = null;
                        await loopRunStore.UpdateRunAsync(run);
                        var successEdge = await ResolveNextEdgeAsync(loopRunStore, node.Id, ok.Edge, ok.EdgeName);
                        if (successEdge is null)
                        {
                            // Only a Cleanup node ends a run. Any other node whose result
                            // has no edge leading on from it is a dead end in the template
                            // (a named output with nothing wired from it included): park on it.
                            // A named output's own turn is already recorded, so that park is
                            // not linked to this execution.
                            var named = ok.Edge == EdgeType.Custom && !string.IsNullOrEmpty(ok.EdgeName);
                            await ParkOnDeadEndAsync(run, loopRunStore, sp, node, named ? ok.EdgeName! : ok.Edge.ToString(),
                                named ? null : runNodeId);
                            return ParkResult.Stop;
                        }
                        run.CurrentNodeId = successEdge.TargetNodeId;
                        run.IncomingEdgeId = successEdge.Id;
                        await loopRunStore.UpdateRunAsync(run);
                        // Surface the edge taken so the run timeline/log shows the
                        // edge's name ("true"/"false", "Respond", a custom edge
                        // name) instead of only the node's Succeeded/Failed status.
                        // Best-effort; attributed to the node the edge left.
                        if (eventLog is not null && runNodeId is Guid successFromId)
                            await TrySafe(run.Id, () => eventLog.AppendAsync(run.Id, EventType.EdgeTraversed, EdgeDisplayName(successEdge), node.Id, runNodeId: successFromId));
                        return ParkResult.Continue;
                    }
                    case NodeOutcome.Fail f:
                    {
                        if (ct.IsCancellationRequested)
                        {
                            // The run was stopped while this node was running; the AI
                            // adapter killed the agent and surfaced this as a Fail
                            // (e.g. "claude-code timed out"). Record an interruption
                            // rather than a failure, and stop without traversing the
                            // OnFailure edge into another node.
                            await EndNodeAsync(LoopRunNodeStatus.Interrupted, f.Output, "Run cancelled");
                            if (runNodeId is not null)
                                await _notifier.NodeStateChangedAsync(run.Id, node.Id, LoopRunNodeStatus.Running, LoopRunNodeStatus.Interrupted);
                            return ParkResult.Stop;
                        }
                        // Same stale-write guard as the Success branch.
                        var stillCurrent = await ReloadRunStillCurrentAsync(loopRunStore, run, entryStatus);
                        await EndNodeAsync(LoopRunNodeStatus.Failed, f.Output, f.Reason);
                        await _notifier.NodeStateChangedAsync(run.Id, node.Id, LoopRunNodeStatus.Running, LoopRunNodeStatus.Failed);
                        if (eventLog is not null && runNodeId is Guid endedId && f.Termination is { } ended)
                            await TrySafe(run.Id, () => eventLog.AppendAsync(run.Id, EventType.RunContainerEnded, ended.Describe(), node.Id, runNodeId: endedId));
                        if (eventLog is not null && runNodeId is Guid id)
                            await TrySafe(run.Id, () => eventLog.AppendAsync(run.Id, EventType.NodeFailed, f.Reason, node.Id, runNodeId: id));
                        if (!stillCurrent)
                            return ParkResult.Stop;
                        run.PreviousNodeOutput = f.Output ?? f.Reason;
                        run.ExternalActionResult = null;
                        run.ExternalActionResultType = ExternalActionResultType.Success;
                        run.ExternalActionEdgeName = null;
                        await loopRunStore.UpdateRunAsync(run);
                        var failEdge = await ResolveNextEdgeAsync(loopRunStore, node.Id, f.Edge);
                        if (failEdge is null)
                        {
                            await ParkOnFailedNodeAsync(run, f.Reason, loopRunStore, sp, node, runNodeId, f.Termination?.HumanFeedbackReason ?? HumanFeedbackReasons.NodeFailed);
                            return ParkResult.Stop;
                        }
                        run.CurrentNodeId = failEdge.TargetNodeId;
                        run.IncomingEdgeId = failEdge.Id;
                        await loopRunStore.UpdateRunAsync(run);
                        // Surface the edge taken on the failure route too (see the
                        // Success branch). Best-effort.
                        if (eventLog is not null && runNodeId is Guid failFromId)
                            await TrySafe(run.Id, () => eventLog.AppendAsync(run.Id, EventType.EdgeTraversed, EdgeDisplayName(failEdge), node.Id, runNodeId: failFromId));
                        return ParkResult.Continue;
                    }
                    case NodeOutcome.Interrupted intr:
                    {
                        // The AI provider stopped the node; the agent process has
                        // already exited. Park it exactly where a halt parks
                        // (ADR-0017) so the existing Resume path can pick it up
                        // against the same session — but stamped Throttled, which
                        // startup leaves alone the way it leaves a human's halt
                        // alone. Deliberately NOT HaltRunAsync: that cancels the
                        // run's CTS to kill a live agent, and there is none here.
                        var stillCurrent = await ReloadRunStillCurrentAsync(loopRunStore, run, entryStatus);
                        await EndNodeAsync(LoopRunNodeStatus.Interrupted, intr.Output, intr.Reason);
                        await _notifier.NodeStateChangedAsync(run.Id, node.Id, LoopRunNodeStatus.Running, LoopRunNodeStatus.Interrupted);
                        if (eventLog is not null && runNodeId is Guid interruptedId)
                            await TrySafe(run.Id, () => eventLog.AppendAsync(run.Id, EventType.NodeInterrupted, intr.Reason, node.Id, runNodeId: interruptedId));
                        if (!stillCurrent)
                            return ParkResult.Stop;
                        _logger.LogInformation(
                            "Run {RunId}: AI provider interrupted node {NodeLabel}; parked for a human Resume ({Reason}, resets {ResetAt})",
                            run.Id, node.Label, intr.Reason, intr.ResetAt?.ToString("o") ?? "unstated");
                        // Assigned unconditionally, including back to null: a
                        // reset time left over from an earlier interruption would
                        // hold this one's retry to a deadline that has nothing to
                        // do with it.
                        run.ThrottleResetAt = intr.ResetAt;
                        // HumanFeedback, not WaitingForIld: the scheduler
                        // auto-resumes what it finds waiting on ILD, and this park
                        // is waiting on a person deciding the limit has reset.
                        // CurrentAiSessionId is deliberately left alone — the
                        // provider cut off a node that HAD started, so Resume
                        // should continue that same session.
                        await ParkForHumanAsync(run, node.Id, node.Label, HaltReason.Throttled,
                            HumanFeedbackReasons.AiProviderThrottled, intr.Reason, loopRunStore, workItems, eventLog, runNodeId);
                        return ParkResult.Stop;
                    }
                    case NodeOutcome.WaitingAction wa:
                    {
                        var stillCurrent = await ReloadRunStillCurrentAsync(loopRunStore, run, entryStatus);
                        await EndNodeAsync(LoopRunNodeStatus.WaitingHuman, wa.Output, null);
                        if (!stillCurrent)
                            return ParkResult.Stop;
                        var outEdges = await loopRunStore.GetEdgesForNodeIdsAsync(new[] { node.Id });
                        // Custom edges surface by their name (the Human node's button
                        // labels); default/fallback edges surface by their role name.
                        var versionNodes = await loopRunStore.GetNodesForVersionAsync(run.LoopTemplateVersionId);
                        var connected = ParkedNode.AnswersFor(wa.Reason, node.Id, outEdges, versionNodes);
                        // A fixed list of actions (the ask to open the pull request) only offers what is connected.
                        var fixedActions = wa.Actions?.Split(',');
                        var offered = fixedActions is { Length: > 0 } ? connected.Where(a => fixedActions.Contains(a.Output)).ToList() : connected;
                        var actions = string.Join(",", offered.Select(a => a.Output));
                        var listedOutputs = offered.Select(a => a.ToString()).ToList();
                        // The item waits on a person before the run will take an
                        // answer, so an answer's move back to Running always lands
                        // after this one.
                        await workItems.TransitionAsync(RunActor(run.Id, run.WorkItemId, node.Label), run.WorkItemId, RemoteWorkItemStatus.HumanFeedback,
                            reason: wa.Reason, actions: string.IsNullOrEmpty(actions) ? null : actions,
                            humanFeedbackReason: wa.Reason, currentLoopRunId: run.Id);
                        var oldStatus = run.Status;
                        if (!await ParkAtQuestionAsync(run, entryStatus, wa, node.Id, runNodeId, loopRunStore, eventLog))
                            return ParkResult.Stop;
                        await _notifier.NodeStateChangedAsync(run.Id, node.Id, LoopRunNodeStatus.Running, LoopRunNodeStatus.WaitingHuman);
                        await _notifier.RunStateChangedAsync(run.Id, oldStatus, LoopRunStatus.WaitingHuman);
                        QueueChange(new WorkItemChange(run.WorkItemId, run.Id, WorkItemChangeKind.Parked, wa.Reason,
                            node.Label, node.NodeType.ToString(), wa.Output, listedOutputs));
                        return ParkResult.Stop;
                    }
                    case NodeOutcome.WaitingIld wi:
                    {
                        // Engine has not created a LoopRunNode yet (capacity gate fires before NodeStarting).
                        var transitioned = await workItems.TransitionAsync(RunActor(run.Id, run.WorkItemId, node.Label), run.WorkItemId, RemoteWorkItemStatus.WaitingForIld,
                            reason: wi.Reason, humanFeedbackReason: HumanFeedbackReasons.AiProviderThrottled);
                        if (transitioned && eventLog is not null)
                            await TrySafe(run.Id, () => eventLog.AppendAsync(run.Id, EventType.RunParked, wi.Reason, node.Id));
                        else if (!transitioned)
                            // The scheduler only auto-resumes items the server reports as
                            // WaitingForIld; with the transition lost this run stays parked
                            // until the next restart's reconciliation.
                            _logger.LogWarning(
                                "Failed to mark work item {WorkItemId} WaitingForIld for run {RunId}; run stays parked until restart",
                                run.WorkItemId, run.Id);
                        return ParkResult.Stop;
                    }
                    case NodeOutcome.Terminal t:
                    {
                        var stillCurrent = await ReloadRunStillCurrentAsync(loopRunStore, run, entryStatus);
                        await CompleteRunNodeAsync(loopRunStore, runNodeId, LoopRunNodeStatus.Succeeded, t.Output, null);
                        await _notifier.NodeStateChangedAsync(run.Id, node.Id, LoopRunNodeStatus.Running, LoopRunNodeStatus.Succeeded);
                        if (!stillCurrent)
                            return ParkResult.Stop;
                        await CompleteRunAsync(run, loopRunStore, workItems, eventLog);
                        return ParkResult.Stop;
                    }
                    case NodeOutcome.WorktreeReady wr:
                    {
                        // Record the worktree/branch even if the run was cancelled
                        // mid-node — without these fields on the row the retention
                        // sweeper can never reclaim what was just created.
                        await TrySafe(run.Id, () => loopRunStore.ReloadAsync(run));
                        run.WorktreePath = wr.WorktreePath;
                        run.BranchName = wr.BranchName;
                        await loopRunStore.UpdateRunAsync(run);
                        break;
                    }
                    case NodeOutcome.Retrying retry:
                    {
                        if (eventLog is not null)
                            await TrySafe(run.Id, () => eventLog.AppendAsync(run.Id, EventType.NodeRetrying,
                                $"{NodeDisplayName(node)} failed, retry {retry.Attempt}/{retry.MaxAttempts} in {retry.Delay.TotalSeconds:0}s: {retry.Error}",
                                node.Id, runNodeId: runNodeId));
                        break;
                    }
                    case NodeOutcome.ResumeFellBack fb:
                    {
                        if (eventLog is not null)
                            await TrySafe(run.Id, () => eventLog.AppendAsync(run.Id, EventType.ResumeFellBackToRetry,
                                $"{NodeDisplayName(node)}: could not resume the agent session, ran it from the beginning instead ({fb.Reason})",
                                node.Id, runNodeId: runNodeId));
                        break;
                    }
                    case NodeOutcome.PrCreated pc:
                    {
                        await TrySafe(run.Id, () => loopRunStore.ReloadAsync(run));
                        run.PrUrl = pc.PrUrl;
                        await loopRunStore.UpdateRunAsync(run);
                        // The run row is throwaway; the PR is not. Tell the
                        // work item straight away so the link survives the run
                        // being reclaimed and this instance being reset — the
                        // manager re-reports it on read if this write is lost.
                        await TrySafe(run.Id, () => workItems.RecordPullRequestAsync(
                            RunActor(run.Id, run.WorkItemId, node.Label), run.WorkItemId, pc.PrUrl, run.Id, merged: false, createdAt: run.StartedAt ?? run.CreatedAt));
                        break;
                    }
                    case NodeOutcome.WorktreeDestroyed _:
                    {
                        await TrySafe(run.Id, () => loopRunStore.ReloadAsync(run));
                        run.WorktreePath = null;
                        run.BranchName = null;
                        await loopRunStore.UpdateRunAsync(run);
                        break;
                    }
                    case NodeOutcome.SessionBound sb:
                    {
                        // Still best-effort — a transient write failure must not
                        // fail an AI node that already did its work — but no
                        // longer silent: a lost binding means the next visit
                        // starts a fresh session instead of resuming.
                        try { await loopRunStore.UpsertSessionBindingAsync(run.Id, node.NodeType.ToString(), sb.SessionPlaceholder, sb.SessionId); }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex,
                                "Run {RunId}: failed to persist session binding '{Placeholder}' for node {NodeId}; the next visit will start a fresh session",
                                run.Id, sb.SessionPlaceholder, node.Id);
                        }
                        break;
                    }
                }
            }
        }
        finally
        {
            if (enumerator is not null) await enumerator.DisposeAsync();
            // The launch is over, however it ended (a timeout kills the CLI before it can say its tasks are gone).
            await ClearBackgroundTasksAsync(run.Id, node.Id);
        }
        return ParkResult.Stop;
    }

    /// <summary>
    /// Refresh the engine's (possibly long-held) run instance with the row's
    /// current column values so persisting node results can't clobber
    /// concurrent control-plane writes (pause, cancel, retain-pin) made by
    /// other scopes while the node was executing. Returns false when the
    /// run's status changed underneath the engine — the caller must stop
    /// without routing or overwriting that state.
    /// </summary>
    private static async Task<bool> ReloadRunStillCurrentAsync(ILoopRunStore store, LoopRun run, LoopRunStatus entryStatus)
    {
        try { await store.ReloadAsync(run); }
        catch { return false; }
        return run.Status == entryStatus;
    }

    /// <summary>
    /// Park the run at the question its node asks. The run becomes WaitingHuman
    /// in the commit that records the question, under the run's lock, so an
    /// answer, which re-checks under that lock, never lands before the question
    /// or on a run that moved on. False when the run is no longer in the status
    /// this drive entered with: stopped or ended meanwhile.
    /// </summary>
    private async Task<bool> ParkAtQuestionAsync(LoopRun run, LoopRunStatus entryStatus, NodeOutcome.WaitingAction wa,
        Guid nodeId, Guid? runNodeId, ILoopRunStore store, IEventLogService? eventLog)
    {
        async Task<bool> ParkAsync()
        {
            await store.ReloadAsync(run);
            if (run.Status != entryStatus) return false;
            run.Status = LoopRunStatus.WaitingHuman;
            run.HumanFeedbackReason = wa.Reason;
            // The answer this visit was entered with is spent: a node that parks again
            // (the PR node, after being told to open its pull request) must not hand it
            // to the next answer's visit as if it were that one's.
            run.ExternalActionResult = null;
            run.ExternalActionResultType = ExternalActionResultType.Success;
            run.ExternalActionEdgeName = null;
            // Parking does not refill the AI traversal budget: only a person's answer does (ADR-0018),
            // so a chat or a grant answering stops unattended still reaches the limit.
            // Reset the PR heartbeat baseline so the poller treats a state already
            // true at park time (e.g. CI already red, or a still-red state on a
            // re-park after a fix loop) as a transition and fires on the first poll.
            if (wa.Reason == HumanFeedbackReasons.PrAwaitingMerge)
                run.PrPolledEdgeStates = null;
            await store.UpdateRunAsync(run);
            return true;
        }

        if (eventLog is null)
            return await ParkAsync();
        try
        {
            await eventLog.AppendAlongsideAsync(run.Id, EventType.HumanFeedbackRequested,
                string.IsNullOrEmpty(wa.Output) ? wa.Reason : wa.Output, nodeId, runNodeId, edgeName: null,
                async () =>
                {
                    if (!await ParkAsync()) throw new RunMovedOnException();
                });
            return true;
        }
        catch (Exception ex) when (ex is RunMovedOnException or RunClosedException)
        {
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Run {RunId}: the question it parks at could not be recorded; parking without it", run.Id);
            return await ParkAsync();
        }
    }

    private sealed class RunMovedOnException : Exception;

    /// <summary>
    /// Writes a Set Variable node's assignments in order, in one transaction,
    /// while its execution is running, so each write is recorded against it; once
    /// they are committed, logs a VariableSet event per write. Null when all were
    /// written; otherwise the failure the node fails with, and none was written.
    /// </summary>
    private async Task<NodeOutcome.Fail?> TryAssignVariablesAsync(ILoopRunStore store, IEventLogService? eventLog,
        Guid runId, Guid nodeId, Guid? runNodeId, NodeOutcome.VariablesAssigned assigned)
    {
        IReadOnlyList<VariableWriteEffect> effects;
        try { effects = await store.SetVariablesAsync(runId, assigned.Assignments); }
        catch (Exception ex)
        {
            var names = string.Join(", ", assigned.Assignments.Select(a => $"'{a.Name}'"));
            return new NodeOutcome.Fail(EdgeType.OnFailure, $"Could not set loop variables {names}; none was set: {ex.Message}");
        }
        if (eventLog is not null)
            for (var i = 0; i < effects.Count; i++)
            {
                var entry = $"{assigned.Assignments[i].Name} ({EffectLabel(effects[i])})";
                await TrySafe(runId, () => eventLog.AppendAsync(runId, EventType.VariableSet, entry, nodeId, runNodeId: runNodeId));
            }
        return null;
    }

    private static string EffectLabel(VariableWriteEffect effect) => effect switch
    {
        VariableWriteEffect.Created => "new",
        VariableWriteEffect.Changed => "changed",
        VariableWriteEffect.Appended => "added",
        _ => "unchanged",
    };

    /// <summary>Human-readable name for a node's live-output transition marker,
    /// falling back to the node type when the template left the label blank.</summary>
    private static string NodeDisplayName(LoopNode node)
        => string.IsNullOrWhiteSpace(node.Label) ? node.NodeType.ToString() : node.Label;

    /// <summary>Human-readable label for a traversed edge: custom edges surface by
    /// their name (e.g. "Respond", "true"/"false"); default and fallback edges
    /// surface by their role. Mirrors how Human-node actions are labelled.</summary>
    private static string EdgeDisplayName(LoopNodeEdge edge)
        => edge.EdgeType == EdgeType.Custom && !string.IsNullOrEmpty(edge.Name)
            ? edge.Name!
            : edge.EdgeType.ToString();

    private static async Task<Guid?> FindPreviousRunNodeIdAsync(ILoopRunStore store, Guid runId)
    {
        var nodes = await store.GetRunNodesAsync(runId);
        return nodes
            .Where(n => n.CompletedAt.HasValue)
            .OrderByDescending(n => n.CompletedAt)
            .FirstOrDefault()?.Id;
    }

    private static async Task CompleteRunNodeAsync(ILoopRunStore store, Guid? runNodeId, LoopRunNodeStatus status, string? output, string? error, ILD.Data.DTOs.TokenUsage? usage = null)
    {
        if (runNodeId is null) return;
        var rn = await store.GetRunNodeByIdAsync(runNodeId.Value);
        if (rn is null) return;
        rn.Status = status;
        rn.Output = output;
        rn.Error = error;
        rn.CompletedAt = DateTime.UtcNow;
        if (usage is not null)
        {
            // Stamp the provider even when no tokens were reported so the run
            // can still be attributed to a provider on the dashboard.
            rn.AiProvider = usage.AiProvider;
            // The turn count and model are facts of the visit even when it reported no tokens or cost.
            rn.Model = usage.Model;
            rn.Turns = usage.Turns;
            rn.CheckShimBypasses = usage.CheckShimBypasses;
            rn.CacheReadTokens = usage.CacheReadTokens;
            rn.CacheWriteTokens = usage.CacheWriteTokens;
            if (usage.HasData)
            {
                rn.InputTokens = usage.InputTokens;
                rn.OutputTokens = usage.OutputTokens;
                rn.CostUsd = usage.CostUsd;
            }
        }
        await store.UpdateRunNodeAsync(rn);
    }

    private static async Task<LoopNodeEdge?> ResolveNextEdgeAsync(ILoopRunStore runStore, Guid fromNodeId, EdgeType edge, string? name = null)
    {
        var edges = await runStore.GetEdgesForNodeIdsAsync(new[] { fromNodeId });
        return edges.FirstOrDefault(e => e.SourceNodeId == fromNodeId && e.EdgeType == edge && e.Name == name);
    }

    private async Task ClearBackgroundTasksAsync(Guid runId, Guid nodeId)
    {
        if (_progressBuffer.Snapshot(runId).BackgroundTasks is null) return;
        _progressBuffer.SetBackgroundTasks(runId, []);
        await TrySafe(runId, () => _notifier.BackgroundTasksChangedAsync(runId, nodeId, []));
    }
}
