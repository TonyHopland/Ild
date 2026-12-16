using ILD.Data.Entities;
using ILD.Data.Enums;

namespace ILD.Core.Services.Remote;

/// <summary>Moves work item permissions between the repository's stored defaults and the Ild block's shape.</summary>
public static class WorkItemPermissionMapping
{
    public static RemoteWorkItemPermissions ToRemote(WorkItemPermissions p) => new()
    {
        OpenPr = ToRemote(p.OpenPr),
        Merge = ToRemote(p.Merge),
        PrComments = ToRemote(p.PrComments),
        IssueComments = ToRemote(p.IssueComments),
        CreateWorkItems = ToRemote(p.CreateWorkItems),
    };

    public static WorkItemPermissions ToEntity(RemoteWorkItemPermissions p) => new()
    {
        OpenPr = ToEntity(p.OpenPr),
        Merge = ToEntity(p.Merge),
        PrComments = ToEntity(p.PrComments),
        IssueComments = ToEntity(p.IssueComments),
        CreateWorkItems = ToEntity(p.CreateWorkItems),
    };

    private static RemoteWorkItemPermissionState ToRemote(WorkItemPermissionState s)
        => s == WorkItemPermissionState.Allow ? RemoteWorkItemPermissionState.Allow : RemoteWorkItemPermissionState.Ask;

    private static WorkItemPermissionState ToEntity(RemoteWorkItemPermissionState s)
        => s == RemoteWorkItemPermissionState.Allow ? WorkItemPermissionState.Allow : WorkItemPermissionState.Ask;
}
