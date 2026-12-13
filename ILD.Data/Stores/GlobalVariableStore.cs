using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace ILD.Data.Stores;

public sealed class GlobalVariableStore : IGlobalVariableStore
{
    private const string ValueChanged = "The variable changed.";

    private readonly AppDbContext _db;

    public GlobalVariableStore(AppDbContext db) => _db = db;

    public async Task<IReadOnlyList<GlobalVariable>> GetAllAsync(CancellationToken ct = default)
        => (await _db.GlobalVariables.AsNoTracking().ToListAsync(ct))
            .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    public Task<GlobalVariable?> GetAsync(Guid id, CancellationToken ct = default)
        => _db.GlobalVariables.AsNoTracking().FirstOrDefaultAsync(g => g.Id == id, ct);

    public Task<GlobalVariable?> GetByNameAsync(string normalizedName, CancellationToken ct = default)
        => _db.GlobalVariables.AsNoTracking().FirstOrDefaultAsync(g => g.NormalizedName == normalizedName, ct);

    public async Task<IReadOnlyList<Request>> AddAsync(GlobalVariable variable, CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        _db.GlobalVariables.Add(variable);
        await _db.SaveChangesAsync(ct);
        var staled = await StalePendingAsync(variable.NormalizedName, variable.UpdatedAt, ct);
        await tx.CommitAsync(ct);
        return staled;
    }

    public async Task<IReadOnlyList<Request>> UpdateAsync(GlobalVariable variable, CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        _db.GlobalVariables.Update(variable);
        await _db.SaveChangesAsync(ct);
        var staled = await StalePendingAsync(variable.NormalizedName, variable.UpdatedAt, ct);
        await tx.CommitAsync(ct);
        return staled;
    }

    public async Task<IReadOnlyList<Request>?> DeleteAsync(Guid id, CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        var name = await _db.GlobalVariables.Where(g => g.Id == id).Select(g => g.NormalizedName).FirstOrDefaultAsync(ct);
        if (name is null || await _db.GlobalVariables.Where(g => g.Id == id).ExecuteDeleteAsync(ct) == 0)
            return null;
        var staled = await StalePendingAsync(name, DateTime.UtcNow, ct);
        await tx.CommitAsync(ct);
        return staled;
    }

    public async Task<GlobalVariableWrite> WriteAsync(
        string name, string value, DateTime? expectedUpdatedAt, CancellationToken ct)
    {
        var normalized = GlobalVariable.Normalize(name);
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        var now = DateTime.UtcNow;
        var written = expectedUpdatedAt is { } snapshot
            ? await _db.GlobalVariables
                .Where(g => g.NormalizedName == normalized && g.UpdatedAt == snapshot)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(g => g.Value, value)
                    .SetProperty(g => g.UpdatedAt, now), ct)
            : await CreateUnlessPresentAsync(name, normalized, value, now, ct);
        if (written == 0)
        {
            await tx.RollbackAsync(CancellationToken.None);
            return new(false, []);
        }

        // Every other pending request was made against the value just replaced.
        var staled = await StalePendingAsync(normalized, now, ct);
        await tx.CommitAsync(ct);
        return new(true, staled);
    }

    /// <summary>
    /// Create the variable a "missing" snapshot expects to still be missing, in
    /// one statement: a variable created since makes it a no-op (0 rows) rather
    /// than a unique violation, which would abort the transaction on Postgres.
    /// </summary>
    private Task<int> CreateUnlessPresentAsync(string name, string normalized, string value, DateTime now, CancellationToken ct)
        => _db.Database.ExecuteSqlAsync($"""
            INSERT INTO "GlobalVariables" ("Id", "Name", "NormalizedName", "Value", "UpdatedAt")
            VALUES ({Guid.NewGuid()}, {name}, {normalized}, {value}, {now})
            ON CONFLICT ("NormalizedName") DO NOTHING
            """, ct);

    /// <summary>Every pending request for the variable goes stale, in the transaction of the write to it.</summary>
    private Task<IReadOnlyList<Request>> StalePendingAsync(string normalizedName, DateTime now, CancellationToken ct)
        => RequestStaling.StalePendingAsync(_db, RequestTargets.GlobalVariable(normalizedName), ValueChanged, now, ct);
}
