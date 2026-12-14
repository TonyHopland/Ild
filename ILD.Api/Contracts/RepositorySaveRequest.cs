using ILD.Data.DTOs;

namespace ILD.Api.Contracts;

/// <summary>
/// A repository as it is created or updated, with the permissions its new work items start with
/// (ADR-0047) so one call saves both. Null keeps what is stored (the built-in defaults on create);
/// a set missing a value is refused.
/// </summary>
public sealed class RepositorySaveRequest : RepositoryDto
{
    public WorkItemPermissionsRequest? DefaultWorkItemPermissions { get; set; }
}
