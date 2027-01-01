using ILD.Core.Services.Implementations.Checks;
using ILD.Data.Entities;
using ILD.Data.Enums;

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
    /// changes while the check runs makes the result belong to no tree, so the same execution (and id) is run again at
    /// the new tree: the tree is read every 10 seconds, and the process is killed once two readings in a row hold the
    /// same change; a tree that differs when the process ends is run again too. One that cannot be run, is killed or
    /// loses the connection to the run ends Cancelled with the reason in its error.
    /// Cancelling <paramref name="ct"/> stops the wait, not the execution; the run owns that.
    /// </summary>
    /// <exception cref="CheckUnavailableException">The check is not defined or is invalid, its cwd is not a directory in the worktree, the worktree could not be hashed, the tree kept changing, or the process was killed or lost its connection.</exception>
    /// <exception cref="OperationCanceledException">The run was cancelled while the check was waiting or running.</exception>
    Task<CheckExecution> RunAsync(Guid runId, string check, bool rerun = false, CancellationToken ct = default);

    /// <summary>
    /// Starts <paramref name="check"/> at the worktree as it is now and returns at once, without waiting for it: the
    /// stored result for that tree and definition (a hit; nothing runs), the execution already running for it
    /// (joined), or a new one, queued so that it has its id when this returns. <paramref name="repeat"/> more attempts
    /// at the same tree are queued behind it and run one after another; once the worktree holds another tree, the
    /// repeat running is killed and the rest are cancelled, since they would no longer be attempts at that tree. Wait for them with <see cref="NextFinishAsync"/>
    /// and <see cref="ListAsync"/>.
    /// </summary>
    /// <exception cref="CheckUnavailableException">The check is not defined or is invalid, or the worktree could not be hashed.</exception>
    Task<CheckStart> StartAsync(Guid runId, string check, int repeat = 0, CancellationToken ct = default);

    /// <summary>
    /// Cancels the repeats that requests queued for <paramref name="check"/> (see <see cref="StartAsync"/>), the one running
    /// included, and waits for them to end. The attempt each request joined or started is left alone, and attempts that
    /// already finished keep their results. Returns how many requests had repeats left.
    /// </summary>
    Task<int> CancelRepeatsAsync(Guid runId, string check);

    /// <summary>
    /// Kills <paramref name="check"/> when it is running at a tree the worktree no longer holds, at once and whatever
    /// differs, where the watch on a running check waits for a change that holds (see <see cref="RunAsync"/>). A repeat killed so is cancelled with the repeats behind it; an attempt
    /// that a request started or joined runs again, with the same id, at the tree the worktree holds now. True when one was killed.
    /// </summary>
    /// <exception cref="CheckUnavailableException">The check is not defined or is invalid, or the worktree could not be hashed.</exception>
    Task<bool> CancelStaleAsync(Guid runId, string check, CancellationToken ct = default);

    /// <summary>A task that completes the next time one of the run's executions ends (in any state). Take it before reading the executions' state, so an ending in between is not missed.</summary>
    Task NextFinishAsync(Guid runId);

    /// <summary>The checks the run's repository defines, in the order its config gives.</summary>
    Task<IReadOnlyList<DefinedCheck>> ListChecksAsync(Guid runId, CancellationToken ct = default);

    /// <summary>The tree hash a check would be run at now (its paths applied), uncommitted changes included.</summary>
    Task<string> CurrentTreeHashAsync(Guid runId, string check, CancellationToken ct = default);

    /// <summary>
    /// The tree hash of <c>origin/&lt;base&gt;</c> for the check, the base being the run's base branch (or the repository's
    /// default). ILD never checks the base out: this only names its tree, so a result exists for it only if the run
    /// happened to run the check at that tree.
    /// </summary>
    /// <exception cref="CheckUnavailableException">The base branch is not known to the worktree.</exception>
    Task<string> BaseTreeHashAsync(Guid runId, string check, CancellationToken ct = default);

    /// <summary>
    /// What each of <paramref name="names"/> (every check when null) is now, read together with as many commands as one
    /// check takes: the tree hash of <see cref="CurrentTreeHashAsync"/>, and whether its definition in the run's worktree
    /// differs from the one in <c>ild.config.json</c> on <c>origin/&lt;base&gt;</c>, the base being the run's base branch (or
    /// the repository's default). A check the base does not define counts as changed, and so does every check when the
    /// base has no config file. A base that is not known to the worktree, or whose config cannot be read, is each check's
    /// <see cref="CheckCurrentTree.DefinitionError"/>.
    /// </summary>
    /// <exception cref="CheckUnavailableException">A check is not defined or is invalid, or the worktree could not be hashed.</exception>
    Task<IReadOnlyList<CheckCurrentTree>> ReadCurrentAsync(Guid runId, IReadOnlyList<string>? names = null, CancellationToken ct = default);

    /// <summary>The trees the run has run its checks at (of one check when <paramref name="check"/> is set), each labelled <c>current</c> and <c>base</c> where it is the tree of the worktree now or of the base branch.</summary>
    Task<IReadOnlyList<CheckTestedTree>> ListTestedAsync(Guid runId, string? check = null, CancellationToken ct = default);

    /// <summary>Every attempt of the run's checks, oldest first; of one check when <paramref name="check"/> is set.</summary>
    Task<IReadOnlyList<CheckExecution>> ListAsync(Guid runId, string? check = null, CancellationToken ct = default);

    /// <summary>How the attempts at the tree did (<c>passed 4/5</c>) at the check's latest definition there, with the tests that failed in at least one of them, flaky ones included; a test that never failed is not listed, though the counts cover it.</summary>
    Task<CheckSummary> GetSummaryAsync(Guid runId, string check, string treeHash, CancellationToken ct = default);

    /// <summary>
    /// Which tests started failing, started passing, fail at both trees, or are flaky at either, between two trees the
    /// check was run at. A test fails at a tree when it failed in every attempt there.
    /// </summary>
    /// <exception cref="CheckNotTestedException">The check has no finished execution at one of the trees.</exception>
    /// <exception cref="CheckUnavailableException">The run is over and the passed results at one of the trees were removed.</exception>
    Task<CheckComparison> CompareAsync(Guid runId, string check, string fromHash, string toHash, CancellationToken ct = default);

    /// <summary>The log of an execution of the run, readable while it runs; null when there is none.</summary>
    Task<string?> ReadLogAsync(Guid runId, Guid executionId, CancellationToken ct = default);

    /// <summary>
    /// The log of an execution of the run as far as it will not change: all of an ended one, and of a running one the lines written to its
    /// file (the head), which a rolling tail never reorders. For a reader that follows the log by line number. Null when there is none.
    /// </summary>
    Task<string?> ReadLogHeadAsync(Guid runId, Guid executionId, CancellationToken ct = default);

    /// <summary>Kills the run's checks, waits for them to end and marks them Cancelled.</summary>
    Task CancelRunAsync(Guid runId);

    /// <summary>Lets go of what is held for a run that has ended or been deleted. Nothing is killed: a run with a check still running keeps its state.</summary>
    void ReleaseRun(Guid runId);
}

/// <summary>
/// What <see cref="IRunChecks.StartAsync"/> began: <see cref="Executions"/> is the attempt that was joined, found or
/// queued, then the repeats behind it, so the last one ends last. <see cref="Cached"/> is true when the first is a
/// stored result and nothing was started for it; <see cref="Joined"/> when it was already running.
/// </summary>
public sealed record CheckStart(IReadOnlyList<CheckExecution> Executions, string TreeHash, bool Cached, bool Joined);

/// <summary>One check at the worktree as it is, <see cref="Check"/> named as it was asked for.</summary>
public sealed record CheckCurrentTree(string Check, string TreeHash, bool DefinitionChanged, string? DefinitionError, bool OnDemand = false);

/// <summary>A check of <c>ild.config.json</c>. One that is <see cref="OnDemand"/> runs only when named: "all checks" leaves it out.</summary>
public sealed record DefinedCheck(string Name, bool OnDemand = false)
{
    public override string ToString() => OnDemand ? $"{Name} (on demand)" : Name;

    public static string Listed(IEnumerable<DefinedCheck> checks) => string.Join(", ", checks);
}

/// <summary>A tree a check was run at: its latest attempt, and how the finished attempts at the latest definition did.</summary>
public sealed record CheckTestedTree(
    string Check, string TreeHash, IReadOnlyList<string> Labels, Guid LatestExecutionId, CheckExecutionState State,
    int Attempts, int PassedAttempts, DateTime LastAt, bool OnDemand = false);

/// <summary>The check has no finished execution at a tree a comparison needs.</summary>
public sealed class CheckNotTestedException(string check, string treeHash)
    : InvalidOperationException($"Check '{check}' has no finished execution at tree {treeHash}.");

/// <summary>
/// The check cannot be run or read: it is not defined or not valid, the run has no worktree, the worktree or the base
/// branch cannot be read, or the tree kept changing. The message says which. Anything else thrown by the check service is
/// a fault, not a state of the check.
/// </summary>
public sealed class CheckUnavailableException(string message, Exception? inner = null) : InvalidOperationException(message, inner)
{
    /// <summary>The check was given up on because the worktree kept changing while it ran.</summary>
    public bool TreeKeptChanging { get; init; }
}
