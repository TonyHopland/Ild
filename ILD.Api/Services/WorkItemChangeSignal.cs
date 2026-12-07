using System.Collections.Concurrent;

namespace ILD.Api.Services;

/// <summary>
/// Tells a waiting <c>workitems/changes</c> call that something it watches may have changed. It carries no
/// detail: a waiter reads the version before it looks at the state, so a pulse that lands in between is
/// seen on the next wait instead of lost. Only this process pulses it; the waiter also re-checks on a timer.
/// It also counts the waits each grant has open.
/// </summary>
public sealed class WorkItemChangeSignal
{
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, int> _open = new();
    private long _version;
    private TaskCompletionSource _next = NewSource();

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

    /// <summary>Takes one of the <paramref name="limit"/> waits <paramref name="owner"/> may have open; false when none is left. Dispose the result to give it back.</summary>
    public IDisposable? TryOpenWait(string owner, int limit)
    {
        var count = _open.AddOrUpdate(owner, 1, (_, n) => n + 1);
        if (count <= limit)
            return new OpenWait(this, owner);
        CloseWait(owner);
        return null;
    }

    /// <summary>How many waits <paramref name="owner"/> has open now.</summary>
    public int OpenWaits(string owner) => _open.GetValueOrDefault(owner);

    private void CloseWait(string owner)
        => _open.AddOrUpdate(owner, 0, (_, n) => Math.Max(0, n - 1));

    private sealed class OpenWait(WorkItemChangeSignal signal, string owner) : IDisposable
    {
        private int _closed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
                signal.CloseWait(owner);
        }
    }

    /// <summary>Completes when the version is no longer <paramref name="seen"/>, after <paramref name="timeout"/>, or when <paramref name="ct"/> is cancelled.</summary>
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
