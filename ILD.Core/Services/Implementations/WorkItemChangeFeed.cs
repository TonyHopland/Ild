using System.Collections.Concurrent;
using ILD.Core.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ILD.Core.Services.Implementations;

/// <inheritdoc />
public sealed class WorkItemChangeFeed : IWorkItemChangeFeed
{
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, int> _open = new();
    private readonly ConcurrentDictionary<Guid, Func<WorkItemChange, Task>> _subscribers = new();
    private readonly ILogger<WorkItemChangeFeed> _log;
    private long _version;
    private TaskCompletionSource _next = NewSource();

    public WorkItemChangeFeed(ILogger<WorkItemChangeFeed>? log = null) => _log = log ?? NullLogger<WorkItemChangeFeed>.Instance;

    public long Version
    {
        get { lock (_gate) return _version; }
    }

    public void Pulse()
    {
        TaskCompletionSource released;
        lock (_gate)
        {
            _version++;
            released = _next;
            _next = NewSource();
        }
        released.TrySetResult();
    }

    public async Task PublishAsync(WorkItemChange change)
    {
        Pulse();
        foreach (var handler in _subscribers.Values)
        {
            try
            {
                await handler(change).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "A subscriber to the change of work item {WorkItemId} ({Kind}) failed", change.WorkItemId, change.Kind);
            }
        }
        // Again once the subscribers have written what they keep, so a waiter that read the version in between looks again.
        Pulse();
    }

    public IDisposable Subscribe(Func<WorkItemChange, Task> handler)
    {
        var id = Guid.NewGuid();
        _subscribers[id] = handler;
        return new Subscription(this, id);
    }

    public IDisposable? TryOpenWait(string owner, int limit)
    {
        var count = _open.AddOrUpdate(owner, 1, (_, n) => n + 1);
        if (count <= limit)
            return new OpenWait(this, owner);
        CloseWait(owner);
        return null;
    }

    public int OpenWaits(string owner) => _open.GetValueOrDefault(owner);

    private void CloseWait(string owner)
        => _open.AddOrUpdate(owner, 0, (_, n) => Math.Max(0, n - 1));

    private sealed class OpenWait(WorkItemChangeFeed feed, string owner) : IDisposable
    {
        private int _closed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
                feed.CloseWait(owner);
        }
    }

    private sealed class Subscription(WorkItemChangeFeed feed, Guid id) : IDisposable
    {
        public void Dispose() => feed._subscribers.TryRemove(id, out _);
    }

    public async Task WaitAsync(long seen, TimeSpan timeout, CancellationToken ct)
    {
        Task pulsed;
        lock (_gate)
            pulsed = _version != seen ? Task.CompletedTask : _next.Task;
        await Task.WhenAny(pulsed, Task.Delay(timeout, ct));
        ct.ThrowIfCancellationRequested();
    }

    private static TaskCompletionSource NewSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
