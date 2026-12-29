using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ILD.Data.Entities;

/// <summary>
/// A listed tool's install this ILD made and no longer wants: replaced, removed or overtaken by an edit. Kept until its
/// zone is removed.
/// </summary>
public class RetiredToolInstall
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid InstallId { get; set; }

    public DateTime RetiredAt { get; set; }

    /// <summary>The name of the listed tool it was installed for; null when retired before ILD kept it.</summary>
    public string? Name { get; set; }
}
