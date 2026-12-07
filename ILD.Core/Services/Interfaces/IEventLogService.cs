using ILD.Data.DTOs;
using ILD.Data.Enums;

namespace ILD.Core.Services.Interfaces;

/// <summary>
/// The only writer of the event log, every run's single ordered timeline.
/// </summary>
public interface IEventLogService
{
    /// <summary>
    /// Append an event to the run <paramref name="runId"/> names, and return its
    /// Id. Throws <see cref="ILD.Data.Stores.RunClosedException"/> for a
    /// conversation event on a run that has ended.
    /// </summary>
    Task<long> AppendAsync(Guid runId, EventType eventType, string message,
        Guid? nodeId = null, Guid? runNodeId = null, string? edgeName = null);

    /// <summary>
    /// <see cref="AppendAsync"/> with <paramref name="alongside"/> run in the
    /// same transaction, under the run's lock and after the closed check: the
    /// event and whatever <paramref name="alongside"/> writes commit together or
    /// not at all, and an exception from it propagates with nothing written.
    /// <paramref name="answeredByKind"/> records the kind of actor who gave a human-feedback answer (<c>Human</c>, <c>Chat</c> or <c>ExternalAgent</c>).
    /// </summary>
    Task<long> AppendAlongsideAsync(Guid runId, EventType eventType, string message,
        Guid? nodeId, Guid? runNodeId, string? edgeName, Func<Task> alongside, string? answeredByKind = null);

    /// <summary>Whether the run's run-ending event has been written and no reopen has followed it.</summary>
    Task<bool> HasRunEndedAsync(Guid runId);

    Task<IEnumerable<EventLogEntry>> GetByRunIdAsync(Guid runId, int? limit = null);
    Task<EventLogPage> GetByRunIdAfterCursorAsync(Guid runId, long cursor, int limit);
}
