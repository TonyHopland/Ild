using ILD.Data.DTOs;

namespace ILD.Core.Services.Interfaces;

/// <summary>
/// Streams chat turns to the <c>/hubs/chat</c> SignalR hub. All methods are
/// best-effort — a notification failure never fails a turn.
/// </summary>
public interface IChatNotifier
{
    /// <summary>
    /// A finalized transcript message (user or assistant) was appended by the turn
    /// named by <paramref name="turnId"/>. Every message belongs to a turn, and a
    /// turn that has since been replaced still finalizes its own: the id is what
    /// keeps that late reply from disturbing what the live turn is streaming.
    /// </summary>
    Task MessageAppendedAsync(Guid chatSessionId, Guid turnId, ChatMessageView message);

    /// <summary>A streamed delta of the reply the turn named by <paramref name="turnId"/> is writing.</summary>
    Task TurnProgressAsync(Guid chatSessionId, Guid turnId, string delta);

    /// <summary>
    /// A turn started for the session. Announced by whoever starts it, before any
    /// turn it replaces is cancelled, so the bubble never sees a busy chat go quiet
    /// during a hand-over.
    /// </summary>
    Task TurnStartedAsync(Guid chatSessionId, Guid turnId);

    /// <summary>
    /// The turn named by <paramref name="turnId"/> finished (or was interrupted),
    /// so the live bubble can settle — but only if that is still the turn it is
    /// watching, which is why the id travels with it.
    /// </summary>
    Task TurnCompletedAsync(Guid chatSessionId, Guid turnId, bool interrupted);

    /// <summary>
    /// Push a full <c>ild-loop-template/v2</c> document to the open Loop Editor so
    /// it can validate and direct-apply it to the live canvas (loop editor context,
    /// ADR-0011). Fire-and-forget: the agent gets no structured ack — a rejected
    /// document is discovered only by re-reading the loop on a later turn.
    /// </summary>
    Task LoopUpdateRequestedAsync(Guid chatSessionId, string document);

    /// <summary>
    /// An edit proposal this chat made was created or decided, so the chat's
    /// inline proposal cards re-read them. A hint only: it carries no state.
    /// </summary>
    Task EditProposalsChangedAsync(Guid chatSessionId);

    /// <summary>
    /// A global variable suggestion this chat made was created or decided, or
    /// went stale, so the chat's inline suggestion cards re-read them. A hint only.
    /// </summary>
    Task GlobalVariableProposalsChangedAsync(Guid chatSessionId);

    /// <summary>
    /// A loop template proposal this chat made was created, saved, rejected or
    /// went stale, so the chat's inline proposal cards re-read them. A hint only:
    /// it never starts a turn or reaches the agent.
    /// </summary>
    Task LoopTemplateProposalsChangedAsync(Guid chatSessionId);

    /// <summary>
    /// Whether the chat is unread may have changed — a reply was stored, the read
    /// marker rose, or the chat was deleted — so the owner's bubbles re-read their
    /// history. Goes to the owner's inbox rather than the chat's group, since a
    /// chat nobody has open is exactly the one whose reply needs flagging. A hint
    /// only: it carries no state.
    /// </summary>
    Task UnreadChangedAsync(string userId, Guid chatSessionId);

    /// <summary>The chat's title changed; a hint to the owner's inbox, like <see cref="UnreadChangedAsync"/>.</summary>
    Task TitleChangedAsync(string userId, Guid chatSessionId);

    /// <summary>
    /// The chat's settings (control level, controlled list, tool groups, creating work items) or its follows changed, so every
    /// open window re-reads them; a hint to the owner's inbox, like <see cref="TitleChangedAsync"/>.
    /// </summary>
    Task SettingsChangedAsync(string userId, Guid chatSessionId) => Task.CompletedTask;

    /// <summary>The chat's container is ready, so a chat shown as preparing can settle.</summary>
    Task ChatPreparedAsync(Guid chatSessionId) => Task.CompletedTask;

    /// <summary>Preparing the chat's container failed with <paramref name="error"/>.</summary>
    Task ChatPreparationFailedAsync(Guid chatSessionId, string error) => Task.CompletedTask;

    /// <summary>
    /// A turn started or ended in the chat, so whether it is busy may have changed;
    /// a hint to the owner's inbox, like <see cref="UnreadChangedAsync"/>. Sent once
    /// a history read would already see the new state.
    /// </summary>
    Task ActivityChangedAsync(string userId, Guid chatSessionId);
}
