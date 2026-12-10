using System.Collections.Concurrent;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ILD.Core.Services.Implementations.Executors;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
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

    // Hashes the worktree as it is, uncommitted changes included, without touching its index or branch: a copy of
    // the index outside the worktree takes `git add -A`. Without paths that is the tree; with paths, the entries
    // (mode, object, path) under them, which are hashed by the caller.
    private const string TreeHashScript = """
        cd -- "$1" || exit 1
        shift
        d=$(mktemp -d) || exit 1
        trap 'rm -rf -- "$d"' EXIT
        cp -- "$(git rev-parse --git-path index)" "$d/index" 2>/dev/null || GIT_INDEX_FILE="$d/index" git read-tree HEAD 2>/dev/null
        export GIT_INDEX_FILE="$d/index"
        git add -A || exit 1
        if [ "$#" -eq 0 ]; then git write-tree; else git ls-files -s -- "$@"; fi
        """;

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<RunChecks> _log;
    private readonly int _headChars;
    private readonly int _tailChars;
    private readonly RunReadLimits _limits;
    private readonly object _gate = new();
    // Guarded by _gate.
    private readonly Dictionary<Key, Task<CheckExecution>> _inFlight = new();
    private readonly Dictionary<Guid, CancellationTokenSource> _runTokens = new();
    private readonly ConcurrentDictionary<Guid, CheckLog> _live = new();
    private readonly ConcurrentDictionary<(Guid Run, string Check), SemaphoreSlim> _gates = new();

    private sealed record Key(Guid RunId, string Check, string TreeHash, string DefinitionHash);

    private sealed record Setup(Guid RunId, string Worktree, string Check, CheckConfig Config, string DefinitionHash, Guid? RepositoryId);

    public RunChecks(IServiceScopeFactory scopes, ILogger<RunChecks> log) : this(scopes, log, CheckLog.DefaultHeadChars, CheckLog.DefaultTailChars) { }

    internal RunChecks(IServiceScopeFactory scopes, ILogger<RunChecks> log, int headChars, int tailChars, RunReadLimits? limits = null)
    {
        _scopes = scopes;
        _log = log;
        _headChars = headChars;
        _tailChars = tailChars;
        _limits = limits ?? RunReadLimits.FromEnvironment();
    }

    public async Task<CheckExecution> RunAsync(Guid runId, string check, bool rerun = false, CancellationToken ct = default)
    {
        var setup = await PrepareAsync(runId, check, ct);
        string treeHash;
        using (var scope = _scopes.CreateScope())
            treeHash = await HashTreeAsync(scope.ServiceProvider.GetRunCommands(), setup, ct);

        var key = new Key(runId, setup.Check, treeHash, setup.DefinitionHash);
        Task<CheckExecution> execution;
        lock (_gate)
        {
            if (!_inFlight.TryGetValue(key, out execution!))
            {
                var token = TokenOf(runId);
                // Started on the pool so that an execution that ends at once finds its entry to remove.
                _inFlight[key] = execution = Task.Run(() => ExecuteAsync(setup, key, rerun, token), CancellationToken.None);
            }
        }
        return await execution.WaitAsync(ct);
    }

    public async Task<IReadOnlyList<CheckExecution>> ListAsync(Guid runId, string? check = null, CancellationToken ct = default)
    {
        using var scope = _scopes.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ICheckExecutionStore>().ListAsync(runId, check, ct);
    }

    public async Task<CheckSummary> GetSummaryAsync(Guid runId, string check, string treeHash, CancellationToken ct = default)
    {
        using var scope = _scopes.CreateScope();
        var executions = await scope.ServiceProvider.GetRequiredService<ICheckExecutionStore>().ListWithResultsAsync(runId, check, treeHash, ct);
        return CheckResultAnalysis.Summarize(AtLatestDefinition(executions));
    }

    public async Task<CheckComparison> CompareAsync(Guid runId, string check, string fromHash, string toHash, CancellationToken ct = default)
    {
        using var scope = _scopes.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ICheckExecutionStore>();
        var from = AtLatestDefinition(await store.ListWithResultsAsync(runId, check, fromHash, ct));
        var to = AtLatestDefinition(await store.ListWithResultsAsync(runId, check, toHash, ct));
        if (from.Count == 0)
            throw new InvalidOperationException($"Check '{check}' has no finished execution at tree {fromHash}.");
        if (to.Count == 0)
            throw new InvalidOperationException($"Check '{check}' has no finished execution at tree {toHash}.");
        return CheckResultAnalysis.Compare(CheckResultAnalysis.Summarize(from), CheckResultAnalysis.Summarize(to));
    }

    /// <summary>The executions at the definition hash of the latest finished one: attempts at an older definition of the check are not attempts at this one.</summary>
    private static List<CheckExecution> AtLatestDefinition(IReadOnlyList<CheckExecution> executions)
    {
        var latest = executions.OrderByDescending(e => e.EndedAt).FirstOrDefault()?.DefinitionHash;
        return executions.Where(e => e.DefinitionHash == latest).ToList();
    }

    public async Task<string?> ReadLogAsync(Guid runId, Guid executionId, CancellationToken ct = default)
    {
        using var scope = _scopes.CreateScope();
        var execution = await scope.ServiceProvider.GetRequiredService<ICheckExecutionStore>().GetAsync(executionId, ct);
        if (execution is null || execution.LoopRunId != runId) return null;
        if (_live.TryGetValue(executionId, out var live)) return live.Snapshot();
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
            running = _inFlight.Where(e => e.Key.RunId == runId).Select(e => e.Value).ToList();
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
            catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException) { }
        }
        ReleaseRun(runId);
        using var scope = _scopes.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ICheckExecutionStore>().CancelUnfinishedAsync(runId);
    }

    /// <summary>Lets go of what the service holds for a run that has ended or is gone: its lock per check and its cancellation source. A run with a check still in flight keeps them.</summary>
    public void ReleaseRun(Guid runId)
    {
        CancellationTokenSource? token;
        lock (_gate)
        {
            // A check still in flight holds both.
            if (_inFlight.Keys.Any(k => k.RunId == runId)) return;
            _runTokens.Remove(runId, out token);
        }
        token?.Dispose();
        foreach (var key in _gates.Keys.Where(k => k.Run == runId).ToList())
            if (_gates.TryRemove(key, out var gate))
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

    private async Task<Setup> PrepareAsync(Guid runId, string check, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var run = await sp.GetRequiredService<ILoopRunStore>().GetByIdAsync(runId)
            ?? throw new InvalidOperationException($"Run {runId} not found.");
        if (string.IsNullOrEmpty(run.WorktreePath))
            throw new InvalidOperationException("The run has no worktree to run a check in.");

        var checks = await new PreviewConfigLoader(sp.GetRunFiles()).LoadChecksAsync(run.WorktreePath, ct);
        var name = checks.Keys.FirstOrDefault(k => string.Equals(k, check, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(
                $"Check '{check}' is not defined in {PreviewConfigLoader.ConfigFileName}." +
                (checks.Count == 0 ? " It defines no checks." : $" It defines: {string.Join(", ", checks.Keys)}."));
        var config = checks[name];
        return new Setup(
            runId, run.WorktreePath, name, config, DefinitionHashOf(config),
            await RunRepository.IdOfAsync(run, sp.GetRequiredService<IWorkItemManager>()));
    }

    private static string DefinitionHashOf(CheckConfig config)
        => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(config)));

    private static async Task<string> HashTreeAsync(IRunCommands commands, Setup setup, CancellationToken ct)
    {
        List<string> arguments = ["-c", TreeHashScript, "sh", Path.GetFullPath(setup.Worktree)];
        var paths = setup.Config.Paths is { Count: > 0 } configured ? configured : null;
        if (paths is not null)
            arguments.AddRange(paths.Select(p => $":(glob){p}"));

        var result = await commands.RunToolAsync(setup.Worktree, "/bin/sh", arguments, null, ct);
        if (!result.Success)
            throw new InvalidOperationException($"Could not hash the worktree for check '{setup.Check}': {result.StdErr.Trim()}");
        return paths is null ? result.StdOut.Trim() : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(result.StdOut)));
    }

    private async Task<CheckExecution> ExecuteAsync(Setup setup, Key key, bool rerun, CancellationToken runToken)
    {
        CheckExecution? row = null;
        try
        {
            using var scope = _scopes.CreateScope();
            var sp = scope.ServiceProvider;
            var store = sp.GetRequiredService<ICheckExecutionStore>();
            var treeHash = key.TreeHash;

            if (!rerun && await store.FindFinishedAsync(setup.RunId, setup.Check, treeHash, setup.DefinitionHash, runToken) is { } stored)
                return stored;

            row = await store.QueueAsync(setup.RunId, setup.Check, treeHash, setup.DefinitionHash, runToken);
            // Two copies of a suite never run in one worktree at once.
            var gate = _gates.GetOrAdd((setup.RunId, setup.Check), _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(runToken);
            try
            {
                var commands = sp.GetRunCommands();
                string? next = null;
                for (var tries = 1; tries <= MaxTreeTries; tries++)
                {
                    // What was waited for may have changed the tree, so it is hashed again.
                    treeHash = next ?? await HashTreeAsync(commands, setup, runToken);
                    if (!rerun && await store.FindFinishedAsync(setup.RunId, setup.Check, treeHash, setup.DefinitionHash, runToken) is { } earlier)
                    {
                        await DiscardAsync(store, row);
                        row = null;
                        return earlier;
                    }

                    row = await store.StartAsync(row!.Id, treeHash, runToken);
                    var cleared = await ClearReportAsync(sp, setup, runToken);
                    var exitCode = await RunProcessAsync(sp, setup, row, runToken);
                    var after = await HashTreeAsync(commands, setup, runToken);
                    if (after == treeHash)
                    {
                        var (results, reportError) = await ReadReportAsync(sp, setup, cleared, runToken);
                        var finished = await store.FinishAsync(
                            row.Id, exitCode == 0 ? CheckExecutionState.Passed : CheckExecutionState.Failed, exitCode, CancellationToken.None,
                            results, reportError);
                        row = null;
                        return finished!;
                    }

                    // The result belongs to no tree: the check ran over files that changed under it.
                    _log.LogInformation("The tree of run {RunId} changed while check {Check} ran; running it again", setup.RunId, setup.Check);
                    await DiscardAsync(store, row);
                    row = await store.QueueAsync(setup.RunId, setup.Check, after, setup.DefinitionHash, runToken);
                    next = after;
                }
                await DiscardAsync(store, row!);
                row = null;
                throw new InvalidOperationException(
                    $"Check '{setup.Check}' was not reported: the worktree kept changing while it ran ({MaxTreeTries} tries).");
            }
            finally
            {
                gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            if (row is not null)
                await FinishAfterFailureAsync(row.Id, CheckExecutionState.Cancelled);
            throw;
        }
        catch when (row is not null)
        {
            // Not a result of the suite (it never started, or could not be hashed): nothing to keep or to serve as a hit.
            await ForgetAsync(row);
            throw;
        }
        finally
        {
            lock (_gate) _inFlight.Remove(key);
        }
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


    private async Task<int> RunProcessAsync(IServiceProvider sp, Setup setup, CheckExecution row, CancellationToken ct)
    {
        var worktree = Path.GetFullPath(setup.Worktree);
        var workingDirectory = Path.GetFullPath(Path.Combine(worktree, setup.Config.Cwd ?? "."));
        if (workingDirectory != worktree && !workingDirectory.StartsWith(worktree.TrimEnd('/') + "/", StringComparison.Ordinal))
            throw new InvalidOperationException($"Check '{setup.Check}' has cwd '{setup.Config.Cwd}' outside the worktree.");
        if (!await sp.GetRunFiles().DirectoryExistsAsync(workingDirectory, ct))
            throw new InvalidOperationException($"Check '{setup.Check}' has cwd '{setup.Config.Cwd}', which is not a directory in the worktree.");

        CheckLogFiles.CreateDirectory(setup.RunId);
        using var log = new CheckLog(CheckLogFiles.PathOf(setup.RunId, row.Id), _headChars, _tailChars);
        _live[row.Id] = log;
        try
        {
            using var prepared = await PreparedRunCommand.CreateAsync(
                sp, setup.RunId, setup.RepositoryId, CmdNodeExecutor.ShellStartInfo(setup.Config.Command, workingDirectory), _log, ct);
            using var process = await sp.GetRunCommands().StartCommandAsync(prepared.Command, ct);
            var pumps = Task.WhenAll(
                BoundedOutput.PumpAsync(process.StandardOutput, long.MaxValue, text => { log.Append(text); return Task.CompletedTask; }),
                BoundedOutput.PumpAsync(process.StandardError, long.MaxValue, text => { log.Append(text); return Task.CompletedTask; }));
            try
            {
                await process.WaitForExitAsync(ct);
                await pumps.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                var reaped = await CmdNodeExecutor.ReapAsync(process);
                if (reaped.Length > 0) _log.LogWarning("Check {Check} of run {RunId} was cancelled{Reaped}", setup.Check, setup.RunId, reaped);
                throw;
            }
            return process.ExitCode;
        }
        finally
        {
            log.Complete();
            _live.TryRemove(row.Id, out _);
        }
    }

    private async Task DiscardAsync(ICheckExecutionStore store, CheckExecution row)
    {
        await store.DeleteAsync(row.Id);
        CheckLogFiles.Delete(row.LoopRunId, row.Id);
    }

    private async Task ForgetAsync(CheckExecution row)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            await DiscardAsync(scope.ServiceProvider.GetRequiredService<ICheckExecutionStore>(), row);
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException)
        {
            _log.LogWarning(ex, "Could not remove check execution {Id} that never produced a result", row.Id);
        }
    }

    private async Task FinishAfterFailureAsync(Guid id, CheckExecutionState state)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            await scope.ServiceProvider.GetRequiredService<ICheckExecutionStore>().FinishAsync(id, state, null, CancellationToken.None);
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException)
        {
            _log.LogWarning(ex, "Could not mark check execution {Id} {State}", id, state);
        }
    }
}
