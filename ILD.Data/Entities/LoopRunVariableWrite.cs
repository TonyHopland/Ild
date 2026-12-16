using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ILD.Data.Entities;

/// <summary>
/// One write to a <see cref="LoopRunVariable"/>, kept after later writes
/// overwrite the variable so a turn can still show the value it set.
/// <see cref="RunNodeId"/> is the node execution that was running when the
/// write landed; null when none was.
/// </summary>
public class LoopRunVariableWrite
{
    /// <summary>
    /// Database-assigned and increasing, so it is also the order of the writes:
    /// timestamps can tie or step backwards with the clock.
    /// </summary>
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public long Id { get; set; }

    [Required]
    [ForeignKey(nameof(LoopRun))]
    public Guid LoopRunId { get; set; }

    public Guid? RunNodeId { get; set; }

    [Required]
    [MaxLength(128)]
    public string Name { get; set; } = string.Empty;

    [Required]
    public string Value { get; set; } = string.Empty;

    /// <summary>
    /// True when the write added <see cref="Value"/> after what the variable held rather than replacing it, so <see cref="Value"/> is
    /// the added text alone and <see cref="PreviousValue"/> is not kept: a log of appends stays as long as the text appended.
    /// A write that created the variable is not an append.
    /// </summary>
    public bool IsAppend { get; set; }

    /// <summary>
    /// The value this write replaced, or null when the write created the
    /// variable or added to it (<see cref="IsAppend"/>). Captured at the write rather than read off the previous history
    /// row, which does not exist for a variable set before history was kept.
    /// </summary>
    public string? PreviousValue { get; set; }

    public DateTime WrittenAt { get; set; }

    [ForeignKey(nameof(LoopRunId))]
    public LoopRun LoopRun { get; set; } = null!;
}
