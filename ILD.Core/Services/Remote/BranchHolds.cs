namespace ILD.Core.Services.Remote;

/// <summary>Why a Ready work item could not be claimed: another claimed item works on its branch.</summary>
public sealed record BranchHold(string Reason);

/// <summary>
/// The Ready work items the WorkItem server last refused to this ILD because their branch is in use, keyed by work item id.
/// One stays until its item is claimed or no longer Ready, since a pass that has no room does not ask again. Written by
/// <see cref="RemoteWorkItemCoordinator"/>, which claims one at a time.
/// </summary>
public sealed class BranchHolds
{
    private static readonly IReadOnlyDictionary<string, BranchHold> Empty = new Dictionary<string, BranchHold>(StringComparer.Ordinal);

    private volatile IReadOnlyDictionary<string, BranchHold> _holds = Empty;

    public BranchHold? Get(string workItemId) => _holds.GetValueOrDefault(workItemId);

    /// <summary>True when it changed what the item shows.</summary>
    public bool Set(string workItemId, BranchHold? hold)
    {
        if (Equals(Get(workItemId), hold)) return false;
        var next = new Dictionary<string, BranchHold>(_holds, StringComparer.Ordinal);
        if (hold is null) next.Remove(workItemId);
        else next[workItemId] = hold;
        _holds = next;
        return true;
    }

    public void KeepOnly(IReadOnlySet<string> readyIds)
        => _holds = _holds.Where(h => readyIds.Contains(h.Key)).ToDictionary(StringComparer.Ordinal);

    public void Clear() => _holds = Empty;

    /// <summary>The hold a claim's answer tells of, or null.</summary>
    public static BranchHold? From(RemoteTransitionResponse claim)
        => !claim.Success && claim.Refusal == RemoteTransitionResponse.BranchInUse
            ? new BranchHold(claim.Reason ?? "The branch is in use by another work item")
            : null;
}
