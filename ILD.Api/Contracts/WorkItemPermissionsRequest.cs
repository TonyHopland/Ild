using ILD.Core.Services.Remote;

namespace ILD.Api.Contracts;

/// <summary>
/// The five work item permissions a person sets (ADR-0047). Each is required and
/// is <c>"ask"</c> or <c>"allow"</c>; anything else fails binding with a 400.
/// </summary>
public sealed class WorkItemPermissionsRequest
{
    public RemoteWorkItemPermissionState? OpenPr { get; set; }
    public RemoteWorkItemPermissionState? Merge { get; set; }
    public RemoteWorkItemPermissionState? PrComments { get; set; }
    public RemoteWorkItemPermissionState? IssueComments { get; set; }
    public RemoteWorkItemPermissionState? CreateWorkItems { get; set; }

    public const string Incomplete = "openPr, merge, prComments, issueComments and createWorkItems are all required, each \"ask\" or \"allow\".";

    /// <summary>The permissions asked for, or null when one is missing.</summary>
    public RemoteWorkItemPermissions? ToPermissions()
        => OpenPr is { } openPr && Merge is { } merge && PrComments is { } prComments && IssueComments is { } issueComments && CreateWorkItems is { } createWorkItems
            ? new RemoteWorkItemPermissions { OpenPr = openPr, Merge = merge, PrComments = prComments, IssueComments = issueComments, CreateWorkItems = createWorkItems }
            : null;
}
