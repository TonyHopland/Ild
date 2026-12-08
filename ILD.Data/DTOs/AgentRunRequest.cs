namespace ILD.Data.DTOs;

/// <summary>Names the run a pause, resume or stop from a grant or a chat is for.</summary>
public class AgentRunRequest
{
    /// <summary>The work item's current run.</summary>
    public Guid? RunId { get; set; }
}
