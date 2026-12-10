using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using ILD.Data.Enums;

namespace ILD.Data.Entities;

/// <summary>One test of a check's report, as it ended in one execution.</summary>
public class CheckTestResult
{
    /// <summary>The longest test name a row can hold.</summary>
    public const int MaxNameLength = 1024;

    /// <summary>The most characters of a failure message and stack trace kept.</summary>
    public const int MaxMessageLength = 4096;

    [Key]
    public Guid Id { get; set; }

    [ForeignKey(nameof(CheckExecution))]
    public Guid CheckExecutionId { get; set; }

    [Required]
    [MaxLength(MaxNameLength)]
    public string Name { get; set; } = string.Empty;

    public CheckTestOutcome Outcome { get; set; }

    public long DurationMs { get; set; }

    /// <summary>The failure message with its stack trace, trimmed to <see cref="MaxMessageLength"/>; null when the test did not fail.</summary>
    [MaxLength(MaxMessageLength)]
    public string? Message { get; set; }

    public CheckExecution? CheckExecution { get; set; }
}
