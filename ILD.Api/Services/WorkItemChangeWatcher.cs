using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace ILD.Api.Services;

/// <summary>What a watcher reports about one work item: the fields an outside session waits on.</summary>
public sealed record WatchedWorkItem(
    string Id,
    bool Deleted,
    string? Status,
    Guid? CurrentRunId,
    string? RunStatus,
    bool IsPaused,
    WatchedParkedNode? ParkedNode);

public sealed record WatchedParkedNode(Guid Id, string Label, string Type);

public sealed record WatchResult(string Cursor, IReadOnlyList<WatchedWorkItem> Changed);

/// <summary>The cursor an earlier answer gave could not be read.</summary>
public sealed class InvalidWatchCursorException() : Exception("The cursor is not one this server issued; call without 'since' to start again.");

/// <summary>
/// Answers <c>workitems/changes</c> (ADR-0037): returns the watched items that differ from a cursor, waiting for one to
/// if none does yet. The cursor is the fingerprint of each item as the caller last saw it, so the server keeps no
/// state per caller, a restart loses nothing, and a change made between two calls is found by the first check of
/// the next one. A fingerprint also holds what a revert would hide: the newest run event of the kinds listed
/// below and the time the item was last saved.
/// </summary>
public sealed class WorkItemChangeWatcher(
    IWorkItemServerClient server, IWorkItemServerOptionsResolver serverOptions, AppDbContext db, IWorkItemChangeFeed feed)
{
    /// <summary>The longest a call may wait for a change.</summary>
    public const int MaxWaitSeconds = 300;
    public const int DefaultWaitSeconds = 50;
    public const int MaxIds = 50;

    /// <summary>How many waits one grant may have open at once; a further one is refused with 429.</summary>
    public const int MaxOpenWaitsPerGrant = 5;

    /// <summary>How often a wait looks again without a pulse, for changes made outside this process.</summary>
    internal static readonly TimeSpan RecheckInterval = TimeSpan.FromSeconds(5);

    private static readonly EventType[] WatchedEvents =
    [
        EventType.HumanFeedbackRequested, EventType.HumanFeedbackReceived, EventType.RunParked,
        EventType.LoopRunCompleted, EventType.LoopRunFailed, EventType.RunPaused, EventType.RunResumed,
    ];

    public async Task<WatchResult> WaitAsync(IReadOnlyList<string> ids, Guid grantId, string? since, TimeSpan wait, CancellationToken ct)
    {
        var seen = since is null ? null : DecodeCursor(since);
        var deadline = DateTime.UtcNow + wait;
        while (true)
        {
            // Before the state is read, so a pulse that follows is never missed.
            var version = feed.Version;
            var current = new List<(WatchedWorkItem Item, string Fingerprint)>();
            var remotes = await ReadRemotesAsync(ids, ct);
            foreach (var id in ids)
                current.Add(await ReadAsync(id, grantId, remotes[id], ct));

            var changed = current
                .Where(c => seen is null || !seen.TryGetValue(c.Item.Id, out var known) || known != c.Fingerprint)
                .Select(c => c.Item)
                .ToList();
            var remaining = deadline - DateTime.UtcNow;
            if (changed.Count > 0 || remaining <= TimeSpan.Zero)
                return new WatchResult(EncodeCursor(current), changed);

            await feed.WaitAsync(version, remaining < RecheckInterval ? remaining : RecheckInterval, ct);
        }
    }

    /// <summary>The watched items' own records, read together: the wait is as slow as the slowest read, not the sum of them.</summary>
    private async Task<Dictionary<string, RemoteWorkItem?>> ReadRemotesAsync(IReadOnlyList<string> ids, CancellationToken ct)
    {
        var options = await serverOptions.ResolveForWorkItemAsync(ids[0], ct);
        var distinct = ids.Distinct().ToList();
        var reads = await Task.WhenAll(distinct.Select(id => server.GetAsync(options, id, ct)));
        return distinct.Zip(reads).ToDictionary(p => p.First, p => p.Second);
    }

    private async Task<(WatchedWorkItem Item, string Fingerprint)> ReadAsync(string id, Guid grantId, RemoteWorkItem? remote, CancellationToken ct)
    {
        // The item's own record only: not the merged view, which reads every run, the preview and the pull requests,
        // and not the history. Any save moves UpdatedAt, which is also what a status that went away and came back changes.
        if (remote is null)
            return (new WatchedWorkItem(id, true, null, null, null, false, null), "deleted");

        // Untracked: a wait reads the same run again and again, and a tracked copy would never show its new state.
        var run = await (await db.LoopRuns.AsNoTracking().OfThisServerAsync(db, ct)).Where(r => r.WorkItemId == id)
            .OrderByDescending(r => r.StartedAt ?? r.CreatedAt).ThenByDescending(r => r.Id).FirstOrDefaultAsync(ct);
        WatchedParkedNode? parked = null;
        long lastEvent = 0;
        if (run is not null)
        {
            if (run.Status == LoopRunStatus.WaitingHuman && !run.IsHalted && run.CurrentNodeId is { } nodeId
                && await db.LoopNodes.AsNoTracking().Where(n => n.Id == nodeId).Select(n => new { n.Label, n.NodeType }).FirstOrDefaultAsync(ct) is { } node)
                parked = new WatchedParkedNode(nodeId, node.Label, node.NodeType.ToString());
            lastEvent = await db.EventLogs.AsNoTracking()
                .Where(e => e.LoopRunId == run.Id && WatchedEvents.Contains(e.EventType))
                .MaxAsync(e => (long?)e.Id, ct) ?? 0;
        }

        var item = new WatchedWorkItem(
            id, false, remote.Status.ToString(), run?.Id, run?.Status.ToString(), run?.IsPaused ?? false, parked);
        return (item, Fingerprint(item, lastEvent, remote.UpdatedAt.Ticks, await RequestsOfGrantAsync(id, grantId, ct)));
    }

    /// <summary>The grant's own requests on the item with their states, so a decision (ADR-0048) moves the fingerprint.</summary>
    private async Task<string> RequestsOfGrantAsync(string workItemId, Guid grantId, CancellationToken ct)
    {
        var requests = await (await db.Requests.AsNoTracking().OfThisServerAsync(db, ct))
            .Where(r => r.RequesterKind == RequesterKinds.Grant && r.RequesterId == grantId && r.WorkItemId == workItemId)
            .Select(r => new { r.Id, r.State, r.DecidedAt })
            .ToListAsync(ct);
        return string.Join(',', requests.OrderBy(r => r.Id).Select(r => $"{r.Id}:{r.State}:{r.DecidedAt?.Ticks}"));
    }

    private static string Fingerprint(WatchedWorkItem item, long lastEvent, long updatedAt, string requests)
    {
        var text = string.Join('|', item.Status, item.CurrentRunId, item.RunStatus, item.IsPaused, item.ParkedNode?.Id, lastEvent, updatedAt, requests);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, 8);
    }

    private static string EncodeCursor(IEnumerable<(WatchedWorkItem Item, string Fingerprint)> current)
        => WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(current.ToDictionary(c => c.Item.Id, c => c.Fingerprint)));

    private static Dictionary<string, string> DecodeCursor(string cursor)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(WebEncoders.Base64UrlDecode(cursor)) ?? throw new InvalidWatchCursorException();
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            throw new InvalidWatchCursorException();
        }
    }
}
