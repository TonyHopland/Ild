using System.ComponentModel.DataAnnotations;

namespace ILD.Data.DTOs;

/// <summary>
/// Request body for the agent-scoped (MCP) create-workitem endpoint.
/// Items created via this path are always landed in Backlog regardless
/// of the repository's default intake status, and are stamped with the
/// originating LoopRun id so users can batch-clean up rogue agent output.
/// </summary>
public class AgentWorkItemCreateRequest
{
    [Required]
    [StringLength(512, MinimumLength = 1)]
    public string Title { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    /// <summary>
    /// Deprecated: template is resolved from tags at run start (PRD §3.7).
    /// Retained on the wire so older MCP clients don't 400; ignored.
    /// </summary>
    public string? LoopTemplateId { get; set; }

    /// <summary>Optional Repository id.</summary>
    public string? RepositoryId { get; set; }

    /// <summary>
    /// Optional list of WorkItem ids that this item depends on. Each id must
    /// reference an existing WorkItem; cycles are rejected.
    /// </summary>
    public List<string>? Dependencies { get; set; }

    /// <summary>
    /// Optional originating LoopRun id. It must be the calling run's own, which is
    /// what the item is stamped with whether or not it is sent.
    /// </summary>
    public string? CreatedByLoopRunId { get; set; }

    /// <summary>
    /// Optional list of tags. Tags determine which loop template executes the
    /// work item — a tag must match a loop template name on the ILD instance.
    /// </summary>
    public List<string>? Tags { get; set; }

    /// <summary>
    /// Optional custom branch name. When set it is the branch every run of this
    /// work item checks out, verbatim and with no per-run suffix; blank/null
    /// leaves the item on the generated per-run name.
    /// </summary>
    [StringLength(256)]
    public string? BranchNameOverride { get; set; }

    /// <summary>
    /// Optional base branch. When set, every run of this work item branches from
    /// it and opens its PR against it; blank/null leaves runs branching from the
    /// repository's default branch.
    /// </summary>
    [StringLength(256)]
    public string? BaseBranchOverride { get; set; }

    /// <summary>
    /// When true, <see cref="BranchNameOverride"/> (required) names a branch that already exists on origin: runs check it out, commit on top of it and push to it (fast-forward only), instead of refusing the name as taken.
    /// </summary>
    public bool? UseExistingBranch { get; set; }

    /// <summary>The issue the new item is linked to, on the provider of its repository. Omit for none.</summary>
    [StringLength(2048)]
    public string? IssueUrl { get; set; }
}
