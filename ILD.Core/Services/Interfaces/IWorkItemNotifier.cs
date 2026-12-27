using ILD.Data.Enums;
using ILD.Core.Services.Remote;

namespace ILD.Core.Services.Interfaces;

/// <summary>
/// Sink for work item lifecycle notifications (in production: SignalR).
/// Implementations must be safe to call from any thread and never throw.
/// </summary>
public interface IWorkItemNotifier
{
    Task WorkItemStateChangedAsync(string workItemId, RemoteWorkItemStatus oldStatus, RemoteWorkItemStatus newStatus);
    Task HumanFeedbackRequiredAsync(string workItemId, string reason);
    Task PreviewStateChangedAsync(string workItemId);
    Task SchedulerStateChangedAsync(bool isPaused, int maxConcurrent);

    /// <summary>
    /// Signals that a work item's active run advanced to a new node, so its
    /// taskboard card can refresh the step it is on without the work item's
    /// status changing. Carries no node detail — listeners re-fetch the item.
    /// </summary>
    Task RunProgressedAsync(string workItemId);

    /// <summary>
    /// Signals that the PR badges a work item's board card shows (state, CI,
    /// review, mergeability) changed or were cleared. A hint only: listeners re-fetch.
    /// </summary>
    Task PrStatusChangedAsync(string workItemId);

    /// <summary>
    /// Signals that many items changed at once, so a board re-reads the columns it
    /// shows instead of one announcement per item. Either dropping
    /// <paramref name="workItemId"/> renumbered the whole board, keeping its order
    /// (the dropped item itself is announced as a state change as well), or, when it
    /// is null, which repositories the items name changed.
    /// </summary>
    Task WorkItemBoardReorderedAsync(string? workItemId);

    /// <summary>
    /// Signals that a request was made (ADR-0048), so inboxes and the work item's Action tab re-read them. A hint only: listeners re-fetch.
    /// </summary>
    Task RequestCreatedAsync(Guid requestId, string kind, string? workItemId);

    /// <summary>
    /// Signals that a request was decided, went stale or was withdrawn, with the state it is in now. A hint only: listeners re-fetch.
    /// </summary>
    Task RequestDecidedAsync(Guid requestId, string kind, string? workItemId, string state);

    /// <summary>
    /// Signals that a work item was deleted, so boards drop its card. <paramref name="affectedIds"/>
    /// are the items that depended on it or that it depended on, whose dependency
    /// lists changed; listeners re-fetch them.
    /// </summary>
    Task WorkItemDeletedAsync(string workItemId, IReadOnlyList<string> affectedIds);

    /// <summary>
    /// Signals that a dependency on a work item was added or removed, so the items it blocks are no longer the same. A hint only: listeners re-fetch.
    /// </summary>
    Task DependentsChangedAsync(string workItemId);
}

public sealed class NoopWorkItemNotifier : IWorkItemNotifier
{
    public Task WorkItemStateChangedAsync(string workItemId, RemoteWorkItemStatus oldStatus, RemoteWorkItemStatus newStatus) => Task.CompletedTask;
    public Task HumanFeedbackRequiredAsync(string workItemId, string reason) => Task.CompletedTask;
    public Task PreviewStateChangedAsync(string workItemId) => Task.CompletedTask;
    public Task SchedulerStateChangedAsync(bool isPaused, int maxConcurrent) => Task.CompletedTask;
    public Task RunProgressedAsync(string workItemId) => Task.CompletedTask;
    public Task PrStatusChangedAsync(string workItemId) => Task.CompletedTask;
    public Task WorkItemBoardReorderedAsync(string? workItemId) => Task.CompletedTask;
    public Task RequestCreatedAsync(Guid requestId, string kind, string? workItemId) => Task.CompletedTask;
    public Task RequestDecidedAsync(Guid requestId, string kind, string? workItemId, string state) => Task.CompletedTask;
    public Task WorkItemDeletedAsync(string workItemId, IReadOnlyList<string> affectedIds) => Task.CompletedTask;
    public Task DependentsChangedAsync(string workItemId) => Task.CompletedTask;
}
