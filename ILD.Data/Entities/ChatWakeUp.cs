using System.ComponentModel.DataAnnotations;

namespace ILD.Data.Entities;

/// <summary>
/// One change in a followed work item that a chat has yet to be told about, or has been (ADR-0043). Held in the
/// database so a restart loses none. Rows pending for a chat (<see cref="DeliveredTurnId"/> null) are delivered
/// together, oldest first, as one turn once the chat is idle; delivering stamps them with that turn's id.
/// </summary>
public class ChatWakeUp : IWorkItemRecord
{
    [Key]
    public Guid Id { get; set; }

    public Guid ChatSessionId { get; set; }

    [Required]
    [MaxLength(ActorSelectedWorkItem.MaxWorkItemIdLength)]
    public string WorkItemId { get; set; } = string.Empty;

    public Guid? RunId { get; set; }

    /// <summary>What happened: a <c>WorkItemChangeKind</c> name (<c>Parked</c>, <c>Completed</c>, <c>Failed</c>, <c>StatusChanged</c> or <c>Deleted</c>).</summary>
    [Required]
    [MaxLength(16)]
    public string Kind { get; set; } = string.Empty;

    /// <summary>The change as JSON, rendered into the turn's text when it is delivered.</summary>
    [Required]
    public string Payload { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; }

    /// <summary>The turn that told the chat; null while pending.</summary>
    public Guid? DeliveredTurnId { get; set; }

    /// <summary>When the wake-up was delivered, kept as a record only: whether a delivery stands is decided by <see cref="DeliveredTurnId"/>.</summary>
    public DateTime? DeliveredAt { get; set; }

    public Guid? ServerId { get; set; }

    bool IWorkItemRecord.IsAboutAnItem => WorkItemId.Length > 0;

    Guid? IWorkItemRecord.MadeForRun => RunId;
}
