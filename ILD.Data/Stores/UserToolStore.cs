using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace ILD.Data.Stores;

public sealed class UserToolStore(AppDbContext db) : IUserToolStore
{
    public async Task<IReadOnlyList<UserTool>> GetAllAsync(CancellationToken ct = default)
        => (await db.UserTools.AsNoTracking().ToListAsync(ct)).OrderBy(t => t.Name, StringComparer.Ordinal).ToList();

    public async Task AddAsync(UserTool tool, CancellationToken ct = default)
    {
        db.UserTools.Add(tool);
        await db.SaveChangesAsync(ct);
    }

    public async Task<UserTool?> ChangeAsync(Guid id, Func<UserTool, bool> change, CancellationToken ct = default)
    {
        while (true)
        {
            db.ChangeTracker.Clear();
            var tool = await db.UserTools.FirstOrDefaultAsync(t => t.Id == id, ct);
            if (tool is null || !change(tool)) return null;
            try
            {
                await db.SaveChangesAsync(ct);
                return tool;
            }
            catch (DbUpdateConcurrencyException)
            {
            }
        }
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
        => await db.UserTools.Where(t => t.Id == id).ExecuteDeleteAsync(ct) > 0;
}
