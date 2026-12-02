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
    /// <summary>Whether the pod or container of the run holding <paramref name="worktreePath"/> no longer exists.</summary>
    Task<bool> IsLostAsync(string worktreePath, CancellationToken ct = default);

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
    public async Task<bool> IsLostAsync(string worktreePath, CancellationToken ct = default)
        => host.Kind == RunHostKind.Kubernetes
           && await runs.GetByWorktreePathAsync(worktreePath) is { } run
           && !host.PredatesContainers(run.WorktreePath)
           && await host.GetTerminationAsync(run.Id, ct: ct) is { Kind: RunTerminationKind.PodLost };

    public async Task<RunPodRestoreResult> RestoreAsync(string worktreePath, CancellationToken ct = default)
    {
        if (await runs.GetByWorktreePathAsync(worktreePath) is not { } run)
            return new(RunPodRestoreOutcome.NoRun, "No run holds this worktree.");
        if (host.PredatesContainers(run.WorktreePath))
            return new(RunPodRestoreOutcome.AlreadyPresent, "This run has no pod to restore.");

        if (await host.RecoverAsync(run.Id, ct) is { } recovered)
        {
            logger.LogWarning("Run {RunId}: {Recovered}", run.Id, recovered);
            await events.AppendAsync(run.Id, EventType.RunRecovered, recovered);
            return new(RunPodRestoreOutcome.Restored, recovered);
        }

        return await host.GetTerminationAsync(run.Id, ct: ct) is { Kind: RunTerminationKind.PodLost }
            ? new(RunPodRestoreOutcome.CannotRestore, "The run's pod no longer exists and the host kept nothing to make it again from. The work item has to be started again.")
            : new(RunPodRestoreOutcome.AlreadyPresent, "The pod is already present; nothing was restored.");
    }
}
