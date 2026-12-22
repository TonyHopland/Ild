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

    [Required]
    [MaxLength(256)]
    public string Model { get; set; } = string.Empty;

    /// <summary>
    /// Max concurrent AI node executions across all this provider's agents.
    /// 0 means unlimited.
    /// </summary>
    public int Parallelism { get; set; }

    public string? Config { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? UpdatedAt { get; set; }
}
