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

    Task<bool> DeleteAsync(Guid id, CancellationToken ct = default);
}
