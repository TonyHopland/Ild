using ILD.Data.Entities;
using ILD.Data.Enums;
using Microsoft.EntityFrameworkCore;

namespace ILD.Api.Services;

internal static class LiveRunIds
{
    /// <summary>The runs that are still going or waiting for a person, and every chat: what a run host keeps when it clears what the others left.</summary>
    public static async Task<IReadOnlySet<Guid>> GetAsync(AppDbContext dbContext, CancellationToken ct)
        => (await dbContext.LoopRuns
                .Where(r => r.Status == LoopRunStatus.Running || r.Status == LoopRunStatus.WaitingHuman)
                .Select(r => r.Id)
                .ToListAsync(ct))
            .Concat(await dbContext.ChatSessions.Select(c => c.Id).ToListAsync(ct))
            .ToHashSet();

    /// <summary>The repositories ILD has: the toolchain store removes the zone of any other.</summary>
    public static async Task<IReadOnlySet<Guid>> RepositoriesAsync(AppDbContext dbContext, CancellationToken ct)
        => (await dbContext.Repositories.Select(r => r.Id).ToListAsync(ct)).ToHashSet();

    /// <summary>
    /// The runs that have not ended (running, waiting, or failed on a node and open to a retry), and those whose work is kept
    /// after they lost their item. A run host that keeps a run's environment keeps these.
    /// </summary>
    public static async Task<IReadOnlySet<Guid>> NotEndedAsync(AppDbContext dbContext, CancellationToken ct)
        => (await dbContext.LoopRuns
                .Where(r => (r.Status != LoopRunStatus.Completed && r.Status != LoopRunStatus.Cancelled)
                    || (r.WorkKept && r.WorktreePath != null))
                .Select(r => r.Id)
                .ToListAsync(ct))
            .ToHashSet();
}
