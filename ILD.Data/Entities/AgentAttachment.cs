using System.ComponentModel.DataAnnotations;

namespace ILD.Data.Entities;

/// <summary>
/// An attachment a run agent uploaded to a work item (ADR-0044). The WorkItem server holds the file and knows nothing
/// of who sent it (ADR-0025), so this instance records it, keyed by the attachment id. The work item and the run live
/// elsewhere or may be purged, so neither is a foreign key; a row for an attachment that is gone is harmless.
/// </summary>
public class AgentAttachment : IWorkItemRecord
{
    [Key]
    public Guid AttachmentId { get; set; }

    [Required]
    [MaxLength(ActorSelectedWorkItem.MaxWorkItemIdLength)]
    public string WorkItemId { get; set; } = string.Empty;

    public Guid LoopRunId { get; set; }

    public DateTime CreatedAt { get; set; }

    public Guid? ServerId { get; set; }

    Guid? IWorkItemRecord.MadeForRun => LoopRunId;
}
