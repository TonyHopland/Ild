using System.ComponentModel.DataAnnotations;

namespace ILD.Data.Entities;

/// <summary>
/// One work item on an actor's selected list (ADR-0050): the items, beside the ones the actor created,
/// that an actor whose scope is <see cref="Enums.ActorScope.Selected"/> acts on under the item's permissions.
/// Each row belongs to exactly one chat or one grant, and is unique on the owner, work item and WorkItem Server, so "is this
/// item on the list" is one indexed lookup. Removed with its owner, and when its item is done or deleted. The work
/// item lives on another server, so its id is not a foreign key: an item that disappears there without a word leaves
/// its row, which the operator sees as gone and can remove.
/// </summary>
public class ActorSelectedWorkItem : IWorkItemRecord
{
    public const int MaxWorkItemIdLength = 64;

    [Key]
    public Guid Id { get; set; }

    public Guid? ChatSessionId { get; set; }

    public Guid? ExternalAgentGrantId { get; set; }

    [Required]
    [MaxLength(MaxWorkItemIdLength)]
    public string WorkItemId { get; set; } = string.Empty;

    public DateTime AddedAt { get; set; }

    public Guid? ServerId { get; set; }
}
