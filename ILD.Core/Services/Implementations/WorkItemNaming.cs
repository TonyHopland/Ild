using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Stores.Interfaces;

namespace ILD.Core.Services.Implementations;

/// <summary>An edit chose an AI agent a work item cannot name. The message is for the person who made it.</summary>
public sealed class AiAgentNameException(string message) : InvalidOperationException(message);

/// <summary>The changes to a work item that change what its Ild block says; null leaves a field as it is.</summary>
/// <param name="AgentId">The AI agent the override targets, by this ILD's id; <see cref="Guid.Empty"/> for none.</param>
internal sealed record WorkItemNamedChanges(
    IReadOnlyList<string>? Tags = null, RemoteAiProviderOverrideMode? OverrideMode = null, Guid? AgentId = null, Guid? RepositoryId = null)
{
    public bool Any => Tags is not null || OverrideMode is not null || AgentId is not null || RepositoryId is not null;
}

/// <summary>
/// What this ILD writes about a work item's repository, loop and AI agent: their address and names, which are what every ILD
/// goes by (ADR-0057, ADR-0058). Every write of a loop's name to an item starts here.
/// </summary>
internal sealed class WorkItemNaming(
    IWorkItemServerClient server, IWorkItemServerOptionsResolver options, IProviderStore providers, IRepositoryAddressBook addressBook, ILocalNameBook nameBook)
{
    public const int MaxAttempts = 5;

    /// <summary>The address a work item names the repository by; throws <see cref="RepositoryAddressException"/> when none is the repository's alone.</summary>
    public async Task<string> AddressOfAsync(Guid repositoryId)
    {
        var addresses = await addressBook.ReadAsync();
        if (addresses.AddressOf(repositoryId) is not { } address)
        {
            if (await providers.GetRepositoryByIdAsync(repositoryId) is null)
                throw new InvalidOperationException("Repository not found");
            throw new RepositoryAddressException(
                "The repository has no address, so a work item cannot name it. Give it a clone URL with a host and a path under Settings → Repositories.");
        }
        if (addresses.Matches(address).Count > 1)
            throw new RepositoryAddressException(
                $"Several repositories have the address {address}, so a work item cannot name one of them. Leave it on one of them under Settings → Repositories.");
        return address;
    }

    /// <summary>Whether an item with these tags can be queued here, and the loop's name to store when it is; null when several loops match.</summary>
    public async Task<(bool CanQueue, string? LoopName)> LoopToQueueWithAsync(IReadOnlyList<string> tags)
    {
        var loops = (await nameBook.ReadAsync()).LoopsTagged(tags);
        return (loops.Count > 0, OnlyName(loops));
    }

    /// <summary>
    /// Has the item name its loop before it is queued: the name it has stays, otherwise it gets the one its tags match, or none when they
    /// match several. Throws <see cref="LoopRequiredException"/> when there is neither, having written nothing.
    /// </summary>
    public async Task RequireLoopAsync(WorkItemActor actor, string workItemId)
    {
        var opts = await options.ResolveForWorkItemAsync(workItemId);
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            if (await server.GetAsync(opts, workItemId) is not { } item || item.Ild?.LoopName is not null) return;
            var (canQueue, loopName) = await LoopToQueueWithAsync(item.Tags);
            if (!canQueue) throw new LoopRequiredException();
            if (loopName is null) return;
            var fill = new RemoteIldDefault(
                workItemId, new RemoteIldBlock { Version = RemoteIldBlock.CurrentVersion, LoopName = loopName }, ExpectedTags: item.Tags);
            // Nothing written: the tags or the name changed since the read.
            if (await server.WriteIldDefaultsAsync(opts, [fill], actor) > 0) return;
        }
    }

    /// <summary>Throws when a work item cannot name this agent.</summary>
    public async Task CheckAgentAsync(Guid agentId) => AgentName(await nameBook.ReadAsync(), agentId);

    /// <summary>
    /// Completes <paramref name="request"/> with <paramref name="changes"/>: the fields that differ from the item as read, and with them
    /// the whole block saying the same by name, provided the block is still the one read. What the item has already is sent neither
    /// way, so the stored ids do not flip between the ids of the ILDs that edit it.
    /// </summary>
    public async Task CompleteAsync(RemoteUpdateWorkItemRequest request, RemoteWorkItem current, WorkItemNamedChanges changes)
    {
        var block = RemoteIldBlock.ToReplace(current.Ild);
        var names = changes.Tags is not null || changes.AgentId is not null ? await nameBook.ReadAsync() : null;

        var moves = changes.RepositoryId is not null && changes.RepositoryId != current.RepositoryId;
        request.RepositoryId = moves ? changes.RepositoryId : null;
        if (moves) block.RepositoryAddress = await AddressOfAsync(changes.RepositoryId!.Value);

        var retags = changes.Tags is not null && !changes.Tags.SequenceEqual(current.Tags);
        request.Tags = retags ? changes.Tags : null;
        if (changes.Tags is not null) block.LoopName = LoopNameAfter(names!, current, changes.Tags);

        var (mode, agentId, agentName) = OverrideAfter(names, current, changes);
        var overrides = mode != current.AiProviderOverride || agentId != current.StoredAiProviderOverrideId || agentName != current.Ild?.AgentName;
        request.AiProviderOverride = overrides ? mode : null;
        request.AiProviderOverrideId = overrides ? agentId : null;
        block.AgentName = agentName;

        // Sent with every such change, also when it says the same: the server takes one that comes without a block for an older ILD's.
        var writes = moves || block.LoopName != current.Ild?.LoopName || agentName != current.Ild?.AgentName
            || ((retags || overrides) && current.Ild is not null);
        request.Ild = writes ? block : null;
        request.ExpectedIld = writes ? current.Ild : null;
        request.ExpectNoIld = writes && current.Ild is null;
    }

    private static string? LoopNameAfter(LocalNames names, RemoteWorkItem current, IReadOnlyList<string> tags)
    {
        var stored = current.Ild?.LoopName;
        var loops = names.LoopsTagged(tags);
        // The tag of a loop this ILD lacks changes nothing it can match, yet taking it off is taking that loop off.
        var takenOff = HasTag(current.Tags, stored) && !HasTag(tags, stored);
        var sameLoops = names.LoopsTagged(current.Tags).Select(l => l.Id).ToHashSet().SetEquals(loops.Select(l => l.Id));
        return stored is not null && sameLoops && !takenOff ? stored : OnlyName(loops);
    }

    private static bool HasTag(IReadOnlyList<string> tags, string? name) => name is not null && tags.Any(tag => LocalNames.Same(tag, name));

    private static string? OnlyName(IReadOnlyList<LocalName> loops) => loops is [var only] ? only.Name.Trim() : null;

    private static (RemoteAiProviderOverrideMode Mode, Guid? AgentId, string? AgentName) OverrideAfter(
        LocalNames? names, RemoteWorkItem current, WorkItemNamedChanges changes)
    {
        var kept = (changes.OverrideMode ?? current.AiProviderOverride, current.StoredAiProviderOverrideId, current.Ild?.AgentName);
        if (changes.OverrideMode is null && changes.AgentId is null) return kept;
        if (kept.Item1 == RemoteAiProviderOverrideMode.None || changes.AgentId == Guid.Empty) return (kept.Item1, null, null);
        if (changes.AgentId is not { } chosen || (chosen == current.AiProviderOverrideId && current.Ild?.AgentName is not null)) return kept;
        return (kept.Item1, chosen, AgentName(names!, chosen));
    }

    private static string AgentName(LocalNames names, Guid agentId)
    {
        if (names.Agent(agentId) is not { } agent)
            throw new AiAgentNameException("The chosen AI agent does not exist. Choose another one.");
        if (names.AgentsNamed(agent.Name).Count > 1)
            throw new AiAgentNameException($"Several AI agents are named \"{agent.Name}\", so a work item cannot name one of them. Rename all but one of them.");
        return agent.Name.Trim();
    }
}
