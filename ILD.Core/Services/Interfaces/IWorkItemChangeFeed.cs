using ILD.Core.Services.Remote;
using ILD.Data.DTOs;

namespace ILD.Core.Services.Interfaces;

public enum WorkItemChangeKind
{
    /// <summary>The run waits on a person: a Human or PR node's question, or a halt such as the AI step limit. A park after a failure or at a dead end is <see cref="Failed"/>.</summary>
    Parked,
    Completed,
    /// <summary>
    /// The run failed, or it waits on a person after something went wrong: a node failed or the run crashed, and it
    /// waits for a retry, or a node finished with a result no edge leads on from (a dead end), which has no retry.
    /// </summary>
    Failed,
    /// <summary>The item moved to another status.</summary>
    StatusChanged,
    /// <summary>The item was deleted.</summary>
    Deleted,
    /// <summary>
    /// CI on the pull request a run is parked at finished (passed, or failed with no <c>on_ci_failed</c> edge to move the run on),
    /// and again when a green pull request becomes mergeable or is refused for a reason on the same head commit, once for each
    /// such standing of a head. Not sent while the provider has not yet said whether it can be merged. It carries the PR, the head commit, the result and, on a failure, the failed checks.
    /// </summary>
    PrChecksFinished,
    /// <summary>A request was decided, or went stale, and its requester is told (ADR-0048). It carries the request, its kind and state, the reason or failure, and the chat that asked when a chat did.</summary>
    RequestDecided,
}

/// <summary>
/// What changed about a work item (ADR-0043). A stop carries the node's label and type, its prompt and the
/// outputs it offers; a <see cref="WorkItemChangeKind.PrChecksFinished"/> carries the PR, its head commit, the CI result, the failed checks and what still refuses a merge; every change carries the run and a reason when there is one, and the chat that made it when a chat did.
/// </summary>
public sealed record WorkItemChange(
    string WorkItemId,
    Guid? RunId,
    WorkItemChangeKind Kind,
    string? Reason = null,
    string? NodeLabel = null,
    string? NodeType = null,
    string? Prompt = null,
    IReadOnlyList<string>? Outputs = null,
    string? HaltReason = null,
    RemoteWorkItemStatus? Status = null,
    Guid? ActorChatSessionId = null,
    string? PrUrl = null,
    string? HeadSha = null,
    RemotePrCiStatus? Ci = null,
    string? FailedChecks = null,
    string? MergeRefusal = null,
    Guid? RequestId = null,
    string? RequestKind = null,
    string? RequestState = null,
    string? RequestOutcome = null,
    Guid? RequestChatSessionId = null);

/// <summary>
/// The one server-side source of "this work item changed" (ADR-0043). A run's parks, completions, failures and cancels, the
/// status changes ILD makes and a delete are published to it, as is a final CI result on a parked PR (from the PR heartbeat), except the scheduler's moves of an item to Running or Human
/// Feedback, which wake no chat and pulse the feed through the notifier; a status change made on the work item server outside ILD
/// is not, beyond the stop of the run it may cause.
/// Two things listen: a waiting <c>workitems/changes</c> call (ADR-0037), which only needs to know that something may
/// have changed, and the chats that follow an item, which are handed the change itself.
/// </summary>
public interface IWorkItemChangeFeed
{
    /// <summary>Moves with every pulse and publication. A waiter reads it before it looks at the state, so a change that lands in between is seen on the next wait.</summary>
    long Version { get; }

    /// <summary>Something a waiting call watches may have changed; no detail. Only this process pulses; a waiter also re-checks on a timer.</summary>
    void Pulse();

    /// <summary>Pulses, then hands <paramref name="change"/> to every subscriber and waits for them. A subscriber that throws is logged and never fails the caller.</summary>
    Task PublishAsync(WorkItemChange change);

    IDisposable Subscribe(Func<WorkItemChange, Task> handler);

    /// <summary>Completes when the version is no longer <paramref name="seen"/>, after <paramref name="timeout"/>, or when <paramref name="ct"/> is cancelled.</summary>
    Task WaitAsync(long seen, TimeSpan timeout, CancellationToken ct);

    /// <summary>Takes one of the <paramref name="limit"/> waits <paramref name="owner"/> may have open; null when none is left. Dispose the result to give it back.</summary>
    IDisposable? TryOpenWait(string owner, int limit);

    /// <summary>How many waits <paramref name="owner"/> has open now.</summary>
    int OpenWaits(string owner);
}
