using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ILD.Data.Entities;

public class RemoteProvider : IHasUpdatedAt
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
    public string Url { get; set; } = string.Empty;

    [MaxLength(1024)]
    public string? ApiKey { get; set; }

    public bool IsDefault { get; set; }

    /// <summary>With <see cref="CommitEmail"/>, what runs in this provider's repositories commit under; both null is the one in Settings.</summary>
    [MaxLength(256)]
    public string? CommitName { get; set; }

    [MaxLength(256)]
    public string? CommitEmail { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? UpdatedAt { get; set; }

    [InverseProperty("RemoteProvider")]
    public ICollection<Repository> Repositories { get; set; } = new List<Repository>();
}
