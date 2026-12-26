namespace ILD.Core.Services.Interfaces;

/// <summary>
/// End-of-run removal: once a run has ended (Completed or Cancelled) and no loop
/// drives it, its worktree, local branch and AI session snapshots go and the run
/// row, history included, stays until retention deletes it. A run that ended because
/// it lost its work item keeps them until then (<c>LoopRun.WorkKept</c>). Called when a run
/// ends by any route, and by the retention sweeper as a backstop for whatever a
/// finished run left behind. The run's checks are stopped first, a pinned
/// run's included; a pinned run keeps everything else.
/// </summary>
public interface IFinishedRunCleaner
{
    /// <summary>
    /// Stop the run's checks, then remove its local state through <c>RunCleanup</c>.
    /// Touches nothing, and returns false, while the engine still drives the run,
    /// or when it is gone or has not ended. A Failed run, and a run whose work is
    /// kept, is removed only with <paramref name="includeKept"/>; without it a kept
    /// run only lets its custom branch name go, for another run to use. A pinned run that has ended has its checks
    /// stopped and their unfinished executions marked Cancelled, keeps its
    /// worktree, branch and sessions, and returns false. A second call while one is in flight for
    /// the same run returns false at once, and the one in flight then tries again
    /// unless it already removed everything, so a call made once the run ended
    /// or was let go is never lost. True when the run's local state was
    /// removed; a failure is logged and leaves the run's pointers for a later
    /// attempt. Never throws.
    /// </summary>
    Task<bool> RemoveLocalStateAsync(Guid runId, bool includeKept = false);
}
