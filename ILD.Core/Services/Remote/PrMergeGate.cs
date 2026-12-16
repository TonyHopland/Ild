using ILD.Data.DTOs;

namespace ILD.Core.Services.Remote;

/// <summary>
/// The one gate every merge of a pull request goes through, the operator's, a grant's and the automatic one: open, green,
/// free to merge and pinnable to a head commit, naming the reason when it is not.
/// </summary>
public static class PrMergeGate
{
    /// <summary>The refusal while the provider has not yet said whether the pull request can be merged; it clears on its own.</summary>
    public const string MergeabilityUnknown = "The provider has not yet worked out whether the pull request can be merged.";

    /// <summary>
    /// Why the pull request may not be merged, or null when it may: no reviewer requested changes, open, not a draft,
    /// no conflict, everything the decision rests on read in full, every check finished and none failed (and at least one exists), nothing the provider reports
    /// as still standing in the way, such as a required review, and a head commit to pin the merge to.
    /// </summary>
    public static string? Refusal(RemotePrSnapshot snapshot)
    {
        if (snapshot.ChangesRequested) return "A reviewer requested changes on the pull request.";
        if (snapshot.Merged) return "The pull request is already merged.";
        if (!string.Equals(snapshot.State, "open", StringComparison.OrdinalIgnoreCase))
            return "The pull request is closed.";
        if (snapshot.Draft) return "The pull request is a draft.";
        if (snapshot.Mergeable == false || string.Equals(snapshot.MergeableState, "dirty", StringComparison.OrdinalIgnoreCase))
            return "The pull request has a merge conflict.";
        if (snapshot.Unreadable is { } unreadable)
            return $"ILD could not read all of the pull request's {unreadable} from the provider, so it cannot tell whether a merge is safe.";
        switch (snapshot.Ci)
        {
            case RemotePrCiStatus.Failed: return "CI has failed on the pull request.";
            case RemotePrCiStatus.Pending: return "CI has not finished on the pull request.";
            case RemotePrCiStatus.None: return "The pull request has no CI checks, so there is no green CI to merge on.";
        }
        // Checked before the block: a provider still computing mergeability also reports the merge as blocked.
        if (snapshot.Mergeable is null || string.Equals(snapshot.MergeableState, "unknown", StringComparison.OrdinalIgnoreCase))
            return MergeabilityUnknown;
        if (snapshot.MergeBlocked) return "The provider reports the merge is blocked (a required review or policy is outstanding, or the branch is behind its base).";
        if (string.IsNullOrEmpty(snapshot.HeadSha)) return "The provider did not say which commit CI ran on, so the merge cannot be pinned to it.";
        return null;
    }

    public static bool MayMerge(RemotePrSnapshot snapshot) => Refusal(snapshot) is null;
}
