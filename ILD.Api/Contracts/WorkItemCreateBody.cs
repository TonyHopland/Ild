using ILD.Data.DTOs;

namespace ILD.Api.Contracts;

/// <summary>
/// A work item to create. <see cref="Permissions"/> is what the item starts with: all five or none. None gives the
/// repository's defaults; a person who changed them in the create form sends them here so no run can start under
/// the defaults in between (ADR-0047).
/// </summary>
public class WorkItemCreateBody : WorkItemCreateRequest
{
    public WorkItemPermissionsRequest? Permissions { get; set; }
}
