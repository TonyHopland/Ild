using ILD.WorkItemServer.Domain;

namespace ILD.WorkItemServer.Dtos;

/// <summary>An item's claim as one ILD sees it. ILDs are named, never identified.</summary>
/// <param name="Number">Goes up with every new claim and every move of the unclaimed item. A run may go on only while its own number is this one.</param>
/// <param name="Holder">The ILD that holds the item, or null when it is unclaimed.</param>
/// <param name="Lapsed">The ILD whose claim timed out, while nobody has moved or claimed the item since.</param>
/// <param name="CanResume">Whether the ILD that asks may take the unclaimed item back in place (<c>POST workitems/{id}/claim/resume</c>), if it knows the number.</param>
public sealed record WorkItemClaimDto(long Number, ClaimHolderDto? Holder, LapsedClaimDto? Lapsed, bool CanResume)
{
    public static readonly WorkItemClaimDto None = new(0, null, null, false);
}

/// <param name="LastSeenAt">When that ILD last called this server, to the minute.</param>
/// <param name="ExpiresAt">When the claim times out unless that ILD answers for the item before.</param>
public sealed record ClaimHolderDto(string Name, string? Url, bool IsYou, DateTime? LastSeenAt, DateTime? ExpiresAt);

public sealed record LapsedClaimDto(string Name, string? Url, bool WasYou, DateTime At);

/// <summary>
/// Takes back an item this ILD held, in place and under its old number, when nobody claimed or moved it since. Also how a failed run is tried again. An item in Backlog, WorkQueue or Done is not given back, nor one in Ready unless the claim
/// timed out: its user moved it there.
/// </summary>
public sealed class ResumeClaimRequest
{
    public long Number { get; set; }

    /// <summary>As <see cref="HeldItemDto.ServerId"/>.</summary>
    public Guid? ServerId { get; set; }

    /// <summary>The custom branch the run works on, empty when it has none. Left out, it is the one the item names.</summary>
    public string? Branch { get; set; }

    /// <summary>The status of the run: Running, HumanFeedback or WaitingForIld.</summary>
    public WorkItemStatus Status { get; set; }

    /// <summary>As on a transition.</summary>
    public string? Actions { get; set; }
    public string? Reason { get; set; }
}

public sealed class HeartbeatRequest
{
    public IReadOnlyList<HeldItemDto> Held { get; set; } = [];
}

/// <summary>An item a live run of the caller is behind, with the number of the claim the run was started under.</summary>
public sealed record HeldItemDto(string Id, long Number)
{
    /// <summary>
    /// The custom branch the run works on, or null when it has none. It replaces the branch the item was claimed with. Left
    /// out, that one stays, which is not the same as null.
    /// </summary>
    public string? Branch
    {
        get;
        init
        {
            field = value;
            IsBranchGiven = true;
        }
    }

    /// <summary>The server the item is on, or null when the ILD does not know. One of another server is neither heard nor written.</summary>
    public Guid? ServerId { get; init; }

    internal bool IsBranchGiven { get; private init; }
}

/// <param name="ServerId">What tells this server from another; it stays when the server moves to a new address.</param>
public sealed record HeartbeatResponse(IReadOnlyList<HeartbeatItemDto> Items, Guid ServerId);

/// <param name="State">One of the constants below.</param>
/// <param name="Status">The item's status; null when it is gone.</param>
/// <param name="ClaimedBy">The name of the other ILD that holds the item, when the state is <see cref="Lost"/>.</param>
/// <param name="BranchInUse">Whether the branch given is not the claim's, because another claimed item of the repository has it.</param>
public sealed record HeartbeatItemDto(string Id, string State, WorkItemStatus? Status, string? ClaimedBy, bool BranchInUse)
{
    /// <summary>The caller holds the item, and was heard.</summary>
    public const string Held = "held";

    /// <summary>Nobody holds the item and the caller may take it back: its claim timed out and nobody touched the item since.</summary>
    public const string Lapsed = "lapsed";

    /// <summary>Another ILD holds the item.</summary>
    public const string Lost = "lost";

    /// <summary>The item was moved on, or claimed anew by the caller itself: the run is over.</summary>
    public const string Moved = "moved";

    /// <summary>The item does not exist.</summary>
    public const string Gone = "gone";

    /// <summary>The caller's item is on another server, so this one says nothing about it.</summary>
    public const string Elsewhere = "elsewhere";
}

/// <summary>An ILD that has called this server.</summary>
public sealed record InstanceDto(string Name, string? Url, DateTime LastSeenAt, bool IsYou);

/// <summary>The items other ILDs or the server changed after the history id a caller gave.</summary>
/// <param name="Latest">What to ask from next time.</param>
public sealed record WorkItemChangesDto(long Latest, IReadOnlyList<string> Ids);
