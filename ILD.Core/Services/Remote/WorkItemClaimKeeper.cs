using ILD.Core.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ILD.Core.Services.Remote;

/// <summary>
/// Keeps this ILD's claims alive on a timer of its own, so neither a slow recovery after a restart nor the drain of a
/// shutdown costs one, and tells the browsers what others changed on the board.
/// </summary>
/// <remarks>
/// It wakes far more often than it asks and goes by the clock, not by how long it waited: a timer does not run while the
/// machine sleeps, and after a wake-up the runs must learn within seconds what they lost.
/// </remarks>
public sealed class WorkItemClaimKeeper(
    IServiceScopeFactory scopes,
    IWorkItemClaims claims,
    IInstanceIdentity identity,
    IOptionsMonitor<WorkItemSchedulerOptions> options,
    IWorkItemNotifier notifier,
    TimeProvider time,
    ILogger<WorkItemClaimKeeper> log,
    IMaintenanceState? maintenance = null) : BackgroundService
{
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan ChangesInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(5);
    private const int MostAnnouncedOneByOne = 20;

    private readonly IMaintenanceState _maintenance = maintenance ?? MaintenanceState.Never;
    private readonly HashSet<(string Id, DateTime At)> _lapsesTold = [];
    private DateTimeOffset _nextHeartbeat = DateTimeOffset.MinValue;
    private DateTimeOffset _nextChanges = DateTimeOffset.MinValue;
    private DateTimeOffset _lastTick = DateTimeOffset.MinValue;
    private long? _changesReadTo;
    private string? _server;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken);
                await Task.Delay(Tick, time, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    internal async Task TickAsync(CancellationToken ct)
    {
        var opts = options.CurrentValue;
        if (!opts.Enabled || string.IsNullOrWhiteSpace(opts.BaseUrl)) return;
        // A restore is replacing the runs, and perhaps the board.
        using var work = _maintenance.TryBeginWork();
        if (work is null) return;

        var now = time.GetUtcNow();
        // Another server: what was read and told of the one before says nothing about it.
        if (_server != opts.BaseUrl)
        {
            (_server, _changesReadTo, _nextHeartbeat, _nextChanges) = (opts.BaseUrl, null, now, now);
            _lapsesTold.Clear();
        }
        if (now < _lastTick) (_nextHeartbeat, _nextChanges) = (now, now);
        _lastTick = now;

        var server = new WorkItemServerOptions { BaseUrl = opts.BaseUrl, ApiKey = opts.ApiKey };
        // First, so an item this ILD takes back is not announced as one it lost.
        if (now >= _nextHeartbeat)
            _nextHeartbeat = now + (await SucceedsAsync(() => BeatAsync(server, ct), "The heartbeat of the live runs failed", ct) ? HeartbeatInterval : RetryInterval);
        if (now >= _nextChanges)
        {
            _nextChanges = now + ChangesInterval;
            await SucceedsAsync(() => ReadChangesAsync(server, ct), "Reading what others changed on the board failed", ct);
        }
    }

    private async Task<bool> SucceedsAsync(Func<Task> step, string failure, CancellationToken ct)
    {
        try
        {
            await step();
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "{Failure}; trying again shortly", failure);
            return false;
        }
    }

    private async Task BeatAsync(WorkItemServerOptions server, CancellationToken ct)
    {
        await identity.RefreshNameAsync(ct);
        await claims.SettleAllAsync(server, ct);
    }

    private async Task ReadChangesAsync(WorkItemServerOptions server, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<IWorkItemServerClient>();
        if (await client.GetChangesAsync(server, _changesReadTo, ct) is not { } changes) return;

        if (_changesReadTo is { } readTo) await AnnounceAsync(client, server, changes, readTo, ct);
        // Last, so what an outage kept from being announced is read again.
        _changesReadTo = changes.Latest;
    }

    private async Task AnnounceAsync(IWorkItemServerClient client, WorkItemServerOptions server, RemoteWorkItemChanges changes, long readTo, CancellationToken ct)
    {
        // The server went back to an older state, so any item may be different.
        if (changes.Latest < readTo || changes.Ids.Count > MostAnnouncedOneByOne)
        {
            await notifier.WorkItemBoardReorderedAsync(null);
            return;
        }
        foreach (var id in changes.Ids)
        {
            if (await client.GetAsync(server, id, ct) is { } item) await AnnounceAsync(item);
            else await notifier.WorkItemDeletedAsync(id, []);
        }
    }

    private async Task AnnounceAsync(RemoteWorkItem item)
    {
        await notifier.WorkItemStateChangedAsync(item.Id, item.Status, item.Status);
        // An item whose ILD stopped answering waits for a person now, whichever ILD they look at.
        if (item is { Status: RemoteWorkItemStatus.HumanFeedback, Claim: { Holder: null, Lapsed: { } lapse } } && _lapsesTold.Add((item.Id, lapse.At)))
            await notifier.HumanFeedbackRequiredAsync(item.Id, item.StatusReason ?? $"{lapse.Name} stopped answering");
    }
}
