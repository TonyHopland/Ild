using ILD.Core.Services.Implementations.Checks;
using ILD.Data.Entities;

namespace ILD.Core.Services.Interfaces;

/// <summary>
/// Runs the test suites a repository defines in <c>ild.config.json</c> (its checks) inside a run and keeps the
/// results by the exact contents of the run's worktree, so a step that needs a result asks ILD instead of running the
/// suite again, and the result is what ILD recorded rather than what an agent said. Results are per run, never shared.
/// </summary>
public interface IRunChecks
{
    /// <summary>
    /// The execution of <paramref name="check"/> at the worktree as it is now: the result already stored for that
    /// tree and check definition, the execution already running for it (joined), or a new one run in the run's
    /// container. <paramref name="rerun"/> runs again even when a result is stored, which adds an attempt. A tree that
    /// changes while the check runs makes the execution belong to no tree, so it is discarded and run again.
    /// Cancelling <paramref name="ct"/> stops the wait, not the execution; the run owns that.
    /// </summary>
    /// <exception cref="InvalidOperationException">The check is not defined or is invalid, could not be started, or the tree kept changing.</exception>
    /// <exception cref="OperationCanceledException">The run was cancelled while the check was waiting or running.</exception>
    Task<CheckExecution> RunAsync(Guid runId, string check, bool rerun = false, CancellationToken ct = default);

    /// <summary>Every attempt of the run's checks, oldest first; of one check when <paramref name="check"/> is set.</summary>
    Task<IReadOnlyList<CheckExecution>> ListAsync(Guid runId, string? check = null, CancellationToken ct = default);

    /// <summary>How the attempts at the tree did (<c>passed 4/5</c>) and each test across them, flaky ones included, at the check's latest definition there.</summary>
    Task<CheckSummary> GetSummaryAsync(Guid runId, string check, string treeHash, CancellationToken ct = default);

    /// <summary>
    /// Which tests started failing, started passing, fail at both trees, or are flaky at either, between two trees the
    /// check was run at. A test fails at a tree when it failed in every attempt there.
    /// </summary>
    /// <exception cref="InvalidOperationException">The check has no finished execution at one of the trees.</exception>
    Task<CheckComparison> CompareAsync(Guid runId, string check, string fromHash, string toHash, CancellationToken ct = default);

    /// <summary>The log of an execution of the run, readable while it runs; null when there is none.</summary>
    Task<string?> ReadLogAsync(Guid runId, Guid executionId, CancellationToken ct = default);

    /// <summary>Kills the run's checks, waits for them to end and marks them Cancelled.</summary>
    Task CancelRunAsync(Guid runId);

    /// <summary>Lets go of what is held for a run that has ended or been deleted. Nothing is killed: a run with a check still running keeps its state.</summary>
    void ReleaseRun(Guid runId);
}
