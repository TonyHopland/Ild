using System.Text.Json.Serialization;
using ILD.Data.Enums;

namespace ILD.Data.DTOs.SignalRPayloads;

public record NodeStateChangedPayload(Guid RunId, Guid NodeId, LoopRunNodeStatus OldStatus, LoopRunNodeStatus NewStatus);

public record LoopRunStateChangedPayload(Guid RunId, LoopRunStatus OldStatus, LoopRunStatus NewStatus);

public record EventLoggedPayload(Guid RunId, long Id, string EventType, Guid? NodeId, Guid? RunNodeId, DateTime Timestamp);

public record RunHaltedPayload(Guid RunId);

/// <summary>The statuses go out by name, as the REST API sends them; the hub would send their numbers.</summary>
public record WorkItemStateChangedPayload(
    string WorkItemId,
    [property: JsonConverter(typeof(JsonStringEnumConverter<WorkItemStatus>))] WorkItemStatus OldStatus,
    [property: JsonConverter(typeof(JsonStringEnumConverter<WorkItemStatus>))] WorkItemStatus NewStatus);

public record HumanFeedbackRequiredPayload(string WorkItemId, string Reason);

public record PreviewStateChangedPayload(string WorkItemId);

public record WorkItemRunProgressedPayload(string WorkItemId);

public record WorkItemPrStatusChangedPayload(string WorkItemId);

/// <summary>Dropping <paramref name="WorkItemId"/> renumbered every item of the board, in the same order.</summary>
public record WorkItemBoardReorderedPayload(string? WorkItemId);

/// <summary>Work item <paramref name="WorkItemId"/> was deleted; <paramref name="AffectedIds"/> had it as a dependency or dependent.</summary>
public record WorkItemDeletedPayload(string WorkItemId, IReadOnlyList<string> AffectedIds);

/// <summary>A dependency on work item <paramref name="WorkItemId"/> was added or removed.</summary>
public record DependentsChangedPayload(string WorkItemId);

public record RequestCreatedPayload(Guid RequestId, string Kind, string? WorkItemId);

public record RequestDecidedPayload(Guid RequestId, string Kind, string? WorkItemId, string State);

public record NodeProgressPayload(Guid RunId, Guid NodeId, string Line, long Seq);

public record BackgroundTasksChangedPayload(Guid RunId, Guid NodeId, IReadOnlyList<RunBackgroundTask> Tasks);

public record PrSnapshotChangedPayload(Guid RunId);

public record PrQueueChangedPayload(Guid RunId);

/// <param name="ServerProblem">Why this ILD takes no new work from its WorkItem Server, or null when it does.</param>
public record SchedulerStateChangedPayload(bool IsPaused, int MaxConcurrent, string? ServerProblem);

/// <summary>
/// <paramref name="TurnId"/> is the turn that produced the message, so a reply
/// finalized by a turn that has already been replaced can be told from the
/// current one: it still belongs in the transcript, but it is not the live
/// turn's reply and must not disturb what that turn is streaming.
/// </summary>
public record ChatMessageAppendedPayload(Guid ChatSessionId, Guid TurnId, ChatMessageView Message);

/// <summary>A streamed delta, tagged with the turn that produced it.</summary>
public record ChatTurnProgressPayload(Guid ChatSessionId, Guid TurnId, string Delta);
public record ChatTurnRetryingPayload(Guid ChatSessionId, Guid TurnId, int Attempt, int MaxAttempts);

/// <summary>
/// <paramref name="TurnId"/> identifies one run of the agent for that chat. A
/// message interrupts rather than queues, so a chat can hand one turn over to the
/// next: the id is what lets the bubble tell its own turn's completion from that
/// of the turn it just replaced.
/// </summary>
public record ChatTurnStartedPayload(Guid ChatSessionId, Guid TurnId);

public record ChatTurnCompletedPayload(Guid ChatSessionId, Guid TurnId, bool Interrupted);

public record ChatPreparedPayload(Guid ChatSessionId);

public record ChatPreparationFailedPayload(Guid ChatSessionId, string Error);

public record ChatLoopUpdatePayload(Guid ChatSessionId, string Document);

public record ChatUnreadChangedPayload(Guid ChatSessionId);

public record ChatTitleChangedPayload(Guid ChatSessionId);
public record ChatSettingsChangedPayload(Guid ChatSessionId);

public record ChatActivityChangedPayload(Guid ChatSessionId);

public record ChatSchedulesChangedPayload(Guid ScheduleId);

public record NetworkPolicyChangedPayload();

/// <summary>
/// <paramref name="Decision"/> is the <see cref="NetworkDecision"/> name, not the
/// enum: the hub serialises enums as numbers where the REST API sends names, and
/// the Settings page reads one shape from both.
/// </summary>
public record NetworkLogAppendedPayload(Guid Id, string Host, int Port, DateTime Timestamp, string Decision, Guid? AiProviderId, string? Reason = null, string? Installer = null, string? Via = null, Guid? RunId = null, Guid? ChatSessionId = null, string? WorkItemId = null);

public record NetworkLogClearedPayload();

/// <summary>
/// One line of the process's own log: what <c>GET /api/v1/logging/entries</c>
/// returns and what a live line arrives as, so the Logging settings page reads
/// one shape from both. <paramref name="Detail"/> is the exception the event
/// carried, when it carried one.
/// </summary>
public record LogEntryPayload(
    long Id,
    DateTimeOffset Timestamp,
    string Level,
    string Source,
    string Message,
    string? Detail);
