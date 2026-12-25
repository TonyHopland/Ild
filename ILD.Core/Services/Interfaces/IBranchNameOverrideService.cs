namespace ILD.Core.Services.Interfaces;

/// <summary>Whether a run's custom branch is already on <c>origin</c>, as far as the remote answered.</summary>
public enum RemoteBranchState
{
    Unknown,
    Existing,
    New,
}

/// <summary>
/// What a work item's custom branch name is worth right now. A <see cref="ValidationError"/> says the name itself
/// may not be used (it is illegal, or it is the base or default branch), so it blocks a save. A
/// <see cref="Conflict"/> says something holds it, which moves between the save and the run, so at save time it is
/// only advice; the binding answer is the one taken at run start.
/// </summary>
public sealed record BranchNameVerdict(string? ValidationError, string? Conflict, RemoteBranchState State = RemoteBranchState.Unknown)
{
    /// <summary>Nothing speaks against the name; <see cref="State"/> was not established.</summary>
    public static readonly BranchNameVerdict Usable = new(null, null);

    /// <summary>The single reason this name cannot be used, or null when it can.</summary>
    public string? Problem => ValidationError ?? Conflict;

    public bool IsUsable => Problem is null;
}

/// <summary>Vets a work item's <c>BranchNameOverride</c> against the runs, the base clone and <c>origin</c> (ADR-0008).</summary>
public interface IBranchNameOverrideService
{
    /// <summary>
    /// Whether the next run of <paramref name="workItemId"/> can use <paramref name="branchName"/>, and whether it
    /// continues that branch or creates it. The base branch and the repository's default branch are refused, as is a
    /// branch a run holds, or a local branch that <c>origin</c> does not have. A remote that does not answer leaves
    /// the state <see cref="RemoteBranchState.Unknown"/>: it is for the caller not to guess.
    /// </summary>
    /// <param name="workItemId">
    /// The item the name is being vetted for, so a conflict can say whether the run holding it is this item's own.
    /// Null/empty when the item does not exist yet (create-time advice).
    /// </param>
    Task<BranchNameVerdict> InspectAsync(
        string? branchName,
        Guid? repositoryId,
        string? workItemId,
        string? baseBranchOverride,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether the live run <paramref name="excludeRunId"/> can be renamed to <paramref name="branchName"/>: a name
    /// anything else holds, locally or on <c>origin</c>, is taken. A remote that does not answer is not a conflict.
    /// </summary>
    Task<BranchNameVerdict> InspectForRunAsync(
        string? branchName,
        Guid? repositoryId,
        string? workItemId,
        Guid excludeRunId,
        CancellationToken cancellationToken = default);
}
