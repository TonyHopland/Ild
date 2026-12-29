using ILD.Core.Services.Remote;

namespace ILD.Core.Services.Interfaces;

public enum RunControlResult
{
    Done,
    WorkItemNotFound,
    /// <summary>The run or item is not in a state the act applies to; nothing changed.</summary>
    Refused,
    /// <summary>The act can never apply to this run; nothing changed.</summary>
    Invalid,
    /// <summary>The start would go past the repository's parallelism limit, which it was to keep to; nothing changed.</summary>
    PastRepositoryLimit,
}

/// <summary>What became of a control act: done, or why not.</summary>
public sealed record RunControlOutcome(RunControlResult Result, string? Error = null)
{
    public static readonly RunControlOutcome Done = new(RunControlResult.Done);

    public static readonly RunControlOutcome WorkItemNotFound = new(RunControlResult.WorkItemNotFound);

    public static RunControlOutcome Refused(string error) => new(RunControlResult.Refused, error);

    public static RunControlOutcome Invalid(string error) => new(RunControlResult.Invalid, error);
}

/// <summary>
/// What an actor who may control a work item does to its run. Who may is <see cref="IActorPolicy"/>'s to say and is
/// decided before these are called.
/// </summary>
public interface IRunControl
{
    /// <summary>
    /// Start a Ready item now, past its repository's parallelism limit but not past the instance's concurrency cap.
    /// The same for the operator, a chat and a grant.
    /// </summary>
    Task<RunControlOutcome> StartAsync(WorkItemActor actor, string workItemId, CancellationToken ct = default);

    /// <summary>As <see cref="StartAsync"/>, but keeping to the repository's parallelism limit.</summary>
    Task<RunControlOutcome> StartWithinRepositoryLimitAsync(WorkItemActor actor, string workItemId, CancellationToken ct = default);

    /// <summary>
    /// A chat or a grant pauses the item's current run (ADR-0050). Unlike the operator's pause, which acts on a run by its
    /// id, it must name the item's live current run, and the run's events say who paused it.
    /// </summary>
    Task<RunControlOutcome> PauseAsync(WorkItemActor actor, string workItemId, Guid runId);

    /// <summary>
    /// A chat or a grant resumes the item's paused run (ADR-0050). Refused at the AI step limit and for a halted run, which
    /// only the operator continues (ADR-0018), and for a run that waits for an answer.
    /// </summary>
    Task<RunControlOutcome> ResumeAsync(WorkItemActor actor, string workItemId, Guid runId);

    /// <summary>
    /// A chat or a grant stops the item's current run as the operator's Abandon does: the item returns to Backlog under the
    /// actor. Refused at the AI step limit (ADR-0018).
    /// </summary>
    Task<RunControlOutcome> StopAsync(WorkItemActor actor, string workItemId, Guid runId);
}
