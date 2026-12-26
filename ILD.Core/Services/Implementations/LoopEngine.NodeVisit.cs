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
    /// <summary>ANSI SGR sequence (bold cyan) that wraps the <c>[ILD: &lt;label&gt;]</c>
    /// node transition marker so the xterm live view renders node hand-offs in a
    /// distinct colour from ordinary output, making node changes easy to spot.</summary>
    private const string NodeMarkerColor = "\u001b[1;36m";

    /// <summary>ANSI SGR reset, closing <see cref="NodeMarkerColor"/> so only the
    /// marker itself is coloured and the following output stays default-styled.</summary>
    private const string AnsiReset = "\u001b[0m";

    /// <summary>One execution of a node, as its outcome handlers see it.</summary>
    private sealed class NodeVisit
    {
        public required LoopEngine Engine { get; init; }
        public required LoopRun Run { get; init; }
        public required LoopNode Node { get; init; }
        public required IServiceProvider Services { get; init; }
        public required ILoopRunStore Store { get; init; }
        public required IWorkItemManager WorkItems { get; init; }
        public required IEventLogService? EventLog { get; init; }
        public required LoopRunStatus EntryStatus { get; init; }
        public required CancellationToken Token { get; init; }
        public Guid? RunNodeId { get; set; }

        public async Task EndNodeAsync(LoopRunNodeStatus status, string? output, string? error, ILD.Data.DTOs.TokenUsage? usage = null)
        {
            await CompleteRunNodeAsync(Store, RunNodeId, status, output, error, usage);
            await Engine.CheckpointRunAsync(Services, Run.Id, Node.Id, RunNodeId);
        }
    }

    private async Task<ParkResult> ExecuteSingleNodeAsync(
        LoopRun run, LoopNode node, IServiceProvider sp, CancellationToken ct)
    {
        var loopRunStore = sp.GetRequiredService<ILoopRunStore>();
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
        Guid? waitingRunNodeId = null;
        if (run.ExternalActionResult is not null)
        {
            waitingRunNodeId = ParkedNode.WaitingVisit(await loopRunStore.GetRunNodesAsync(run.Id), node.Id)?.Id;
        }

        var visit = new NodeVisit
        {
            Engine = this,
            Run = run,
            Node = node,
            Services = sp,
            Store = loopRunStore,
            WorkItems = workItems,
            EventLog = eventLog,
            EntryStatus = entryStatus,
            Token = ct,
            RunNodeId = waitingRunNodeId,
        };
        var ctx = CreateExecutionContext(run, node, sp, ct);

        if (entryStatus == LoopRunStatus.Running)
        {
            try
            {
                await LostRunEnvironment.RestoreAsync(sp.GetService<IRunLifecycle>(), eventLog, _logger, run, node.Id, ct);
            }
            catch (RunEnvironmentUnpreparedException ex)
            {
                _logger.LogWarning(ex, "Run {RunId}: node {NodeId} is not run", run.Id, node.Id);
                await ParkUnrunNodeAsync(visit, ex.Message);
                return ParkResult.Stop;
            }
        }

        IAsyncEnumerator<NodeOutcome>? enumerator = null;
        var begun = false;
        var heldWhenItFailed = false;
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
                    begun = true;
                }
                // A node reads its work item before it does anything, and waits for an answer as every other step does. When the
                // server does answer now, the node is tried once more, as the failure may as well be another service's.
                catch (Exception ex) when (!begun && !heldWhenItFailed && WorkItemClaims.IsNoAnswer(ex, ct))
                {
                    _logger.LogWarning(ex, "Run {RunId}: node {NodeId} could not start; trying again", run.Id, node.Id);
                    var claim = new RunClaim(sp, run, ct);
                    heldWhenItFailed = await claim.IsHeldAsync();
                    if (!heldWhenItFailed)
                    {
                        await claim.WaitAsync();
                        // Also takes back what the run says it waits for: the node may now run for hours.
                        await claim.WaitUntilHeldAsync();
                    }
                    await enumerator.DisposeAsync();
                    enumerator = executor.ExecuteAsync(ctx).GetAsyncEnumerator(ct);
                    continue;
                }
                catch (OperationCanceledException)
                {
                    // Cancellation (e.g. the run was stopped while a process-based
                    // node was executing) is not a node failure. Mark the in-flight
                    // node as interrupted and let the cancellation propagate up to
                    // LaunchAsync, which swallows it cleanly.
                    if (visit.RunNodeId is not null)
                    {
                        await visit.EndNodeAsync(LoopRunNodeStatus.Interrupted, null, "Run cancelled");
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
                    if (await TryAssignVariablesAsync(loopRunStore, eventLog, run.Id, node.Id, visit.RunNodeId, assigned) is not { } writeFailure)
                        continue;
                    outcome = writeFailure;
                }

                var park = outcome switch
                {
                    NodeOutcome.NodeStarting ns => await OnStartingAsync(visit, ns),
                    NodeOutcome.Success ok => await OnSuccessAsync(visit, ok),
                    NodeOutcome.Fail f => await OnFailAsync(visit, f),
                    NodeOutcome.Interrupted intr => await OnInterruptedAsync(visit, intr),
                    NodeOutcome.WaitingAction wa => await OnWaitingActionAsync(visit, wa),
                    NodeOutcome.WaitingIld wi => await OnWaitingIldAsync(visit, wi),
                    NodeOutcome.Terminal t => await OnTerminalAsync(visit, t),
                    NodeOutcome.WorktreeReady wr => await OnWorktreeReadyAsync(visit, wr),
                    NodeOutcome.Retrying retry => await OnRetryingAsync(visit, retry),
                    NodeOutcome.ResumeFellBack fb => await OnResumeFellBackAsync(visit, fb),
                    NodeOutcome.PrCreated pc => await OnPrCreatedAsync(visit, pc),
                    NodeOutcome.WorktreeDestroyed => await OnWorktreeDestroyedAsync(visit),
                    NodeOutcome.SessionBound sb => await OnSessionBoundAsync(visit, sb),
                    _ => null,
                };
                if (park is not null)
                    return park.Value;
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

    // Failed and parked without following OnFailure: the node never ran, and a retry of it is what tries again. No checkpoint
    // is taken, as there is nothing new to keep and an unprepared environment must not replace the one that is kept.
    private async Task ParkUnrunNodeAsync(NodeVisit visit, string reason)
    {
        if (visit.RunNodeId is null && await OnStartingAsync(visit, new NodeOutcome.NodeStarting(null)) is not null) return;
        await CompleteRunNodeAsync(visit.Store, visit.RunNodeId, LoopRunNodeStatus.Failed, null, reason);
        await _notifier.NodeStateChangedAsync(visit.Run.Id, visit.Node.Id, LoopRunNodeStatus.Running, LoopRunNodeStatus.Failed);
        if (visit.EventLog is not null && visit.RunNodeId is Guid id)
            await TrySafe(visit.Run.Id, () => visit.EventLog.AppendAsync(visit.Run.Id, EventType.NodeFailed, reason, visit.Node.Id, runNodeId: id));
        await ParkOnFailedNodeAsync(visit.Run, reason, visit.Store, visit.Services, visit.Node, visit.RunNodeId);
    }

    private NodeExecutionContext CreateExecutionContext(LoopRun run, LoopNode node, IServiceProvider sp, CancellationToken ct)
    {
        // Capture the complete live stream into the per-run buffer (which both
        // backs the mid-run replay and assigns the sequence number) before
        // broadcasting each chunk, so the live and backlog views stay in sync.
        // The first chunk a node emits is preceded by an `[ILD: <label>]`
        // transition marker, wrapped in an ANSI colour (see NodeMarkerColor) so
        // the live view renders node hand-offs in a distinct colour and the
        // change between nodes is easy to spot.
        var headerEmitted = 0;
        return new NodeExecutionContext(run, node, sp, ct,
            async line =>
            {
                if (Interlocked.Exchange(ref headerEmitted, 1) == 0)
                {
                    var header = $"\n{NodeMarkerColor}[ILD: {NodeDisplayName(node)}]{AnsiReset}\n";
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
    }

    private async Task<ParkResult?> OnStartingAsync(NodeVisit visit, NodeOutcome.NodeStarting ns)
    {
        if (!await ReloadRunStillCurrentAsync(visit.Store, visit.Run, visit.EntryStatus))
            return ParkResult.Stop;
        var rn = new LoopRunNode
        {
            Id = Guid.NewGuid(),
            LoopRunId = visit.Run.Id,
            LoopNodeId = visit.Node.Id,
            NodeLabel = visit.Node.Label,
            Status = LoopRunNodeStatus.Running,
            StartedAt = DateTime.UtcNow,
            EffectiveInput = ns.EffectiveInput,
            PreviousNodeId = await FindPreviousRunNodeIdAsync(visit.Store, visit.Run.Id),
            IncomingEdgeId = visit.Run.IncomingEdgeId,
        };
        await visit.Store.CreateRunNodeAsync(rn);
        visit.RunNodeId = rn.Id;
        var started = await TryWriteVisitAsync(visit, run =>
        {
            run.CurrentNodeId = visit.Node.Id;
            run.IncomingEdgeId = null;
            run.NodeExecutionCount++;
            // The AI budget is spent here rather than at the gate that
            // reads it, so a node the provider capacity gate defers
            // (WaitingIld, yielded before this point) costs nothing:
            // it never ran, and the scheduler will re-drive it.
            if (visit.Node.NodeType == NodeType.AI) run.AiTraversalCount++;
        });
        if (!started)
        {
            await CompleteRunNodeAsync(visit.Store, rn.Id, LoopRunNodeStatus.Interrupted, null, "Run stopped");
            return ParkResult.Stop;
        }
        await _notifier.NodeStateChangedAsync(visit.Run.Id, visit.Node.Id, LoopRunNodeStatus.Pending, LoopRunNodeStatus.Running);
        // The work item's current step just changed; nudge the
        // taskboard (which listens on the work-item hub, not the
        // per-run hub) to refresh the card. Best-effort.
        await TrySafe(visit.Run.Id, () => _workItemNotifier.RunProgressedAsync(visit.Run.WorkItemId));
        if (visit.EventLog is not null)
            await TrySafe(visit.Run.Id, () => visit.EventLog.AppendAsync(visit.Run.Id, EventType.NodeStarted, ns.EffectiveInput ?? string.Empty, visit.Node.Id, runNodeId: rn.Id));
        return null;
    }

    private async Task<ParkResult?> OnSuccessAsync(NodeVisit visit, NodeOutcome.Success ok)
    {
        // The node's result is recorded whatever became of the run (the work
        // happened); the run itself is only written, and routed, while it is
        // still in the status this visit entered with.
        await visit.EndNodeAsync(LoopRunNodeStatus.Succeeded, ok.Output, null, ok.Usage);
        await _notifier.NodeStateChangedAsync(visit.Run.Id, visit.Node.Id, LoopRunNodeStatus.Running, LoopRunNodeStatus.Succeeded);
        if (visit.EventLog is not null && visit.RunNodeId is Guid id)
            await TrySafe(visit.Run.Id, () => visit.EventLog.AppendAsync(visit.Run.Id, EventType.NodeCompleted, ok.Output ?? string.Empty, visit.Node.Id, runNodeId: id));
        if (!await TryRecordResultAsync(visit, ok.Output))
            return ParkResult.Stop;
        var successEdge = await ResolveNextEdgeAsync(visit.Store, visit.Node.Id, ok.Edge, ok.EdgeName);
        if (successEdge is null)
        {
            // Only a Cleanup node ends a run. Any other node whose result
            // has no edge leading on from it is a dead end in the template
            // (a named output with nothing wired from it included): park on it.
            // A named output's own turn is already recorded, so that park is
            // not linked to this execution.
            var named = ok.Edge == EdgeType.Custom && !string.IsNullOrEmpty(ok.EdgeName);
            await ParkOnDeadEndAsync(visit.Run, visit.Store, visit.Services, visit.Node, named ? ok.EdgeName! : ok.Edge.ToString(),
                named ? null : visit.RunNodeId);
            return ParkResult.Stop;
        }
        if (!await TryFollowAsync(visit, successEdge))
            return ParkResult.Stop;
        // Surface the edge taken so the run timeline/log shows the
        // edge's name ("true"/"false", "Respond", a custom edge
        // name) instead of only the node's Succeeded/Failed status.
        // Best-effort; attributed to the node the edge left.
        if (visit.EventLog is not null && visit.RunNodeId is Guid successFromId)
            await TrySafe(visit.Run.Id, () => visit.EventLog.AppendAsync(visit.Run.Id, EventType.EdgeTraversed, EdgeDisplayName(successEdge), visit.Node.Id, runNodeId: successFromId));
        return ParkResult.Continue;
    }

    private async Task<ParkResult?> OnFailAsync(NodeVisit visit, NodeOutcome.Fail f)
    {
        if (visit.Token.IsCancellationRequested)
        {
            // The run was stopped while this node was running; the AI
            // adapter killed the agent and surfaced this as a Fail
            // (e.g. "claude-code timed out"). Record an interruption
            // rather than a failure, and stop without traversing the
            // OnFailure edge into another node.
            await visit.EndNodeAsync(LoopRunNodeStatus.Interrupted, f.Output, "Run cancelled", f.Usage);
            if (visit.RunNodeId is not null)
                await _notifier.NodeStateChangedAsync(visit.Run.Id, visit.Node.Id, LoopRunNodeStatus.Running, LoopRunNodeStatus.Interrupted);
            return ParkResult.Stop;
        }
        await visit.EndNodeAsync(LoopRunNodeStatus.Failed, f.Output, f.Reason, f.Usage);
        await _notifier.NodeStateChangedAsync(visit.Run.Id, visit.Node.Id, LoopRunNodeStatus.Running, LoopRunNodeStatus.Failed);
        if (visit.EventLog is not null && visit.RunNodeId is Guid endedId && f.Termination is { } ended)
            await TrySafe(visit.Run.Id, () => visit.EventLog.AppendAsync(visit.Run.Id, EventType.RunContainerEnded, ended.Describe(), visit.Node.Id, runNodeId: endedId));
        if (visit.EventLog is not null && visit.RunNodeId is Guid id)
            await TrySafe(visit.Run.Id, () => visit.EventLog.AppendAsync(visit.Run.Id, EventType.NodeFailed, f.Reason, visit.Node.Id, runNodeId: id));
        if (!await TryRecordResultAsync(visit, f.Output ?? f.Reason))
            return ParkResult.Stop;
        var failEdge = await ResolveNextEdgeAsync(visit.Store, visit.Node.Id, f.Edge);
        if (failEdge is null)
        {
            await ParkOnFailedNodeAsync(visit.Run, f.Reason, visit.Store, visit.Services, visit.Node, visit.RunNodeId, f.Termination?.HumanFeedbackReason ?? HumanFeedbackReasons.NodeFailed);
            return ParkResult.Stop;
        }
        if (!await TryFollowAsync(visit, failEdge))
            return ParkResult.Stop;
        // Surface the edge taken on the failure route too (see the
        // Success branch). Best-effort.
        if (visit.EventLog is not null && visit.RunNodeId is Guid failFromId)
            await TrySafe(visit.Run.Id, () => visit.EventLog.AppendAsync(visit.Run.Id, EventType.EdgeTraversed, EdgeDisplayName(failEdge), visit.Node.Id, runNodeId: failFromId));
        return ParkResult.Continue;
    }

    private async Task<ParkResult?> OnInterruptedAsync(NodeVisit visit, NodeOutcome.Interrupted intr)
    {
        // The AI provider stopped the node; the agent process has
        // already exited. Park it exactly where a halt parks
        // (ADR-0017) so the existing Resume path can pick it up
        // against the same session — but stamped Throttled, which
        // startup leaves alone the way it leaves a human's halt
        // alone. Deliberately NOT HaltRunAsync: that cancels the
        // run's CTS to kill a live agent, and there is none here.
        await visit.EndNodeAsync(LoopRunNodeStatus.Interrupted, intr.Output, intr.Reason, intr.Usage);
        await _notifier.NodeStateChangedAsync(visit.Run.Id, visit.Node.Id, LoopRunNodeStatus.Running, LoopRunNodeStatus.Interrupted);
        if (visit.EventLog is not null && visit.RunNodeId is Guid interruptedId)
            await TrySafe(visit.Run.Id, () => visit.EventLog.AppendAsync(visit.Run.Id, EventType.NodeInterrupted, intr.Reason, visit.Node.Id, runNodeId: interruptedId));
        // HumanFeedback, not WaitingForIld: the scheduler
        // auto-resumes what it finds waiting on ILD, and this park
        // is waiting on a person deciding the limit has reset.
        // CurrentAiSessionId is deliberately left alone — the
        // provider cut off a node that HAD started, so Resume
        // should continue that same session.
        var parked = await ParkForHumanAsync(visit.Run, visit.Node.Id, visit.Node.Label, HaltReason.Throttled,
            HumanFeedbackReasons.AiProviderThrottled, intr.Reason, visit.Store, visit.WorkItems, visit.EventLog, visit.RunNodeId,
            // Assigned unconditionally, including back to null: a
            // reset time left over from an earlier interruption would
            // hold this one's retry to a deadline that has nothing to
            // do with it.
            alsoSet: run => run.ThrottleResetAt = intr.ResetAt, expected: visit.EntryStatus);
        if (parked)
            _logger.LogInformation(
                "Run {RunId}: AI provider interrupted node {NodeLabel}; parked for a human Resume ({Reason}, resets {ResetAt})",
                visit.Run.Id, visit.Node.Label, intr.Reason, intr.ResetAt?.ToString("o") ?? "unstated");
        return ParkResult.Stop;
    }

    private async Task<ParkResult?> OnWaitingActionAsync(NodeVisit visit, NodeOutcome.WaitingAction wa)
    {
        await visit.EndNodeAsync(LoopRunNodeStatus.WaitingHuman, wa.Output, null);
        // Read after the checkpoint above, so a run stopped during it does not have its item moved.
        if (!await ReloadRunStillCurrentAsync(visit.Store, visit.Run, visit.EntryStatus))
            return ParkResult.Stop;
        // Custom edges surface by their name (the Human node's button
        // labels); default/fallback edges surface by their role name.
        var connected = await ParkedNode.AnswersAtAsync(visit.Store, visit.Run, visit.Node.Id, wa.Reason);
        // A fixed list of actions (the ask to open the pull request) only offers what is connected.
        var fixedActions = wa.Actions?.Split(',');
        var offered = fixedActions is { Length: > 0 } ? connected.Where(a => fixedActions.Contains(a.Output)).ToList() : connected;
        var listedOutputs = offered.Select(a => a.ToString()).ToList();
        // The item waits on a person before the run will take an
        // answer, so an answer's move back to Running always lands
        // after this one.
        await MoveToNeedsYouAsync(visit.WorkItems, visit.Run, visit.Node.Label, wa.Reason, wa.Reason, ParkedNode.Actions(offered), visit.Token);
        var oldStatus = visit.Run.Status;
        if (!await ParkAtQuestionAsync(visit.Run, visit.EntryStatus, wa, visit.Node.Id, visit.RunNodeId, visit.Store, visit.EventLog))
            return ParkResult.Stop;
        await _notifier.NodeStateChangedAsync(visit.Run.Id, visit.Node.Id, LoopRunNodeStatus.Running, LoopRunNodeStatus.WaitingHuman);
        await _notifier.RunStateChangedAsync(visit.Run.Id, oldStatus, LoopRunStatus.WaitingHuman);
        QueueChange(new WorkItemChange(visit.Run.WorkItemId, visit.Run.Id, WorkItemChangeKind.Parked, wa.Reason,
            visit.Node.Label, visit.Node.NodeType.ToString(), wa.Output, listedOutputs));
        return ParkResult.Stop;
    }

    private async Task<ParkResult?> OnWaitingIldAsync(NodeVisit visit, NodeOutcome.WaitingIld wi)
    {
        // Engine has not created a LoopRunNode yet (capacity gate fires before NodeStarting).
        var transitioned = false;
        try
        {
            transitioned = await visit.WorkItems.TransitionAsync(RunActor(visit.Run.Id, visit.Run.WorkItemId, visit.Node.Label), visit.Run.WorkItemId, RemoteWorkItemStatus.WaitingForIld,
                reason: wi.Reason, humanFeedbackReason: HumanFeedbackReasons.AiProviderThrottled);
        }
        catch (Exception ex) when (WorkItemClaims.IsNoAnswer(ex, visit.Token))
        {
            _logger.LogWarning(ex, "The WorkItem server did not answer the move of {WorkItemId}", visit.Run.WorkItemId);
        }
        if (transitioned && visit.EventLog is not null)
            await TrySafe(visit.Run.Id, () => visit.EventLog.AppendAsync(visit.Run.Id, EventType.RunParked, wi.Reason, visit.Node.Id));
        else if (!transitioned)
            // The scheduler only auto-resumes items the server reports as
            // WaitingForIld; with the transition lost this run stays parked
            // until the stuck-run watchdog finds that nobody drives it.
            _logger.LogWarning(
                "Failed to mark work item {WorkItemId} WaitingForIld for run {RunId}; run stays parked until the watchdog resumes it",
                visit.Run.WorkItemId, visit.Run.Id);
        return ParkResult.Stop;
    }

    private async Task<ParkResult?> OnTerminalAsync(NodeVisit visit, NodeOutcome.Terminal t)
    {
        await CompleteRunNodeAsync(visit.Store, visit.RunNodeId, LoopRunNodeStatus.Succeeded, t.Output, null);
        await _notifier.NodeStateChangedAsync(visit.Run.Id, visit.Node.Id, LoopRunNodeStatus.Running, LoopRunNodeStatus.Succeeded);
        await CompleteRunAsync(visit);
        return ParkResult.Stop;
    }

    private async Task<ParkResult?> OnWorktreeReadyAsync(NodeVisit visit, NodeOutcome.WorktreeReady wr)
    {
        // Record the worktree/branch even if the run was cancelled
        // mid-node — without these fields on the row the retention
        // sweeper can never reclaim what was just created.
        await visit.Store.TryChangeRunAsync(visit.Run, _ => true, run =>
        {
            run.WorktreePath = wr.WorktreePath;
            run.BranchName = wr.BranchName;
        });
        return null;
    }

    private async Task<ParkResult?> OnRetryingAsync(NodeVisit visit, NodeOutcome.Retrying retry)
    {
        if (visit.EventLog is not null)
            await TrySafe(visit.Run.Id, () => visit.EventLog.AppendAsync(visit.Run.Id, EventType.NodeRetrying,
                $"{NodeDisplayName(visit.Node)} failed, retry {retry.Attempt}/{retry.MaxAttempts} in {retry.Delay.TotalSeconds:0}s: {retry.Error}",
                visit.Node.Id, runNodeId: visit.RunNodeId));
        return null;
    }

    private async Task<ParkResult?> OnResumeFellBackAsync(NodeVisit visit, NodeOutcome.ResumeFellBack fb)
    {
        if (visit.EventLog is not null)
            await TrySafe(visit.Run.Id, () => visit.EventLog.AppendAsync(visit.Run.Id, EventType.ResumeFellBackToRetry,
                $"{NodeDisplayName(visit.Node)}: could not resume the agent session, ran it from the beginning instead ({fb.Reason})",
                visit.Node.Id, runNodeId: visit.RunNodeId));
        return null;
    }

    private async Task<ParkResult?> OnPrCreatedAsync(NodeVisit visit, NodeOutcome.PrCreated pc)
    {
        await visit.Store.TryChangeRunAsync(visit.Run, _ => true, run =>
        {
            run.PrUrl = pc.PrUrl;
            // A stored answer was the yes to open it: replayed by recovery it would read as one about the pull request.
            ClearExternalAction(run);
        });
        // The run row is throwaway; the PR is not. Tell the
        // work item straight away so the link survives the run
        // being reclaimed and this instance being reset — the
        // manager re-reports it on read if this write is lost.
        await TrySafe(visit.Run.Id, () => visit.WorkItems.RecordPullRequestAsync(
            RunActor(visit.Run.Id, visit.Run.WorkItemId, visit.Node.Label), visit.Run.WorkItemId, pc.PrUrl, visit.Run.Id, merged: false, createdAt: visit.Run.StartedAt ?? visit.Run.CreatedAt));
        return null;
    }

    private async Task<ParkResult?> OnWorktreeDestroyedAsync(NodeVisit visit)
    {
        await visit.Store.TryChangeRunAsync(visit.Run, _ => true, run =>
        {
            run.WorktreePath = null;
            run.BranchName = null;
        });
        return null;
    }

    private async Task<ParkResult?> OnSessionBoundAsync(NodeVisit visit, NodeOutcome.SessionBound sb)
    {
        // Still best-effort — a transient write failure must not
        // fail an AI node that already did its work — but no
        // longer silent: a lost binding means the next visit
        // starts a fresh session instead of resuming.
        try { await visit.Store.UpsertSessionBindingAsync(visit.Run.Id, visit.Node.NodeType.ToString(), sb.SessionPlaceholder, sb.SessionId); }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Run {RunId}: failed to persist session binding '{Placeholder}' for node {NodeId}; the next visit will start a fresh session",
                visit.Run.Id, sb.SessionPlaceholder, visit.Node.Id);
        }
        return null;
    }

    private static Task<bool> TryWriteVisitAsync(NodeVisit visit, Action<LoopRun> change)
        => visit.Store.TryChangeRunAsync(visit.Run, run => run.Status == visit.EntryStatus, change);

    private static Task<bool> TryRecordResultAsync(NodeVisit visit, string? output)
        => TryWriteVisitAsync(visit, run =>
        {
            run.PreviousNodeOutput = output;
            ClearExternalAction(run);
        });

    private static Task<bool> TryFollowAsync(NodeVisit visit, LoopNodeEdge edge)
        => TryWriteVisitAsync(visit, run =>
        {
            run.CurrentNodeId = edge.TargetNodeId;
            run.IncomingEdgeId = edge.Id;
        });

    private static void ClearExternalAction(LoopRun run)
    {
        run.ExternalActionResult = null;
        run.ExternalActionResultType = ExternalActionResultType.Success;
        run.ExternalActionEdgeName = null;
    }

    /// <summary>
    /// Refresh the engine's (possibly long-held) run instance and say whether
    /// the run is still in the status this visit entered with. False means
    /// stop: it was stopped or ended meanwhile.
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
        bool Unchanged(LoopRun r) => r.Status == entryStatus;
        void Park(LoopRun r)
        {
            r.Status = LoopRunStatus.WaitingHuman;
            r.HumanFeedbackReason = wa.Reason;
            // The answer this visit was entered with is spent: a node that parks again
            // (the PR node, after being told to open its pull request) must not hand it
            // to the next answer's visit as if it were that one's.
            ClearExternalAction(r);
            // Parking does not refill the AI traversal budget: only a person's answer does (ADR-0018),
            // so a chat or a grant answering stops unattended still reaches the limit.
            // Reset the PR heartbeat baseline so the poller treats a state already
            // true at park time (e.g. CI already red, or a still-red state on a
            // re-park after a fix loop) as a transition and fires on the first poll.
            if (wa.Reason == HumanFeedbackReasons.PrAwaitingMerge)
                r.PrPolledEdgeStates = null;
        }
        Task<bool> ParkAsync() => store.TryChangeRunAsync(run, Unchanged, Park);

        if (eventLog is null)
            return await ParkAsync();
        try
        {
            await eventLog.AppendAlongsideAsync(run.Id, EventType.HumanFeedbackRequested,
                string.IsNullOrEmpty(wa.Output) ? wa.Reason : wa.Output, nodeId, runNodeId, edgeName: null,
                // Appending holds the run's lock already, so the park is written here.
                async () =>
                {
                    await store.ReloadAsync(run);
                    if (!Unchanged(run)) throw new RunMovedOnException();
                    Park(run);
                    await store.UpdateRunAsync(run);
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
