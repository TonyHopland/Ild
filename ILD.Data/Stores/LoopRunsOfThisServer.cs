using ILD.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace ILD.Data.Stores;

public static class LoopRunsOfThisServer
{
    /// <summary>Item numbers overlap between WorkItem Servers, so a lookup by number is only of the runs of the one in use.</summary>
    public static async Task<IQueryable<LoopRun>> OfThisServerAsync(this IQueryable<LoopRun> runs, AppDbContext db, CancellationToken ct = default)
    {
        return await db.WorkItemServerIdAsync(ct) is { } server ? runs.Where(r => r.ServerId == null || r.ServerId == server) : runs;
    }

    internal static async Task<Guid?> WorkItemServerIdAsync(this AppDbContext db, CancellationToken ct = default)
    {
        var value = await db.AppSettings.AsNoTracking()
            .Where(s => s.Key == LoopRun.ServerIdSetting).Select(s => s.Value).FirstOrDefaultAsync(ct);
        return Guid.TryParse(value, out var id) ? id : null;
    }
}
