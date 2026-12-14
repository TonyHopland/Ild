using System.Collections.Concurrent;

namespace ILD.Core.Services.Remote;

/// <summary>
/// The parked runs whose Merge permission the PR heartbeat has read once and found not Allow. It is not read for them again:
/// a later switch to Allow arms the pull request through the permission save. Kept for the life of the process, so a
/// restart reads each of them once more.
/// </summary>
public sealed class MergePermissionReads
{
    private readonly ConcurrentDictionary<Guid, byte> _read = new();

    public bool WasRead(Guid runId) => _read.ContainsKey(runId);

    public void MarkRead(Guid runId) => _read.TryAdd(runId, 0);

    /// <summary>Forgets every run but <paramref name="parked"/>, so the set does not outgrow the runs still parked.</summary>
    public void KeepOnly(IEnumerable<Guid> parked)
    {
        var keep = parked.ToHashSet();
        foreach (var runId in _read.Keys)
            if (!keep.Contains(runId)) _read.TryRemove(runId, out _);
    }
}
