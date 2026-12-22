using ILD.Data.Entities;

namespace ILD.Core.Services.Interfaces;

/// <summary>
/// The two limits one launch needs room in: its provider's, which all that provider's agents
/// share, and its agent's own. 0 means unlimited.
/// </summary>
public sealed record AiSlot(Guid ProviderId, int ProviderLimit, Guid AgentId, int AgentLimit)
{
    public static AiSlot For(AiAgent agent)
        => new(agent.AiProviderId, agent.AiProvider!.Parallelism, agent.Id, agent.Parallelism ?? 0);
}

/// <summary>In-memory counter of in-flight AI node executions per provider and per agent.</summary>
public interface IAiProviderConcurrencyTracker
{
    /// <summary>Non-mutating capacity peek for callers that don't claim a slot (e.g. resume gating).</summary>
    bool HasCapacity(AiSlot slot);

    /// <summary>Atomically check both limits and claim a slot in each. Returns false, claiming neither, if either is full.</summary>
    bool TryEnter(AiSlot slot);

    void Exit(AiSlot slot);
}

public sealed class AiProviderConcurrencyTracker : IAiProviderConcurrencyTracker
{
    // Counted per tier: an agent may share its id with its provider.
    private readonly Dictionary<Guid, int> _providers = new();
    private readonly Dictionary<Guid, int> _agents = new();
    private readonly object _lock = new();

    public bool HasCapacity(AiSlot slot)
    {
        lock (_lock)
        {
            return HasRoom(_providers, slot.ProviderId, slot.ProviderLimit) && HasRoom(_agents, slot.AgentId, slot.AgentLimit);
        }
    }

    public bool TryEnter(AiSlot slot)
    {
        lock (_lock)
        {
            if (!HasCapacity(slot)) return false;
            Add(_providers, slot.ProviderId, 1);
            Add(_agents, slot.AgentId, 1);
            return true;
        }
    }

    public void Exit(AiSlot slot)
    {
        lock (_lock)
        {
            Add(_providers, slot.ProviderId, -1);
            Add(_agents, slot.AgentId, -1);
        }
    }

    private static bool HasRoom(Dictionary<Guid, int> active, Guid id, int limit)
        => limit <= 0 || active.GetValueOrDefault(id) < limit;

    private static void Add(Dictionary<Guid, int> active, Guid id, int delta)
    {
        var count = active.GetValueOrDefault(id) + delta;
        if (count > 0) active[id] = count;
        else active.Remove(id);
    }
}
