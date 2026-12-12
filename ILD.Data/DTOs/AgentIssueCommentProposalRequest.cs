namespace ILD.Data.DTOs;

/// <summary>
/// Request body for <c>POST /api/v1/agent/workitems/{id}/issue-comment-proposals</c>: a suggested comment for the issue
/// the work item is linked to. Suggesting posts nothing — a human approves or rejects each suggestion.
/// </summary>
public class AgentIssueCommentProposalRequest
{
    /// <summary>The comment text, posted exactly as written once a person approves it.</summary>
    public string? Body { get; set; }
}
