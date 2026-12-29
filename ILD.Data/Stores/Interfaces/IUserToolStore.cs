using ILD.Data.Entities;

namespace ILD.Data.Stores.Interfaces;

public interface IUserToolStore
{
    /// <summary>Ordered by name.</summary>
    Task<IReadOnlyList<UserTool>> GetAllAsync(CancellationToken ct = default);

    Task AddAsync(UserTool tool, CancellationToken ct = default);

    /// <summary>
    /// Applies <paramref name="change"/> to the entry and saves it, again from the entry as it is now when an edit got in
    /// between. Null when there is no such entry, or <paramref name="change"/> answers false, which saves nothing.
    /// </summary>
    Task<UserTool?> ChangeAsync(Guid id, Func<UserTool, bool> change, CancellationToken ct = default);

    /// <summary>Removes the entry and retires what it had installed.</summary>
    Task<bool> DeleteAsync(Guid id, CancellationToken ct = default);

    /// <summary>Records an install no entry took. <see cref="ChangeAsync"/> records the one an entry lets go itself.</summary>
    Task RetireAsync(Guid install, string name, CancellationToken ct = default);

    /// <summary>The retired installs let go at or before <paramref name="before"/> (UTC).</summary>
    Task<IReadOnlyList<Guid>> RetiredBeforeAsync(DateTime before, CancellationToken ct = default);

    /// <summary>Every retired install still recorded.</summary>
    Task<IReadOnlyList<RetiredToolInstall>> GetRetiredAsync(CancellationToken ct = default);

    /// <summary>Drops the records of installs whose zones are gone.</summary>
    Task ForgetRetiredAsync(IReadOnlyCollection<Guid> installs, CancellationToken ct = default);
}
