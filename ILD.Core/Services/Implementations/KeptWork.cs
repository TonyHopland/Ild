using ILD.Data.Entities;

namespace ILD.Core.Services.Implementations;

/// <summary>What a run that lost its work item says of the work it leaves behind (<see cref="LoopRun.WorkKept"/>).</summary>
public static class KeptWork
{
    public static string Reason(string reason, LoopRun run)
        => $"{reason}. Its work is kept until finished runs are removed: worktree {run.WorktreePath}, branch {Executors.RunWorktreeNaming.BranchFor(run.WorkItemId, run.Id)}. "
            + "Clean up worktree under Run actions removes it now";
}
