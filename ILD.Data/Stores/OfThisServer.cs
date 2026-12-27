using ILD.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace ILD.Data.Stores;

/// <summary>Item numbers overlap between WorkItem Servers, so a lookup by number is only of the rows of the one in use.</summary>
public static class OfThisServer
{
    public static async Task<IQueryable<T>> OfThisServerAsync<T>(this IQueryable<T> rows, AppDbContext db, CancellationToken ct = default)
        where T : class, IOfWorkItemServer
        => rows.OfServer(await db.WorkItemServerIdAsync(ct));

    public static IQueryable<T> OfServer<T>(this IQueryable<T> rows, Guid? server) where T : class, IOfWorkItemServer
        => server is null ? rows : rows.Where(r => r.ServerId == null || r.ServerId == server);

    public static bool IsOfAnotherServer(this IOfWorkItemServer row, Guid? server)
        => server is not null && row.ServerId is { } own && own != server;

    public static async Task<Guid?> WorkItemServerIdAsync(this AppDbContext db, CancellationToken ct = default)
        => Guid.TryParse(await db.ServerIdValue().FirstOrDefaultAsync(ct), out var id) ? id : null;

    /// <summary>The server of what a run says or does: the run's own, which need not be the one in use.</summary>
    public static async Task<Guid?> ServerOfRunAsync(this AppDbContext db, Guid? runId, CancellationToken ct = default)
        => (runId is { } id ? await db.LoopRuns.AsNoTracking().Where(r => r.Id == id).Select(r => r.ServerId).FirstOrDefaultAsync(ct) : null)
            ?? await db.WorkItemServerIdAsync(ct);

    internal static IQueryable<string> ServerIdValue(this AppDbContext db)
        => db.AppSettings.AsNoTracking().Where(s => s.Key == LoopRun.ServerIdSetting).Select(s => s.Value);

    /// <summary>What was recorded before any server had said which it is belongs to the first that does.</summary>
    internal static async Task NameServerOfRecordsAsync(this AppDbContext db, Guid server, CancellationToken ct = default)
    {
        await Name(db.ActorSelectedWorkItems);
        await Name(db.ChatFollowedWorkItems);
        await Name(db.ChatWakeUps.Where(w => w.WorkItemId != ""));
        await Name(db.Requests.Where(r => r.WorkItemId != null || r.Kind == RequestKinds.CreateWorkItem));
        await Name(db.AgentAttachments);
        await Name(db.WorkItemStatusReasons);
        await Name(db.NetworkLogEntries.Where(l => l.WorkItemId != null));

        Task<int> Name<T>(IQueryable<T> rows) where T : class, IWorkItemRecord
            => rows.Where(r => r.ServerId == null).ExecuteUpdateAsync(s => s.SetProperty(r => r.ServerId, server), ct);
    }
}
