using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ILD.Data.Entities;

/// <summary>The login and the default settings of the <see cref="AiAgent"/>s under it.</summary>
public class AiProvider : IHasUpdatedAt
{
    [Key]
    public Guid Id { get; set; }

    [Required]
    [MaxLength(256)]
    public string Name { get; set; } = string.Empty;

    [Required]
    [MaxLength(128)]
    public string Type { get; set; } = string.Empty;

    [Required]
    [MaxLength(1024)]
    public string BaseUrl { get; set; } = string.Empty;

    [MaxLength(1024)]
    public string? ApiKey { get; set; }

    /// <summary>The CLI's own settings as one JSON, under its own names: the defaults of this provider's agents.</summary>
    public string? Settings { get; set; }

    /// <summary>A setting from before <see cref="Settings"/> that could not be converted into them, kept until it is saved over.</summary>
    public string? Unconverted { get; set; }

    /// <summary>The model the settings name. Filled for a launch, never stored.</summary>
    [NotMapped]
    public string Model { get; set; } = string.Empty;

    /// <summary>On the copy made for an agent's launch: why nothing is started for it. Never stored.</summary>
    [NotMapped]
    public string? LaunchRefused { get; set; }

    /// <summary>The model from before <see cref="Settings"/>, until the conversion reads it.</summary>
    [Required]
    [MaxLength(256)]
    [Column("Model")]
    public string LegacyModel { get; set; } = string.Empty;

    /// <summary>
    /// Max concurrent AI node executions across all this provider's agents.
    /// 0 means unlimited.
    /// </summary>
    public int Parallelism { get; set; }

    public string? Config { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? UpdatedAt { get; set; }
}
