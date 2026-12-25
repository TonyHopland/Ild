using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <summary>How a request to make a run's lost pod again ended.</summary>
public enum RunPodRestoreOutcome
{
    /// <summary>The pod was made again; <see cref="RunPodRestoreResult.Message"/> says what of the run's work came back.</summary>
    Restored,
    /// <summary>The pod is there (or the host has none to lose): nothing was done.</summary>
    AlreadyPresent,
    /// <summary>The pod is gone and the host cannot make it again: it keeps no record of what the run was made from.</summary>
    CannotRestore,
    /// <summary>No run holds that worktree.</summary>
    NoRun,
}

public sealed record RunPodRestoreResult(RunPodRestoreOutcome Outcome, string Message);

/// <summary>Makes a run's lost pod again on a person's request, outside any node (ADR-0040).</summary>
public interface IRunPodRestorer
{
    /// <summary>The id of the run holding <paramref name="worktreePath"/> when its pod no longer exists and could be restored; null otherwise.</summary>
    Task<Guid?> LostRunAsync(string worktreePath, CancellationToken ct = default);

    /// <summary>
    /// Makes the pod of the run holding <paramref name="worktreePath"/> again, on its surviving volume or from its checkpoint, and records on
    /// the run what came back. Runs no node, sends no message and never changes the run's status.
    /// </summary>
    Task<RunPodRestoreResult> RestoreAsync(string worktreePath, CancellationToken ct = default);
}

public sealed class RunPodRestorer(ILoopRunStore runs, IRunHost host, IEventLogService events, ILogger<RunPodRestorer> logger) : IRunPodRestorer
{
    // Only a Kubernetes run is made again from a record kept with it; a lost Docker or Podman container is not reported here, since a
    // Restore pod button for it would end in a refusal.
    public async Task<Guid?> LostRunAsync(string worktreePath, CancellationToken ct = default)
    {
        if (host.Kind != RunHostKind.Kubernetes
            || await runs.GetByWorktreePathAsync(worktreePath) is not { } run
            || host.PredatesContainers(run.WorktreePath))
            return null;
        return await host.GetTerminationAsync(run.Id, ct: ct) is { Kind: RunTerminationKind.PodLost } ? run.Id : null;
    }

    public async Task<RunPodRestoreResult> RestoreAsync(string worktreePath, CancellationToken ct = default)
    {
        if (await runs.GetByWorktreePathAsync(worktreePath) is not { } run)
            return new(RunPodRestoreOutcome.NoRun, "No run holds this worktree.");
        if (host.Kind != RunHostKind.Kubernetes || host.PredatesContainers(run.WorktreePath))
            return new(RunPodRestoreOutcome.CannotRestore, "Only a run in a Kubernetes pod can be made again; this run's host keeps nothing to restore it from.");

        string? recovered;
        try
        {
            recovered = await host.RecoverAsync(run.Id, ct);
        }
        catch (RunEnvironmentUnpreparedException ex)
        {
            logger.LogWarning(ex, "Run {RunId}: its lost environment could not be made again", run.Id);
            return new(RunPodRestoreOutcome.CannotRestore, ex.Message);
        }
        if (recovered is not null)
        {
            await LostRunEnvironment.RecordAsync(events, logger, LogLevel.Information, run.Id, recovered);
            return new(RunPodRestoreOutcome.Restored, recovered);
        }

        return await host.GetTerminationAsync(run.Id, ct: ct) is { Kind: RunTerminationKind.PodLost }
            ? new(RunPodRestoreOutcome.CannotRestore, "The run's pod no longer exists and the host kept nothing to make it again from. The work item has to be started again.")
            : new(RunPodRestoreOutcome.AlreadyPresent, "The pod is already present; nothing was restored.");
    }
}
