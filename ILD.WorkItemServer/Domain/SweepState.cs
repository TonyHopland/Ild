using System.ComponentModel.DataAnnotations;

namespace ILD.WorkItemServer.Domain;

/// <summary>
/// The one row of what the server knows of itself: when claims were last checked for a timeout, so that time in which
/// nobody could heartbeat does not count, and what tells this server from another one. Its row lock is also what claims
/// take turns on.
/// </summary>
public class SweepState
{
    public const int OnlyId = 1;

    [Key]
    public int Id { get; set; }

    public DateTime? LastSweepAt { get; set; }

    /// <summary>Goes with the data to another address, so an ILD can tell the same server from one whose item numbers are its own.</summary>
    public Guid? ServerId { get; set; }

    /// <summary>No item is claimed anew before this, so that after time away the ILDs report their items first.</summary>
    public DateTime? NoNewClaimsBefore { get; set; }
}
