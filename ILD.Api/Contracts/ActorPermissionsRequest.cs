using ILD.Data.DTOs;
using ILD.Data.Enums;

namespace ILD.Api.Contracts;

/// <summary>
/// The operator's change to a chat's or grant's permissions (ADR-0050). A part that is left out stays as it is; the ids add to and
/// remove from the selected list.
/// </summary>
public sealed class ActorPermissionsRequest
{
    public ActorPermissionState? ActOnWorkItems { get; set; }
    public ActorPermissionState? CreateWorkItems { get; set; }
    public ActorPermissionState? ControlRuns { get; set; }
    public ActorPermissionState? AnswerRuns { get; set; }
    public ActorPermissionState? ChangeGlobalVariables { get; set; }
    public ActorPermissionState? ChangeLoopTemplates { get; set; }
    public ActorScope? Scope { get; set; }
    public string[]? AddWorkItemIds { get; set; }
    public string[]? RemoveWorkItemIds { get; set; }

    public ActorPermissionsPatch ToPatch()
        => new(ActOnWorkItems, CreateWorkItems, ControlRuns, AnswerRuns, ChangeGlobalVariables, ChangeLoopTemplates, Scope);
}
