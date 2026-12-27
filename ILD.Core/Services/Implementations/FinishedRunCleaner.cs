using ILD.Core.Services.Interfaces;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <inheritdoc cref="IFinishedRunCleaner"/>
public sealed class FinishedRunCleaner : IFinishedRunCleaner
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<FinishedRunCleaner> _log;
    private readonly object _gate = new();
    // Guarded by _gate.
    private readonly Dictionary<Guid, Request> _inFlight = new();

    private readonly ClaudeProjectFolders _claudeProjects;

    public FinishedRunCleaner(IServiceScopeFactory scopes, ILogger<FinishedRunCleaner> log, ClaudeProjectFolders claudeProjects)
    {
        _scopes = scopes;
        _log = log;
        _claudeProjects = claudeProjects;
    }

    /// <summary>
    /// The removal running for one run. A call that arrives meanwhile may know more
    /// than the running one did when it read the run — that the run has ended, or
    /// that the engine let it go — so it asks for another attempt instead of being
    /// dropped.
    /// </summary>
    private sealed class Request
    {
        public bool Again;
        public bool IncludeKept;
    }

    public async Task<bool> RemoveLocalStateAsync(Guid runId, bool includeKept = false)
    {
        Request mine;
        lock (_gate)
        {
            if (_inFlight.TryGetValue(runId, out var running))
            {
                running.Again = true;
                running.IncludeKept |= includeKept;
                return false;
            }
            _inFlight[runId] = mine = new Request { IncludeKept = includeKept };
        }

        while (true)
        {
            var removed = await RemoveOnceAsync(runId, includeKept);
            lock (_gate)
            {
                if (removed || !mine.Again)
                {
                    _inFlight.Remove(runId);
                    return removed;
                }
                mine.Again = false;
                includeKept = mine.IncludeKept;
            }
        }
    }

    private async Task<bool> RemoveOnceAsync(Guid runId, bool includeKept)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var sp = scope.ServiceProvider;

            if (await RunCleanup.IsDrivenByEngineAsync(sp, runId))
                return false;

            var runs = sp.GetRequiredService<ILoopRunStore>();
            var run = await runs.GetByIdAsync(runId);
            if (run is null) return false;
            if (!RunCleanup.HasEnded(run) && !(includeKept && run.Status == LoopRunStatus.Failed))
                return false;
            if (run.WorkKept && !includeKept)
            {
                // An item that is elsewhere offers no way to stop it.
                await sp.GetRequiredService<IRunReclaimer>().StopPreviewAsync(run);
                // The branch name goes to whichever run needs it next, and the kept work stays under the run's own.
                if (sp.GetService<IRunBranchRenameService>() is { } names)
                    await names.FreeCustomNameAsync(runId);
                return false;
            }

            // A check the run started ends with it, before its worktree goes.
            if (sp.GetService<IRunChecks>() is { } checks)
                await checks.CancelRunAsync(runId);
            if (run.Retain) return false;

            var outcome = await RunCleanup.CleanUpAsync(
                run, sp.GetRequiredService<IRunReclaimer>(), runs, sp.GetRequiredService<IAdapterSessionSnapshotStore>(), _claudeProjects,
                sp.GetRequiredService<AgentTerminalHolds>());
            if (outcome == RunCleanupOutcome.ReclaimFailed)
                _log.LogWarning("Run {RunId} ended but its worktree or branch could not be removed; the retention sweeper retries", runId);
            return outcome == RunCleanupOutcome.Cleaned;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Removing the local state of ended run {RunId} failed; the retention sweeper retries", runId);
            return false;
        }
    }
}
