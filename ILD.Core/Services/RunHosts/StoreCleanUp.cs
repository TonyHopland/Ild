using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.RunHosts;

/// <summary>The clean-up a person started last: under way, or what it came to.</summary>
public sealed record StoreCleanUpState(bool Running, DateTimeOffset? FinishedAt = null, int Removed = 0, long FreedBytes = 0, string? Error = null)
{
    public IReadOnlyList<string> RemovedNames { get; init; } = [];
}

/// <summary>
/// Cleans up the toolchain store when a person asks, one clean-up at a time, apart from the request that asked. What the last
/// one came to is kept until ILD restarts.
/// </summary>
/// <param name="stopping">Ends a clean-up under way when ILD stops.</param>
public sealed class StoreCleanUp(
    IRunSweep? sweep, Func<CancellationToken, Task<IReadOnlySet<Guid>>> repositoryIds, TimeProvider time, CancellationToken stopping,
    ILogger<StoreCleanUp>? logger = null)
{
    // Not less: ILD, and any other that shares the store, remembers for up to a day what is installed.
    private static readonly TimeSpan Unused = TimeSpan.FromDays(2);

    private readonly Lock _gate = new();
    private volatile StoreCleanUpState? _last;

    /// <summary>Null before the first.</summary>
    public StoreCleanUpState? Last => _last;

    /// <summary>Starts a clean-up, unless one is under way or the host has no store.</summary>
    public void Start()
    {
        if (sweep is null) return;
        lock (_gate)
        {
            if (_last?.Running == true) return;
            _last = new StoreCleanUpState(Running: true);
        }
        _ = Task.Run(() => RunAsync(sweep), CancellationToken.None);
    }

    private async Task RunAsync(IRunSweep store)
    {
        try
        {
            var outcome = await store.CleanUpToolStoreAsync(await repositoryIds(stopping), Unused, stopping);
            _last = new StoreCleanUpState(false, time.GetUtcNow(), outcome.Removed, outcome.FreedBytes,
                outcome.Problems.Count == 0 ? null : string.Join('\n', outcome.Problems))
            {
                RemovedNames = outcome.RemovedNames,
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger?.LogWarning(ex, "The clean-up of the toolchain store failed");
            _last = new StoreCleanUpState(false, time.GetUtcNow(), Error: ex.Message);
        }
    }
}
