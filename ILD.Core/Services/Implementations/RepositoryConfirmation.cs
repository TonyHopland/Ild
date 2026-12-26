using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace ILD.Core.Services.Implementations;

/// <summary>Which repository a work item belongs to that stores only the id of one (ADR-0057).</summary>
/// <param name="SuggestedRepositoryId">This ILD's repository with that id, which on an item another ILD made is another repository.</param>
/// <param name="OtherItems">How many other items store the same id and no address, and get the same answer.</param>
/// <param name="OtherIlds">Whether the WorkItem server knows another ILD, which may be the one that has the repository.</param>
public sealed record RepositoryQuestion(Guid? SuggestedRepositoryId, int OtherItems, bool OtherIlds, IReadOnlyList<RepositoryChoice> Repositories);

/// <param name="Address">Null when the repository has none, so that no item can name it.</param>
public sealed record RepositoryChoice(Guid Id, string Name, string? Address);

/// <summary>The work item has a repository address, or no repository at all, so there is nothing to confirm.</summary>
public sealed class NoRepositoryQuestionException() : Exception("The work item does not wait for its repository to be confirmed.");

/// <summary>
/// Gives the work items that store one repository id and no address the address of the repository a person says they belong to,
/// and the names of their loop and AI agent. The one place that takes the stored ids and tags as meant for this ILD, which
/// only a person can know to be true (ADR-0057, ADR-0058).
/// </summary>
public sealed class RepositoryConfirmation(
    IWorkItemServerClient server, IWorkItemServerOptionsResolver options, IProviderStore providers, IRepositoryAddressBook addressBook,
    ILocalNameBook nameBook, AppDbContext db, IWorkItemNotifier notifier, IWorkItemScheduler scheduler)
{
    private const int BatchSize = 200;

    private readonly WorkItemNaming _naming = new(server, options, providers, addressBook, nameBook);

    /// <summary>Null when there is no such item; throws <see cref="NoRepositoryQuestionException"/> when it is not asked about.</summary>
    public async Task<RepositoryQuestion?> AskAsync(string workItemId, CancellationToken ct = default)
    {
        var opts = await options.ResolveForRepositoryAsync(null, ct);
        if (await SameRepositoryAsync(opts, workItemId, ct) is not { } items) return null;

        var addresses = await addressBook.ReadAsync(ct);
        var repositories = (await db.Repositories.AsNoTracking().Select(r => new { r.Id, r.Name }).ToListAsync(ct))
            .Select(r => new RepositoryChoice(r.Id, r.Name, addresses.AddressOf(r.Id)))
            .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
        return new RepositoryQuestion(
            repositories.FirstOrDefault(r => r.Id == items[0].StoredRepositoryId && r.Address is not null)?.Id,
            items.Count - 1,
            (await server.ListInstancesAsync(opts, ct)).Any(i => !i.IsYou),
            repositories);
    }

    /// <summary>The address items get when this repository is chosen; throws <see cref="InvalidOperationException"/> when they cannot name it.</summary>
    public Task<string> AddressOfAsync(Guid repositoryId) => _naming.AddressOfAsync(repositoryId);

    /// <summary>
    /// Writes the address to the item and every other one with its stored repository id and no address, and returns how many got something.
    /// Null and <see cref="NoRepositoryQuestionException"/> as in <see cref="AskAsync"/>.
    /// </summary>
    public async Task<int?> ConfirmAsync(string workItemId, Guid repositoryId, string address, WorkItemActor actor, CancellationToken ct = default)
    {
        var opts = await options.ResolveForRepositoryAsync(null, ct);
        if (await SameRepositoryAsync(opts, workItemId, ct) is not { } items) return null;

        var names = await nameBook.ReadAsync(ct);
        var matches = (await addressBook.ReadAsync(ct)).Matches(address);
        // Where several repositories have the address, the stored id has to name the chosen one or another of them.
        Guid? chosen = matches.Count > 1 && !matches.Contains(items[0].StoredRepositoryId!.Value) ? repositoryId : null;
        var written = 0;
        try
        {
            foreach (var batch in items.Select(item => Fill(item, address, chosen, names)).Chunk(BatchSize))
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
    }

    private async Task<List<RemoteWorkItem>?> SameRepositoryAsync(WorkItemServerOptions opts, string workItemId, CancellationToken ct)
    {
        var all = await server.ListAsync(opts, status: null, tags: null, ct);
        if (all.FirstOrDefault(w => w.Id == workItemId) is not { } asked) return null;
        if (asked.Ild?.RepositoryAddress is not null || asked.StoredRepositoryId is not { } repositoryId) throw new NoRepositoryQuestionException();
        return all.Where(w => w.Ild?.RepositoryAddress is null && w.StoredRepositoryId == repositoryId).ToList();
    }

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
