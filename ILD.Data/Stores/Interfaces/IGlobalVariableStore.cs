using ILD.Data.Entities;

namespace ILD.Data.Stores.Interfaces;

/// <summary>
/// The instance's global variables. Every write makes the variable's pending
/// requests stale in the same transaction, since each was made against the
/// value the write replaced (ADR-0027, ADR-0048). The requests a write staled are returned
/// to be announced.
/// </summary>
public interface IGlobalVariableStore
{
    /// <summary>Ordered by name.</summary>
    Task<IReadOnlyList<GlobalVariable>> GetAllAsync(CancellationToken ct = default);

    Task<GlobalVariable?> GetAsync(Guid id, CancellationToken ct = default);

    /// <summary>By <see cref="GlobalVariable.NormalizedName"/>; null when there is none.</summary>
    Task<GlobalVariable?> GetByNameAsync(string normalizedName, CancellationToken ct = default);

    Task<IReadOnlyList<Request>> AddAsync(GlobalVariable variable, CancellationToken ct);
    Task<IReadOnlyList<Request>> UpdateAsync(GlobalVariable variable, CancellationToken ct);

    /// <summary>Null when there was no such variable.</summary>
    Task<IReadOnlyList<Request>?> DeleteAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Write <paramref name="value"/> to the variable only while it is as a request found it: its
    /// <see cref="GlobalVariable.UpdatedAt"/> is <paramref name="expectedUpdatedAt"/>, or, when that is null, it does not
    /// exist yet and is created. Nothing is written otherwise.
    /// </summary>
    Task<GlobalVariableWrite> WriteAsync(string name, string value, DateTime? expectedUpdatedAt, CancellationToken ct);
}

/// <param name="Written">False when the variable was no longer as expected.</param>
/// <param name="Staled">The other pending requests for the variable the write made stale.</param>
public sealed record GlobalVariableWrite(bool Written, IReadOnlyList<Request> Staled);
