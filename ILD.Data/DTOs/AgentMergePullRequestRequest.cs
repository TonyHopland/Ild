namespace ILD.Data.DTOs;

/// <summary>Options for a grant's merge of a work item's pull request.</summary>
public class AgentMergePullRequestRequest
{
    /// <summary>When true (the default), the source branch is deleted after the merge; best effort.</summary>
    public bool DeleteBranch { get; set; } = true;
}
