namespace ILD.Data.DTOs;

/// <summary>
/// Request body for <c>POST /api/v1/agent/workitems/{id}/issue-comments</c>: a comment for the issue the work item is
/// linked to. Under Allow it is posted at once; under Ask a human approves or rejects it.
/// </summary>
public class AgentIssueCommentRequest
{
    /// <summary>The comment text, posted exactly as written.</summary>
    public string? Body { get; set; }
}
