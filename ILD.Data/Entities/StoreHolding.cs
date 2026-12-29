using System.ComponentModel.DataAnnotations;

namespace ILD.Data.Entities;

/// <summary>What one part of the toolchain store held when ILD last read it, as Settings → Tools shows it.</summary>
public class StoreHolding
{
    public const int MaxKeyLength = 200;

    [Key]
    [MaxLength(MaxKeyLength)]
    public string Key { get; set; } = string.Empty;

    public DateTime ReadAt { get; set; }

    /// <summary>The items and the other bytes, as JSON.</summary>
    public string Json { get; set; } = string.Empty;
}
