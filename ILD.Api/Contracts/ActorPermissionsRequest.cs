using ILD.Data.DTOs;

namespace ILD.Api.Contracts;

/// <summary>
/// The operator's change to a grant's permissions (ADR-0050). A part that is left out stays as it is; the ids add to and remove from
/// the selected list.
/// </summary>
public sealed class ActorPermissionsRequest
{
    public ActorPermissionsPatch? Permissions { get; set; }
    public string[]? AddWorkItemIds { get; set; }
    public string[]? RemoveWorkItemIds { get; set; }
}
