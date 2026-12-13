using ILD.Data.Entities;
using ILD.Data.Enums;

namespace ILD.Data.DTOs;

/// <summary>A change to an actor's permissions and scope; a null part is left alone.</summary>
public sealed record ActorPermissionsPatch(
    ActorPermissionState? ActOnWorkItems = null,
    ActorPermissionState? CreateWorkItems = null,
    ActorPermissionState? ControlRuns = null,
    ActorPermissionState? AnswerRuns = null,
    ActorPermissionState? ChangeGlobalVariables = null,
    ActorPermissionState? ChangeLoopTemplates = null,
    ActorScope? Scope = null)
{
    /// <summary>What <paramref name="current"/> becomes; <paramref name="current"/> itself is not changed.</summary>
    public ActorPermissions AppliedTo(ActorPermissions current) => new()
    {
        ActOnWorkItems = ActOnWorkItems ?? current.ActOnWorkItems,
        CreateWorkItems = CreateWorkItems ?? current.CreateWorkItems,
        ControlRuns = ControlRuns ?? current.ControlRuns,
        AnswerRuns = AnswerRuns ?? current.AnswerRuns,
        ChangeGlobalVariables = ChangeGlobalVariables ?? current.ChangeGlobalVariables,
        ChangeLoopTemplates = ChangeLoopTemplates ?? current.ChangeLoopTemplates,
        Scope = Scope ?? current.Scope,
    };

    public bool IsDefined()
        => IsDefined(ActOnWorkItems) && IsDefined(CreateWorkItems) && IsDefined(ControlRuns) && IsDefined(AnswerRuns)
            && IsDefined(ChangeGlobalVariables) && IsDefined(ChangeLoopTemplates) && (Scope is not { } scope || Enum.IsDefined(scope));

    private static bool IsDefined(ActorPermissionState? state) => state is not { } s || Enum.IsDefined(s);
}

/// <summary>What the operator sees of an actor: its permissions, scope and the work items on its selected list.</summary>
public sealed record ActorPermissionsView(ActorPermissions Permissions, IReadOnlyList<string> SelectedWorkItemIds);
