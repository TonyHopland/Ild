using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace ILD.Data.Stores;

public sealed class StoreHoldingStore(AppDbContext db) : IStoreHoldingStore
{
    public async Task<IReadOnlyList<StoreHolding>> GetAllAsync(CancellationToken ct = default)
        => await db.StoreHoldings.AsNoTracking().ToListAsync(ct);

    public async Task WriteAsync(IReadOnlyList<StoreHolding> save, IReadOnlyList<string> remove, CancellationToken ct = default)
    {
        var keys = save.Select(s => s.Key).Concat(remove).ToList();
        var rows = await db.StoreHoldings.Where(h => keys.Contains(h.Key)).ToDictionaryAsync(h => h.Key, ct);
        foreach (var holding in save)
        {
            if (rows.TryGetValue(holding.Key, out var row)) (row.ReadAt, row.Json) = (holding.ReadAt, holding.Json);
            else db.StoreHoldings.Add(holding);
        }
        db.StoreHoldings.RemoveRange(remove.Where(rows.ContainsKey).Select(k => rows[k]));
        await db.SaveChangesAsync(ct);
    }
}
