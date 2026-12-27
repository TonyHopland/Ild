using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace ILD.Data.Stores;

public sealed class NetworkPolicyStore : INetworkPolicyStore
{
    private readonly AppDbContext _db;

    public NetworkPolicyStore(AppDbContext db) { _db = db; }

    public async Task<IReadOnlyList<NetworkPolicyEntry>> GetEntriesAsync(CancellationToken ct = default)
        => await _db.NetworkPolicyEntries.AsNoTracking()
            .OrderBy(e => e.ListKind).ThenBy(e => e.Host).ThenBy(e => e.CreatedAt)
            .ToListAsync(ct);

    public Task<NetworkPolicyEntry?> GetEntryAsync(Guid id, CancellationToken ct = default)
        => _db.NetworkPolicyEntries.AsNoTracking().FirstOrDefaultAsync(e => e.Id == id, ct);

    public Task<NetworkPolicyEntry?> FindEntryAsync(NetworkListKind kind, string host, Guid? aiProviderId, CancellationToken ct = default, bool installers = false)
        => _db.NetworkPolicyEntries.AsNoTracking()
            .FirstOrDefaultAsync(e => e.ListKind == kind && e.Host == host && e.AiProviderId == aiProviderId && e.Installers == installers, ct);

    public async Task AddEntriesAsync(IReadOnlyList<NetworkPolicyEntry> entries, CancellationToken ct = default)
    {
        _db.NetworkPolicyEntries.AddRange(entries);
        await _db.SaveChangesAsync(ct);
    }

    public async Task AddEntryAsync(NetworkPolicyEntry entry, CancellationToken ct = default)
    {
        if (entry.Id == Guid.Empty) entry.Id = Guid.NewGuid();
        if (entry.CreatedAt == default) entry.CreatedAt = DateTime.UtcNow;
        _db.NetworkPolicyEntries.Add(entry);
        await _db.SaveChangesAsync(ct);
    }

    public async Task<NetworkPolicyEntry?> UpdateEntryAsync(Guid id, string host, NetworkListKind kind, Guid? aiProviderId, CancellationToken ct = default, bool installers = false)
    {
        var entry = await _db.NetworkPolicyEntries.FirstOrDefaultAsync(e => e.Id == id, ct);
        if (entry is null) return null;
        entry.Host = host;
        entry.ListKind = kind;
        entry.AiProviderId = aiProviderId;
        entry.Installers = installers;
        await _db.SaveChangesAsync(ct);
        return entry;
    }

    public async Task<bool> DeleteEntryAsync(Guid id, CancellationToken ct = default)
        => await _db.NetworkPolicyEntries.Where(e => e.Id == id).ExecuteDeleteAsync(ct) > 0;

    public async Task<NetworkLogPage> GetLogPageAsync(NetworkLogQuery query, CancellationToken ct = default)
    {
        var rows = _db.NetworkLogEntries.AsNoTracking().AsQueryable();
        if (query.RunId is { } runId) rows = rows.Where(l => l.RunId == runId);
        if (query.ChatSessionId is { } chatId) rows = rows.Where(l => l.ChatSessionId == chatId);
        var server = await _db.WorkItemServerIdAsync(ct);
        if (query.WorkItemId is { } workItemId)
            rows = rows.OfServer(server).Where(l => l.WorkItemId != null && l.WorkItemId.ToLower() == workItemId.ToLower());
        if (query.Before is { } before)
        {
            var beforeId = query.BeforeId ?? Guid.Empty;
            rows = rows.Where(l => l.Timestamp < before || (l.Timestamp == before && l.Id.CompareTo(beforeId) < 0));
        }
        var page = await rows
            .OrderByDescending(l => l.Timestamp).ThenByDescending(l => l.Id)
            .Take(query.Take + 1)
            .ToListAsync(ct);
        foreach (var entry in page.Where(l => l.IsOfAnotherServer(server)))
            entry.WorkItemId = null;
        return new NetworkLogPage(page.Take(query.Take).ToList(), page.Count > query.Take);
    }

    public Task<NetworkLogEntry?> GetLogEntryAsync(Guid id, CancellationToken ct = default)
        => _db.NetworkLogEntries.AsNoTracking().FirstOrDefaultAsync(l => l.Id == id, ct);

    public async Task<IReadOnlyList<NetworkLogDestination>> GetLogDestinationsAsync(Guid? aiProviderId, bool installers, DateTime since, CancellationToken ct = default)
    {
        var rows = _db.NetworkLogEntries.AsNoTracking().Where(l => l.Timestamp >= since && l.Reason == null);
        rows = installers
            ? rows.Where(l => l.Installer != null)
            : rows.Where(l => l.Installer == null && (aiProviderId == null || l.AiProviderId == aiProviderId));
        var grouped = await rows
            .GroupBy(l => new { l.Host, l.AiProviderId })
            .Select(g => new { g.Key.Host, g.Key.AiProviderId, Count = g.Count(), LastSeen = g.Max(l => l.Timestamp) })
            .ToListAsync(ct);
        return [.. grouped.Select(d => new NetworkLogDestination(d.Host, d.AiProviderId, d.Count, d.LastSeen))];
    }

    public async Task AppendLogAsync(IReadOnlyList<NetworkLogEntry> entries, CancellationToken ct = default)
    {
        foreach (var entry in entries)
        {
            if (entry.Id == Guid.Empty) entry.Id = Guid.NewGuid();
        }
        var runIds = entries.Where(e => e.RunId != null && e.WorkItemId == null).Select(e => e.RunId!.Value).Distinct().ToList();
        if (runIds.Count > 0)
        {
            var workItems = await _db.LoopRuns.AsNoTracking().Where(r => runIds.Contains(r.Id))
                .ToDictionaryAsync(r => r.Id, r => r.WorkItemId, ct);
            foreach (var entry in entries.Where(e => e.RunId is { } id && workItems.ContainsKey(id)))
                entry.WorkItemId = workItems[entry.RunId!.Value];
        }
        _db.NetworkLogEntries.AddRange(entries);
        await _db.SaveChangesAsync(ct);
    }

    public Task<int> ClearLogAsync(CancellationToken ct = default)
        => _db.NetworkLogEntries.ExecuteDeleteAsync(ct);

    public Task<int> DeleteLogOlderThanAsync(DateTime cutoff, CancellationToken ct = default)
        => _db.NetworkLogEntries.Where(l => l.Timestamp < cutoff).ExecuteDeleteAsync(ct);
}
