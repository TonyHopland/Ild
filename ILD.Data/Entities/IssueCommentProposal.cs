using System.ComponentModel.DataAnnotations;
using ILD.Data.Enums;

namespace ILD.Data.Entities;

/// <summary>
/// An agent's suggested comment for the issue a work item is linked to, posted
/// only if a human approves it (ADR-0046). It targets the issue the work item
/// was linked to when it was made, so it never lands on a different one.
/// The source run or chat is only referenced, never owned.
/// </summary>
public class IssueCommentProposal : IAgentProposal<IssueCommentProposalStatus>
{
    public const int MaxBodyLength = 8192;
    public const int MaxUrlLength = 2048;

    [Key]
    public Guid Id { get; set; }

    [Required]
    [MaxLength(128)]
    public string WorkItemId { get; set; } = string.Empty;

    [Required]
    [MaxLength(MaxUrlLength)]
    public string IssueUrl { get; set; } = string.Empty;

    [Required]
    [MaxLength(MaxBodyLength)]
    public string Body { get; set; } = string.Empty;

    public Guid? CreatedByLoopRunId { get; set; }

    public Guid? CreatedByChatSessionId { get; set; }

    public Guid? CreatedByExternalGrantId { get; set; }

    public IssueCommentProposalStatus Status { get; set; } = IssueCommentProposalStatus.Pending;

    public static ProposalStatuses<IssueCommentProposalStatus> Statuses { get; } = new()
    {
        Pending = IssueCommentProposalStatus.Pending,
        Rejected = IssueCommentProposalStatus.Rejected,
        Stale = IssueCommentProposalStatus.Stale,
        Superseded = IssueCommentProposalStatus.Superseded,
    };

    [MaxLength(2000)]
    public string? RejectionReason { get; set; }

    /// <summary>Who approved or rejected it, as the decision service was told.</summary>
    [MaxLength(256)]
    public string? DecidedBy { get; set; }

    /// <summary>The posted comment's web address once approved. A provider whose comments have none (Azure DevOps) gives the address of the work item they were posted on.</summary>
    [MaxLength(MaxUrlLength)]
    public string? PostedCommentUrl { get; set; }

    /// <summary>The reason an approval's post failed, kept on the Stale proposal it gave back.</summary>
    [MaxLength(2000)]
    public string? FailureMessage { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? DecidedAt { get; set; }

    /// <summary>Unused: the source is not told the decision.</summary>
    public DateTime? DecisionDeliveredAt { get; set; }
}
