using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace ILD.Core.Services.Implementations;

public sealed record AddressFillPreview(
    int Total, IReadOnlyList<AddressFillRepository> Repositories, IReadOnlyList<AddressFillDuplicate> Duplicates, AddressFillUnmapped Unmapped);

public sealed record AddressFillRepository(Guid Id, string Name, string Address, int Items);

public sealed record AddressFillDuplicate(string Address, IReadOnlyList<AddressFillHolder> Repositories);

public sealed record AddressFillHolder(Guid Id, string Name);

/// <summary>The unfinished items no address can be given; <paramref name="Items"/> lists the first of the <paramref name="Total"/>.</summary>
public sealed record AddressFillUnmapped(int Total, IReadOnlyList<AddressFillItem> Items);

public sealed record AddressFillItem(string Id, string Title);

/// <summary>
/// Gives the work items made before addresses existed the address of their repository. The one place that reads the
/// stored repository id as this ILD's own, which only the person who starts it can know to be true (ADR-0057).
/// </summary>
public sealed class RepositoryAddressFill(
    IWorkItemServerClient server, IWorkItemServerOptionsResolver options, IRepositoryAddressBook addressBook, AppDbContext db,
    IWorkItemNotifier notifier, IWorkItemScheduler scheduler)
{
    private const int BatchSize = 200;
    private const int MaxListedUnmapped = 50;

    private sealed record Candidate(RemoteWorkItem Item, Guid RepositoryId, string? Address);

    public async Task<AddressFillPreview> PreviewAsync(CancellationToken ct = default)
    {
        var addresses = await addressBook.ReadAsync(ct);
        var names = await db.Repositories.AsNoTracking().ToDictionaryAsync(r => r.Id, r => r.Name, ct);
        var candidates = await ItemsWithoutAddressAsync(await options.ResolveForRepositoryAsync(null, ct), addresses, ct);
        var fillable = candidates.Where(c => c.Address is not null).ToList();
        // A finished item of a repository deleted since can never be mapped, and needs nobody's attention.
        var unmapped = candidates.Where(c => c.Address is null && c.Item.Status != RemoteWorkItemStatus.Done).ToList();

        return new AddressFillPreview(
            fillable.Count,
            fillable.GroupBy(c => (c.RepositoryId, c.Address))
                .Select(g => new AddressFillRepository(g.Key.RepositoryId, names.GetValueOrDefault(g.Key.RepositoryId, ""), g.Key.Address!, g.Count()))
                .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList(),
            addresses.Shared
                .Select(shared => new AddressFillDuplicate(shared.Key, shared
                    .Select(id => new AddressFillHolder(id, names.GetValueOrDefault(id, "")))
                    .OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase).ToList()))
                .OrderBy(d => d.Address, StringComparer.Ordinal).ToList(),
            new AddressFillUnmapped(
                unmapped.Count, unmapped.Take(MaxListedUnmapped).Select(c => new AddressFillItem(c.Item.Id, c.Item.Title)).ToList()));
    }

    /// <summary>Writes every address the preview counts and returns how many items got one.</summary>
    public async Task<int> WriteAsync(WorkItemActor actor, CancellationToken ct = default)
    {
        var opts = await options.ResolveForRepositoryAsync(null, ct);
        var fills = (await ItemsWithoutAddressAsync(opts, await addressBook.ReadAsync(ct), ct))
            .Where(c => c.Address is not null)
            .Select(c => new RemoteIldDefault(
                c.Item.Id, new RemoteIldBlock { Version = RemoteIldBlock.CurrentVersion, RepositoryAddress = c.Address }, c.RepositoryId));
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

    private async Task<List<Candidate>> ItemsWithoutAddressAsync(WorkItemServerOptions opts, RepositoryAddresses addresses, CancellationToken ct)
        => (await server.ListAsync(opts, status: null, tags: null, ct))
            .Where(w => w.Ild?.RepositoryAddress is null && w.StoredRepositoryId is not null)
            .Select(w => new Candidate(w, w.StoredRepositoryId!.Value, addresses.AddressOf(w.StoredRepositoryId.Value)))
            .ToList();
}
