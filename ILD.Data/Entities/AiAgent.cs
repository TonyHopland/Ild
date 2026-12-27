using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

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

    /// <summary>What differs from the provider's settings, merged over them as a JSON Merge Patch.</summary>
    public string? Settings { get; set; }

    public string? ExtraArgs { get; set; }

    /// <summary>A setting from before <see cref="Settings"/> that could not be converted into them, kept until it is saved over.</summary>
    public string? Unconverted { get; set; }

    /// <summary>The settings from before <see cref="Settings"/>, until the conversion reads them.</summary>
    [MaxLength(256)]
    [Column("Model")]
    public string? LegacyModel { get; set; }

    [Column("CustomMcpServersJson")]
    public string? LegacyMcpServersJson { get; set; }

    [Column("OpencodeConfigJson")]
    public string? LegacyOpencodeConfigJson { get; set; }

    public List<AiAgentTag> Tags { get; set; } = new();

    public DateTime CreatedAt { get; set; }

    public DateTime? UpdatedAt { get; set; }
}
