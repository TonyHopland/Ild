using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ILD.Data.Entities;

/// <summary>
/// A listed tool's install this ILD made and no longer wants: replaced, removed or overtaken by an edit. Kept until the
/// store's prune has removed its zone.
/// </summary>
public class RetiredToolInstall
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid InstallId { get; set; }

    public DateTime RetiredAt { get; set; }
}
