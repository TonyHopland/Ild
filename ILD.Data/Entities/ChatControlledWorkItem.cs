using System.ComponentModel.DataAnnotations;

namespace ILD.Data.Entities;

/// <summary>
/// One work item on a <see cref="ChatSession"/>'s controlled list (ADR-0042): the items,
/// beside the ones the chat created, that a chat at <see cref="Enums.ChatControlLevel.OwnAndSelected"/>
/// may fully control. A row per chat and work item, unique on the pair, so "is this item on
/// the list" is one indexed lookup. Removed with its chat. The work item lives on another
/// server, so its id is not a foreign key: an item that no longer exists leaves its row, which the
/// operator sees as gone and can remove.
/// </summary>
public class ChatControlledWorkItem
{
    public const int MaxWorkItemIdLength = 64;

    [Key]
    public Guid Id { get; set; }

    public Guid ChatSessionId { get; set; }

    [Required]
    [MaxLength(MaxWorkItemIdLength)]
    public string WorkItemId { get; set; } = string.Empty;

    public DateTime AddedAt { get; set; }
}
