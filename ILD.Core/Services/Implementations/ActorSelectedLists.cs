using ILD.Core.Services.Interfaces;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Data.Stores;
using Microsoft.EntityFrameworkCore;

namespace ILD.Core.Services.Implementations;

/// <summary>Whose selected list (<see cref="ActorSelectedWorkItem"/>) it is: one chat's or one grant's.</summary>
public readonly record struct ActorKey(Guid? ChatSessionId, Guid? GrantId)
{
    public static ActorKey Chat(Guid id) => new(id, null);

    public static ActorKey Grant(Guid id) => new(null, id);
}

/// <summary>The edits to a chat's or a grant's selected list, which both keep in the same table.</summary>
internal static class ActorSelectedLists
{
    /// <summary>The list as it counts now: its entries of the WorkItem Server in use.</summary>
    public static async Task<IQueryable<ActorSelectedWorkItem>> OfAsync(AppDbContext db, ActorKey key, CancellationToken ct)
    {
        var listed = await db.ActorSelectedWorkItems.OfThisServerAsync(db, ct);
        return key.ChatSessionId is { } chat
            ? listed.Where(i => i.ChatSessionId == chat)
            : listed.Where(i => i.ExternalAgentGrantId == key.GrantId);
    }

    public static async Task<List<string>> IdsAsync(AppDbContext db, ActorKey key, CancellationToken ct)
        => await (await OfAsync(db, key, ct)).AsNoTracking().OrderBy(i => i.AddedAt).ThenBy(i => i.WorkItemId).Select(i => i.WorkItemId).ToListAsync(ct);

    public static List<string> Clean(IReadOnlyList<string>? ids)
        => (ids ?? []).Select(i => i?.Trim() ?? string.Empty).Where(i => i.Length > 0).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>The ids to put on a list: trimmed, without repeats, each naming a work item that exists. Throws <see cref="InvalidOperationException"/> for one that does not.</summary>
    public static async Task<List<string>> ValidIdsAsync(IWorkItemManager? workItems, IReadOnlyList<string>? ids)
    {
        var clean = Clean(ids);
        foreach (var id in clean)
        {
            if (id.Length > ActorSelectedWorkItem.MaxWorkItemIdLength || (workItems is not null && await workItems.GetWorkItemAsync(id) is null))
                throw new InvalidOperationException($"Work item {id} not found.");
        }
        return clean;
    }

    /// <summary>Adds and removes, staging the new rows on <paramref name="db"/> without saving them. Returns the ids as they were before and what was added and removed.</summary>
    public static async Task<(List<string> Before, List<string> Added, List<string> Removed)> ChangeAsync(
        AppDbContext db, ActorKey key, IReadOnlyList<string> add, IReadOnlyList<string> remove, DateTime at, CancellationToken ct)
    {
        var before = await IdsAsync(db, key, ct);
        var toAdd = add.Except(before).Except(remove).ToList();
        var toRemove = remove.Intersect(before).ToList();
        if (toRemove.Count > 0)
            await (await OfAsync(db, key, ct)).Where(i => toRemove.Contains(i.WorkItemId)).ExecuteDeleteAsync(ct);
        db.ActorSelectedWorkItems.AddRange(toAdd.Select(id => new ActorSelectedWorkItem
        {
            Id = Guid.NewGuid(),
            ChatSessionId = key.ChatSessionId,
            ExternalAgentGrantId = key.GrantId,
            WorkItemId = id,
            AddedAt = at,
        }));
        return (before, toAdd, toRemove);
    }
}
