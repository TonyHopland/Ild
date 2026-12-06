using ILD.Data.DTOs;

namespace ILD.Core.Services.Remote;

/// <summary>
/// The base gate for ILD merging a pull request itself: open, green and free to merge, naming the reason when it is not.
/// AutoMerge uses it as it is. A grant with control of work adds two refusals of its own in the manager: changes
/// requested, and a snapshot that names no head commit to pin the merge to.
/// </summary>
public static class PrMergeGate
{
    /// <summary>
    /// Why the pull request may not be merged, or null when it may: open, not a draft, no conflict,
    /// every check finished and none failed (and at least one exists), and nothing the provider reports
    /// as still standing in the way, such as a required review.
    /// </summary>
    public static string? Refusal(RemotePrSnapshot snapshot)
    {
        if (snapshot.Merged) return "The pull request is already merged.";
        if (!string.Equals(snapshot.State, "open", StringComparison.OrdinalIgnoreCase))
            return "The pull request is closed.";
        if (snapshot.Draft) return "The pull request is a draft.";
        if (snapshot.Mergeable == false || string.Equals(snapshot.MergeableState, "dirty", StringComparison.OrdinalIgnoreCase))
            return "The pull request has a merge conflict.";
        switch (snapshot.Ci)
        {
            case RemotePrCiStatus.Failed: return "CI has failed on the pull request.";
            case RemotePrCiStatus.Pending: return "CI has not finished on the pull request.";
            case RemotePrCiStatus.None: return "The pull request has no CI checks, so there is no green CI to merge on.";
        }
        if (snapshot.MergeBlocked) return "The provider reports the merge is blocked (a required review or policy is outstanding, or the branch is behind its base).";
        if (snapshot.Mergeable != true) return "The provider has not yet worked out whether the pull request can be merged.";
        return null;
    }

    public static bool MayMerge(RemotePrSnapshot snapshot) => Refusal(snapshot) is null;
}
