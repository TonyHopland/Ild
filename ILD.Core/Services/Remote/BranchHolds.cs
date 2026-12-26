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

    /// <summary>The server refuses a claim with a sentence only; this is the one it has for a branch.</summary>
    public static BranchHold? From(string? refusal)
        => refusal is not null && refusal.StartsWith("The branch ", StringComparison.Ordinal) && refusal.Contains(" is in use by #", StringComparison.Ordinal)
            ? new BranchHold(refusal)
            : null;
}
