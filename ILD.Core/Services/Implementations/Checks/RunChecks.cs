using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ILD.Core.Services.Implementations.Executors;
using ILD.Core.Services.Implementations.PackageFeeds;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Isolated;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations.Checks;

/// <inheritdoc cref="IRunChecks"/>
public sealed class RunChecks : IRunChecks
{
    /// <summary>How often a check is run again because the tree changed under it before it is reported as never holding still.</summary>
    internal const int MaxTreeTries = 3;

    /// <summary>How often a running check is killed because the tree moved under it before it is reported as never holding still.</summary>
    internal const int MaxTreeMoves = 20;

    /// <summary>How often the tree of a running check is read again, so a check whose tree moved (a commit, an edit) is killed rather than run to the end for a result that cannot count.</summary>
    internal static readonly TimeSpan DefaultTreeWatch = TimeSpan.FromSeconds(10);

    // Hashes the worktree as it is, uncommitted changes included, without touching its index or branch: a copy of
    // the index outside the worktree takes `git add -A`. With a base ref ($2) it hashes that commit's tree instead,
    // from a temporary index seeded by `git read-tree`. The first line is the tree, which is the hash of a check without
    // paths. Each check with paths follows as arguments, the number of its pathspecs and then those, and adds the entries
    // (mode, object, path) under them and a line holding only a dot, for TreeListing to hash.
    // A file can vanish between git listing and reading it, so `git add` gets three tries.
    private const string TreeHashScript = """
        cd -- "$1" || exit 1
        base=$2
        shift 2
        d=$(mktemp -d) || exit 1
        trap 'rm -rf -- "$d"' EXIT
        if [ -n "$base" ]; then
          GIT_INDEX_FILE="$d/index" git read-tree "$base" || exit 1
          export GIT_INDEX_FILE="$d/index"
        else
          cp -- "$(git rev-parse --git-path index)" "$d/index" 2>/dev/null || GIT_INDEX_FILE="$d/index" git read-tree HEAD 2>/dev/null
          export GIT_INDEX_FILE="$d/index"
          git add -A 2>/dev/null || { sleep 0.2; git add -A 2>/dev/null; } || { sleep 0.2; git add -A; } || exit 1
        fi
        git write-tree || exit 1
        while [ "$#" -gt 0 ]; do
          n=$1
          shift
          (
            i=0
            while [ "$i" -lt "$n" ]; do set -- "$@" "$1"; shift; i=$((i+1)); done
            shift $(($# - n))
            git ls-files -s -- "$@"
          ) || exit 1
          shift "$n"
          echo .
        done
        """;

    // One line per entry that differs between two trees ($2, $3), under the paths after them.
    private const string TreeChangesScript = """
        cd -- "$1" || exit 1
        from=$2
        to=$3
        shift 3
        git -c core.quotePath=false diff-tree -r --raw --no-renames --no-abbrev --ignore-submodules=none "$from" "$to" -- "$@"
        """;

    private const int MaxNamedFiles = 10;

    // Stands for a list of changes over the output limit; no raw diff line looks like it.
    private const string TooManyToList = "too many to list";

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<RunChecks> _log;
    private readonly int _headChars;
    private readonly int _tailChars;
    private readonly RunReadLimits _limits;
    private readonly TimeSpan _treeWatch;
    private readonly object _gate = new();
    // Guarded by _gate.
    private readonly Dictionary<Key, Flight> _inFlight = new();
    private readonly Dictionary<Guid, TaskCompletionSource> _finishSignals = new();
    private readonly Dictionary<Guid, CancellationTokenSource> _runTokens = new();
    private readonly Dictionary<(Guid Run, string Check), SemaphoreSlim> _gates = new();
    private readonly ConcurrentDictionary<Guid, CheckLog> _live = new();
    // Guarded by _gate. The process of each check running now, at most one per run and check (see the gate in ExecuteAsync).
    private readonly Dictionary<(Guid Run, string Check), Running> _running = new();

    /// <summary>What a request joins is the key with no <paramref name="RerunsOf"/>; the repeats a request queued are one chain, held under the id of its last row.</summary>
    private sealed record Key(Guid RunId, string Check, string TreeHash, string DefinitionHash, Guid? RerunsOf = null);

    private sealed record Setup(
        Guid RunId, string Worktree, string Check, CheckConfig Config, string DefinitionHash, Guid? RepositoryId, LoopRun Run);

    /// <param name="Stop">Cancels the repeats of one request; null for the attempt a request joins.</param>
    private sealed record Flight(CheckExecution Row, Task<CheckExecution> Task, CancellationTokenSource? Stop = null);

    /// <summary>The worktree as read once: the hash results are stored under, and the git tree of all of it, to tell what changed between two readings.</summary>
    private sealed record TreeReading(string Hash, string Tree);

    /// <summary>A check's process running at <paramref name="Start"/>; cancelling <paramref name="Moved"/> kills it because the tree is no longer that one.</summary>
    private sealed record Running(TreeReading Start, CancellationTokenSource Moved);

    /// <summary>The tree a repeat was queued at is not the worktree's any more, so the repeat would not be one.</summary>
    private sealed class TreeMovedException() : OperationCanceledException("The worktree moved to another tree.");

    private sealed record Begun(CheckStart Start, Task<CheckExecution> Done);

    public RunChecks(IServiceScopeFactory scopes, ILogger<RunChecks> log) : this(scopes, log, CheckLog.DefaultHeadChars, CheckLog.DefaultTailChars) { }

    internal RunChecks(IServiceScopeFactory scopes, ILogger<RunChecks> log, int headChars, int tailChars, RunReadLimits? limits = null, TimeSpan? treeWatch = null)
    {
        _treeWatch = treeWatch ?? DefaultTreeWatch;
        _scopes = scopes;
        _log = log;
        _headChars = headChars;
        _tailChars = tailChars;
        _limits = limits ?? RunReadLimits.FromEnvironment();
    }

    public async Task<CheckExecution> RunAsync(Guid runId, string check, bool rerun = false, CancellationToken ct = default)
        => await (await BeginAsync(runId, check, 0, rerun, ct)).Done.WaitAsync(ct);

    public async Task<CheckStart> StartAsync(Guid runId, string check, int repeat = 0, CancellationToken ct = default)
        => (await BeginAsync(runId, check, repeat, false, ct)).Start;

    private async Task<Begun> BeginAsync(Guid runId, string check, int repeat, bool rerun, CancellationToken ct)
    {
        var setup = await PrepareAsync(runId, check, ct);
        var treeHash = (await ReadTreeAsync(setup, null, ct)).Hash;
        var key = new Key(runId, setup.Check, treeHash, setup.DefinitionHash);
        // Taken before anything is queued: a run stopped from here on cancels what is queued, instead of a new token reviving it.
        CancellationToken runToken;
        lock (_gate) runToken = TokenOf(runId);

        var (primary, done, cached, joined) = await JoinOrStartAsync(setup, key, rerun, runToken, ct);
        if (repeat <= 0)
            return new Begun(new CheckStart([primary], treeHash, cached, joined), done);

        // The repeats run one after another, behind the attempt that is already on its way.
        var rows = new List<CheckExecution>();
        using (var scope = _scopes.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ICheckExecutionStore>();
            for (var i = 0; i < repeat; i++)
                rows.Add(await store.QueueAsync(runId, setup.Check, treeHash, setup.DefinitionHash, CancellationToken.None));
        }
        Task<CheckExecution> chain;
        lock (_gate)
        {
            var chainKey = key with { RerunsOf = rows[^1].Id };
            var stop = CancellationTokenSource.CreateLinkedTokenSource(runToken);
            _inFlight[chainKey] = new Flight(rows[^1], chain = Task.Run(() => RerunAsync(setup, chainKey, done, rows, stop), CancellationToken.None), stop);
        }
        return new Begun(new CheckStart([primary, .. rows], treeHash, false, joined), chain);
    }

    /// <summary>The execution already running at the key, or the stored result there, or a new execution (queued before this returns, so it has its id).</summary>
    private async Task<(CheckExecution Row, Task<CheckExecution> Done, bool Cached, bool Joined)> JoinOrStartAsync(
        Setup setup, Key key, bool rerun, CancellationToken runToken, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_inFlight.TryGetValue(key, out var running))
                return (running.Row, running.Task, false, true);
        }

        CheckExecution row;
        using (var scope = _scopes.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ICheckExecutionStore>();
            if (!rerun && await store.FindFinishedAsync(setup.RunId, setup.Check, key.TreeHash, setup.DefinitionHash, ct) is { } stored)
                return (stored, Task.FromResult(stored), true, false);
            row = await store.QueueAsync(setup.RunId, setup.Check, key.TreeHash, setup.DefinitionHash, CancellationToken.None);
        }

        Flight flight;
        lock (_gate)
        {
            if (!_inFlight.TryGetValue(key, out flight!))
            {
                // Started on the pool so that an execution that ends at once finds its entry to remove.
                _inFlight[key] = new Flight(row, Task.Run(() => ExecuteAsync(setup, key, row, rerun, runToken), CancellationToken.None));
                return (row, _inFlight[key].Task, false, false);
            }
        }
        // Another request queued the same execution first: this row is not needed.
        await ForgetAsync(row);
        return (flight.Row, flight.Task, false, true);
    }

    public async Task<IReadOnlyList<DefinedCheck>> ListChecksAsync(Guid runId, CancellationToken ct = default)
        => (await LoadChecksAsync(runId, ct)).Checks.Select(c => new DefinedCheck(c.Key, c.Value.OnDemand)).ToList();

    public async Task<string> CurrentTreeHashAsync(Guid runId, string check, CancellationToken ct = default)
        => (await ReadTreeAsync(await PrepareAsync(runId, check, ct), null, ct)).Hash;

    public async Task<string> BaseTreeHashAsync(Guid runId, string check, CancellationToken ct = default)
    {
        var setup = await PrepareAsync(runId, check, ct);
        return (await ReadTreeAsync(setup, await BaseRefAsync(setup), ct)).Hash;
    }

    // Prints the config file as the base branch holds it. Exits 3 when the worktree does not know the base, 4 when the base has no such file.
    private const string BaseConfigScript = """
        cd -- "$1" || exit 1
        git rev-parse --git-dir >/dev/null || exit 1
        git rev-parse --verify --quiet "$2^{commit}" >/dev/null || exit 3
        git cat-file -e "$2:./$3" 2>/dev/null || exit 4
        git show "$2:./$3"
        """;

    public async Task<IReadOnlyList<CheckCurrentTree>> ReadCurrentAsync(Guid runId, IReadOnlyList<string>? names = null, CancellationToken ct = default)
    {
        if (names is { Count: 0 })
            return [];
        var (run, checks) = await LoadChecksAsync(runId, ct);
        names ??= checks.Keys.ToList();
        if (names.Count == 0)
            return [];
        using var scope = _scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var repositoryId = await RunRepository.IdOfAsync(run, sp.GetRequiredService<IWorkItemManager>());
        var setups = names.Select(name => SetupOf(run, checks, name, repositoryId)).ToList();
        var commands = sp.GetRunCommands();
        var trees = await ReadTreesAsync(commands, setups, null, ct);
        var (onBase, baseError) = await ReadBaseDefinitionsAsync(commands, setups[0], ct);
        return setups.Select((setup, i) => new CheckCurrentTree(
            names[i], trees[i].Hash,
            onBase is not null && (!onBase.TryGetValue(setup.Check, out var baseConfig) || DefinitionHashOf(baseConfig) != setup.DefinitionHash),
            baseError?.Invoke(setup.Check),
            setup.Config.OnDemand)).ToList();
    }

    /// <summary>The checks <c>origin/&lt;base&gt;</c> defines for the run, or, when they cannot be read, why, as said of one check.</summary>
    private async Task<(IReadOnlyDictionary<string, CheckConfig>? Definitions, Func<string, string>? Error)> ReadBaseDefinitionsAsync(
        IRunCommands commands, Setup setup, CancellationToken ct)
    {
        var baseRef = await BaseRefAsync(setup);
        RunHostOutput result;
        try { result = await RunScriptAsync(commands, setup.Worktree, BaseConfigScript, [baseRef, PreviewConfigLoader.ConfigFileName], ct); }
        catch (CheckUnavailableException ex) { return (null, _ => ex.Message); }
        if (result.ExitCode == 3)
            return (null, check => $"The base branch is not known to the worktree, so check '{check}' cannot be compared with it.");
        // A base without the config file defines no checks, so every check is new.
        if (result.ExitCode == 4)
            return (PreviewConfigLoader.ReadDefinitions(string.Empty), null);
        if (!result.Success)
            return (null, _ => $"Could not read {PreviewConfigLoader.ConfigFileName} on the base branch: {result.StdErr.Trim()}");
        return (PreviewConfigLoader.ReadDefinitions(result.StdOut), null);
    }

    /// <summary><c>origin/&lt;base&gt;</c> for the run: its base branch, or its repository's default.</summary>
    private async Task<string> BaseRefAsync(Setup setup)
    {
        var repository = new Repository();
        if (setup.RepositoryId is { } repositoryId)
        {
            using var scope = _scopes.CreateScope();
            if (scope.ServiceProvider.GetService<IProviderStore>() is { } providers)
                repository = await providers.GetRepositoryByIdAsync(repositoryId) ?? repository;
        }
        return $"origin/{RunBaseBranch.Resolve(setup.Run, repository)}";
    }

    public async Task<IReadOnlyList<CheckTestedTree>> ListTestedAsync(Guid runId, string? check = null, CancellationToken ct = default)
    {
        var defined = await ListChecksAsync(runId, ct);
        var name0 = check is null ? null : (await PrepareAsync(runId, check, ct)).Check;
        var executions = await ListAsync(runId, name0, ct);
        var tested = new List<CheckTestedTree>();
        foreach (var (name, onDemand) in defined.Where(d => name0 is null || d.Name == name0))
        {
            var own = executions.Where(e => e.Check == name && e.SupersededById is null).ToList();
            if (own.Count == 0) continue;
            var current = await TryHashAsync(() => CurrentTreeHashAsync(runId, name, ct));
            var baseHash = await TryHashAsync(() => BaseTreeHashAsync(runId, name, ct));
            foreach (var tree in own.GroupBy(e => e.TreeHash))
            {
                var labels = new List<string>();
                if (tree.Key == current) labels.Add("current");
                if (tree.Key == baseHash) labels.Add("base");
                var latest = tree.OrderByDescending(e => e.StartedAt).First();
                var finished = CheckResultAnalysis.AtLatestDefinition(tree.Where(e => e.State is CheckExecutionState.Passed or CheckExecutionState.Failed).ToList());
                tested.Add(new CheckTestedTree(
                    name, tree.Key, labels, latest.Id, latest.State, finished.Count,
                    finished.Count(e => e.State == CheckExecutionState.Passed), tree.Max(e => e.EndedAt ?? e.StartedAt), onDemand));
            }
        }
        return tested.OrderBy(t => t.Check, StringComparer.Ordinal).ThenByDescending(t => t.LastAt).ToList();
    }

    /// <summary>A hash for a label, or null when it cannot be had (no base branch to compare with, say): a listing goes on without the label.</summary>
    private async Task<string?> TryHashAsync(Func<Task<string>> hash)
    {
        try { return await hash(); }
        catch (CheckUnavailableException ex)
        {
            _log.LogDebug(ex, "No tree hash for a label");
            return null;
        }
    }

    public async Task<int> CancelRepeatsAsync(Guid runId, string check)
    {
        List<Flight> chains;
        lock (_gate)
            chains = _inFlight
                .Where(e => e.Key.RunId == runId && e.Key.RerunsOf is not null && string.Equals(e.Key.Check, check, StringComparison.OrdinalIgnoreCase))
                .Select(e => e.Value)
                .ToList();
        foreach (var chain in chains)
        {
            // Disposed when the chain has just ended on its own: there is nothing left to cancel.
            try { await chain.Stop!.CancelAsync(); }
            catch (ObjectDisposedException) { }
        }
        foreach (var chain in chains)
        {
            try { await chain.Task; }
            catch (Exception ex) { _log.LogDebug(ex, "The repeats of check {Check} of run {RunId} ended as they were cancelled", check, runId); }
        }
        return chains.Count;
    }

    public async Task<bool> CancelStaleAsync(Guid runId, string check, CancellationToken ct = default)
    {
        var setup = await PrepareAsync(runId, check, ct);
        Running? running;
        lock (_gate) _running.TryGetValue((runId, setup.Check), out running);
        if (running is null || (await ReadTreeAsync(setup, null, ct)).Hash == running.Start.Hash)
            return false;
        await MoveAsync(running);
        return true;
    }

    private static async Task MoveAsync(Running running)
    {
        // Disposed when the process has just ended on its own.
        try { await running.Moved.CancelAsync(); }
        catch (ObjectDisposedException) { }
    }

    public Task NextFinishAsync(Guid runId)
    {
        lock (_gate)
        {
            if (!_finishSignals.TryGetValue(runId, out var signal))
                _finishSignals[runId] = signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return signal.Task;
        }
    }

    private void SignalFinish(Guid runId)
    {
        TaskCompletionSource? signal;
        lock (_gate) _finishSignals.Remove(runId, out signal);
        signal?.TrySetResult();
    }

    public async Task<IReadOnlyList<CheckExecution>> ListAsync(Guid runId, string? check = null, CancellationToken ct = default)
    {
        using var scope = _scopes.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ICheckExecutionStore>().ListAsync(runId, check, ct);
    }

    public async Task<CheckSummary> GetSummaryAsync(Guid runId, string check, string treeHash, CancellationToken ct = default)
    {
        using var scope = _scopes.CreateScope();
        var executions = await scope.ServiceProvider.GetRequiredService<ICheckExecutionStore>().ListSummarizedAsync(runId, check, treeHash, ct);
        return CheckResultAnalysis.SummarizeLatestDefinition(executions);
    }

    public async Task<CheckComparison> CompareAsync(Guid runId, string check, string fromHash, string toHash, CancellationToken ct = default)
    {
        using var scope = _scopes.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ICheckExecutionStore>();
        var from = CheckResultAnalysis.AtLatestDefinition(await store.ListWithResultsAsync(runId, check, fromHash, ct));
        var to = CheckResultAnalysis.AtLatestDefinition(await store.ListWithResultsAsync(runId, check, toHash, ct));
        if (from.Count == 0)
            throw new CheckNotTestedException(check, fromHash);
        if (to.Count == 0)
            throw new CheckNotTestedException(check, toHash);
        if (from.Concat(to).Any(e => e.TestsTrimmed))
            throw new CheckUnavailableException(
                $"Check '{check}' cannot be compared between these trees: the results of its passed tests were removed after the run ended.");
        return CheckResultAnalysis.Compare(CheckResultAnalysis.Summarize(from), CheckResultAnalysis.Summarize(to));
    }

    public Task<string?> ReadLogAsync(Guid runId, Guid executionId, CancellationToken ct = default)
        => ReadLogAsync(runId, executionId, head: false, ct);

    public Task<string?> ReadLogHeadAsync(Guid runId, Guid executionId, CancellationToken ct = default)
        => ReadLogAsync(runId, executionId, head: true, ct);

    private async Task<string?> ReadLogAsync(Guid runId, Guid executionId, bool head, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var execution = await scope.ServiceProvider.GetRequiredService<ICheckExecutionStore>().GetAsync(executionId, ct);
        if (execution is null || execution.LoopRunId != runId) return null;
        if (_live.TryGetValue(executionId, out var live)) return live.Snapshot(head);
        var path = CheckLogFiles.PathOf(runId, executionId);
        return File.Exists(path) ? await File.ReadAllTextAsync(path, ct) : null;
    }

    public async Task CancelRunAsync(Guid runId)
    {
        CancellationTokenSource? token;
        List<Task<CheckExecution>> running;
        lock (_gate)
        {
            _runTokens.Remove(runId, out token);
            running = _inFlight.Where(e => e.Key.RunId == runId).Select(e => e.Value.Task).ToList();
        }
        if (token is not null)
        {
            try { await token.CancelAsync(); }
            finally { token.Dispose(); }
        }
        // The kill is done when each execution has reaped its process and written its state.
        foreach (var execution in running)
        {
            try { await execution; }
            catch (Exception ex) { _log.LogDebug(ex, "A check of run {RunId} ended in an error as the run was stopped", runId); }
        }
        ReleaseRun(runId);
        using var scope = _scopes.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ICheckExecutionStore>().CancelUnfinishedAsync(runId);
    }

    /// <summary>Lets go of what the service holds for a run that has ended or is gone: its lock per check and its cancellation source. A run with a check still in flight keeps them.</summary>
    public void ReleaseRun(Guid runId)
    {
        CancellationTokenSource? token;
        var gates = new List<SemaphoreSlim>();
        lock (_gate)
        {
            if (_inFlight.Keys.Any(k => k.RunId == runId)) return;
            _runTokens.Remove(runId, out token);
            _finishSignals.Remove(runId);
            foreach (var key in _gates.Keys.Where(k => k.Run == runId).ToList())
                if (_gates.Remove(key, out var gate))
                    gates.Add(gate);
        }
        // Only an execution in flight takes a gate, and the run has none, so nothing holds or waits on these.
        token?.Dispose();
        foreach (var gate in gates)
            gate.Dispose();
    }

    internal int HeldStateCount
    {
        get { lock (_gate) return _runTokens.Count + _gates.Count; }
    }

    private CancellationToken TokenOf(Guid runId)
    {
        // Called under _gate.
        if (!_runTokens.TryGetValue(runId, out var source))
            _runTokens[runId] = source = new CancellationTokenSource();
        return source.Token;
    }

    private async Task<(LoopRun Run, IReadOnlyDictionary<string, CheckConfig> Checks)> LoadChecksAsync(Guid runId, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var run = await sp.GetRequiredService<ILoopRunStore>().GetByIdAsync(runId)
            ?? throw new CheckUnavailableException($"Run {runId} not found.");
        if (string.IsNullOrEmpty(run.WorktreePath))
            throw new CheckUnavailableException("The run has no worktree to run a check in.");
        return (run, await ReachRunAsync(() => new PreviewConfigLoader(sp.GetRunFiles()).LoadChecksAsync(run.WorktreePath, ct)));
    }

    /// <summary>What the run host fails with when the run's container cannot be reached, is gone, or was never made.</summary>
    internal static bool IsRunUnreachable(Exception ex) => ex is RunUnreachableException or RunPodLostException or PredatesContainersException;

    /// <summary>A read of the run through its host, where a run that cannot be reached is a check that cannot be read.</summary>
    private static async Task<T> ReachRunAsync<T>(Func<Task<T>> read)
    {
        try { return await read(); }
        catch (Exception ex) when (IsRunUnreachable(ex)) { throw new CheckUnavailableException(ex.Message, ex); }
    }

    private async Task<Setup> PrepareAsync(Guid runId, string check, CancellationToken ct)
    {
        var (run, checks) = await LoadChecksAsync(runId, ct);
        using var scope = _scopes.CreateScope();
        var repositoryId = await RunRepository.IdOfAsync(run, scope.ServiceProvider.GetRequiredService<IWorkItemManager>());
        return SetupOf(run, checks, check, repositoryId);
    }

    private static Setup SetupOf(LoopRun run, IReadOnlyDictionary<string, CheckConfig> checks, string check, Guid? repositoryId)
    {
        var name = checks.Keys.FirstOrDefault(k => string.Equals(k, check, StringComparison.OrdinalIgnoreCase))
            ?? throw new CheckUnavailableException(
                $"Check '{check}' is not defined in {PreviewConfigLoader.ConfigFileName}." +
                (checks.Count == 0 ? " It defines no checks." : $" It defines: {DefinedCheck.Listed(checks.Select(c => new DefinedCheck(c.Key, c.Value.OnDemand)))}."));
        var config = checks[name];
        return new Setup(run.Id, run.WorktreePath!, name, config, DefinitionHashOf(config), repositoryId, run);
    }

    // The profile a check's preview runs is part of what it tests, whatever its paths leave out.
    private static string DefinitionHashOf(CheckConfig config)
        => Convert.ToHexStringLower(SHA256.HashData(config.PreviewProfile is null
            ? JsonSerializer.SerializeToUtf8Bytes(config)
            : JsonSerializer.SerializeToUtf8Bytes(new { Check = config, Profile = config.PreviewProfile })));

    private async Task<TreeReading> ReadTreeAsync(Setup setup, string? baseRef, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        return await ReadTreeAsync(scope.ServiceProvider.GetRunCommands(), setup, ct, baseRef);
    }

    private static async Task<TreeReading> ReadTreeAsync(IRunCommands commands, Setup setup, CancellationToken ct, string? baseRef = null)
        => (await ReadTreesAsync(commands, [setup], baseRef, ct))[0];

    /// <summary>The worktree, or with <paramref name="baseRef"/> that commit, read by one command for all of <paramref name="setups"/>: a reading each.</summary>
    private static async Task<TreeReading[]> ReadTreesAsync(IRunCommands commands, IReadOnlyList<Setup> setups, string? baseRef, CancellationToken ct)
    {
        var scoped = setups.Where(s => s.Config.Paths is { Count: > 0 }).ToList();
        using var listing = new TreeListing();
        var result = await RunScriptAsync(
            commands, setups[0].Worktree, TreeHashScript,
            [baseRef ?? string.Empty, .. scoped.SelectMany(s => (string[])[s.Config.Paths!.Count.ToString(CultureInfo.InvariantCulture), .. Pathspecs(s)])], ct,
            new RunToolStreams(StandardOutputTo: listing));
        // What arrived says how far the script got: to the tree, and then one check with paths after another. A lost
        // connection can fail a script that printed everything, which no one check is to blame for.
        if (!result.Success)
            throw Unhashable((listing.Tree is null ? null : scoped.ElementAtOrDefault(listing.Hashes.Count)) ?? setups[0], result);
        var tree = listing.Tree!;
        var next = 0;
        return setups.Select(s => new TreeReading(s.Config.Paths is { Count: > 0 } ? listing.Hashes[next++] : tree, tree)).ToArray();
    }

    /// <summary>The entries under the check's paths that differ between the two readings, as raw diff lines: mode, object and path.</summary>
    private static async Task<string[]> ChangesAsync(IRunCommands commands, Setup setup, TreeReading from, TreeReading to, CancellationToken ct)
        => (await RunTreeScriptAsync(commands, setup, TreeChangesScript, [from.Tree, to.Tree], ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Runs a script in the worktree with <paramref name="arguments"/> after it and then the check's paths as pathspecs.</summary>
    private static async Task<string> RunTreeScriptAsync(
        IRunCommands commands, Setup setup, string script, IEnumerable<string> arguments, CancellationToken ct)
    {
        var result = await RunScriptAsync(commands, setup.Worktree, script, [.. arguments, .. Pathspecs(setup)], ct);
        return result.Success ? result.StdOut : throw Unhashable(setup, result);
    }

    /// <summary>Runs a script with the worktree as its first argument and <paramref name="arguments"/> after it.</summary>
    private static Task<RunHostOutput> RunScriptAsync(
        IRunCommands commands, string worktree, string script, IEnumerable<string> arguments, CancellationToken ct, RunToolStreams? streams = null)
    {
        List<string> all = ["-c", script, "sh", Path.GetFullPath(worktree), .. arguments];
        return ReachRunAsync(() => commands.RunToolAsync(worktree, "/bin/sh", all, streams, ct));
    }

    private static IEnumerable<string> Pathspecs(Setup setup) => (setup.Config.Paths ?? []).Select(p => $":(glob){p}");

    private static CheckUnavailableException Unhashable(Setup setup, RunHostOutput result)
        => new($"Could not hash the worktree for check '{setup.Check}': {result.StdErr.Trim()}");

    /// <summary>Counts, into <paramref name="changed"/>, the files that differ between two readings, to name them if the check is given up on. False when they could not be listed.</summary>
    private async Task<bool> CountChangesAsync(
        IRunCommands commands, Setup setup, TreeReading from, TreeReading to, Dictionary<string, int> changed, CancellationToken ct)
    {
        try
        {
            foreach (var line in await ChangesAsync(commands, setup, from, to, ct))
            {
                var path = line[(line.IndexOf('\t') + 1)..];
                changed[path] = changed.GetValueOrDefault(path) + 1;
            }
            return true;
        }
        catch (Exception ex) when (ex is CheckUnavailableException or ReadLimitExceededException)
        {
            _log.LogDebug(ex, "Could not list what changed in run {RunId} while check {Check} ran", setup.RunId, setup.Check);
            return false;
        }
    }

    private static string NeverHeldStill(Setup setup, int runs, Dictionary<string, int> changed, bool unlisted)
    {
        var message = $"Check '{setup.Check}' was not reported: the worktree kept changing while it ran ({runs} runs).";
        if (changed.Count == 0)
            return unlisted ? $"{message} The files that changed could not be listed. If the check writes them itself, add them to .gitignore." : message;
        var named = string.Join(", ", changed.OrderByDescending(c => c.Value).ThenBy(c => c.Key, StringComparer.Ordinal).Take(MaxNamedFiles).Select(c => c.Key));
        var more = changed.Count > MaxNamedFiles ? $", and {changed.Count - MaxNamedFiles} more" : string.Empty;
        var partly = unlisted ? " Some changes could not be listed." : string.Empty;
        return $"{message}{partly} If the check writes these files itself, add them to .gitignore: {named}{more}.";
    }

    /// <summary>
    /// Runs the repeats of a request one after another once the attempt before them has ended; returns the last. They are
    /// attempts at the tree the request was made at: once the worktree holds another, the rest are cancelled.
    /// </summary>
    private async Task<CheckExecution> RerunAsync(Setup setup, Key chainKey, Task<CheckExecution> before, List<CheckExecution> rows, CancellationTokenSource stop)
    {
        var next = 0;
        try
        {
            try { await before.WaitAsync(stop.Token); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogInformation(ex, "The attempt before the repeats of check {Check} did not end in a result", setup.Check); }
            CheckExecution last = rows[^1];
            for (; next < rows.Count; next++)
                last = await ExecuteAsync(setup, null, rows[next], true, stop.Token, chainKey.TreeHash);
            return last;
        }
        catch (Exception ex)
        {
            // What was queued and never ran is ended, with the reason when it was not cancelled.
            foreach (var row in rows.Skip(next + 1))
                await EndUnrunAsync(
                    row.Id, ex is OperationCanceledException ? null : $"Not run: an earlier attempt failed: {ex.Message}");
            if (ex is OperationCanceledException && next < rows.Count)
                await EndUnrunAsync(rows[next].Id);
            throw;
        }
        finally
        {
            lock (_gate)
            {
                _inFlight.Remove(chainKey);
                stop.Dispose();
            }
            SignalFinish(setup.RunId);
        }
    }

    /// <param name="pinnedTree">For a repeat, the tree it was queued at: it runs only there, and is cancelled when the worktree holds another.</param>
    private async Task<CheckExecution> ExecuteAsync(Setup setup, Key? key, CheckExecution queued, bool rerun, CancellationToken token, string? pinnedTree = null)
    {
        CheckExecution? row = queued;
        try
        {
            using var scope = _scopes.CreateScope();
            var sp = scope.ServiceProvider;
            var store = sp.GetRequiredService<ICheckExecutionStore>();

            // Two copies of a suite never run in one worktree at once.
            SemaphoreSlim? gate;
            lock (_gate)
            {
                if (!_gates.TryGetValue((setup.RunId, setup.Check), out gate))
                    _gates[(setup.RunId, setup.Check)] = gate = new SemaphoreSlim(1, 1);
            }
            await gate.WaitAsync(token);
            try
            {
                var commands = sp.GetRunCommands();
                TreeReading? next = null;
                var moves = 0;
                var runs = 0;
                var changed = new Dictionary<string, int>(StringComparer.Ordinal);
                var unlisted = false;
                for (var tries = 1; tries <= MaxTreeTries; tries++)
                {
                    // What was waited for may have changed the tree, so it is hashed again.
                    var start = next ?? await ReadTreeAsync(commands, setup, token);
                    var treeHash = start.Hash;
                    if (pinnedTree is not null && treeHash != pinnedTree)
                        throw new TreeMovedException();
                    if (!rerun && await store.FindFinishedAsync(setup.RunId, setup.Check, treeHash, setup.DefinitionHash, token) is { } earlier)
                    {
                        // The id handed out stays, pointing at the execution that holds the result.
                        await EndUnrunAsync(row!.Id, supersededById: earlier.Id);
                        row = null;
                        return earlier;
                    }

                    row = await store.StartAsync(row!.Id, treeHash, token);
                    var cleared = await ClearReportAsync(sp, setup, token);
                    runs++;
                    var (exitCode, movedTo) = await RunWatchedAsync(sp, setup, row, start, token);
                    if (movedTo is not null)
                    {
                        // Killed because the tree moved: a repeat is cancelled, an attempt someone waits on runs again at the new tree.
                        if (pinnedTree is not null)
                            throw new TreeMovedException();
                        unlisted |= !await CountChangesAsync(commands, setup, start, movedTo, changed, token);
                        if (++moves > MaxTreeMoves)
                            break;
                        _log.LogInformation("The tree of run {RunId} moved while check {Check} ran; killed it to run it again", setup.RunId, setup.Check);
                        next = movedTo;
                        tries--;
                        continue;
                    }
                    var after = await ReadTreeAsync(commands, setup, token);
                    if (after.Hash == treeHash)
                    {
                        var (results, reportError) = await ReadReportAsync(sp, setup, cleared, token);
                        var finished = await store.FinishAsync(
                            row.Id, exitCode == 0 ? CheckExecutionState.Passed : CheckExecutionState.Failed, exitCode, CancellationToken.None,
                            results, reportError);
                        row = null;
                        return finished!;
                    }

                    // The result belongs to no tree: the check ran over files that changed under it. The execution
                    // keeps its id and is run again at the tree it now sees.
                    _log.LogInformation("The tree of run {RunId} changed while check {Check} ran; running it again", setup.RunId, setup.Check);
                    if (pinnedTree is not null)
                        throw new TreeMovedException();
                    unlisted |= !await CountChangesAsync(commands, setup, start, after, changed, token);
                    next = after;
                }
                throw new CheckUnavailableException(NeverHeldStill(setup, runs, changed, unlisted)) { TreeKeptChanging = true };
            }
            finally
            {
                gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            if (row is not null)
                await EndUnrunAsync(row.Id);
            throw;
        }
        catch (Exception ex) when (row is not null)
        {
            // Not a result of the suite (it never started, or could not be hashed): the execution ends with the reason, which is no hit, and the caller waiting on its id reads it.
            _log.LogWarning(ex, "Check {Check} of run {RunId} could not be run", setup.Check, setup.RunId);
            await EndUnrunAsync(row.Id, ex.Message, treeKeptChanging: ex is CheckUnavailableException { TreeKeptChanging: true });
            throw;
        }
        finally
        {
            if (key is not null)
                lock (_gate) _inFlight.Remove(key);
            SignalFinish(setup.RunId);
        }
    }

    /// <summary>
    /// Runs the check's process at <paramref name="start"/> while reading the tree again every <see cref="_treeWatch"/>, and kills
    /// it when a change holds for two readings (see <see cref="WatchTreeAsync"/>) or <see cref="CancelStaleAsync"/> found any.
    /// Returns the exit code, or the tree it moved to.
    /// </summary>
    private async Task<(int ExitCode, TreeReading? MovedTo)> RunWatchedAsync(IServiceProvider sp, Setup setup, CheckExecution row, TreeReading start, CancellationToken token)
    {
        using var moved = CancellationTokenSource.CreateLinkedTokenSource(token);
        var running = new Running(start, moved);
        lock (_gate) _running[(setup.RunId, setup.Check)] = running;
        using var stopWatch = new CancellationTokenSource();
        var watch = WatchTreeAsync(setup, running, stopWatch.Token);
        try
        {
            return (await RunProcessAsync(sp, setup, row, start, moved.Token), null);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && moved.IsCancellationRequested)
        {
            return (-1, await ReadTreeAsync(setup, null, token));
        }
        finally
        {
            lock (_gate)
            {
                if (_running.GetValueOrDefault((setup.RunId, setup.Check)) == running)
                    _running.Remove((setup.RunId, setup.Check));
            }
            await stopWatch.CancelAsync();
            await watch;
        }
    }

    /// <summary>
    /// Moves <paramref name="running"/> once two readings in a row hold the same change from its start, so a file written
    /// anew each time, or gone by the next reading, does not restart the check and does not hide an edit that stays. A file
    /// that two readings in a row happen to see with the same content does restart it, even if it went in between. Changes
    /// too many to list in two readings in a row count as the same one.
    /// </summary>
    private async Task WatchTreeAsync(Setup setup, Running running, CancellationToken ct)
    {
        if (_treeWatch == Timeout.InfiniteTimeSpan)
            return;
        try
        {
            var previous = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                await Task.Delay(_treeWatch, ct);
                try
                {
                    using var scope = _scopes.CreateScope();
                    var commands = scope.ServiceProvider.GetRunCommands();
                    var now = await ReadTreeAsync(commands, setup, ct);
                    string[] changes;
                    try { changes = now.Hash == running.Start.Hash ? [] : await ChangesAsync(commands, setup, running.Start, now, ct); }
                    catch (ReadLimitExceededException) { changes = [TooManyToList]; }
                    if (previous.Overlaps(changes))
                    {
                        await MoveAsync(running);
                        return;
                    }
                    previous = new HashSet<string>(changes, StringComparer.Ordinal);
                }
                catch (CheckUnavailableException ex)
                {
                    _log.LogDebug(ex, "Could not hash the tree of run {RunId} while check {Check} ran", setup.RunId, setup.Check);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>The files in the run that match the check's report path: direct children of its directory, since only the last segment may hold wildcards.</summary>
    private static async Task<List<string>> FindReportsAsync(IRunFiles files, Setup setup, CancellationToken ct)
    {
        var path = Path.GetFullPath(Path.Combine(setup.Worktree, setup.Config.Report!.Path));
        var directory = Path.GetDirectoryName(path)!;
        return (await files.ListFilesAsync(directory, Path.GetFileName(path), ct))
            .Select(f => f.Path)
            .Where(p => string.Equals(Path.GetDirectoryName(Path.GetFullPath(p)), directory, StringComparison.Ordinal))
            .ToList();
    }

    /// <summary>What the run host fails with when it cannot list, delete, read or open a file of the run, or the run is gone.</summary>
    private static bool IsRunFileFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or RunPodLostException;

    /// <summary>Deletes what an earlier attempt left at the report path, so this attempt never reads its report. False when something could not be removed.</summary>
    private async Task<bool> ClearReportAsync(IServiceProvider sp, Setup setup, CancellationToken ct)
    {
        if (setup.Config.Report is null) return true;
        try
        {
            var files = sp.GetRunFiles();
            var stale = await FindReportsAsync(files, setup, ct);
            return stale.Count == 0 || await files.DeleteAsync(stale, ct);
        }
        catch (Exception ex) when (IsRunFileFailure(ex))
        {
            _log.LogWarning(ex, "Could not clear the report of check {Check} of run {RunId}", setup.Check, setup.RunId);
            return false;
        }
    }

    /// <summary>
    /// Reads the check's report through the run host. A report that is missing, too big or invalid comes back as an
    /// error and no results; it never changes the execution's state or exit code.
    /// </summary>
    private async Task<(List<CheckTestResult> Results, string? Error)> ReadReportAsync(IServiceProvider sp, Setup setup, bool cleared, CancellationToken ct)
    {
        var results = new List<CheckTestResult>();
        if (setup.Config.Report is not { } report) return (results, null);
        try
        {
            if (!cleared)
                throw new IOException("a report left by an earlier attempt could not be removed");
            var files = sp.GetRunFiles();
            var found = await FindReportsAsync(files, setup, ct);
            if (found.Count == 0)
                throw new FileNotFoundException($"no report was written at '{report.Path}'");
            var limit = _limits.MaxFileBytes;
            foreach (var path in found.Order(StringComparer.Ordinal))
            {
                if (await files.GetFileLengthAsync(path, ct) is { } length && length > limit)
                    throw new IOException($"the report '{Path.GetFileName(path)}' is larger than {limit / RunReadLimits.Megabyte} MB");
                await using var stream = await files.OpenFileForReadAsync(path, ct)
                    ?? throw new FileNotFoundException($"the report '{Path.GetFileName(path)}' could not be opened");
                results.AddRange(TestReportParser.Parse(report.Format, stream));
            }
            return (results, null);
        }
        catch (Exception ex) when (ex is FormatException || IsRunFileFailure(ex))
        {
            _log.LogInformation(ex, "Check {Check} of run {RunId} has no readable test report", setup.Check, setup.RunId);
            return ([], $"Could not read the test report: {ex.Message}");
        }
    }

    private async Task<int> RunProcessAsync(IServiceProvider sp, Setup setup, CheckExecution row, TreeReading start, CancellationToken ct)
    {
        var worktree = Path.GetFullPath(setup.Worktree);
        var workingDirectory = Path.GetFullPath(Path.Combine(worktree, setup.Config.Cwd ?? "."));
        if (workingDirectory != worktree && !workingDirectory.StartsWith(worktree.TrimEnd('/') + "/", StringComparison.Ordinal))
            throw new CheckUnavailableException($"Check '{setup.Check}' has cwd '{setup.Config.Cwd}' outside the worktree.");
        if (!await sp.GetRunFiles().DirectoryExistsAsync(workingDirectory, ct))
            throw new CheckUnavailableException($"Check '{setup.Check}' has cwd '{setup.Config.Cwd}', which is not a directory in the worktree.");

        CheckLogFiles.CreateDirectory(setup.RunId);
        using var log = new CheckLog(CheckLogFiles.PathOf(setup.RunId, row.Id), _headChars, _tailChars);
        _live[row.Id] = log;
        try
        {
            // Declared in this order so that the copy is gone before the next one of the run starts, however this ends.
            using var slot = setup.Config.Preview is null ? null : await HoldCopySlotAsync(setup.RunId, ct);
            await using var copy = setup.Config.Preview is null ? null : await StartCopyAsync(sp, setup, row, start, log, ct);
            var command = copy is null ? setup.Config.Command : PreviewTemplates.ExpandPorts(setup.Config.Command, copy.Ports);
            // ILD shutting down takes the copy away, so the check ends with it rather than fail against nothing.
            using var stoppable = CancellationTokenSource.CreateLinkedTokenSource(ct, copy?.Stopping ?? CancellationToken.None);

            using var prepared = await PreparedRunCommand.CreateAsync(
                sp, setup.RunId, setup.RepositoryId, CmdNodeExecutor.ShellStartInfo(command, workingDirectory), _log, stoppable.Token,
                new Dictionary<string, string> { [CheckShimFiles.OffVariable] = CheckShimFiles.Off });
            using var process = await sp.GetRunCommands().StartCommandAsync(prepared.Command with { MarkProcesses = true }, stoppable.Token);
            var pumps = Task.WhenAll(
                BoundedOutput.PumpAsync(process.StandardOutput, long.MaxValue, text => { log.Append(text); return Task.CompletedTask; }),
                BoundedOutput.PumpAsync(process.StandardError, long.MaxValue, text => { log.Append(text); return Task.CompletedTask; }));
            try
            {
                await process.WaitForExitAsync(stoppable.Token);
                await pumps.WaitAsync(stoppable.Token);
            }
            catch (OperationCanceledException)
            {
                var reaped = await CmdNodeExecutor.ReapAsync(process);
                if (reaped.Length > 0) _log.LogWarning("Check {Check} of run {RunId} was cancelled{Reaped}", setup.Check, setup.RunId, reaped);
                throw;
            }
            // Neither is the check's own result, so neither may be stored as one: the next request runs it again.
            if (process.ExitCode is ExecRunProcess.ConnectionLostExitCode or ExecRunProcess.KilledExitCode)
                throw new CheckUnavailableException(CouldNotRun(setup.Check, process));
            return process.ExitCode;
        }
        finally
        {
            log.Complete();
            _live.TryRemove(row.Id, out _);
        }
    }

    // One copy per run at a time: each is a whole app beside the checks still running. The key cannot be a check's name.
    private async Task<IDisposable> HoldCopySlotAsync(Guid runId, CancellationToken ct)
    {
        SemaphoreSlim? slot;
        lock (_gate)
        {
            if (!_gates.TryGetValue((runId, CopySlot), out slot))
                _gates[(runId, CopySlot)] = slot = new SemaphoreSlim(1, 1);
        }
        await slot.WaitAsync(ct);
        return new Held(slot);
    }

    private const string CopySlot = " preview copy";

    private sealed class Held(SemaphoreSlim slot) : IDisposable
    {
        public void Dispose() => slot.Release();
    }

    private static async Task<IPreviewCopy> StartCopyAsync(
        IServiceProvider sp, Setup setup, CheckExecution row, TreeReading start, CheckLog log, CancellationToken ct)
    {
        var profile = setup.Config.Preview!.Trim();
        log.Append($"Starting a copy of preview profile '{profile}'...\n");
        var feeds = (await sp.GetRequiredService<IPackageFeedResolver>().ResolveAsync(setup.RepositoryId)).Feeds;
        try
        {
            var copy = await sp.GetRequiredService<IWorktreePreviewService>().StartCopyAsync(
                new PreviewCopyRequest(
                    setup.RunId, row.Id, setup.Worktree, start.Tree, profile, JsonSerializer.Serialize(setup.Config.PreviewProfile), feeds), ct);
            log.Append("The preview copy is healthy; running the check.\n");
            return copy;
        }
        catch (PreviewCopyFailedException ex)
        {
            log.Append(ex.Log);
            log.Append($"{ex.Message}\n");
            throw new CheckUnavailableException($"Check '{setup.Check}' could not run. {ex.Message}", ex);
        }
    }

    private static string CouldNotRun(string check, IRunProcess process)
    {
        var why = process.Termination?.Describe()
            ?? (process.ExitCode == ExecRunProcess.ConnectionLostExitCode
                ? "The connection to the run was lost before the check ended."
                : $"It was killed (exit code {ExecRunProcess.KilledExitCode}), often for lack of memory.");
        return $"Check '{check}' could not run to its end. {why}";
    }

    private async Task ForgetAsync(CheckExecution row)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            await scope.ServiceProvider.GetRequiredService<ICheckExecutionStore>().DeleteAsync(row.Id);
            CheckLogFiles.Delete(row.LoopRunId, row.Id);
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException)
        {
            _log.LogWarning(ex, "Could not remove check execution {Id} that never produced a result", row.Id);
        }
    }

    private async Task EndUnrunAsync(Guid id, string? error = null, Guid? supersededById = null, bool treeKeptChanging = false)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            await scope.ServiceProvider.GetRequiredService<ICheckExecutionStore>().EndUnrunAsync(id, error, supersededById, treeKeptChanging, CancellationToken.None);
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException)
        {
            _log.LogWarning(ex, "Could not end check execution {Id} without a result", id);
        }
    }
}
