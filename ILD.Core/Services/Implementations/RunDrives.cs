using System.Collections.Concurrent;

namespace ILD.Core.Services.Implementations;

/// <summary>
/// Which runs this ILD drives, and how a drive is cut off. A run has at most one drive at a time: two would duplicate
/// LoopRunNode rows and corrupt visit counts. Its token is the ownership: whoever adds it owns the run until the drive's
/// task removes it.
/// </summary>
/// <param name="afterDrive">Run inside the drive's task once nothing owns the run, so whoever waits for the task waits for it
/// too.</param>
internal sealed class RunDrives(Func<Guid, Task> afterDrive)
{
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _tokens = new();
    private readonly ConcurrentDictionary<Guid, Task> _tasks = new();

    /// <summary>Runs <paramref name="work"/> in the background as the run's drive; null, with nothing run, when the run is already
    /// driven. <see cref="Cancel"/> cancels the token passed to it.</summary>
    public Task<T>? TryDrive<T>(Guid runId, Func<CancellationToken, Task<T>> work)
    {
        var cts = new CancellationTokenSource();
        if (!_tokens.TryAdd(runId, cts))
        {
            cts.Dispose();
            return null;
        }
        var task = Task.Run(async () =>
        {
            try
            {
                return await work(cts.Token);
            }
            finally
            {
                // The task goes before the token: the next claim needs the token gone, so it cannot have its task removed here.
                _tasks.TryRemove(runId, out _);
                _tokens.TryRemove(runId, out _);
                cts.Dispose();
                await afterDrive(runId);
            }
        });
        _tasks[runId] = task;
        return task;
    }

    public void Cancel(Guid runId)
    {
        if (_tokens.TryGetValue(runId, out var cts))
        {
            try { cts.Cancel(); } catch { }
        }
    }

    // Read off the tokens, not the tasks: a driven run has no task stored right after its claim and between the two removals.
    // The stuck-run watchdog relies on never seeing a driven run as inactive.
    public bool IsDriven(Guid runId) => _tokens.ContainsKey(runId);

    /// <summary>A snapshot.</summary>
    public Guid[] DrivenRuns() => _tokens.Keys.ToArray();

    /// <summary>The drive's task, or null when none is stored.</summary>
    public Task? TaskOf(Guid runId) => _tasks.TryGetValue(runId, out var task) ? task : null;
}
