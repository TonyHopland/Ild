using System.ComponentModel.DataAnnotations;

namespace ILD.Data.Entities;

/// <summary>
/// What one session of an agent terminal (ADR-0055) used on one day, and which agent ran it. A step's usage is on its
/// <see cref="LoopRunNode"/>; this is kept apart, as a terminal is no step. Deleted with its run, once
/// its figures are in <see cref="LoopRunAnalyticsBucket"/>. A row with nothing used only says which agent
/// ran the session, and queries leave it out unless they ask for it.
/// </summary>
public class AgentTerminalUsage
{
    [Key]
    public Guid Id { get; set; }

    public Guid LoopRunId { get; set; }

    public LoopRun LoopRun { get; set; } = null!;

    /// <summary>One opening of the terminal.</summary>
    public Guid TerminalId { get; set; }

    [MaxLength(256)]
    public string SessionId { get; set; } = string.Empty;

    /// <summary>The day it was spent, at UTC midnight.</summary>
    public DateTime Day { get; set; }

    /// <summary>When the row was created; null for one from before this was kept.</summary>
    public DateTime? RecordedAt { get; set; }

    /// <summary>The name of the agent that was opened.</summary>
    [MaxLength(256)]
    public string AgentName { get; set; } = string.Empty;

    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CacheReadTokens { get; set; }
    public long CacheWriteTokens { get; set; }

    /// <summary>Null when the CLI says no cost.</summary>
    public decimal? CostUsd { get; set; }

    public string? Model { get; set; }
}
