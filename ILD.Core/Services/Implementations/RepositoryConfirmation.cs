using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace ILD.Core.Services.Implementations;

/// <summary>Which repository a work item belongs to whose address no repository here has, or that stores only the id of one (ADR-0057).</summary>
/// <param name="Address">The address the item has, which the answer replaces; null when it has none.</param>
/// <param name="SuggestedRepositoryId">
/// This ILD's repository with the stored id, which on an item another ILD made is another repository. Null for an item with an address.
/// </param>
/// <param name="OtherItems">How many other items get the same answer: those with the same address, or with the same id and no address.</param>
/// <param name="OtherIlds">Whether the WorkItem server knows another ILD, which may be the one that has the repository.</param>
public sealed record RepositoryQuestion(
    string? Address, Guid? SuggestedRepositoryId, int OtherItems, bool OtherIlds, IReadOnlyList<RepositoryChoice> Repositories);

/// <param name="Address">Null when the repository has none, so that no item can name it.</param>
public sealed record RepositoryChoice(Guid Id, string Name, string? Address);

/// <summary>The work item names a repository here, or no repository at all, or no longer the address the answer is about.</summary>
public sealed class NoRepositoryQuestionException(string message = "The work item does not wait for its repository to be confirmed.")
    : Exception(message);

/// <summary>
/// Gives work items the address of the repository a person says they belong to. Those that store one repository id and no address
/// also get the names of their loop and AI agent: the one place that takes the stored ids and tags as meant for this ILD, which only a
/// person can know to be true (ADR-0057, ADR-0058). Those that name an address no repository here has get nothing but the new one.
/// </summary>
public sealed class RepositoryConfirmation(
    IWorkItemServerClient server, IWorkItemServerOptionsResolver options, IProviderStore providers, IRepositoryAddressBook addressBook,
    ILocalNameBook nameBook, AppDbContext db, IWorkItemNotifier notifier, IWorkItemScheduler scheduler)
{
    private const int BatchSize = 200;

    private readonly WorkItemNaming _naming = new(server, options, providers, addressBook, nameBook);

    /// <summary>The items one answer is for, the asked one among them, and the address they have in common; null when they have none.</summary>
    private sealed record Asked(RemoteWorkItem Item, string? Address, List<RemoteWorkItem> Items);

    /// <summary>Null when there is no such item; throws <see cref="NoRepositoryQuestionException"/> when it is not asked about.</summary>
    public async Task<RepositoryQuestion?> AskAsync(string workItemId, CancellationToken ct = default)
    {
        var opts = await options.ResolveForRepositoryAsync(null, ct);
        var addresses = await addressBook.ReadAsync(ct);
        if (await AskedAsync(opts, addresses, workItemId, ct) is not { } asked) return null;

        var repositories = (await db.Repositories.AsNoTracking().Select(r => new { r.Id, r.Name }).ToListAsync(ct))
            .Select(r => new RepositoryChoice(r.Id, r.Name, addresses.AddressOf(r.Id)))
            .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
        return new RepositoryQuestion(
            asked.Address,
            asked.Address is null
                ? repositories.FirstOrDefault(r => r.Id == asked.Item.StoredRepositoryId && r.Address is not null)?.Id
                : null,
            asked.Items.Count(w => w.Id != workItemId),
            (await server.ListInstancesAsync(opts, ct)).Any(i => !i.IsYou),
            repositories);
    }

    /// <summary>The address items get when this repository is chosen; throws <see cref="InvalidOperationException"/> when they cannot name it.</summary>
    public Task<string> AddressOfAsync(Guid repositoryId) => _naming.AddressOfAsync(repositoryId);

    /// <summary>
    /// Writes the address to every item <see cref="AskAsync"/> counted, and returns how many got something.
    /// <paramref name="replaced"/> is the address the person was shown, null for an item without one.
    /// Null and <see cref="NoRepositoryQuestionException"/> as in <see cref="AskAsync"/>.
    /// </summary>
    public async Task<int?> ConfirmAsync(
        string workItemId, Guid repositoryId, string address, string? replaced, WorkItemActor actor, CancellationToken ct = default)
    {
        var opts = await options.ResolveForRepositoryAsync(null, ct);
        var addresses = await addressBook.ReadAsync(ct);
        if (await AskedAsync(opts, addresses, workItemId, ct) is not { } asked) return null;
        if (asked.Address != replaced)
            throw new NoRepositoryQuestionException("The work item's address changed meanwhile, so nothing was written. Open it again.");

        var names = await nameBook.ReadAsync(ct);
        var several = addresses.Matches(address).Count > 1;
        var written = 0;
        try
        {
            foreach (var batch in asked.Items.Select(Answer).Chunk(BatchSize))
                written += await server.WriteIldDefaultsAsync(opts, batch, actor, ct);
        }
        finally
        {
            if (written > 0)
            {
                await notifier.WorkItemBoardReorderedAsync(null);
                scheduler.Pulse();
            }
        }
        return written;

        RemoteIldDefault Answer(RemoteWorkItem item)
        {
            // Where several repositories have the address, the stored id is what names the chosen one.
            Guid? chosen = several && item.StoredRepositoryId != repositoryId ? repositoryId : null;
            return replaced is null ? Fill(item, address, chosen, names) : Replace(item, address, chosen);
        }
    }

    private async Task<Asked?> AskedAsync(
        WorkItemServerOptions opts, RepositoryAddresses addresses, string workItemId, CancellationToken ct)
    {
        var all = await server.ListAsync(opts, status: null, tags: null, ct);
        if (all.FirstOrDefault(w => w.Id == workItemId) is not { } item) return null;
        if (item.Ild?.RepositoryAddress is { } stored)
        {
            if (addresses.Matches(stored).Count > 0) throw new NoRepositoryQuestionException();
            var old = RepositoryAddress.Normalize(stored);
            // An address ILD cannot read has no normalised form, and is the same only as the very same text.
            var sharing = all.Where(w => w.Ild?.RepositoryAddress is { } other
                && (other == stored || (old is not null && RepositoryAddress.Normalize(other) == old))
                && w.Claim?.IsHeldElsewhere != true);
            return new Asked(item, stored, sharing.ToList());
        }
        if (item.StoredRepositoryId is not { } repositoryId) throw new NoRepositoryQuestionException();
        return new Asked(item, null, all.Where(w => w.Ild?.RepositoryAddress is null && w.StoredRepositoryId == repositoryId).ToList());
    }

    private static RemoteIldDefault Replace(RemoteWorkItem item, string address, Guid? repositoryId) => new(
        item.Id,
        new RemoteIldBlock { Version = RemoteIldBlock.CurrentVersion, RepositoryAddress = address },
        RepositoryId: repositoryId,
        ReplacedRepositoryAddress: item.Ild!.RepositoryAddress);

    private static RemoteIldDefault Fill(RemoteWorkItem item, string address, Guid? repositoryId, LocalNames names)
    {
        var (loopName, agentName) = (LoopNameFor(item, names), AgentNameFor(item, names));
        return new RemoteIldDefault(
            item.Id,
            new RemoteIldBlock { Version = RemoteIldBlock.CurrentVersion, RepositoryAddress = address, LoopName = loopName, AgentName = agentName },
            item.StoredRepositoryId,
            loopName is null ? null : item.Tags,
            agentName is null ? null : item.StoredAiProviderOverrideId,
            repositoryId);
    }

    /// <summary>Also of an item in progress: its run does not need the name, but the item does once it is back in Ready.</summary>
    private static string? LoopNameFor(RemoteWorkItem item, LocalNames names)
        => item.Ild?.LoopName is null && item.Status is not (RemoteWorkItemStatus.Backlog or RemoteWorkItemStatus.Done)
            && names.LoopsTagged(item.Tags) is [var only]
            ? only.Name.Trim()
            : null;

    private static string? AgentNameFor(RemoteWorkItem item, LocalNames names)
        => item.AiProviderOverride != RemoteAiProviderOverrideMode.None && item.Ild?.AgentName is null
            && item.StoredAiProviderOverrideId is { } id && names.Agent(id) is { } agent && names.AgentsNamed(agent.Name).Count == 1
            ? agent.Name.Trim()
            : null;
}
