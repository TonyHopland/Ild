using System.ComponentModel.DataAnnotations;

namespace ILD.Data.DTOs;

/// <summary>
/// An AI agent as written by the API. The settings are the agent's own values: a null or blank
/// one means it has none and runs with its provider's.
/// </summary>
public class AiAgentDto
{
    /// <summary>The provider the agent is created under. Saving cannot change it; a move does.</summary>
    public Guid? AiProviderId { get; set; }

    [Required]
    [StringLength(128, MinimumLength = 1)]
    public string Name { get; set; } = string.Empty;

    /// <summary>True makes the agent the default. Null on update leaves the mark as it is.</summary>
    public bool? IsDefault { get; set; }

    /// <summary>The agent's own limit; null or 0 = none beyond the provider's.</summary>
    [Range(0, 1000)]
    public int? Parallelism { get; set; }

    [StringLength(Entities.AiAgent.MaxModelLength)]
    public string? Model { get; set; }

    public string? CustomMcpServersJson { get; set; }

    public string? ExtraArgs { get; set; }

    public string? OpencodeConfigJson { get; set; }

    /// <summary>The agent's tags. Null on update leaves them unchanged.</summary>
    public List<string>? Tags { get; set; }
}

/// <summary>Own values not saved yet, to see what an agent of the provider would get.</summary>
public class AiAgentPreviewDto
{
    public Guid AiProviderId { get; set; }

    public string? Model { get; set; }

    public string? CustomMcpServersJson { get; set; }

    public string? ExtraArgs { get; set; }

    public string? OpencodeConfigJson { get; set; }
}

/// <summary>A move to another provider of the same type.</summary>
public class MoveAiAgentDto
{
    public Guid TargetProviderId { get; set; }

    /// <summary>The changes the preview listed; the move is refused when they are no longer these. Not read by the preview.</summary>
    public List<string> Changes { get; set; } = new();
}
