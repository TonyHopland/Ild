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

    /// <summary>Ends a queued or running execution Cancelled without a result, saying why it was not run (<paramref name="error"/>) or which execution holds the result for its tree (<paramref name="supersededById"/>); one already in a final state stays as it is.</summary>
    Task EndUnrunAsync(Guid id, string? error, Guid? supersededById, CancellationToken ct = default);

    /// <summary>The latest Passed or Failed execution at the key, or null.</summary>
    Task<CheckExecution?> FindFinishedAsync(Guid loopRunId, string check, string treeHash, string definitionHash, CancellationToken ct = default);

    Task<CheckExecution?> GetAsync(Guid id, CancellationToken ct = default);

    /// <summary>Every execution of the run, oldest first, of one check when <paramref name="check"/> is set.</summary>
    Task<IReadOnlyList<CheckExecution>> ListAsync(Guid loopRunId, string? check = null, CancellationToken ct = default);

    /// <summary>The finished (Passed or Failed) executions at the tree hash with their test results, by definition hash then attempt.</summary>
    Task<IReadOnlyList<CheckExecution>> ListWithResultsAsync(Guid loopRunId, string check, string treeHash, CancellationToken ct = default);

    /// <summary>Removes an execution that belongs to no tree.</summary>
    Task DeleteAsync(Guid id, CancellationToken ct = default);

    /// <summary>Marks every Queued or Running execution Cancelled, of one run or (without a run) of all: what a process that ended left behind.</summary>
    Task<int> CancelUnfinishedAsync(Guid? loopRunId = null, CancellationToken ct = default);
}
