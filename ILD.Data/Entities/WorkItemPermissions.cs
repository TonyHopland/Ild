using ILD.Data.Enums;

namespace ILD.Data.Entities;

/// <summary>
/// The five work item permissions (ADR-0047). Owned by <see cref="Repository"/> as
/// the defaults written to each new work item.
/// </summary>
public class WorkItemPermissions
{
    public WorkItemPermissionState OpenPr { get; set; } = WorkItemPermissionState.Allow;
    public WorkItemPermissionState Merge { get; set; } = WorkItemPermissionState.Ask;
    public WorkItemPermissionState PrComments { get; set; } = WorkItemPermissionState.Allow;
    public WorkItemPermissionState IssueComments { get; set; } = WorkItemPermissionState.Ask;
    public WorkItemPermissionState Edit { get; set; } = WorkItemPermissionState.Ask;

    /// <summary>The defaults of a repository nobody changed, and of an item with no repository.</summary>
    public static WorkItemPermissions Defaults() => new();

    public WorkItemPermissions Copy() => (WorkItemPermissions)MemberwiseClone();
}
