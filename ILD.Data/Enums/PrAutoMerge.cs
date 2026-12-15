namespace ILD.Data.Enums;

/// <summary>
/// Where ILD's merge of a pull request whose Merge permission is Allow stands. Null until the PR heartbeat claims its
/// one attempt. Earlier versions turned on the provider's own auto-merge; their states stay so their rows still read,
/// and the heartbeat cancels such an auto-merge once (<see cref="ProviderAutoMerge"/>).
/// </summary>
public enum PrAutoMerge
{
    /// <summary>Earlier versions: the provider's own auto-merge was turned on. ILD cancels it and merges no such run.</summary>
    Native,

    /// <summary>Earlier versions: ILD was to merge once CI is green. Treated as no state.</summary>
    IldPending,

    /// <summary>ILD has claimed its one attempt and is merging.</summary>
    IldMerging,

    IldMerged,

    /// <summary>ILD's attempt failed; a human has to merge. Never retried.</summary>
    IldFailed,

    /// <summary>The provider's auto-merge an earlier version turned on has been cancelled; ILD merges as with no state.</summary>
    Disarmed,

    /// <summary>Earlier versions: the provider may have turned its auto-merge on. ILD cancels it and merges no such run.</summary>
    IldPendingUnconfirmed,

    /// <summary>Earlier versions: a cancel of the provider's auto-merge was under way. ILD cancels it and merges no such run.</summary>
    Disarming,
}

/// <summary>The states in which a pull request may still carry the auto-merge an earlier version turned on at the provider.</summary>
public static class ProviderAutoMerge
{
    public static readonly IReadOnlyCollection<PrAutoMerge> MayBeArmed =
        [PrAutoMerge.Native, PrAutoMerge.IldPendingUnconfirmed, PrAutoMerge.Disarming];

    public static bool MayBeArmedFor(PrAutoMerge? state) => state is { } s && MayBeArmed.Contains(s);
}
