using System.ComponentModel.DataAnnotations;

namespace ILD.WorkItemServer.Domain;

/// <summary>
/// The one row that says when claims were last checked for a timeout, so that time in which nobody could heartbeat does
/// not count. Its row lock is also what claims take turns on.
/// </summary>
public class SweepState
{
    public const int OnlyId = 1;

    [Key]
    public int Id { get; set; }

    public DateTime? LastSweepAt { get; set; }
}
