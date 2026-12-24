using ILD.Core.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Core.Services.Implementations;

/// <summary>The change feed of the runs' work items, published in order by one background reader.</summary>
public sealed partial class LoopEngine
{
    /// <summary>
    /// Tell the change feed (ADR-0043) what happened to the run's work item. Best effort: the run is already committed,
    /// so the change is queued and published in order by one background reader, and a slow subscriber (the chats recorder
    /// reads the work item server) holds up only a completing run, which waits for what it queued before it moves to Done.
    /// </summary>
    private void QueueChange(WorkItemChange change)
    {
        _changes.Writer.TryWrite(new QueuedChange(change, null));
        EnsureChangePublisher();
    }

    /// <summary>Completes once every change queued before the call has been handed to the feed.</summary>
    internal Task FlushPublishedChangesAsync()
    {
        var flushed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _changes.Writer.TryWrite(new QueuedChange(null, flushed));
        EnsureChangePublisher();
        return flushed.Task;
    }

    private void EnsureChangePublisher()
    {
        if (Interlocked.Exchange(ref _changePublisherStarted, 1) == 0)
            _ = Task.Run(PublishQueuedChangesAsync);
    }

    private async Task PublishQueuedChangesAsync()
    {
        await foreach (var (change, flushed) in _changes.Reader.ReadAllAsync())
        {
            if (change is not null)
                await TrySafe(change.RunId ?? Guid.Empty, () => _sp.GetService<IWorkItemChangeFeed>()?.PublishAsync(change) ?? Task.CompletedTask);
            flushed?.TrySetResult();
        }
    }

    private readonly record struct QueuedChange(WorkItemChange? Change, TaskCompletionSource? Flushed);
}
