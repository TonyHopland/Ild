using System.Text.Json;
using ILD.Core.Services.RunHosts.Tools;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Core.Services.Implementations;

/// <summary>What the toolchain store held, in ILD's database.</summary>
public sealed class SavedStoreHoldings(IServiceScopeFactory scopes) : IStoreHoldings
{
    private sealed record Content(IReadOnlyList<HeldItem> Items, long? OtherBytes, bool Cut);

    public async Task<IReadOnlyList<HeldStore>> ReadAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        return Read(await scope.ServiceProvider.GetRequiredService<IStoreHoldingStore>().GetAllAsync(ct));
    }

    public static IReadOnlyList<HeldStore> Read(IEnumerable<StoreHolding> rows)
        => [.. rows.Select(row =>
        {
            var content = JsonSerializer.Deserialize<Content>(row.Json)!;
            return new HeldStore(row.Key, new DateTimeOffset(DateTime.SpecifyKind(row.ReadAt, DateTimeKind.Utc)), content.Items, content.OtherBytes, content.Cut);
        })];

    public async Task WriteAsync(IReadOnlyList<HeldStore> save, IReadOnlyList<string> remove, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var rows = save.Where(s => s.Key.Length <= StoreHolding.MaxKeyLength).Select(s => new StoreHolding
        {
            Key = s.Key,
            ReadAt = s.ReadAt.UtcDateTime,
            Json = JsonSerializer.Serialize(new Content(s.Items, s.OtherBytes, s.Cut)),
        }).ToList();
        await scope.ServiceProvider.GetRequiredService<IStoreHoldingStore>().WriteAsync(rows, remove, ct);
    }
}
