using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace ILD.Data.Stores;

public sealed class UserToolStore(AppDbContext db, TimeProvider? time = null) : IUserToolStore
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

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
            if (tool is null) return null;
            var before = tool.InstallId;
            if (!change(tool)) return null;
            // Saved with the change, so that no stop of ILD loses track of the zone it no longer wants.
            if (before is { } replaced && tool.InstallId != replaced) Retire(replaced, tool.Name);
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
    {
        while (true)
        {
            db.ChangeTracker.Clear();
            var tool = await db.UserTools.FirstOrDefaultAsync(t => t.Id == id, ct);
            if (tool is null) return false;
            if (tool.InstallId is { } install) Retire(install, tool.Name);
            db.UserTools.Remove(tool);
            try
            {
                await db.SaveChangesAsync(ct);
                return true;
            }
            catch (DbUpdateConcurrencyException)
            {
            }
        }
    }

    public async Task RetireAsync(Guid install, string name, CancellationToken ct = default)
    {
        db.ChangeTracker.Clear();
        Retire(install, name);
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<Guid>> RetiredBeforeAsync(DateTime before, CancellationToken ct = default)
        => await db.RetiredToolInstalls.Where(r => r.RetiredAt <= before).Select(r => r.InstallId).ToListAsync(ct);

    public async Task<IReadOnlyList<RetiredToolInstall>> GetRetiredAsync(CancellationToken ct = default)
        => await db.RetiredToolInstalls.AsNoTracking().ToListAsync(ct);

    public async Task ForgetRetiredAsync(IReadOnlyCollection<Guid> installs, CancellationToken ct = default)
        => await db.RetiredToolInstalls.Where(r => installs.Contains(r.InstallId)).ExecuteDeleteAsync(ct);

    private void Retire(Guid install, string name)
        => db.RetiredToolInstalls.Add(new RetiredToolInstall { InstallId = install, Name = name, RetiredAt = _time.GetUtcNow().UtcDateTime });
}
