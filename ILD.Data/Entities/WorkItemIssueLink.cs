using System.ComponentModel.DataAnnotations;

namespace ILD.Data.Entities;

/// <summary>
/// The issue a work item is linked to, kept on this instance and keyed by work
/// item id: the WorkItem Server contract does not carry it (ADR-0025). At most
/// one per work item.
/// </summary>
public class WorkItemIssueLink
{
    public const int MaxUrlLength = 2048;

    [Key]
    [MaxLength(128)]
    public string WorkItemId { get; set; } = string.Empty;

    [Required]
    [MaxLength(MaxUrlLength)]
    public string IssueUrl { get; set; } = string.Empty;

    public DateTime UpdatedAt { get; set; }

    [MaxLength(256)]
    public string? UpdatedBy { get; set; }
}

/// <summary>
/// The link half of an edit proposal held on the WorkItem Server: the issue URL
/// the proposal sets (empty clears it) and the link the work item had when it
/// was made. Approving applies it only while the link still equals the snapshot.
/// </summary>
public class WorkItemEditProposalIssueLink
{
    /// <summary>The WorkItem Server's id of the proposal.</summary>
    [Key]
    public Guid ProposalId { get; set; }

    [Required]
    [MaxLength(128)]
    public string WorkItemId { get; set; } = string.Empty;

    [Required]
    [MaxLength(WorkItemIssueLink.MaxUrlLength)]
    public string ProposedIssueUrl { get; set; } = string.Empty;

    [MaxLength(WorkItemIssueLink.MaxUrlLength)]
    public string? SnapshotIssueUrl { get; set; }
}
