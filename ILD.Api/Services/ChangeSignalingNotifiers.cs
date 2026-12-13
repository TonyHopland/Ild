using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.DTOs;
using ILD.Data.Enums;

namespace ILD.Api.Services;

/// <summary>Pulses <see cref="IWorkItemChangeFeed"/> on the work item notifications a waiting grant call cares about, then passes every call on.</summary>
public sealed class ChangeSignalingWorkItemNotifier(IWorkItemNotifier inner, IWorkItemChangeFeed feed) : IWorkItemNotifier
{
    public Task WorkItemStateChangedAsync(string workItemId, RemoteWorkItemStatus oldStatus, RemoteWorkItemStatus newStatus)
    {
        feed.Pulse();
        return inner.WorkItemStateChangedAsync(workItemId, oldStatus, newStatus);
    }

    public Task HumanFeedbackRequiredAsync(string workItemId, string reason)
    {
        feed.Pulse();
        return inner.HumanFeedbackRequiredAsync(workItemId, reason);
    }

    public Task RunProgressedAsync(string workItemId)
    {
        feed.Pulse();
        return inner.RunProgressedAsync(workItemId);
    }

    public Task WorkItemDeletedAsync(string workItemId, IReadOnlyList<string> affectedIds)
    {
        feed.Pulse();
        return inner.WorkItemDeletedAsync(workItemId, affectedIds);
    }

    public Task DependencyResolvedAsync(string workItemId) => inner.DependencyResolvedAsync(workItemId);
    public Task PreviewStateChangedAsync(string workItemId) => inner.PreviewStateChangedAsync(workItemId);
    public Task SchedulerStateChangedAsync(bool isPaused, int maxConcurrent) => inner.SchedulerStateChangedAsync(isPaused, maxConcurrent);
    public Task PrStatusChangedAsync(string workItemId) => inner.PrStatusChangedAsync(workItemId);
    public Task WorkItemBoardReorderedAsync(string workItemId) => inner.WorkItemBoardReorderedAsync(workItemId);
    public Task WorkItemEditProposalsChangedAsync(string workItemId) => inner.WorkItemEditProposalsChangedAsync(workItemId);
    public Task GlobalVariableProposalsChangedAsync(string name) => inner.GlobalVariableProposalsChangedAsync(name);
    public Task LoopTemplateProposalsChangedAsync(Guid templateId) => inner.LoopTemplateProposalsChangedAsync(templateId);
    public Task HumanInputProposalsChangedAsync(string workItemId) => inner.HumanInputProposalsChangedAsync(workItemId);
    public Task RequestCreatedAsync(Guid requestId, string kind, string? workItemId) => inner.RequestCreatedAsync(requestId, kind, workItemId);
    public Task RequestDecidedAsync(Guid requestId, string kind, string? workItemId, string state)
    {
        feed.Pulse();
        return inner.RequestDecidedAsync(requestId, kind, workItemId, state);
    }
}

/// <summary>Pulses <see cref="IWorkItemChangeFeed"/> when a run changes state, pauses, resumes or halts, then passes every call on.</summary>
public sealed class ChangeSignalingRunNotifier(IRunNotifier inner, IWorkItemChangeFeed feed) : IRunNotifier
{
    public Task RunStateChangedAsync(Guid runId, LoopRunStatus oldStatus, LoopRunStatus newStatus)
    {
        feed.Pulse();
        return inner.RunStateChangedAsync(runId, oldStatus, newStatus);
    }

    public Task PausedAsync(Guid runId)
    {
        feed.Pulse();
        return inner.PausedAsync(runId);
    }

    public Task ResumedAsync(Guid runId)
    {
        feed.Pulse();
        return inner.ResumedAsync(runId);
    }

    public Task HaltedAsync(Guid runId)
    {
        feed.Pulse();
        return inner.HaltedAsync(runId);
    }

    public Task NodeStateChangedAsync(Guid runId, Guid nodeId, LoopRunNodeStatus oldStatus, LoopRunNodeStatus newStatus) => inner.NodeStateChangedAsync(runId, nodeId, oldStatus, newStatus);
    public Task EventLoggedAsync(Guid runId, long eventId, string eventType, Guid? nodeId, Guid? runNodeId, DateTime timestamp) => inner.EventLoggedAsync(runId, eventId, eventType, nodeId, runNodeId, timestamp);
    public Task NodeProgressAsync(Guid runId, Guid nodeId, string line, long seq) => inner.NodeProgressAsync(runId, nodeId, line, seq);
    public Task BackgroundTasksChangedAsync(Guid runId, Guid nodeId, IReadOnlyList<RunBackgroundTask> tasks) => inner.BackgroundTasksChangedAsync(runId, nodeId, tasks);
    public Task PrSnapshotChangedAsync(Guid runId) => inner.PrSnapshotChangedAsync(runId);
    public Task PrQueueChangedAsync(Guid runId) => inner.PrQueueChangedAsync(runId);
}
