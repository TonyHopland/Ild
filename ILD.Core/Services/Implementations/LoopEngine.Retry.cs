using ILD.Core.Services.Implementations.Executors;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <summary>Retrying and resuming a run from one of its node executions.</summary>
public sealed partial class LoopEngine
{
    public Task RetryFromNodeAsync(Guid runId, Guid runNodeId) => RetryCoreAsync(runId, runNodeId, resumeSession: false, note: null, onAccepted: null);

    public Task ResumeFromNodeAsync(Guid runId, Guid runNodeId) => RetryCoreAsync(runId, runNodeId, resumeSession: true, note: null, onAccepted: null);

    public async Task<string?> GetResumeUnavailableReasonAsync(Guid runId, Guid runNodeId)
    {
        using var scope = _sp.CreateScope();
        return await ResumeUnavailableReasonAsync(scope.ServiceProvider, runId, runNodeId);
    }

    /// <summary>
    /// Why <paramref name="runNodeId"/> cannot be resumed from its agent session, or null when it can:
    /// it is the failed or interrupted AI attempt the run is on, a session id was recorded for it,
    /// and the agent it ran on can continue a session.
    /// </summary>
    private static async Task<string?> ResumeUnavailableReasonAsync(IServiceProvider sp, Guid runId, Guid runNodeId)
    {
        var store = sp.GetRequiredService<ILoopRunStore>();
        var run = await store.GetByIdAsync(runId);
        var target = await store.GetRunNodeByIdAsync(runNodeId);
        if (run is null || target is null || target.LoopRunId != runId) return "attempt not found";
        var nodes = await sp.GetRequiredService<ILoopTemplateStore>().GetNodesForVersionAsync(run.LoopTemplateVersionId);
        var node = nodes.FirstOrDefault(n => n.Id == target.LoopNodeId);
        if (node?.NodeType != NodeType.AI) return "not an AI node";
        if (target.Status is not (LoopRunNodeStatus.Failed or LoopRunNodeStatus.Interrupted))
            return "only a failed or interrupted attempt can be resumed";
        if ((await store.GetRunNodesAsync(runId)).LastOrDefault()?.Id != runNodeId)
            return "not the attempt the run is parked on";
        if (string.IsNullOrWhiteSpace(target.AiSessionId)) return "no session recorded";

        var wi = await sp.GetRequiredService<IWorkItemManager>().GetWorkItemAsync(run.WorkItemId);
        if (wi is null) return "work item not found";
        var cfg = NodeConfig.Parse<NodeConfig.Ai>(node.Config);
        var (agent, agentError) = await AiNodeProviderResolver.ResolveAsync(
            sp.GetRequiredService<IProviderStore>(), cfg.AiProviderTag, wi.AiProviderOverride, wi.AiProviderOverrideId);
        if (agent is null) return agentError;
        var traits = sp.GetRequiredService<IAgentAdapterRegistry>().GetTraits(agent.AiProvider!.Type);
        return traits.SupportsSessionResume ? null : $"{traits.DisplayName} can't resume sessions";
    }

    /// <param name="onAccepted">Runs once the retry is certain to happen, before the node is launched again.</param>
    private async Task RetryCoreAsync(Guid runId, Guid runNodeId, bool resumeSession, string? note, Func<IServiceProvider, Task>? onAccepted)
    {
        using var advancing = Advancing(runId);
        using var scope = _sp.CreateScope();
        var loopRunStore = scope.ServiceProvider.GetRequiredService<ILoopRunStore>();
        var workItems = scope.ServiceProvider.GetRequiredService<IWorkItemManager>();
        var eventLog = scope.ServiceProvider.GetRequiredService<IEventLogService>();
        var run = await loopRunStore.GetByIdAsync(runId);
        if (run is null) return;
        var outOfMemory = run.HumanFeedbackReason == HumanFeedbackReasons.OutOfMemory;
        var oldStatus = run.Status;
        var ended = !IsAlive(run.Status) || await eventLog.HasRunEndedAsync(runId);
        if (ended && !EndedOnFailedNode(run))
            throw new InvalidOperationException(RetryOfEndedRunRefused);
        if (!ended && run.Status == LoopRunStatus.Running && !run.IsPaused)
            throw new InvalidOperationException("Cannot retry while run is actively executing");
        var target = await loopRunStore.GetRunNodeByIdAsync(runNodeId);
        if (target is null || target.LoopRunId != runId)
        {
            if (ended) throw new InvalidOperationException(RetryOfEndedRunRefused);
            return;
        }

        // Walk the chain to find the predecessor's output to use as PreviousNodeOutput.
        string? prevOutput = null;
        if (target.PreviousNodeId is Guid prevId)
        {
            var prev = await loopRunStore.GetRunNodeByIdAsync(prevId);
            prevOutput = prev?.Output;
        }

        (string SessionId, string Note)? resume = null;
        if (resumeSession)
        {
            if (await ResumeUnavailableReasonAsync(scope.ServiceProvider, runId, runNodeId) is { } why)
                throw new InvalidOperationException($"Cannot resume this attempt: {why}");
            resume = (target.AiSessionId!, WithNote(outOfMemory ? OutOfMemoryNote(target.Error, resumed: true) : ResumeNote(target.Error), note));
        }

        await KillStrayCommandsAsync(scope.ServiceProvider, runId);
        if (ended)
            await ReopenToRetryAsync(run, target, prevOutput, resume, loopRunStore, workItems, eventLog, scope.ServiceProvider.GetService<IWorkItemClaims>());
        else
        {
            var retryNote = resume is not null ? null : WithNote(outOfMemory && await IsAiNodeAsync(scope.ServiceProvider, run, target) ? OutOfMemoryNote(target.Error, resumed: false) : "", note);
            // Asked again: the run may have been stopped or set going while the retry was prepared.
            if (!await loopRunStore.TryChangeRunAsync(run,
                    r => r.Status == oldStatus && (r.Status != LoopRunStatus.Running || r.IsPaused),
                    r =>
                    {
                        PrepareRetry(r, target, prevOutput, resume);
                        if (string.IsNullOrWhiteSpace(retryNote)) return;
                        r.SteeringNote = retryNote;
                        r.CurrentAiSessionId = null;
                    }))
                throw new InvalidOperationException("The run changed while the retry was being prepared; try again");
        }
        await StaleHumanInputRequestsAsync(scope.ServiceProvider, run, runNodeId: null);
        if (onAccepted is not null)
            await onAccepted(scope.ServiceProvider);
        try
        {
            await workItems.TransitionAsync(RunActor(run.Id, run.WorkItemId), run.WorkItemId, RemoteWorkItemStatus.Running,
                reason: $"{(resumeSession ? "Resumed" : "Retried")} from {target.NodeLabel ?? "a step"}", currentLoopRunId: run.Id);
        }
        catch (Exception ex)
        {
            // The run is Running again: it is driven either way, and the item
            // catches up on the run's next transition.
            _logger.LogWarning(ex, "Run {RunId} retried, but work item {WorkItemId} could not be moved to Running",
                runId, run.WorkItemId);
        }
        await _notifier.RunStateChangedAsync(runId, oldStatus, LoopRunStatus.Running);
        _ = LaunchAfterAwaitAsync(runId);
    }

    /// <summary>Point <paramref name="run"/> back at <paramref name="target"/>'s node, with the input it had, and set it Running.</summary>
    private static void PrepareRetry(LoopRun run, LoopRunNode target, string? prevOutput, (string SessionId, string Note)? resume = null)
    {
        run.CurrentNodeId = target.LoopNodeId;
        run.PreviousNodeOutput = prevOutput;
        ClearExternalAction(run);
        // Clear any halt state: retrying a node is a different way of restarting a
        // run that may have been parked by a Halt. Without this the steer/resume
        // dialog stays stuck on (it gates on IsHalted + WaitingHuman) the next time
        // the run parks at a genuine human-feedback node. Mirrors ResumeFromHaltAsync.
        run.IsHalted = false;
        run.HaltReason = null;
        run.ThrottleResetAt = null;
        // A resume continues the failed attempt's agent session with a short note; the
        // AI node executor sends only that note, as it does after a halt.
        run.SteeringNote = resume?.Note;
        if (resume is not null) run.CurrentAiSessionId = resume.Value.SessionId;
        run.HumanFeedbackReason = null;
        ResetUnattendedCounters(run);
        run.Status = LoopRunStatus.Running;
        run.IsPaused = false;
    }

    private static string ResumeNote(string? error)
    {
        var reason = AiFailureClassifier.FirstLine(error, 300);
        if (reason.Length == 0) reason = "unknown";
        return $"You were interrupted (reason: {reason}). Continue the task from where you left off.";
    }

    private static string WithNote(string text, string? note)
        => string.IsNullOrWhiteSpace(note) ? text : text.Length == 0 ? note : $"{text}\n\n{note}";

    private static string OutOfMemoryNote(string? error, bool resumed)
    {
        var cause = AiFailureClassifier.FirstLine(error, 300);
        var heavy = "Do not run heavy commands side by side (for example whole test suites at once, or in the background): run them one at a time, and do less at once.";
        return resumed
            ? $"Your previous attempt ran out of memory ({cause}). {heavy} Continue the task from where you left off."
            : $"The previous attempt at this task ran out of memory ({cause}). {heavy}";
    }

    private static async Task<bool> IsAiNodeAsync(IServiceProvider sp, LoopRun run, LoopRunNode target)
        => (await sp.GetRequiredService<ILoopTemplateStore>().GetNodesForVersionAsync(run.LoopTemplateVersionId))
            .FirstOrDefault(n => n.Id == target.LoopNodeId)?.NodeType == NodeType.AI;

    private const string RetryOfEndedRunRefused = "Cannot retry a node of a run that has ended; start a new run instead";

    // The reopen path (ReopenToRetryAsync, EndedOnFailedNode) exists only to
    // revive runs that ended Failed on a failed node before such a failure
    // parked the run; once none of those are left, it can be removed.

    /// <summary>
    /// Reopen a run that ended on a failed node before such a failure parked the
    /// run instead — Failed with "Node Failed" — and set it up to retry
    /// <paramref name="target"/>. Only the work item's latest run, with no other
    /// live run, while the item still waits on a person; any other ended run is
    /// refused and stays ended. The reopen event and the whole retry are written
    /// together under the run's lock, so a concurrent end or second reopen cannot
    /// split them and a run is never left reopened but not retried. The run gave its
    /// claim on the item up when it ended, so it takes that back first.
    /// </summary>
    private static async Task ReopenToRetryAsync(LoopRun run, LoopRunNode target, string? prevOutput, (string SessionId, string Note)? resume,
        ILoopRunStore store, IWorkItemManager workItems, IEventLogService eventLog, IWorkItemClaims? claims)
    {
        if ((await store.GetLatestByWorkItemAsync(run.WorkItemId))?.Id != run.Id
            || await store.GetActiveByWorkItemAsync(run.WorkItemId) is not null
            || (await workItems.GetWorkItemAsync(run.WorkItemId))?.Status != RemoteWorkItemStatus.HumanFeedback)
            throw new InvalidOperationException(RetryOfEndedRunRefused);
        if (claims is not null)
            switch (await claims.TakeBackAsync(run, RemoteWorkItemStatus.Running))
            {
                case ClaimCheck.Refused refused:
                    throw new InvalidOperationException(refused.Reason);
                case ClaimCheck.NoAnswer:
                    throw new InvalidOperationException("The WorkItem Server did not answer. Nothing was changed.");
            }

        await eventLog.AppendAlongsideAsync(run.Id, EventType.RunReopened,
            $"Reopened to retry {target.NodeLabel ?? "a step"}", target.LoopNodeId, target.Id, edgeName: null,
            async () =>
            {
                await store.ReloadAsync(run);
                if (!EndedOnFailedNode(run))
                    throw new InvalidOperationException(RetryOfEndedRunRefused);
                PrepareRetry(run, target, prevOutput, resume);
                run.CompletedAt = null;
                await store.UpdateRunAsync(run);
            });
    }

    private static bool EndedOnFailedNode(LoopRun run)
        => run.Status == LoopRunStatus.Failed && run.HumanFeedbackReason == HumanFeedbackReasons.NodeFailed;
}
