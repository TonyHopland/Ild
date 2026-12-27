using System.ComponentModel.DataAnnotations;

namespace ILD.Data.Entities;

/// <summary>
/// One work item a <see cref="ChatSession"/> follows (ADR-0043): while it does, a change to the item (its run
/// parks, completes or fails, its status changes to anything but Running or Human Feedback, or it is deleted) is queued as a
/// <see cref="ChatWakeUp"/> for the chat, unless the chat made the change itself. A row per chat and work
/// item, unique on the pair, removed with its chat. The work item lives on another server, so its id is not a
/// foreign key.
/// </summary>
public class ChatFollowedWorkItem : IWorkItemRecord
{
    [Key]
    public Guid Id { get; set; }

    public Guid ChatSessionId { get; set; }

    [Required]
    [MaxLength(ActorSelectedWorkItem.MaxWorkItemIdLength)]
    public string WorkItemId { get; set; } = string.Empty;

    public DateTime FollowedAt { get; set; }

    public Guid? ServerId { get; set; }
}
