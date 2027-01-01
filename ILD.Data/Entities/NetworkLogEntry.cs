using System.ComponentModel.DataAnnotations;
using ILD.Data.Enums;

namespace ILD.Data.Entities;

/// <summary>
/// One destination an agent asked the egress proxy for, recorded whatever the
/// outcome. Not linked to the provider row: a log line must outlive the
/// provider it was made under.
/// </summary>
public class NetworkLogEntry : IWorkItemRecord
{
    [Key]
    public Guid Id { get; set; }

    [Required]
    [MaxLength(253)]
    public string Host { get; set; } = string.Empty;

    public int Port { get; set; }

    public DateTime Timestamp { get; set; }

    public NetworkDecision Decision { get; set; }

    public Guid? AiProviderId { get; set; }

    /// <summary>The toolchain zone whose installer made the connection (<c>agents</c>, <c>toolchains</c>, <c>repo-&lt;id&gt;</c>, <c>tool-&lt;id&gt;</c>, <c>agent-&lt;key&gt;</c>); null for any other.</summary>
    [MaxLength(64)]
    public string? Installer { get; set; }

    /// <summary>Why a refusal was not the lists' doing (<c>loopback</c>, <c>protected: ILD database</c>); null otherwise.</summary>
    [MaxLength(128)]
    public string? Reason { get; set; }

    /// <summary>What carried the connection when it was not the proxy: <c>gateway</c> for a model call ILD made on a run's behalf (ADR-0031); null for a connection the proxy relayed.</summary>
    [MaxLength(32)]
    public string? Via { get; set; }

    /// <summary>The run whose launch made the connection (its agent, preview or model call); null for a launch that belongs to no run, and for rows from before this was recorded.</summary>
    public Guid? RunId { get; set; }

    /// <summary>The work item of <see cref="RunId"/>, kept on the row so the log filters by item without a join and a live row can say it; null with the run.</summary>
    [MaxLength(64)]
    public string? WorkItemId { get; set; }

    /// <summary>The chat session whose launch made the connection; null for any other, and for rows from before this was recorded.</summary>
    public Guid? ChatSessionId { get; set; }

    /// <summary>The server of <see cref="WorkItemId"/>.</summary>
    public Guid? ServerId { get; set; }

    bool IWorkItemRecord.IsAboutAnItem => WorkItemId is not null;

    Guid? IWorkItemRecord.MadeForRun => RunId;
}
