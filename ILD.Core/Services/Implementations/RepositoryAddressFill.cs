using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace ILD.Core.Services.Implementations;

/// <param name="Total">How many items get anything: an address, a loop or an agent.</param>
/// <param name="WithoutLoop">The queued items that name no loop and get none, since their tags match none or several here.</param>
public sealed record AddressFillPreview(
    int Total, IReadOnlyList<AddressFillRepository> Repositories, IReadOnlyList<AddressFillDuplicate> Duplicates, AddressFillItems Unmapped,
    IReadOnlyList<AddressFillName> Loops, IReadOnlyList<AddressFillName> Agents, AddressFillItems WithoutLoop);

public sealed record AddressFillRepository(Guid Id, string Name, string Address, int Items);

public sealed record AddressFillDuplicate(string Address, IReadOnlyList<AddressFillHolder> Repositories);

public sealed record AddressFillHolder(Guid Id, string Name);

/// <summary>A loop or an AI agent, and how many items get its name.</summary>
public sealed record AddressFillName(string Name, int Items);

/// <summary><paramref name="Items"/> lists the first of the <paramref name="Total"/>.</summary>
public sealed record AddressFillItems(int Total, IReadOnlyList<AddressFillItem> Items);

public sealed record AddressFillItem(string Id, string Title);

/// <summary>
/// Gives the work items made before addresses and names existed the address of their repository and the names of their loop
/// and AI agent. The one place that reads the stored ids and tags as meant for this ILD, which only the person who starts it
/// can know to be true (ADR-0057, ADR-0058).
/// </summary>
public sealed class RepositoryAddressFill(
    IWorkItemServerClient server, IWorkItemServerOptionsResolver options, IRepositoryAddressBook addressBook, ILocalNameBook nameBook, AppDbContext db,
    IWorkItemNotifier notifier, IWorkItemScheduler scheduler)
{
    private const int BatchSize = 200;
    private const int MaxListed = 50;

    /// <summary>What an item gets; null for what it has already or cannot get.</summary>
    private sealed record Candidate(RemoteWorkItem Item, string? Address, string? LoopName, string? AgentName)
    {
        public bool GetsAnything => Address is not null || LoopName is not null || AgentName is not null;

        public bool LacksAddress => Item.Ild?.RepositoryAddress is null && Item.StoredRepositoryId is not null;
    }

    public async Task<AddressFillPreview> PreviewAsync(CancellationToken ct = default)
    {
        var addresses = await addressBook.ReadAsync(ct);
        var names = await db.Repositories.AsNoTracking().ToDictionaryAsync(r => r.Id, r => r.Name, ct);
        var candidates = await CandidatesAsync(await options.ResolveForRepositoryAsync(null, ct), addresses, ct);

        return new AddressFillPreview(
            candidates.Count(c => c.GetsAnything),
            candidates.Where(c => c.Address is not null)
                .GroupBy(c => (RepositoryId: c.Item.StoredRepositoryId!.Value, c.Address))
                .Select(g => new AddressFillRepository(g.Key.RepositoryId, names.GetValueOrDefault(g.Key.RepositoryId, ""), g.Key.Address!, g.Count()))
                .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList(),
            addresses.Shared
                .Select(shared => new AddressFillDuplicate(shared.Key, shared
                    .Select(id => new AddressFillHolder(id, names.GetValueOrDefault(id, "")))
                    .OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase).ToList()))
                .OrderBy(d => d.Address, StringComparer.Ordinal).ToList(),
            // A finished item of a repository deleted since can never be mapped, and needs nobody's attention.
            Listed(candidates.Where(c => c.LacksAddress && c.Address is null && c.Item.Status != RemoteWorkItemStatus.Done)),
            Counted(candidates.Select(c => c.LoopName)),
            Counted(candidates.Select(c => c.AgentName)),
            Listed(candidates.Where(c => c.Item.Ild?.LoopName is null && c.LoopName is null
                && c.Item.Status is RemoteWorkItemStatus.WorkQueue or RemoteWorkItemStatus.Ready)));
    }

    /// <summary>Writes everything the preview counts and returns how many items got something.</summary>
    public async Task<int> WriteAsync(WorkItemActor actor, CancellationToken ct = default)
    {
        var opts = await options.ResolveForRepositoryAsync(null, ct);
        var fills = (await CandidatesAsync(opts, await addressBook.ReadAsync(ct), ct))
            .Where(c => c.GetsAnything)
            .Select(c => new RemoteIldDefault(
                c.Item.Id,
                new RemoteIldBlock
                {
                    Version = RemoteIldBlock.CurrentVersion,
                    RepositoryAddress = c.Address,
                    LoopName = c.LoopName,
                    AgentName = c.AgentName,
                },
                c.Address is null ? null : c.Item.StoredRepositoryId,
                c.LoopName is null ? null : c.Item.Tags,
                c.AgentName is null ? null : c.Item.StoredAiProviderOverrideId));
        var written = 0;
        try
        {
            foreach (var batch in fills.Chunk(BatchSize))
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

    private async Task<List<Candidate>> CandidatesAsync(WorkItemServerOptions opts, RepositoryAddresses addresses, CancellationToken ct)
    {
        var names = await nameBook.ReadAsync(ct);
        return (await server.ListAsync(opts, status: null, tags: null, ct))
            .Select(w => new Candidate(
                w,
                w.Ild?.RepositoryAddress is null && w.StoredRepositoryId is { } repository ? addresses.AddressOf(repository) : null,
                LoopNameFor(w, names),
                AgentNameFor(w, names)))
            .ToList();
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

    private static List<AddressFillName> Counted(IEnumerable<string?> names)
        => names.OfType<string>().GroupBy(name => name).Select(g => new AddressFillName(g.Key, g.Count()))
            .OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase).ToList();

    private static AddressFillItems Listed(IEnumerable<Candidate> candidates)
    {
        var all = candidates.ToList();
        return new AddressFillItems(all.Count, all.Take(MaxListed).Select(c => new AddressFillItem(c.Item.Id, c.Item.Title)).ToList());
    }
}
