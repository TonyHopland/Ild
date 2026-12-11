using ILD.Data.DTOs;

namespace ILD.Core.Services.Remote;

/// <summary>
/// The base gate for ILD merging a pull request itself: open, green and free to merge, naming the reason when it is not.
/// AutoMerge uses it as it is. <see cref="GrantRefusal"/> adds the two a grant with control of work meets.
/// </summary>
public static class PrMergeGate
{
    /// <summary>The refusal while the provider has not yet said whether the pull request can be merged; it clears on its own.</summary>
    public const string MergeabilityUnknown = "The provider has not yet worked out whether the pull request can be merged.";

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
        // Checked before the block: a provider still computing mergeability also reports the merge as blocked.
        if (snapshot.Mergeable is null || string.Equals(snapshot.MergeableState, "unknown", StringComparison.OrdinalIgnoreCase))
            return MergeabilityUnknown;
        if (snapshot.MergeBlocked) return "The provider reports the merge is blocked (a required review or policy is outstanding, or the branch is behind its base).";
        return null;
    }

    /// <summary>
    /// <see cref="Refusal"/> plus what a grant with control of work adds: changes requested, and a snapshot that names no
    /// head commit to pin the merge to. What <c>merge_pull_request</c> answers for a grant.
    /// </summary>
    public static string? GrantRefusal(RemotePrSnapshot snapshot)
        => snapshot.ChangesRequested ? "A reviewer requested changes on the pull request."
            : Refusal(snapshot)
                ?? (string.IsNullOrEmpty(snapshot.HeadSha) ? "The provider did not say which commit CI ran on, so the merge cannot be pinned to it." : null);

    public static bool MayMerge(RemotePrSnapshot snapshot) => Refusal(snapshot) is null;
}
