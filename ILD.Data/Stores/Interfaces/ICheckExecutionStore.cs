using ILD.Data.Entities;
using ILD.Data.Enums;

namespace ILD.Data.Stores.Interfaces;

/// <summary>The executions of a run's checks: every attempt at every (check, tree hash, definition hash) of the run.</summary>
public interface ICheckExecutionStore
{
    /// <summary>Adds an execution in the Queued state and returns it.</summary>
    Task<CheckExecution> QueueAsync(Guid loopRunId, string check, string treeHash, string definitionHash, CancellationToken ct = default);

    /// <summary>
    /// Moves a queued execution to Running at <paramref name="treeHash"/> (the tree it waited to run at may have
    /// changed), numbering it after the attempts already at that key. Returns the execution.
    /// </summary>
    Task<CheckExecution> StartAsync(Guid id, string treeHash, CancellationToken ct = default);

    /// <summary>Ends an execution in <paramref name="state"/>, with the tests of its report or why there are none, in one save; one already in a final state stays as it is. Results the database refuses are dropped and noted in the report error, never failing the execution.</summary>
    Task<CheckExecution?> FinishAsync(Guid id, CheckExecutionState state, int? exitCode, CancellationToken ct = default,
        IReadOnlyList<CheckTestResult>? results = null, string? reportError = null);

    /// <summary>Ends a queued or running execution Cancelled without a result, saying why it was not run (<paramref name="error"/>) or which execution holds the result for its tree (<paramref name="supersededById"/>), and whether it was given up on because the worktree kept changing (<paramref name="treeKeptChanging"/>); one already in a final state stays as it is.</summary>
    Task EndUnrunAsync(Guid id, string? error, Guid? supersededById, bool treeKeptChanging, CancellationToken ct = default);

    /// <summary>The latest Passed or Failed execution at the key, or null.</summary>
    Task<CheckExecution?> FindFinishedAsync(Guid loopRunId, string check, string treeHash, string definitionHash, CancellationToken ct = default);

    Task<CheckExecution?> GetAsync(Guid id, CancellationToken ct = default);

    /// <summary>Every execution of the run, oldest first, of one check when <paramref name="check"/> is set.</summary>
    Task<IReadOnlyList<CheckExecution>> ListAsync(Guid loopRunId, string? check = null, CancellationToken ct = default);

    /// <summary>The finished (Passed or Failed) executions at the tree hash with their test results, by definition hash then attempt.</summary>
    Task<IReadOnlyList<CheckExecution>> ListWithResultsAsync(Guid loopRunId, string check, string treeHash, CancellationToken ct = default);

    /// <summary>
    /// The run's executions, oldest first, of one check and tree when given, with their test counts and only the results
    /// that say what failed: the failed ones, and the passed ones of a test that failed in another attempt at the same
    /// check, tree and definition.
    /// </summary>
    Task<IReadOnlyList<CheckExecution>> ListSummarizedAsync(Guid loopRunId, string? check = null, string? treeHash = null, CancellationToken ct = default);

    /// <summary>The finished executions not yet trimmed of runs that are Completed, Cancelled or Failed and have no check queued or running.</summary>
    Task<IReadOnlyList<UntrimmedCheckExecution>> ListUntrimmedAsync(CancellationToken ct = default);

    /// <summary>
    /// Stores the execution's test counts where they are missing and removes the results <see cref="ListSummarizedAsync"/>
    /// never returns, in one transaction; nothing happens unless its run is still in <paramref name="runStatus"/>.
    /// </summary>
    Task TrimTestResultsAsync(Guid id, LoopRunStatus runStatus, CancellationToken ct = default);

    /// <summary>Removes an execution that belongs to no tree.</summary>
    Task DeleteAsync(Guid id, CancellationToken ct = default);

    /// <summary>The run and id of each Queued or Running execution.</summary>
    Task<IReadOnlyList<(Guid RunId, Guid ExecutionId)>> ListUnfinishedAsync(CancellationToken ct = default);

    /// <summary>Marks every Queued or Running execution Cancelled, of one run or (without a run) of all: what a process that ended left behind.</summary>
    Task<int> CancelUnfinishedAsync(Guid? loopRunId = null, CancellationToken ct = default);
}

/// <summary>A finished execution whose results are all still stored, with what its run was when it was listed.</summary>
public sealed record UntrimmedCheckExecution(Guid Id, Guid LoopRunId, LoopRunStatus RunStatus, string WorkItemId);
