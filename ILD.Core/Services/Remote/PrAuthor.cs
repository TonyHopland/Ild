using ILD.Data.DTOs;

namespace ILD.Core.Services.Remote;

/// <summary>
/// Whether the author of a review or comment on a pull request is a person (ADR-0018): what decides if a
/// review or comment refills the run's AI traversal budget. The review ledger records an author only as the
/// forge's login, so a person is told from a bot by that login, and by whether ILD itself wrote the item.
/// </summary>
public static class PrAuthor
{
    /// <summary>
    /// False for a login that is empty, ends in <c>[bot]</c> (how GitHub names apps and its AI reviewer), is
    /// <c>Copilot</c> or starts with <c>copilot-</c>. Anything else is a person, including the account ILD posts
    /// under, which is the operator's own.
    /// </summary>
    public static bool IsPerson(string? login)
    {
        if (string.IsNullOrWhiteSpace(login)) return false;
        var name = login.Trim();
        return !name.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase)
            && !name.Equals("Copilot", StringComparison.OrdinalIgnoreCase)
            && !name.StartsWith("copilot-", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A comment is a person's when a person wrote it: not ILD, whatever the account, and not a bot.</summary>
    public static bool IsPerson(RemotePrReviewItem item) => !PrCommentMarker.WasPostedByIld(item) && IsPerson(item.Author);

    /// <summary>Whether the snapshot holds a review requesting changes written after <paramref name="alreadyCounted"/>, by anyone.</summary>
    public static bool HasChangesRequestedAfter(RemotePrSnapshot snapshot, DateTime? alreadyCounted)
        => snapshot.Conversation.Any(e => e.Kind == "review" && string.Equals(e.State, "CHANGES_REQUESTED", StringComparison.Ordinal)
            && (alreadyCounted is null || e.CreatedAt.ToUniversalTime() > alreadyCounted.Value.ToUniversalTime()));

    /// <summary>
    /// When the newest review that requested changes was written, in UTC, if a person wrote it (bot reviews are
    /// ignored) and it is newer than <paramref name="alreadyCounted"/>, the time of the newest review that already
    /// refilled the budget. The forge keeps reporting a review until it is dismissed, so without this an unchanged
    /// old review would refill the budget on every lap of a fix loop. Times are compared in UTC because a forge may
    /// send a numeric offset, and the database refuses a non-UTC time.
    /// </summary>
    public static DateTime? NewChangesRequestedByPerson(RemotePrSnapshot snapshot, DateTime? alreadyCounted)
        => snapshot.Conversation
            .Where(e => e.Kind == "review" && string.Equals(e.State, "CHANGES_REQUESTED", StringComparison.Ordinal) && IsPerson(e.Author))
            .Select(e => e.CreatedAt.ToUniversalTime())
            .Where(at => alreadyCounted is null || at > alreadyCounted.Value.ToUniversalTime())
            .Cast<DateTime?>()
            .Max();
}
