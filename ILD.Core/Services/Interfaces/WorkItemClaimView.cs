using ILD.Core.Services.Remote;

namespace ILD.Core.Services.Interfaces;

/// <summary>Which ILD works on an item and which one last stopped answering for it, as the UI and agents read it (ADR-0059).</summary>
/// <param name="Holder">Null when no ILD holds the item.</param>
/// <param name="IsMine">Whether the holder is this ILD.</param>
/// <param name="Lapsed">The end of a claim whose holder stopped answering, until somebody claims or moves the item.</param>
public sealed record WorkItemClaimView(ClaimHolderView? Holder, bool IsMine, ClaimLapseView? Lapsed)
{
    /// <summary>Null from a server that does not know claims.</summary>
    public static WorkItemClaimView? From(RemoteWorkItemClaim? claim) => claim is null ? null : new(
        claim.Holder is { } holder ? new ClaimHolderView(holder.Name, holder.Url, holder.LastSeenAt, holder.ExpiresAt) : null,
        claim.Holder?.IsYou == true,
        claim.Lapsed is { } lapsed ? new ClaimLapseView(lapsed.Name, lapsed.WasYou, lapsed.At) : null);
}

public sealed record ClaimHolderView(string Name, string? Url, DateTime? LastSeenAt, DateTime? ExpiresAt);

public sealed record ClaimLapseView(string Name, bool WasMine, DateTime At);
