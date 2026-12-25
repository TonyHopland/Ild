using ILD.Data.DTOs;

namespace ILD.Core.Services.Interfaces;

public enum ChatFollowOutcome
{
    /// <summary>The chat follows the item now (it already did, or it began to).</summary>
    Followed,
    ChatNotFound,
    ItemNotFound,
    /// <summary>The chat's level does not cover the item.</summary>
    NotCovered,
    /// <summary>The item is Done: nothing more will happen to it.</summary>
    ItemDone,
}

public sealed record ChatFollowResult(ChatFollowOutcome Outcome, string? Error = null)
{
    public bool Followed => Outcome == ChatFollowOutcome.Followed;
}

/// <summary>
/// The work items a chat follows and the wake-ups they queue for it (ADR-0043). A chat can follow only an item its
/// scope covers (ADR-0050), and the follow ends when the item is done, the chat is deleted or the scope no longer
/// covers the item. An item that is done or deleted also leaves the selected list of every chat and grant.
/// </summary>
public interface IChatFollowService
{
    Task<IReadOnlyList<ChatItemView>> ListAsync(Guid chatSessionId, CancellationToken ct = default);

    Task<ChatFollowResult> FollowAsync(Guid chatSessionId, string workItemId, CancellationToken ct = default);

    /// <summary>Stops the follow and drops the wake-ups not yet delivered for it. False when the chat did not follow the item.</summary>
    Task<bool> UnfollowAsync(Guid chatSessionId, string workItemId, CancellationToken ct = default);

    /// <summary>Ends every follow the chat's level no longer covers, with the wake-ups they still hold. Returns how many follows ended.</summary>
    Task<int> DropUncoveredAsync(Guid chatSessionId, CancellationToken ct = default);

    /// <summary>Queues a wake-up of <paramref name="change"/> for every chat that follows its work item and may still control it.</summary>
    Task RecordAsync(WorkItemChange change, CancellationToken ct = default);

    /// <summary>Records as done every selected item that is Done, for those whose change was never published here.</summary>
    Task DropDoneSelectedAsync(CancellationToken ct = default);
}
