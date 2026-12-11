namespace ILD.Core.Services.Implementations;

/// <summary>
/// Serialises changes to one work item's issue link with the approvals that read it. Work items share a
/// fixed set of locks by hash, so memory stays bounded; two items on one lock only wait for each other.
/// </summary>
public sealed class WorkItemIssueLinkLocks
{
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<IDisposable> EnterAsync(string workItemId, CancellationToken ct)
    {
        var gate = _locks[(uint)StringComparer.Ordinal.GetHashCode(workItemId) % (uint)_locks.Length];
        await gate.WaitAsync(ct);
        return new Release(gate);
    }

    private sealed class Release(SemaphoreSlim gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) gate.Release();
        }
    }
}
