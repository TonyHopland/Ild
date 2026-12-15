using System.Collections.Concurrent;

namespace ILD.Core.Services.Remote;

/// <summary>
/// How often in a row the cancel of a provider's auto-merge an earlier version turned on has failed, per run. Kept for
/// the life of the process; a restart counts again from nothing.
/// </summary>
public sealed class ProviderAutoMergeCancels
{
    /// <summary>Failures in a row after which a person is asked to cancel it at the provider.</summary>
    public const int FailuresBeforeAsking = 3;

    private readonly ConcurrentDictionary<Guid, int> _failures = new();

    /// <summary>Counts one more failed cancel and reports how many there have been in a row.</summary>
    public int Failed(Guid runId) => _failures.AddOrUpdate(runId, 1, (_, n) => n + 1);

    public void Forget(Guid runId) => _failures.TryRemove(runId, out _);
}
