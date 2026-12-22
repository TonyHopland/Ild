using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;

namespace ILD.Core.Services.Implementations;

/// <summary>An agent as a launch uses it, and the lease that keeps it and its provider from being deleted meanwhile.</summary>
public sealed record AiAgentLaunch(AiAgent Agent, IDisposable? Lease) : IDisposable
{
    private static readonly TimeSpan Retry = TimeSpan.FromMilliseconds(20);

    /// <summary>
    /// <paramref name="picked"/> as stored now, leased on the provider it is under; null when it has been deleted.
    /// It is read again after the lease is taken, so a move in between is followed.
    /// </summary>
    public static async Task<AiAgentLaunch?> BeginAsync(
        IProviderStore store, IAiUsageLeases? leases, AiAgent picked, CancellationToken ct = default)
    {
        if (leases is null) return new(picked, null);
        while (true)
        {
            var agent = await store.ReadAiAgentAsync(picked.Id);
            if (agent is null) return null;
            if (leases.TryUse(agent.Id, agent.AiProviderId) is not { } lease)
            {
                // A delete holds it, and is over in a moment: the next read says how it went.
                await Task.Delay(Retry, ct);
                continue;
            }
            AiAgent? current = null;
            var kept = false;
            try
            {
                current = await store.ReadAiAgentAsync(picked.Id);
                kept = current?.AiProviderId == agent.AiProviderId;
            }
            finally
            {
                if (!kept) lease.Dispose();
            }
            if (kept) return new(current!, lease);
        }
    }

    public void Dispose() => Lease?.Dispose();
}
