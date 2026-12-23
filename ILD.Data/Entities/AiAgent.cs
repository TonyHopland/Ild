using System.ComponentModel.DataAnnotations;

namespace ILD.Data.Entities;

/// <summary>
/// What a node, chat or override runs on: a name and tags under an <see cref="AiProvider"/>, which holds the login.
/// A setting the agent has no value for is the provider's, read at each launch.
/// </summary>
public class AiAgent : IHasUpdatedAt
{
    [Key]
    public Guid Id { get; set; }

    public Guid AiProviderId { get; set; }

    public AiProvider? AiProvider { get; set; }

    [Required]
    [MaxLength(256)]
    public string Name { get; set; } = string.Empty;

    public bool IsDefault { get; set; }

    /// <summary>The agent's own limit beside the provider's; null is none.</summary>
    public int? Parallelism { get; set; }

    /// <summary>The longest model name a save takes, on a provider or an agent; the columns hold more.</summary>
    public const int MaxModelLength = 128;

    [MaxLength(256)]
    public string? Model { get; set; }

    public string? CustomMcpServersJson { get; set; }

    public string? ExtraArgs { get; set; }

    public string? OpencodeConfigJson { get; set; }

    public List<AiAgentTag> Tags { get; set; } = new();

    public DateTime CreatedAt { get; set; }

    public DateTime? UpdatedAt { get; set; }
}
