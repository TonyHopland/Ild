using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;

namespace ILD.Core.Services.Implementations.Checks;

/// <summary>Waiting on a run's check executions, in one place for the Check node and the agent's check tools.</summary>
public static class CheckWaits
{
    /// <summary>How often a wait reads the state again without a signal, for an execution that ended without one.</summary>
    public static readonly TimeSpan Recheck = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Reads the run's executions until <paramref name="done"/> holds for them or <paramref name="timeout"/> has passed
    /// (never, when null), reading again when one of them ends and at least every <see cref="Recheck"/>. Returns them as last read.
    /// </summary>
    public static async Task<Dictionary<Guid, CheckExecution>> WaitUntilAsync(
        this IRunChecks checks, Guid runId, Func<IReadOnlyDictionary<Guid, CheckExecution>, bool> done,
        TimeSpan? timeout, TimeProvider time, CancellationToken ct)
    {
        var deadline = time.GetUtcNow() + timeout;
        while (true)
        {
            // Taken before the state is read, so an ending in between is not missed.
            var signal = checks.NextFinishAsync(runId);
            var rows = (await checks.ListAsync(runId, ct: ct)).ToDictionary(e => e.Id);
            var remaining = deadline - time.GetUtcNow();
            if (done(rows) || remaining <= TimeSpan.Zero)
                return rows;
            try { await signal.WaitAsync(remaining < Recheck ? remaining.Value : Recheck, time, ct); }
            catch (TimeoutException) { }
        }
    }
}
