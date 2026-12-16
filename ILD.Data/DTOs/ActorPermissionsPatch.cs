using ILD.Data.Entities;
using ILD.Data.Enums;

namespace ILD.Data.DTOs;

/// <summary>A change to an actor's permissions and scope; a null part is left alone.</summary>
public sealed record ActorPermissionsPatch(
    ActorPermissionState? CreateWorkItems = null,
    ActorPermissionState? EditWorkItems = null,
    ActorPermissionState? ManageRuns = null,
    ActorScope? Scope = null)
{
    /// <summary>What <paramref name="current"/> becomes; <paramref name="current"/> itself is not changed.</summary>
    public ActorPermissions AppliedTo(ActorPermissions current) => new()
    {
        CreateWorkItems = CreateWorkItems ?? current.CreateWorkItems,
        EditWorkItems = EditWorkItems ?? current.EditWorkItems,
        ManageRuns = ManageRuns ?? current.ManageRuns,
        Scope = Scope ?? current.Scope,
    };

    public bool IsDefined()
        => IsDefined(CreateWorkItems) && IsDefined(EditWorkItems) && IsDefined(ManageRuns) && (Scope is not { } scope || Enum.IsDefined(scope));

    private static bool IsDefined(ActorPermissionState? state) => state is not { } s || Enum.IsDefined(s);
}

/// <summary>What the operator sees of an actor: its permissions, scope and the work items on its selected list.</summary>
public sealed record ActorPermissionsView(ActorPermissions Permissions, IReadOnlyList<string> SelectedWorkItemIds,
    bool? OverrideWorkItemPermissions = null);
