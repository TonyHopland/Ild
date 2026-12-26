using ILD.Core.Services.Interfaces;

namespace ILD.Core.Services.Remote;

/// <summary>What the repository address, loop name and agent name a work item stores mean on this ILD.</summary>
public static class WorkItemMatch
{
    /// <summary>Whether <see cref="Apply"/> looks at a loop or an agent for this item; for none, reading them can be left out.</summary>
    public static bool ReadsNames(RemoteWorkItem item) => IsQueued(item) || PinsAgent(item);

    /// <summary>Sets what the item says about this ILD: its repository, its AI agent and why this ILD cannot start it.</summary>
    public static void Apply(RemoteWorkItem item, RepositoryAddresses addresses, LocalNames names)
    {
        (item.RepositoryId, var block) = Repository(addresses, item.Ild?.RepositoryAddress, item.StoredRepositoryId);
        item.AiProviderOverrideId = AgentOf(item, names);
        item.StartBlock = block ?? (IsQueued(item) ? BlockOfQueued(item, names) : null);
    }

    /// <summary>The brief of an item with the repository this ILD finds for it.</summary>
    public static RemoteWorkItemBrief Brief(RemoteWorkItemBrief brief, RepositoryAddresses addresses) => brief with
    {
        RepositoryId = Repository(addresses, brief.RepositoryAddress, brief.RepositoryId).RepositoryId,
        UnconfirmedRepositoryId = brief.RepositoryAddress is null ? brief.RepositoryId : null,
    };

    public static (Guid? RepositoryId, WorkItemStartBlock? StartBlock) Repository(RepositoryAddresses addresses, string? address, Guid? storedId)
    {
        if (address is null)
            return (null, storedId is null ? null : new WorkItemStartBlock(WorkItemStartBlockKind.NoRepositoryAddress));
        return addresses.Matches(address) switch
        {
            [var only] => (only, null),
            // The stored id chooses between those that match, and never matches on its own.
            var several when storedId is { } id && several.Contains(id) => (id, null),
            [] => (null, new WorkItemStartBlock(WorkItemStartBlockKind.MissingRepository, address)),
            _ => (null, new WorkItemStartBlock(WorkItemStartBlockKind.SeveralRepositoriesMatch, address)),
        };
    }

    /// <summary>The one loop an item runs, by its stored name alone, or why there is none.</summary>
    public static (LocalName? Loop, WorkItemStartBlock? StartBlock) Loop(LocalNames names, string? loopName, IReadOnlyList<string> tags)
    {
        if (loopName is null)
            return (null, new WorkItemStartBlock(names.LoopsTagged(tags).Count > 1 ? WorkItemStartBlockKind.SeveralLoopsMatch : WorkItemStartBlockKind.NoLoopSet));
        return names.LoopsNamed(loopName) switch
        {
            [var only] => (only, null),
            [] => (null, new WorkItemStartBlock(WorkItemStartBlockKind.MissingLoop, loopName)),
            _ => (null, new WorkItemStartBlock(WorkItemStartBlockKind.SeveralLoopsMatch, loopName)),
        };
    }

    private static WorkItemStartBlock? BlockOfQueued(RemoteWorkItem item, LocalNames names)
    {
        if (item.Ild?.RepositoryAddress is null && item.StoredRepositoryId is null)
            return new WorkItemStartBlock(WorkItemStartBlockKind.NoRepositorySet);
        if (Loop(names, item.Ild?.LoopName, item.Tags).StartBlock is { } loopBlock)
            return loopBlock;
        if (!PinsAgent(item) || item.AiProviderOverrideId is not null)
            return null;
        // Choosing an agent whose name is shared is refused, so an item that only stores its id is told of the name.
        var agentName = item.Ild?.AgentName
            ?? (item.StoredAiProviderOverrideId is { } stored && names.Agent(stored) is { } pinned && names.AgentsNamed(pinned.Name).Count > 1
                ? pinned.Name
                : null);
        return new WorkItemStartBlock(
            agentName is not null && names.AgentsNamed(agentName).Count > 1 ? WorkItemStartBlockKind.SeveralAgentsMatch : WorkItemStartBlockKind.MissingAgent,
            agentName);
    }

    private static Guid? AgentOf(RemoteWorkItem item, LocalNames names)
    {
        if (!PinsAgent(item)) return null;
        if (item.Ild?.AgentName is { } name)
            return names.AgentsNamed(name) is [var only] ? only.Id : null;
        // A run started before items stored the agent's name goes on with the agent it was started with.
        return IsInProgress(item) && item.StoredAiProviderOverrideId is { } stored ? names.Agent(stored)?.Id : null;
    }

    private static bool PinsAgent(RemoteWorkItem item)
        => item.AiProviderOverride != RemoteAiProviderOverrideMode.None && (item.Ild?.AgentName is not null || item.StoredAiProviderOverrideId is not null);

    private static bool IsQueued(RemoteWorkItem item) => item.Status is RemoteWorkItemStatus.WorkQueue or RemoteWorkItemStatus.Ready;

    internal static bool IsInProgress(RemoteWorkItem item)
        => item.Status is RemoteWorkItemStatus.Running or RemoteWorkItemStatus.HumanFeedback or RemoteWorkItemStatus.WaitingForIld;
}
