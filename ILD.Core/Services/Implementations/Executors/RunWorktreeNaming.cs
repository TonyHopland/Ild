using ILD.Data.Entities;

namespace ILD.Core.Services.Implementations.Executors;

/// <summary>
/// Branch (and therefore worktree path) naming for a run. Each run gets its
/// own branch so that two runs of the same work item never share one — git
/// forbids two worktrees checked out on the same branch, and a shared branch
/// is what let a prior run's commits leak into the next run. See ADR-0008.
/// </summary>
/// <remarks>
/// The name is a single flat segment under <c>ild/</c> (<c>-run-</c>, not
/// <c>/run-</c>) on purpose: a nested <c>ild/wi-X/run-Y</c> would collide
/// (git ref dir/file conflict) with any legacy <c>ild/wi-X</c> branch left
/// over from the old per-work-item scheme.
/// </remarks>
internal static class RunWorktreeNaming
{
    public static string BranchFor(string workItemId, Guid runId)
        => $"ild/wi-{Sanitize(workItemId)}-run-{runId:N}";

    /// <summary>
    /// What a request about the run's claim says of its branch: the custom one, empty when it has a generated one, and
    /// nothing once the run has given its branch up.
    /// </summary>
    public static string? ClaimedBranchOf(LoopRun run)
        => string.IsNullOrEmpty(run.BranchName) ? null : CustomBranchOf(run) ?? string.Empty;

    /// <summary>The run's branch when a person named it, or null when it has the generated name or no branch yet.</summary>
    public static string? CustomBranchOf(LoopRun run)
        => string.IsNullOrEmpty(run.BranchName) || run.BranchName == BranchFor(run.WorkItemId, run.Id) ? null : run.BranchName;

    private static string Sanitize(string id)
    {
        if (string.IsNullOrEmpty(id)) return "unknown";
        var chars = id.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-').ToArray();
        return new string(chars);
    }
}
