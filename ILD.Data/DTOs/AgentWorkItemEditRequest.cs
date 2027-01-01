using System.ComponentModel.DataAnnotations;

namespace ILD.Data.DTOs;

/// <summary>The optional body of <c>DELETE /api/v1/agent/workitems/{id}</c>.</summary>
public class AgentWorkItemDeleteRequest
{
    /// <summary>Why the agent asks for it, shown to the human deciding.</summary>
    [StringLength(2000)]
    public string? Rationale { get; set; }
}

/// <summary>
/// What an actor asks to change on a work item: every field is optional and only the ones sent are a change (a field left
/// out, or null, is not one, and an empty branch override clears it). It is what a call that becomes a request holds, and what
/// the <c>workItemEdit</c> request stores; <c>PUT /api/v1/agent/workitems/{id}</c> and the dependency routes make it.
/// </summary>
public class AgentWorkItemEditRequest
{
    [StringLength(512)]
    public string? Title { get; set; }

    public string? Description { get; set; }

    /// <summary>
    /// Replacement list of tags. Different tags choose the item's loop again (ADR-0058);
    /// a tag that names no loop is a label.
    /// </summary>
    public List<string>? Tags { get; set; }

    [StringLength(256)]
    public string? BranchNameOverride { get; set; }

    [StringLength(256)]
    public string? BaseBranchOverride { get; set; }

    /// <summary>Ids of work items the item should start depending on.</summary>
    public List<string>? AddDependencies { get; set; }

    /// <summary>Ids of the item's current dependencies it should stop depending on.</summary>
    public List<string>? RemoveDependencies { get; set; }

    /// <summary>
    /// The issue URL the item should be linked to, on a provider of its repository. Omit (null) to leave the link
    /// out of the change; an empty string removes it.
    /// </summary>
    [StringLength(2048)]
    public string? IssueUrl { get; set; }

    /// <summary>Why the agent asks for it, shown to the human deciding.</summary>
    [StringLength(2000)]
    public string? Rationale { get; set; }
}
