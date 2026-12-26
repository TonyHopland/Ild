using System.ComponentModel.DataAnnotations;

namespace ILD.WorkItemServer.Domain;

/// <summary>An ILD that has called this server, as its <c>X-ILD-Instance</c> header names it.</summary>
public class IldInstance
{
    /// <summary>The ILD's own id. It decides whose claim is whose, so no answer of this server ever carries it.</summary>
    [Key]
    public Guid Id { get; set; }

    [Required]
    [MaxLength(NameMaxLength)]
    public string Name { get; set; } = string.Empty;

    /// <summary>Where people open that ILD, or null.</summary>
    [MaxLength(UrlMaxLength)]
    public string? Url { get; set; }

    public DateTime LastSeenAt { get; set; }

    public const int NameMaxLength = 256;
    public const int UrlMaxLength = 2048;
}
