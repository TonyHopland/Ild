using System.Text.Json.Serialization;

namespace ILD.Core.Services.Remote;

/// <summary>The claim on a work item (mirrors the WorkItem server's): which ILD works on it, and which one last did.</summary>
public sealed class RemoteWorkItemClaim
{
    /// <summary>Goes up with every new claim, and when a person moves an item nobody holds. A run whose number is behind it has lost the item.</summary>
    public long Number { get; set; }

    /// <summary>Null when no ILD holds the item.</summary>
    public RemoteClaimHolder? Holder { get; set; }

    /// <summary>Set only when the last claim ended because its ILD stopped answering.</summary>
    public RemoteClaimLapse? Lapsed { get; set; }

    /// <summary>This ILD held the item last and nobody touched it since, so its run can take it back.</summary>
    public bool CanResume { get; set; }

    [JsonIgnore]
    public bool IsHeldElsewhere => Holder is { IsYou: false };

    /// <summary>Another ILD holds the item or was the last to, so nothing this ILD still has of it says how it stands.</summary>
    [JsonIgnore]
    public bool IsElsewhere => IsHeldElsewhere || (Holder is null && Lapsed is { WasYou: false });
}

public sealed record RemoteClaimHolder(string Name, string? Url, bool IsYou, DateTime? LastSeenAt, DateTime? ExpiresAt);

public sealed record RemoteClaimLapse(string Name, string? Url, bool WasYou, DateTime At);

/// <summary>An ILD the WorkItem server has seen. Its id is never told.</summary>
public sealed record RemoteInstance(string Name, string? Url, DateTime LastSeenAt, bool IsYou);

/// <param name="Branch">The custom branch the item's run works on, or null when it has a generated one.</param>
/// <param name="ServerId">The server the item is on, or null when this ILD does not know. Another server neither hears nor writes it.</param>
public sealed record RemoteHeldItem(string Id, long Number, string? Branch = null, Guid? ServerId = null);

public sealed class RemoteHeartbeatResponse
{
    /// <summary>What tells the server from another; it stays when the server moves to a new address.</summary>
    public Guid ServerId { get; set; }

    public IReadOnlyList<RemoteHeldItemState> Items { get; set; } = [];
}

/// <param name="State">One of <see cref="RemoteClaimStates"/>.</param>
/// <param name="ClaimedBy">The name of the ILD that holds the item instead, when one does.</param>
/// <param name="BranchInUse">Whether another claimed item works on the branch that was sent.</param>
public sealed record RemoteHeldItemState(string Id, string State, RemoteWorkItemStatus? Status = null, string? ClaimedBy = null, bool BranchInUse = false);

public static class RemoteClaimStates
{
    public const string Held = "held";
    /// <summary>Nobody holds it and this ILD can take it back.</summary>
    public const string Lapsed = "lapsed";
    /// <summary>Another ILD holds it.</summary>
    public const string Lost = "lost";
    /// <summary>A person moved it on.</summary>
    public const string Moved = "moved";
    public const string Gone = "gone";
    /// <summary>The run's item is on another server.</summary>
    public const string Elsewhere = "elsewhere";
}

public sealed class RemoteResumeClaimRequest
{
    public long Number { get; set; }

    /// <summary>As <see cref="RemoteHeldItem.ServerId"/>.</summary>
    public Guid? ServerId { get; set; }

    /// <summary>The custom branch the run works on, empty when it has none. Left out, it is the one the item names.</summary>
    public string? Branch { get; set; }
    public RemoteWorkItemStatus Status { get; set; }
    public string? Actions { get; set; }
    public string? Reason { get; set; }
}

/// <summary>The items changed on the board since an earlier read, by anyone but this ILD.</summary>
public sealed class RemoteWorkItemChanges
{
    /// <summary>What the next read passes as <c>after</c>.</summary>
    public long Latest { get; set; }
    public IReadOnlyList<string> Ids { get; set; } = [];
}

/// <summary>
/// This ILD may not change a work item (HTTP 409); nothing was changed. The message says why, such as "Claimed by Gaming PC".
/// <see cref="ClaimedBy"/> is null when no ILD holds the item but it was moved on or deleted.
/// </summary>
public sealed class WorkItemClaimedException(string reason, string? claimedBy) : Exception(reason)
{
    public WorkItemClaimedException(string claimedBy) : this($"Claimed by {claimedBy}", claimedBy)
    {
    }

    public string? ClaimedBy { get; } = claimedBy;
}

/// <summary>Another claimed work item works on the branch the item was to get (HTTP 409); nothing was changed.</summary>
public sealed class WorkItemBranchInUseException(string message) : Exception(message);

/// <summary>The WorkItem server did not say whether this ILD may act on a work item (HTTP 503); nothing was changed, unless the message says what was.</summary>
public sealed class WorkItemServerNoAnswerException(string message) : Exception(message)
{
    public WorkItemServerNoAnswerException() : this(Text)
    {
    }

    public const string Text = "The WorkItem Server did not answer. Nothing was changed.";
}
