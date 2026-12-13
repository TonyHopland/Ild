using System.ComponentModel.DataAnnotations;

namespace ILD.WorkItemServer.Domain;

/// <summary>
/// An edit request this server held before requests moved to Ild (ADR-0048), waiting for Ild to take it over:
/// Ild reads the rows, stores them as requests and acknowledges them, which deletes them here. Temporary: item 14/14
/// of the permissions redesign removes this table and its routes.
/// </summary>
public class EditRequestHandover
{
    [Key]
    public Guid Id { get; set; }

    /// <summary>The work item's public id, as a read shows it.</summary>
    [Required]
    public string WorkItemId { get; set; } = string.Empty;

    /// <summary>pending, approved, rejected or stale.</summary>
    [Required]
    [MaxLength(16)]
    public string State { get; set; } = string.Empty;

    /// <summary>What was asked, as camelCase JSON: the proposed fields, the dependency adds and removes and the rationale.</summary>
    [Required]
    public string Payload { get; set; } = "{}";

    /// <summary>The item's fields when it was asked, as camelCase JSON.</summary>
    public string? Snapshot { get; set; }

    /// <summary>run, chat or grant.</summary>
    [Required]
    [MaxLength(16)]
    public string RequesterKind { get; set; } = string.Empty;

    public Guid RequesterId { get; set; }

    public Guid? RunNodeId { get; set; }

    public int? ChatReplySequence { get; set; }

    /// <summary>Why a person rejected it.</summary>
    [MaxLength(2000)]
    public string? Reason { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? DecidedAt { get; set; }

    public DateTime? DecisionDeliveredAt { get; set; }
}
