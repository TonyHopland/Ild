using System.ComponentModel.DataAnnotations;
using ILD.Data.Enums;

namespace ILD.Data.Entities;

/// <summary>
/// A standalone interactive chat with a configured <see cref="AiAgent"/>,
/// opened from the in-app chat bubble. Deliberately NOT a <c>LoopRun</c> (see
/// ADR-0010): it has no WorkItem, worktree, branch, or PR, but reuses the loop's
/// agent-adapter execution layer and the same <see cref="AdapterSessionSnapshot"/>
/// store (widened to key on either a LoopRun or a ChatSession). It is durable —
/// the session row, its bound adapter session, its <see cref="ChatMessage"/>
/// transcript, and its scratch directory survive process restarts. A user retains
/// many chats as browsable history (ADR-0013); a chat is reclaimed when the user
/// explicitly deletes it (per-chat or "delete all"), or, only if the opt-in
/// inactivity setting is on, once it has had no new message for that many days
/// and is not starred.
/// </summary>
public class ChatSession : IHasUpdatedAt
{
    [Key]
    public Guid Id { get; set; }

    /// <summary>The owning user (the authenticated username). A user may retain many chats.</summary>
    [Required]
    [MaxLength(128)]
    public string UserId { get; set; } = string.Empty;

    /// <summary>The history list's name for the chat; null until the first turn names it.</summary>
    [MaxLength(120)]
    public string? Name { get; set; }

    // Changed only by conditional updates, like LastReadSequence, so a turn's tracked
    // copy can never write a rename back over.
    public ChatTitleSource TitleSource { get; set; }

    /// <summary>The chosen <see cref="AiAgent"/>; the session keeps it for as long as the agent exists.</summary>
    [Required]
    public Guid AiAgentId { get; set; }

    /// <summary>The provider type (e.g. <c>claude-code</c>) captured at start for display/recovery.</summary>
    [Required]
    [MaxLength(64)]
    public string ProviderType { get; set; } = string.Empty;

    /// <summary>
    /// Comma-separated tool allowlist (subset of <c>read</c>/<c>write</c>/
    /// <c>execute</c>/<c>ild</c>/<c>repositories</c>) chosen at start and editable mid-chat.
    /// A change applies from the next turn, because the agent process is started with them.
    /// </summary>
    [Required]
    [MaxLength(256)]
    public string ToolAllowlistCsv { get; set; } = string.Empty;

    /// <summary>
    /// What the chat may do and on which work items (ADR-0050). Read from this row at each check, never carried in
    /// the agent's token. Written directly to the row (ExecuteUpdate), not through a tracked entity, so a turn's
    /// tracked copy can never write older permissions back over the operator's change.
    /// </summary>
    public ActorPermissions Permissions { get; set; } = ActorPermissions.ForNewChat();

    /// <summary>
    /// Operator-set (ADR-0052): when on, and Manage runs is Allow and the item is in scope, the chat merges and comments on the pull
    /// request and issue of a work item whose own permission says Ask, without a request. Chat-only, off by default; written like
    /// <see cref="Permissions"/>, straight to the row, and read afresh at every check.
    /// </summary>
    public bool OverrideWorkItemPermissions { get; set; }

    /// <summary>The durable scratch directory the agent runs in (acts as the synthesized worktree).</summary>
    [Required]
    [MaxLength(1024)]
    public string ScratchPath { get; set; } = string.Empty;

    /// <summary>
    /// The bound adapter session id captured mid-stream, so a later turn (or a
    /// turn after a restart) resumes the SAME agent session. Null until the
    /// first turn binds one.
    /// </summary>
    [MaxLength(256)]
    public string? CurrentSessionId { get; set; }

    /// <summary>
    /// Which one-per-session briefings this chat's agent has already been given, and
    /// the adapter session each went to — see <see cref="SessionBriefings"/> for the
    /// what and the why. A resumed session keeps everything it was ever sent, so a
    /// block that is constant for the session's life is pushed once rather than on
    /// every turn; comparing the recorded session against <see cref="CurrentSessionId"/>
    /// re-briefs an agent session that was rebound or forked. Durable alongside the
    /// binding it describes, so it survives a restart with it.
    /// </summary>
    [MaxLength(2048)]
    public string? DeliveredBriefings { get; set; }

    /// <summary>
    /// The highest message sequence the user has seen in this chat. A reply above it
    /// makes the chat unread; null means nothing is recorded, so the chat is never
    /// unread. Only ever raised, and only by a conditional update: a tracked copy of
    /// the session would write a stale value back over a concurrent raise.
    /// </summary>
    public int? LastReadSequence { get; set; }

    /// <summary>
    /// Starred by the user, so the history list shows it on top. Changed only by a
    /// conditional update, like <see cref="LastReadSequence"/>, which also leaves
    /// <see cref="UpdatedAt"/> alone: starring is not activity.
    /// </summary>
    public bool IsFavorite { get; set; }

    /// <summary>
    /// The <see cref="ChatSchedule"/> that started this chat, or null for one the
    /// user started. Cleared when the schedule is deleted; the chat stays.
    /// </summary>
    public Guid? ScheduleId { get; set; }

    public ChatSchedule? Schedule { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>Last-activity timestamp; shown as the history row's date-stamp.</summary>
    public DateTime? UpdatedAt { get; set; }

    public List<ChatMessage> Messages { get; set; } = new();
}
