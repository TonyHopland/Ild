using ILD.Data.Entities;

namespace ILD.Data.DTOs;

/// <summary>Renderable transcript turn returned to the chat bubble.</summary>
public sealed record ChatMessageView(
    Guid Id,
    string Role,
    string Content,
    bool Interrupted,
    int Sequence,
    DateTime CreatedAt);

/// <summary>
/// One work item on a chat's selected list, with what the picker shows of it; <paramref name="Gone"/>
/// when the work item no longer exists, in which case the title and status are null.
/// </summary>
public sealed record ChatItemView(string WorkItemId, string? Title, string? Status, bool Gone);

/// <summary>A change to a chat's settings, shown as a line in its transcript.</summary>
public sealed record ChatSettingChangeView(Guid Id, string Setting, string OldValue, string NewValue, DateTime At);

/// <summary>
/// A resumed chat session plus its rehydrated transcript.
/// <paramref name="ActiveTurnId"/> is the turn the server has in flight for this
/// chat, or null when it is idle — turn liveness belongs to the turn runner
/// rather than to the stored session, so it is filled in by the controller.
/// <paramref name="AgentMissing"/> is whether the chat's agent has been deleted, and
/// <paramref name="AgentReplaceable"/> whether another agent of its type can then carry it on.
/// </summary>
public sealed record ChatSessionView(
    Guid Id,
    string? Name,
    Guid AiProviderId,
    string ProviderType,
    IReadOnlyList<string> Tools,
    DateTime CreatedAt,
    IReadOnlyList<ChatMessageView> Messages,
    Guid? ActiveTurnId = null,
    bool Preparing = false,
    string? PreparationError = null,
    IReadOnlyList<ChatItemView>? SelectedItems = null,
    IReadOnlyList<ChatSettingChangeView>? SettingChanges = null,
    IReadOnlyList<ChatItemView>? FollowedItems = null,
    ActorPermissions? Permissions = null,
    bool OverrideWorkItemPermissions = false,
    bool AgentMissing = false,
    bool AgentReplaceable = false);

/// <summary>
/// A lightweight history-list row (ADR-0013): no transcript, just what the chat
/// bubble needs to render a resumable past chat (name + date-stamp), whether it
/// holds a reply the user has not read, and whether the user starred it.
/// <paramref name="ScheduleId"/> and <paramref name="ScheduleName"/> name the Chat Schedule
/// that started it, if one did and still exists.
/// <paramref name="IsBusy"/> is whether the turn runner has a turn in flight for
/// it, filled in by the controller like <see cref="ChatSessionView.ActiveTurnId"/>.
/// <paramref name="NeedsYou"/> is whether the chat has a request waiting for a person to decide.
/// <paramref name="FollowedCount"/> is the number of work items the chat follows: every follow row of the chat,
/// whether or not the item still exists (a follow ends when its item is completed, set to Done or deleted).
/// <paramref name="OverrideWorkItemPermissions"/> is the chat's operator-set override of work item permissions (ADR-0052).
/// </summary>
public sealed record ChatSessionSummaryView(
    Guid Id,
    string? Name,
    DateTime CreatedAt,
    DateTime? UpdatedAt,
    bool HasUnread,
    bool IsFavorite,
    Guid? ScheduleId = null,
    string? ScheduleName = null,
    bool IsBusy = false,
    ActorPermissions? Permissions = null,
    bool NeedsYou = false,
    int FollowedCount = 0,
    bool OverrideWorkItemPermissions = false);

/// <summary>
/// The answer to a message that has been accepted: the turn it started. A client
/// that has just sent a message knows its turn from this rather than from the
/// start broadcast, which can be dropped — and a client that does not know the
/// turn cannot tell that turn's events from those of the one it displaced.
/// </summary>
public sealed record ChatSendAcceptedView(Guid TurnId);
