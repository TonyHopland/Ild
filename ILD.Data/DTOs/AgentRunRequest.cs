namespace ILD.Data.DTOs;

/// <summary>Names the run a grant's pause, resume or stop is for.</summary>
public class AgentRunRequest
{
    /// <summary>The work item's current run.</summary>
    public Guid? RunId { get; set; }
}
