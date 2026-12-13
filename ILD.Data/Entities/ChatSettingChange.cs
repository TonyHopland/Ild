using System.ComponentModel.DataAnnotations;

namespace ILD.Data.Entities;

/// <summary>
/// A change the operator made to one of a <see cref="ChatSession"/>'s settings mid-chat, shown
/// as a line in the transcript so it reads what the chat was allowed at each point. Kept apart
/// from <see cref="ChatMessage"/>: a running turn has already reserved the next message
/// sequence for its reply, and a settings line is neither an unread reply nor part of what the
/// agent was told. Removed with its chat.
/// </summary>
public class ChatSettingChange
{
    [Key]
    public Guid Id { get; set; }

    public Guid ChatSessionId { get; set; }

    public DateTime At { get; set; }

    /// <summary>What changed: <c>Act on work items</c>, <c>Create work items</c>, <c>Control runs</c>, <c>Answer a waiting run</c>, <c>Change global variables</c>, <c>Change loop templates</c>, <c>Scope</c>, <c>Selected list</c> or <c>Tools</c>.</summary>
    [Required]
    [MaxLength(32)]
    public string Setting { get; set; } = string.Empty;

    public string OldValue { get; set; } = string.Empty;

    public string NewValue { get; set; } = string.Empty;
}
