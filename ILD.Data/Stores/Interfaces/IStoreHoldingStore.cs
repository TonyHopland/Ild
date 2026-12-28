using ILD.Data.Entities;

namespace ILD.Data.Stores.Interfaces;

public interface IStoreHoldingStore
{
    Task<IReadOnlyList<StoreHolding>> GetAllAsync(CancellationToken ct = default);

    /// <summary>Adds or replaces the rows in <paramref name="save"/> and deletes those keyed in <paramref name="remove"/>.</summary>
    Task WriteAsync(IReadOnlyList<StoreHolding> save, IReadOnlyList<string> remove, CancellationToken ct = default);
}
