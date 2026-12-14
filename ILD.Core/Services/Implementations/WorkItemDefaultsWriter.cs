using System.Collections.Concurrent;
using System.Text.Json;
using ILD.Core.Services.Remote;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <summary>Sends the permissions an item reads as to the WorkItem Server, so a read never has to write.</summary>
public interface IWorkItemDefaultsWriter
{
    /// <summary>Queues the blocks to be written where the item still has none. Returns at once.</summary>
    void Enqueue(WorkItemServerOptions opts, WorkItemActor actor, IReadOnlyList<RemoteIldDefault> items);
}

/// <summary>
/// Writes the defaults of items that carry no permissions in the background, in batches of one call each. An item is
/// queued once: while it waits, and for <see cref="Backoff"/> after a failed write, reads that find it still without a
/// block do not queue it again. A failure is logged (ADR-0047, ADR-0049).
/// </summary>
public sealed class WorkItemDefaultsWriter(IWorkItemServerClient server, ILogger<WorkItemDefaultsWriter> logger, TimeProvider? clock = null)
    : BackgroundService, IWorkItemDefaultsWriter
{
    public const int BatchSize = 200;
    public static readonly TimeSpan Backoff = TimeSpan.FromMinutes(10);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentQueue<(WorkItemServerOptions Opts, WorkItemActor Actor, RemoteIldDefault Item)> _queue = new();
    private readonly ConcurrentDictionary<string, DateTime> _retryAfter = new();
    private readonly SemaphoreSlim _signal = new(0);

    public void Enqueue(WorkItemServerOptions opts, WorkItemActor actor, IReadOnlyList<RemoteIldDefault> items)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var queued = false;
        foreach (var item in items)
        {
            var take = false;
            _retryAfter.AddOrUpdate(item.Id,
                _ => { take = true; return DateTime.MaxValue; },
                (_, after) => { take = after <= now; return take ? DateTime.MaxValue : after; });
            if (!take) continue;
            _queue.Enqueue((opts, actor, item));
            queued = true;
        }
        if (queued) _signal.Release();
    }

    /// <summary>Writes everything queued, one call per batch. A failed batch is logged and left alone until its backoff has passed.</summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        while (!_queue.IsEmpty)
        {
            var batch = new List<(WorkItemServerOptions Opts, WorkItemActor Actor, RemoteIldDefault Item)>();
            while (batch.Count < BatchSize && _queue.TryDequeue(out var next)) batch.Add(next);
            foreach (var group in batch.GroupBy(b => b.Opts))
            {
                var ids = group.Select(b => b.Item.Id).ToList();
                try
                {
                    await server.WriteIldDefaultsAsync(group.Key, group.Select(b => b.Item).ToList(), group.First().Actor, ct);
                    foreach (var id in ids) _retryAfter.TryRemove(id, out _);
                }
                catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Could not write the default permissions of {Count} work items; they read as the defaults and are tried again in {Backoff}", ids.Count, Backoff);
                    var after = _clock.GetUtcNow().UtcDateTime + Backoff;
                    foreach (var id in ids) _retryAfter[id] = after;
                }
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _signal.WaitAsync(stoppingToken);
                await FlushAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        }
    }
}
