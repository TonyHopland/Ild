using ILD.Data.Stores.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.Remote;
using ILD.Data.DTOs;
using Microsoft.Extensions.Logging;
using ILD.Data.Enums;
using ILD.Data.Entities;
namespace ILD.Core.Services.Interfaces;

/// <summary>
/// Result of an external event for a node parked in <c>WaitingHuman</c>.
/// </summary>
public sealed record NodeSignal(ExternalActionResultType Type, string? Output = null, string? Error = null, string? EdgeName = null)
{
    public static NodeSignal Success(string? output = null) => new(ExternalActionResultType.Success, output);
    /// <summary>The error a person's Reject carries, which is what a node reads when they gave no reason.</summary>
    public const string RejectedByUser = "Rejected by user";

    public static NodeSignal Reject(string error, string? output = null) => new(ExternalActionResultType.Reject, output, error);

    /// <summary>Route to one of a node's named outputs (e.g. a Human node button).</summary>
    public static NodeSignal Custom(string edgeName, string? output = null) => new(ExternalActionResultType.Success, output, EdgeName: edgeName);

    /// <summary>Back-compat alias: the historical "respond" outlet is the output named "Respond".</summary>
    public static NodeSignal Respond(string? output = null) => Custom("Respond", output);
}

/// <summary>
/// Makes the signal for a parked run, called under the run's lock once the run is known to take it. What it writes through
/// <paramref name="runs"/> or changes on <paramref name="run"/>, the row as it is now, commits with the signal or not at
/// all. Null sends nothing and drops the changes to <paramref name="run"/>, but what was written through
/// <paramref name="runs"/> still commits, so a source returning null must have handed nothing over.
/// </summary>
public delegate Task<(NodeSignal Signal, bool ByPerson)?> SignalSource(LoopRun run, ILoopRunStore runs);

public interface ILoopEngine
{
    /// <param name="claimNumber">The number of the claim the item was moved to Running with; the run keeps it.</param>
    Task StartRunAsync(string workItemId, long? claimNumber = null, CancellationToken cancellationToken = default);
    Task PauseRunAsync(Guid runId);
    Task ResumeRunAsync(Guid runId);

    /// <summary>
    /// End a run and nothing else: stop the in-flight node, write the row
    /// terminal with <paramref name="reason"/>, and tell the UI. How a run gets
    /// ended by the cancel button, by a human sending the work item to Done, by
    /// a poll pass reacting to a Done the server already holds, by startup
    /// reconcile, and by a merged PR finishing a run parked on a failure.
    ///
    /// Not a choke point, and nothing has to funnel through here. Other writers
    /// end runs their own way, on purpose: the engine's own lifecycle finishes
    /// its runs Completed at a Cleanup node (a node failure with nowhere to go,
    /// or a crash, parks the run instead of ending it); <c>StuckRunWatchdog</c>
    /// marks a driverless "Completed yet Running" row Failed, deliberately
    /// keeping the completion timestamp it was finalized with; and
    /// <c>WorkItemManager</c> writes Completed on the Cleanup→Backlog path and
    /// Cancelled as its fallback for a stop that failed. Routing any of those through here
    /// would overwrite the outcome each one means to record.
    ///
    /// That is the point of the Active Work Item Set being derived: a run stops
    /// holding its work item's concurrency slot as soon as its row leaves
    /// <c>LoopRunStore.IsAlive</c>, whichever writer got there first, so no
    /// terminal path has to remember to release anything.
    ///
    /// What the work item should say afterwards is deliberately the caller's
    /// business: a human finishing it wants Done, the cancel button wants
    /// HumanFeedback, and a poll pass reacting to the server wants to leave
    /// alone the status the server already has. Callers that need a disposition
    /// apply it themselves rather than inheriting one they have to overwrite.
    ///
    /// Returns that run's work item id — the item whose concurrency slot has
    /// just come back, and the one a caller is about to give a status of its
    /// own — or <c>null</c> if there is no such run. Handing it back is what
    /// lets a caller apply its disposition without loading the run itself: an
    /// entity it tracked before this wrote the row would be stale, and writing
    /// through it puts the run back the way it was.
    ///
    /// Idempotent: a run that has already ended stays exactly as it ended.
    ///
    /// <paramref name="actorChatSessionId"/> names the chat that asked for the stop, which is not woken by it (ADR-0043).
    /// </summary>
    Task<string?> StopRunAsync(Guid runId, string reason, Guid? actorChatSessionId = null);

    /// <summary>
    /// Ends a run whose work item is not this ILD's any more: another ILD holds it, a person moved it on, or it is gone.
    /// As <see cref="StopRunAsync"/>, except that the run's work is kept (<c>LoopRun.WorkKept</c>), and that a run at its
    /// Cleanup node whose item is Done, by <paramref name="itemStatus"/>, has completed.
    /// True only when this call cancelled the run, not when it completed it or left it as it had ended or is ending.
    /// </summary>
    Task<bool> EndLostRunAsync(Guid runId, string reason, RemoteWorkItemStatus? itemStatus);

    /// <summary>
    /// <see cref="StopRunAsync"/>, then park the work item in HumanFeedback for
    /// a human to pick up — what the UI's cancel button means.
    /// </summary>
    Task CancelRunAsync(Guid runId);

    /// <summary>
    /// Halt the in-flight AI node of an actively-running run: kill the agent
    /// process now (cancel the run's CTS) and park the run at
    /// <c>WaitingHuman</c> with <c>IsHalted</c> set, keeping <c>CurrentNodeId</c>
    /// so it can be resumed against the same session. No-op unless the run is
    /// <c>Running</c> on an AI node (guards the halt-races-completion case).
    /// </summary>
    Task HaltRunAsync(Guid runId);

    /// <summary>
    /// A run's pod or container is gone while the run is <c>Running</c>: fail the node it was on and park the run as Node Failed, with
    /// <paramref name="ended"/> as the reason, and cut off whatever the loop is waiting on. No-op for a run that is not Running.
    /// </summary>
    Task ParkRunOnLostPodAsync(Guid runId, RunTermination ended);

    /// <summary>
    /// Resume a halted run, optionally steering it with <paramref name="note"/>
    /// as the next message to the same agent session. Re-runs the parked AI
    /// node. Requires the run to be <c>WaitingHuman</c> and <c>IsHalted</c> —
    /// distinct from <see cref="ResumeRunAsync"/>, which refuses WaitingHuman runs.
    ///
    /// <paramref name="trigger"/> says who asked for this resume. Only a person
    /// (<see cref="ResumeTrigger.Person"/>, the default) refills the AI traversal
    /// budget (ADR-0018); a resume ILD gave itself is counted on the run so its
    /// retries stay bounded, and a recovery after a restart leaves the count alone.
    /// </summary>
    Task ResumeFromHaltAsync(Guid runId, string? note, ResumeTrigger trigger = ResumeTrigger.Person);

    /// <summary>
    /// Once at startup: a run an earlier version parked to wait for the processes its agent left running is parked as an ordinary halt for a
    /// person, with a reason saying ILD no longer waits and that the node can be resumed. Returns how many runs were converted.
    /// </summary>
    Task<int> ParkRunsOfTheRetiredProcessWaitAsync();

    /// <summary>
    /// Park every run this process is driving for a host shutdown, then wait up
    /// to <paramref name="timeout"/> for their driving loops to unwind.
    ///
    /// A run on an AI node is halted the way <see cref="HaltRunAsync"/> halts
    /// one — <c>WaitingHuman</c> + <c>IsHalted</c>, keeping <c>CurrentNodeId</c>
    /// and the captured agent session — but stamped
    /// <c>HaltReason.Shutdown</c> and with no work-item transition, so the
    /// item stays Running on the server and the next start recognises the run as
    /// still ours and resumes it against the same session. A run on any other
    /// node is only cancelled and left <c>Running</c> for ordinary crash
    /// recovery: a Cmd or Condition node is cheap to redo and not worth a park
    /// a human might have to clear.
    ///
    /// The wait is the point rather than a courtesy: the park is written before
    /// the agent is killed, but the interrupted-node bookkeeping happens as the
    /// loop unwinds, so a process that exited first would leave exactly the
    /// half-written state this removes. Never throws — a drain that failed must
    /// not hold the process open.
    /// </summary>
    Task DrainForShutdownAsync(TimeSpan timeout);
    Task<LoopRunStatus?> GetRunStatusAsync(Guid runId);
    Task<IEnumerable<Guid>> GetActiveRunIdsAsync();

    /// <summary>
    /// Deliver the outcome of an externally-signalled node (PR heartbeat,
    /// human-feedback API, scheduled timer, etc.) and re-enter the run loop.
    /// </summary>
    Task SignalNodeResultAsync(Guid runId, Guid runNodeId, NodeSignal signal);

    /// <summary>
    /// As <see cref="SignalNodeResultAsync(Guid, Guid, NodeSignal)"/>, saying whether a person caused the signal (a
    /// review or comment a person wrote on the pull request). Only then is the AI traversal budget refilled (ADR-0018).
    /// </summary>
    Task SignalNodeResultAsync(Guid runId, Guid runNodeId, NodeSignal signal, bool byPerson);

    /// <summary>
    /// As <see cref="SignalNodeResultAsync(Guid, Guid, NodeSignal, bool)"/>, for a signal that hands the run something
    /// which must count as handed over only if the run is told: <paramref name="source"/> makes it.
    /// </summary>
    Task SignalNodeResultAsync(Guid runId, Guid runNodeId, SignalSource source);

    /// <summary>
    /// Deliver a person's answer to the parked node <paramref name="runNodeId"/>:
    /// record it as the run's HumanFeedbackReceived event (<paramref name="feedback"/>,
    /// <paramref name="edgeName"/>) and resume the run with <paramref name="signal"/>,
    /// the event and the resume committing together or not at all. Unlike
    /// <see cref="SignalNodeResultAsync"/> it never drops the answer quietly:
    /// a run or node that is not waiting — including one a concurrent answer has
    /// just resumed — throws <c>HumanFeedbackRefusedException</c>, and a run that
    /// has ended throws <see cref="ILD.Data.Stores.RunClosedException"/>, with
    /// nothing written. Once delivered, a failure to move the work item to
    /// Running is logged and the run is driven regardless. That move is attributed to
    /// <paramref name="answeredBy"/> when given (an external agent answering), else to the run.
    /// </summary>
    Task DeliverHumanFeedbackAsync(Guid runId, Guid runNodeId, NodeSignal signal, string feedback, string? edgeName, WorkItemActor? answeredBy);

    Task ResumeRecoveredRunAsync(Guid runId);

    /// <summary>
    /// Apply the branch rename saved on a parked (<c>WaitingHuman</c>) run right away: with no agent running, git can change now.
    /// The run's single-owner gate is held meanwhile, so a resume landing during the rename waits for it instead of starting an agent
    /// on a branch that is moving. True when it was applied or dropped; false when it was left pending because a driver owns the run
    /// (it applies the rename before its next node), the run is not parked, or the host is stopping.
    /// </summary>
    Task<bool> ApplyPendingBranchRenameAsync(Guid runId);

    /// <summary>
    /// Re-enter the run at the template node corresponding to
    /// <paramref name="runNodeId"/>, replaying with the same
    /// <c>{{Node.Input}}</c> seed that the node saw the last
    /// time it started. Fails if the run is currently executing, or has ended —
    /// except a run that ended Failed on a failed node before such a failure
    /// parked the run, which is reopened when it is its work item's latest run,
    /// no other run of the item is live and the item waits on a person.
    /// </summary>
    Task RetryFromNodeAsync(Guid runId, Guid runNodeId);

    /// <summary>
    /// Like <see cref="RetryFromNodeAsync"/> for a failed or interrupted AI attempt, but
    /// continues that attempt's agent session with a short continuation prompt instead of
    /// starting a fresh one. Refused when <see cref="GetResumeUnavailableReasonAsync"/> names a reason.
    /// </summary>
    Task ResumeFromNodeAsync(Guid runId, Guid runNodeId);

    /// <summary>
    /// <b>Retry</b> the node a run is parked on after it failed (an out-of-memory kill, or any failure that parked the run): the node starts over from
    /// scratch, with the optional <paramref name="note"/> after its prompt, and the way it ended told to the agent when that was running out of memory.
    /// </summary>
    Task RetryAfterFailureAsync(Guid runId, string? note, string user);

    /// <summary>
    /// <b>Resume</b> the node a run is parked on after it failed, in the same agent session from its saved session and the run's files as they were left.
    /// Refused with the reason when the session cannot be restored.
    /// </summary>
    Task ResumeAfterFailureAsync(Guid runId, string? note, string user);

    /// <summary>Why the attempt cannot be resumed from its agent session (shown with the disabled button), or null when it can.</summary>
    Task<string?> GetResumeUnavailableReasonAsync(Guid runId, Guid runNodeId);

    /// <summary>
    /// Execute the template's Cleanup node once (out-of-band), regardless of
    /// the current node, then leave the run state untouched. Used when a run
    /// is abandoned but external resources (worktrees, etc.) still need
    /// teardown. No-op if the template has no Cleanup node.
    /// </summary>
    Task CleanupRunAsync(Guid runId);
}

/// <summary>Who resumed a halted run: what decides whether the AI traversal budget is refilled (ADR-0018).</summary>
public enum ResumeTrigger
{
    /// <summary>The operator, in ILD. Refills the budget.</summary>
    Person,

    /// <summary>ILD itself, after a provider limit reset. Refills nothing and is counted on the run.</summary>
    ThrottleAuto,

    /// <summary>ILD's own recovery after a restart. Refills nothing.</summary>
    Recovery,
}
