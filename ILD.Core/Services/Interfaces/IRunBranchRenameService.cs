using ILD.Core.Services.Remote;

namespace ILD.Core.Services.Interfaces;

/// <summary>Why a live run's branch can no longer (or not yet) be renamed. <see cref="Code"/> is stable for the UI; <see cref="Message"/> is for a person.</summary>
public sealed record BranchRenameLock(string Code, string Message)
{
    public const string Ended = "ended";
    public const string NoWorktree = "no-worktree";
    public const string PrOpen = "pr-open";
    public const string ExistingBranch = "existing-branch";
    public const string Pushed = "pushed";
    public const string OriginUnreachable = "origin-unreachable";
}

/// <summary>Whether the run's branch can be renamed now (<see cref="Lock"/> null), and the rename it is waiting to apply or last settled.</summary>
public sealed record BranchRenameState(BranchRenameLock? Lock, string? PendingBranchName, string? LastRenameNote)
{
    public bool Eligible => Lock is null;

    /// <summary>Whether <see cref="LastRenameNote"/> says the last request was dropped rather than applied.</summary>
    public bool LastRenameDropped => BranchRenameNotes.IsDropped(LastRenameNote);
}

/// <summary>
/// The note a settled rename leaves on the run (<c>LoopRun.BranchRenameNote</c>). Its wording is for a person; clients are told whether
/// it is a drop by <see cref="IsDropped"/>, which is the only reader of the prefix, so the text can change without breaking them.
/// </summary>
public static class BranchRenameNotes
{
    private const string DroppedPrefix = "Dropped: ";

    public static string Dropped(string reason) => DroppedPrefix + reason;

    public static bool IsDropped(string? note) => note?.StartsWith(DroppedPrefix, StringComparison.Ordinal) == true;
}

public enum BranchRenameOutcome
{
    /// <summary>The branch was renamed at once.</summary>
    Applied,
    /// <summary>Saved on the run; the engine applies it before the next node runs.</summary>
    Pending,
    /// <summary>The run already has that branch (any pending rename was withdrawn).</summary>
    Unchanged,
    NotFound,
    /// <summary>The name is not a legal branch name.</summary>
    Invalid,
    /// <summary>The run's branch can not be renamed (see the message).</summary>
    NotEligible,
    /// <summary>Another run, a local branch or origin already has the name.</summary>
    Taken,
    /// <summary>The run was parked and the rename was tried at once, and refused; the message says why.</summary>
    Dropped,
}

public sealed record BranchRenameResult(BranchRenameOutcome Outcome, string? Message = null, string? BranchName = null)
{
    public bool Accepted => Outcome is BranchRenameOutcome.Applied or BranchRenameOutcome.Pending or BranchRenameOutcome.Unchanged;
}

/// <summary>
/// Renames the branch of a live run until it is pushed (ADR-0008). A request is saved on the run and the engine applies it
/// between nodes, because git must never change under a running agent; a parked run has no agent, so it is applied at once.
/// </summary>
public interface IRunBranchRenameService
{
    /// <summary>Whether the run's branch can be renamed now, read fresh (origin is asked).</summary>
    Task<BranchRenameState?> StateAsync(Guid runId, CancellationToken ct = default);

    /// <summary>
    /// Ask for the run's branch to become <paramref name="branchName"/>; blank asks for the generated name. The work item gets the
    /// name first, so the next run uses it too and a name another claimed item works on is refused before anything changes.
    /// </summary>
    Task<BranchRenameResult> RequestAsync(Guid runId, string? branchName, WorkItemActor actor, CancellationToken ct = default);

    /// <summary>
    /// Apply the run's pending rename, if it has one. Under the repository's lock the run is checked again: a branch pushed meanwhile,
    /// a name taken meanwhile, or a refusal from git or the host drops the request with the reason noted on the run and in its event log,
    /// and gives the work item back the name the run has. Never throws for those.
    /// </summary>
    Task ApplyPendingAsync(Guid runId, CancellationToken ct = default);

    /// <summary>
    /// Gives the branch of an ended run whose work is kept (<c>LoopRun.WorkKept</c>) its generated name, when it has a custom one, so
    /// another run can use that. Does nothing for any other run.
    /// </summary>
    Task FreeCustomNameAsync(Guid runId, CancellationToken ct = default);
}
