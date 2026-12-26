using ILD.WorkItemServer;
using ILD.WorkItemServer.Services;
using Microsoft.EntityFrameworkCore;

namespace ILD.Tests.WorkItemServer;

internal static class ClaimSweeps
{
    /// <summary>One check for timed out claims as the server does every 30 seconds: without the one before it, it would take the server to have been away.</summary>
    public static async Task<int> SweepAsync(this IWorkItemService service, WorkItemServerDbContext db, DateTime now, CancellationToken ct)
    {
        await db.SweepState.ExecuteUpdateAsync(s => s.SetProperty(x => x.LastSweepAt, now.AddSeconds(-30)), ct);
        return await service.ReclaimStaleAsync(TimeSpan.FromMinutes(15), ct);
    }
}
