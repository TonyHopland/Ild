using ILD.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace ILD.Data.Stores;

/// <summary>
/// The pending requests a write made stale, in the transaction of that write (ADR-0048): a global variable's or a loop
/// template's own write moves every request made against what it replaced, so none stays pending against it.
/// </summary>
internal static class RequestStaling
{
    /// <summary>Every pending request for <paramref name="targetKey"/> goes stale with <paramref name="reason"/>; the ones that did, to be announced once the write has committed.</summary>
    public static async Task<IReadOnlyList<Request>> StalePendingAsync(
        AppDbContext db, string targetKey, string reason, DateTime now, CancellationToken ct)
    {
        var pending = await db.Requests.AsNoTracking()
            .Where(r => r.TargetKey == targetKey && r.State == RequestStates.Pending)
            .ToListAsync(ct);
        if (pending.Count == 0) return [];

        var ids = pending.Select(r => r.Id).ToList();
        await db.Requests
            .Where(r => ids.Contains(r.Id) && r.State == RequestStates.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.State, RequestStates.Stale)
                .SetProperty(r => r.Reason, reason)
                .SetProperty(r => r.DecidedAt, now), ct);
        foreach (var r in pending)
        {
            r.State = RequestStates.Stale;
            r.Reason = reason;
            r.DecidedAt = now;
        }
        return pending;
    }
}
