namespace ILD.Core.Services.Remote;

/// <summary>A work item's AI agent override on this ILD.</summary>
/// <param name="AgentId">The agent it targets, by this ILD's own id.</param>
/// <param name="IsMissing">It targets an agent this ILD does not have, or cannot tell from another one of the same name.</param>
public readonly record struct AiAgentOverride(RemoteAiProviderOverrideMode Mode, Guid? AgentId, bool IsMissing = false)
{
    public static AiAgentOverride None => new(RemoteAiProviderOverrideMode.None, null);
}

/// <summary>
/// The single rule for whether a work item's AI provider override replaces the
/// agent an AI node would otherwise run against. Applied only through
/// <see cref="AiNodeProviderResolver"/>, which the node executor and the remote
/// coordinator share.
/// </summary>
public static class AiProviderOverrideRule
{
    /// <summary>
    /// OverrideAll swaps every AI node; OverrideDefault swaps only nodes that
    /// fell back to the default agent (a node whose tag matched an agent
    /// is left alone). Either way the override is a no-op without a target
    /// agent.
    /// </summary>
    public static bool Applies(AiAgentOverride chosen, bool nodePinsProvider)
        => (chosen.AgentId is not null || chosen.IsMissing) && chosen.Mode switch
        {
            RemoteAiProviderOverrideMode.OverrideAll => true,
            RemoteAiProviderOverrideMode.OverrideDefault => !nodePinsProvider,
            _ => false,
        };
}
