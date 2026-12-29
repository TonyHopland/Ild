namespace ILD.Core.Services.Interfaces;

/// <summary>
/// Serializes turn execution for a chat session and implements the interrupt
/// primitive: submitting a new message while a turn is streaming cancels the
/// in-flight adapter (keeping its partial reply flagged interrupted) and then
/// starts a fresh turn that resumes the same bound session. Messages interrupt;
/// they never queue.
/// </summary>
public interface IChatTurnRunner
{
    /// <summary>
    /// Interrupt any in-flight turn for the session, then start a new background
    /// turn for <paramref name="userMessage"/>. Returns once the new turn has
    /// started (it streams to completion in the background).
    /// <paramref name="openWorkItemId"/>, <paramref name="openLoopDocument"/> and
    /// <paramref name="openSettingsSection"/> are the ambient per-turn Chat Context
    /// (ADR-0011): the work item the user has open, the live loop document of the open
    /// Loop Editor and the id of the open Settings section, each null when not open.
    /// An unknown section id is ignored.
    ///
    /// <para>Returns the id of the turn it started, so the caller that sent the
    /// message knows which turn is now in flight without waiting to be told: the
    /// start broadcast can be dropped, and until the id is known a client can only
    /// hold a placeholder that matches any turn.</para>
    /// </summary>
    Task<Guid> SubmitAsync(Guid chatSessionId, string userMessage, string? openWorkItemId = null, string? openLoopDocument = null, string? openSettingsSection = null);

    /// <summary>
    /// Start a turn for <paramref name="userMessage"/> only if the chat is idle: no
    /// turn in flight and no send, stop or delete under way. A busy chat is never
    /// waited on, interrupted or queued behind; the answer is null at once. Deciding
    /// that and starting the turn are one step under the chat's gate, so no send
    /// can land in between. The turn carries no Chat Context.
    ///
    /// <para><paramref name="onStarting"/> is given the turn's id once the chat
    /// reads as having it and before it runs; if it throws, nothing starts and the
    /// exception is rethrown. <paramref name="onEnded"/> is given the id again once
    /// the turn has ended, with whether it was interrupted (stopped, replaced by a
    /// newer message, or cut off by its chat being deleted); a failure in it is
    /// logged, not thrown.</para>
    /// </summary>
    Task<Guid?> TrySubmitIfIdleAsync(Guid chatSessionId, string userMessage, Func<Guid, Task> onStarting, Func<Guid, bool, Task> onEnded);

    /// <summary>
    /// As <see cref="TrySubmitIfIdleAsync"/>, for a turn a followed work item starts (ADR-0043): <paramref name="eventText"/> is
    /// stored in the transcript as a system event and is what the chat is told. Never interrupts a turn in flight; null at once
    /// when the chat is busy, and the caller keeps what it has to say and tries again.
    /// </summary>
    Task<Guid?> TrySubmitEventIfIdleAsync(Guid chatSessionId, string eventText, Func<Guid, Task> onStarting, Func<Guid, bool, Task> onEnded);

    /// <summary>Cancel any in-flight turn for the session and await its finalization.</summary>
    Task InterruptAsync(Guid chatSessionId);

    /// <summary>
    /// The turn currently in flight for the session, or null when it has none.
    /// The runner is the only thing that knows: a client that has just loaded or
    /// just reconnected has no other way to learn the chat is mid-turn.
    /// </summary>
    Guid? ActiveTurnId(Guid chatSessionId);

    /// <summary>True while any chat has a turn in flight or a send, stop or delete under way.</summary>
    bool AnyTurnActive { get; }

    /// <summary>
    /// Cancel any in-flight turn for the session, then run <paramref name="delete"/>
    /// while still holding the session's turn gate, so a message submitted in the
    /// meantime cannot start a turn until the session is gone. That turn then finds
    /// no session and does nothing, so it cannot recreate what the delete removed.
    /// </summary>
    Task DeleteAsync(Guid chatSessionId, Func<Task> delete);

    /// <summary>
    /// Run <paramref name="delete"/> only if the chat is idle: no turn in flight and
    /// no send, stop or delete under way. A busy chat is never waited on or
    /// interrupted; the answer is false at once. The delete runs under the chat's
    /// gate, so whatever it re-checks cannot be changed by a send until it returns;
    /// its answer is passed back, and an exception from it is rethrown.
    /// </summary>
    Task<bool> TryDeleteIfIdleAsync(Guid chatSessionId, Func<Task<bool>> delete);
}
