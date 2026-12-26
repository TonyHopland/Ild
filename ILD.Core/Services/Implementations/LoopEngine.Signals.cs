using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <summary>Delivering a result or a person's answer to a run parked on a node.</summary>
public sealed partial class LoopEngine
{
    public Task SignalNodeResultAsync(Guid runId, Guid runNodeId, NodeSignal signal)
        => SignalNodeResultAsync(runId, runNodeId, signal, byPerson: false);

    public Task SignalNodeResultAsync(Guid runId, Guid runNodeId, NodeSignal signal, bool byPerson)
        => SignalNodeResultAsync(runId, runNodeId, (_, _) => Task.FromResult<(NodeSignal, bool)?>((signal, byPerson)));

    public async Task SignalNodeResultAsync(Guid runId, Guid runNodeId, SignalSource source)
    {
        using var advancing = Advancing(runId);
        using var scope = _sp.CreateScope();
        var loopRunStore = scope.ServiceProvider.GetRequiredService<ILoopRunStore>();
        var workItems = scope.ServiceProvider.GetRequiredService<IWorkItemManager>();
        var run = await loopRunStore.GetByIdAsync(runId);
        if (run is null) return;
        // Nothing is taken from the caller when it may not: its next pass finds the same result again.
        if (run.Status == LoopRunStatus.WaitingHuman && !await MayActAsync(scope.ServiceProvider, run)) return;

        // Under the run's lock, on the rows as they are now, as an answer is: a
        // signal that read the run before an answer committed must not then
        // overwrite it.
        var applied = false;
        await loopRunStore.UnderRunLockAsync(runId, async () =>
        {
            await loopRunStore.ReloadAsync(run);
            if (run.Status != LoopRunStatus.WaitingHuman)
            {
                _logger.LogWarning("SignalNodeResult rejected: run {RunId} not WaitingHuman (status={Status})", runId, run.Status);
                return;
            }
            if (await loopRunStore.GetWaitingHumanLoopNodeIdAsync(runId, runNodeId) is null)
            {
                _logger.LogWarning("SignalNodeResult rejected: runNode {RunNodeId} not a WaitingHuman node for run {RunId}", runNodeId, runId);
                return;
            }
            if (await source(run, loopRunStore) is not { } made)
                return;
            ApplySignal(run, made.Signal, made.ByPerson);
            await loopRunStore.UpdateRunAsync(run);
            applied = true;
        });
        if (!applied) return;

        var old = LoopRunStatus.WaitingHuman;
        // Move the work item back out of HumanFeedback. The run is resuming to
        // Running here, but unlike the other resume paths this handler had been
        // omitting the transition — stranding the card in HumanFeedback while the
        // run actively executed. Every resume that flips the run to Running pairs
        // it with this transition (run start, ResumeFromHaltAsync, RetryFromNodeAsync).
        try
        {
            await workItems.TransitionAsync(RunActor(run.Id, run.WorkItemId), run.WorkItemId, RemoteWorkItemStatus.Running,
                reason: "Run resumed", currentLoopRunId: run.Id);
        }
        catch (Exception ex)
        {
            // The signal is applied and the run is Running: it is driven either way.
            _logger.LogWarning(ex, "Run {RunId} resumed, but work item {WorkItemId} could not be moved to Running",
                runId, run.WorkItemId);
        }
        await _notifier.RunStateChangedAsync(runId, old, LoopRunStatus.Running);
        _ = LaunchAfterAwaitAsync(runId);
    }

    public async Task DeliverHumanFeedbackAsync(Guid runId, Guid runNodeId, NodeSignal signal, string feedback, string? edgeName, WorkItemActor? answeredBy)
    {
        using var advancing = Advancing(runId);
        using var scope = _sp.CreateScope();
        var sp = scope.ServiceProvider;
        var loopRunStore = sp.GetRequiredService<ILoopRunStore>();
        var run = await loopRunStore.GetByIdAsync(runId)
            ?? throw new HumanFeedbackRefusedException("The run this answer is for no longer exists.");
        var loopNodeId = EnsureStillWaiting(run, await loopRunStore.GetWaitingHumanLoopNodeIdAsync(runId, runNodeId));
        await RequireClaimAsync(sp, run);

        await sp.GetRequiredService<IEventLogService>().AppendAlongsideAsync(
            runId, EventType.HumanFeedbackReceived, feedback, loopNodeId, runNodeId, edgeName,
            async () =>
            {
                // Under the run's lock, on the rows as they are now: a second
                // answer that read them before the first committed finds the run
                // Running, or already parked again at a later question, here.
                await loopRunStore.ReloadAsync(run);
                EnsureStillWaiting(run, await loopRunStore.GetWaitingHumanLoopNodeIdAsync(runId, runNodeId));
                // An answer from a chat or a grant does not refill the AI traversal budget; only a person's does (ADR-0018).
                ApplySignal(run, signal, byPerson: answeredBy is null || answeredBy.Kind == RemoteWorkItemActorKind.Human);
                await loopRunStore.UpdateRunAsync(run);
            },
            answeredBy?.Kind.ToString() ?? nameof(RemoteWorkItemActorKind.Human));

        await _notifier.RunStateChangedAsync(runId, LoopRunStatus.WaitingHuman, LoopRunStatus.Running);
        await StaleHumanInputRequestsAsync(sp, run, runNodeId);
        try
        {
            await sp.GetRequiredService<IWorkItemManager>().TransitionAsync(
                answeredBy ?? RunActor(run.Id, run.WorkItemId), run.WorkItemId, RemoteWorkItemStatus.Running,
                reason: answeredBy?.Kind == RemoteWorkItemActorKind.Chat ? "A chat answered the run" : "A person answered the run", currentLoopRunId: run.Id);
        }
        catch (Exception ex)
        {
            // The answer is delivered and the run is Running: it is driven either
            // way, and the item catches up on the run's next transition.
            _logger.LogWarning(ex, "Run {RunId} resumed on a human answer, but work item {WorkItemId} could not be moved to Running",
                runId, run.WorkItemId);
        }
        _ = LaunchAfterAwaitAsync(runId);
    }

    /// <summary>
    /// The pending answers to a question the run has left, and the pending ask to open its pull request, can no longer be
    /// delivered: those of the answered visit <paramref name="runNodeId"/>, or of
    /// every question of the run when it is null (cancelled, retried). Best
    /// effort: the move is committed, and an approval that finds one still
    /// pending is refused and marks it stale itself.
    /// </summary>
    private async Task StaleHumanInputRequestsAsync(IServiceProvider sp, LoopRun run, Guid? runNodeId)
    {
        try
        {
            if (sp.GetService<IRequestEvents>() is not { } events) return;
            await events.StaleAsync(
                RequestKinds.AnswerRun, run.WorkItemId,
                r => runNodeId is { } visit
                    ? RequestPayloads.AnswerRun.Read(r.Payload).RunNodeId == visit
                    : RequestPayloads.AnswerRun.Read(r.Payload).RunId == run.Id,
                "The question this answered is no longer open.");
            await events.StaleAsync(
                RequestKinds.OpenPr, run.WorkItemId,
                r => r.RequesterId == run.Id && (runNodeId is not { } visit || r.RunNodeId == visit || r.RunNodeId is null),
                "The run left the question this asked.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Run {RunId} left a question unanswered, but the pending answers to it could not be marked stale", run.Id);
        }
    }

    /// <summary>
    /// Refuse an answer unless its run waits on a person at exactly that node: a
    /// resumed run applies whatever answer it holds to the node it is parked at,
    /// so an answer to one question must never reach another.
    /// </summary>
    private static Guid EnsureStillWaiting(LoopRun run, Guid? waitingLoopNodeId)
    {
        if (run.Status != LoopRunStatus.WaitingHuman || run.IsHalted)
            throw new HumanFeedbackRefusedException("This run is no longer waiting for an answer.");
        if (waitingLoopNodeId is not { } loopNodeId || loopNodeId != run.CurrentNodeId)
            throw new HumanFeedbackRefusedException("The question this answer is for is no longer open.");
        return loopNodeId;
    }

    /// <summary>
    /// Record a parked node's outcome on its run and move the run back to Running. The AI traversal budget is
    /// refilled only when <paramref name="byPerson"/>: an answer a chat or a grant gave, or a pull request event
    /// no person caused, leaves the count where it was (ADR-0018).
    /// </summary>
    private static void ApplySignal(LoopRun run, NodeSignal signal, bool byPerson)
    {
        run.ExternalActionResult = signal.Output ?? signal.Error ?? string.Empty;
        run.ExternalActionResultType = signal.Type;
        run.ExternalActionEdgeName = signal.EdgeName;
        // Clear the parked reason now that the human has responded; otherwise the
        // stale reason keeps the "Human Input Needed" badge visible in the running
        // view (the badge keys off HumanFeedbackReason, not status) until some
        // later transition happens to null it. Mirrors ResumeFromHaltAsync. The
        // field is a transient "currently parked" pointer for display only — its
        // sole reader is WorkItemReader.BuildView; nothing routes on it, the
        // interaction history lives in the EventLog, and the next park writes a
        // fresh reason — so nulling it here loses nothing.
        run.HumanFeedbackReason = null;
        if (byPerson) ResetUnattendedCounters(run);
        run.Status = LoopRunStatus.Running;
    }
}
