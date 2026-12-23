using ILD.Core.Services.Implementations.Executors;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;

namespace ILD.Core.Services.Remote;

/// <summary>
/// The single answer to which agent an AI node runs on. Shared by the node
/// executor (which claims the concurrency slot) and the remote coordinator
/// (which peeks capacity before resuming a parked run) so the two cannot drift
/// — if they disagree, runs either strand forever or flap between resume and
/// re-park.
/// </summary>
public static class AiNodeProviderResolver
{
    /// <summary>
    /// The work item's override when <see cref="AiProviderOverrideRule"/> says
    /// it applies (a node whose tag no agent holds counts as falling back to
    /// the default, whether or not a default exists); otherwise the agent
    /// holding the node's tag (compared trimmed and case-insensitively), else
    /// the default agent. Exactly one of the two results is set, and the agent
    /// carries its provider.
    /// </summary>
    public static async Task<(AiAgent? Agent, string? Error)> ResolveAsync(
        IProviderStore store, string? tag, RemoteAiProviderOverrideMode overrideMode, Guid? overrideId)
    {
        var trimmedTag = tag?.Trim();
        var tagged = string.IsNullOrEmpty(trimmedTag) ? null : await store.GetAiAgentByTagAsync(trimmedTag);

        if (AiProviderOverrideRule.Applies(overrideMode, overrideId, nodePinsProvider: tagged is not null))
        {
            var overrideAgent = await store.GetAiAgentByIdAsync(overrideId!.Value);
            return overrideAgent is null
                ? (null, "The work item's agent override names a deleted agent. Pick another agent on the work item, or remove the override.")
                : (overrideAgent, null);
        }

        var agent = tagged ?? await store.GetDefaultAiAgentAsync();
        if (agent is null)
        {
            return (null, string.IsNullOrEmpty(trimmedTag)
                ? "AI node has no agent: no default agent is configured"
                : $"AI node has no agent: no default agent is configured and no agent has tag '{trimmedTag}'");
        }

        return (agent, null);
    }

    /// <summary>As <see cref="ResolveAsync"/>, for an AI node by its stored config.</summary>
    public static async Task<AiAgent?> AgentOfNodeAsync(
        IProviderStore store, string? nodeConfig, RemoteAiProviderOverrideMode overrideMode, Guid? overrideId)
        => (await ResolveAsync(store, NodeConfig.Parse<NodeConfig.Ai>(nodeConfig).AiProviderTag, overrideMode, overrideId)).Agent;
}
