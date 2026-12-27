namespace ILD.Core.Services.Interfaces;

/// <summary>
/// Who is launching on which agent and provider right now, so neither is deleted under a launch.
/// Not a limit: a chat turn holds a lease but no <see cref="AiSlot"/>.
/// </summary>
public interface IAiUsageLeases
{
    /// <summary>Held for as long as a launch runs; null while either is being deleted.</summary>
    IDisposable? TryUse(Guid agentId, Guid providerId);

    /// <summary>Held while the agent is deleted; null while a launch uses it.</summary>
    IDisposable? TryReserveAgent(Guid agentId);

    /// <inheritdoc cref="TryReserveAgent"/>
    IDisposable? TryReserveProvider(Guid providerId);

    bool IsAgentInUse(Guid agentId);

    bool IsProviderInUse(Guid providerId);
}

public sealed class AiUsageLeases : IAiUsageLeases
{
    // Counted per tier, like the limits; a reservation is a negative count.
    private readonly Dictionary<Guid, int> _agents = new();
    private readonly Dictionary<Guid, int> _providers = new();
    private readonly object _lock = new();

    public IDisposable? TryUse(Guid agentId, Guid providerId)
    {
        lock (_lock)
        {
            if (_agents.GetValueOrDefault(agentId) < 0 || _providers.GetValueOrDefault(providerId) < 0) return null;
            Add(_agents, agentId, 1);
            Add(_providers, providerId, 1);
        }
        return new Release(() =>
        {
            lock (_lock)
            {
                Add(_agents, agentId, -1);
                Add(_providers, providerId, -1);
            }
        });
    }

    public IDisposable? TryReserveAgent(Guid agentId) => TryReserve(_agents, agentId);

    public IDisposable? TryReserveProvider(Guid providerId) => TryReserve(_providers, providerId);

    public bool IsAgentInUse(Guid agentId)
    {
        lock (_lock) return _agents.GetValueOrDefault(agentId) > 0;
    }

    public bool IsProviderInUse(Guid providerId)
    {
        lock (_lock) return _providers.GetValueOrDefault(providerId) > 0;
    }

    private IDisposable? TryReserve(Dictionary<Guid, int> counts, Guid id)
    {
        lock (_lock)
        {
            if (counts.GetValueOrDefault(id) != 0) return null;
            counts[id] = -1;
        }
        return new Release(() =>
        {
            lock (_lock) counts.Remove(id);
        });
    }

    private static void Add(Dictionary<Guid, int> counts, Guid id, int delta)
    {
        var count = counts.GetValueOrDefault(id) + delta;
        if (count != 0) counts[id] = count;
        else counts.Remove(id);
    }

    private sealed class Release(Action release) : IDisposable
    {
        private Action? _release = release;

        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
