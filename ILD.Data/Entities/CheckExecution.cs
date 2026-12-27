using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using ILD.Data.Enums;

namespace ILD.Data.Entities;

/// <summary>
/// One attempt at running a check of a run's repository at one state of its worktree. The key is
/// (<see cref="LoopRunId"/>, <see cref="Check"/>, <see cref="TreeHash"/>, <see cref="DefinitionHash"/>);
/// every attempt at a key is kept, so an earlier tree's result stays available and several attempts at one tree
/// show a flaky test. Results are never shared between runs; the rows go with the run.
/// </summary>
public class CheckExecution
{
    /// <summary>The longest check name a row can hold.</summary>
    public const int MaxCheckLength = 128;

    [Key]
    public Guid Id { get; set; }

    [ForeignKey(nameof(LoopRun))]
    public Guid LoopRunId { get; set; }

    [Required]
    [MaxLength(MaxCheckLength)]
    public string Check { get; set; } = string.Empty;

    /// <summary>What the worktree held when the check ran, uncommitted changes included.</summary>
    [Required]
    [MaxLength(64)]
    public string TreeHash { get; set; } = string.Empty;

    /// <summary>SHA-256 of the check's definition, so a changed definition never reuses an old result.</summary>
    [Required]
    [MaxLength(64)]
    public string DefinitionHash { get; set; } = string.Empty;

    public CheckExecutionState State { get; set; }

    public DateTime StartedAt { get; set; }

    public DateTime? EndedAt { get; set; }

    public int? ExitCode { get; set; }

    /// <summary>1 for the first execution at the key, counting up.</summary>
    public int Attempt { get; set; }

    /// <summary>Why the check's test report could not be read or parsed; null when it was, or the check declares none. Never changes <see cref="State"/>.</summary>
    public string? ReportError { get; set; }

    /// <summary>The longest <see cref="Error"/> kept.</summary>
    public const int MaxErrorLength = 2000;

    /// <summary>Why the check gave no result (a bad working directory, a worktree that never held still, a process killed or cut off before it ended); null otherwise. Such an execution ends Cancelled and is never a hit.</summary>
    [MaxLength(MaxErrorLength)]
    public string? Error { get; set; }

    /// <summary>The execution that holds the result for this one's tree, when this one was not run because that result existed by the time it could start; null otherwise. It ends Cancelled.</summary>
    public Guid? SupersededById { get; set; }

    /// <summary>Given up on because the worktree kept changing while it ran.</summary>
    public bool TreeKeptChanging { get; set; }

    /// <summary>How many results of the execution passed, set when it finishes; null for one that has not, or finished before the counts were kept.</summary>
    public int? PassedTests { get; set; }

    public int? FailedTests { get; set; }

    public int? SkippedTests { get; set; }

    /// <summary>The passed and skipped rows of <see cref="TestResults"/> have been removed, leaving only those the run view still shows.</summary>
    public bool TestsTrimmed { get; set; }

    public LoopRun? LoopRun { get; set; }

    public List<CheckTestResult> TestResults { get; set; } = [];
}
