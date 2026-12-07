namespace ILD.Api.Services;

/// <summary>
/// Tells a waiting <c>workitems/changes</c> call that something it watches may have changed. It carries no
/// detail: a waiter reads the version before it looks at the state, so a pulse that lands in between is
/// seen on the next wait instead of lost. Only this process pulses it; the waiter also re-checks on a timer.
/// </summary>
public sealed class WorkItemChangeSignal
{
    private readonly object _gate = new();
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
