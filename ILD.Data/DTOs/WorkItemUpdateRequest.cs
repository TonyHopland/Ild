using System.ComponentModel.DataAnnotations;

namespace ILD.Data.DTOs;

/// <summary>An edit of a work item. A field that is left out, or null, stays as it is.</summary>
public class WorkItemUpdateRequest
{
    [StringLength(512, MinimumLength = 1)]
    public string? Title { get; set; }

    /// <summary>An empty string clears it.</summary>
    public string? Description { get; set; }

    /// <summary>An empty string leaves the repository as it is: an item cannot lose it.</summary>
    public string? RepositoryId { get; set; }

    /// <summary>Replaces the tags; an empty list clears them. Different tags also choose the item's loop again (ADR-0058).</summary>
    public List<string>? Tags { get; set; }

    /// <summary>AI provider override mode as its enum name ("None", "OverrideDefault", "OverrideAll"). None also clears the agent.</summary>
    [StringLength(32)]
    public string? AiProviderOverride { get; set; }

    /// <summary>The AI agent the override targets, by this ILD's id; an empty string clears it.</summary>
    public string? AiProviderOverrideId { get; set; }

    /// <summary>Custom branch name of the item's runs; an empty string goes back to the generated name per run.</summary>
    [StringLength(256)]
    public string? BranchNameOverride { get; set; }

    /// <summary>The branch the item's runs start from and their PRs target; an empty string goes back to the repository's default branch.</summary>
    [StringLength(256)]
    public string? BaseBranchOverride { get; set; }

    /// <summary>The issue the item is linked to, on the provider of its repository; an empty string removes the link.</summary>
    [StringLength(2048)]
    public string? IssueUrl { get; set; }
}
