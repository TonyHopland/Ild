using ILD.Data.Entities;
using ILD.Data.Enums;

namespace ILD.Core.Services.Implementations;

/// <summary>One setting of an actor that changed, in the words the transcript line or the audit entry uses.</summary>
public sealed record ActorSettingChange(string Setting, string OldValue, string NewValue);

public static class ActorPermissionChanges
{
    public static IReadOnlyList<ActorSettingChange> Between(ActorPermissions before, ActorPermissions after)
    {
        var changes = new List<ActorSettingChange>();
        Add("Create new work items", before.CreateWorkItems, after.CreateWorkItems);
        Add("Edit work items", before.EditWorkItems, after.EditWorkItems);
        Add("Manage runs", before.ManageRuns, after.ManageRuns);
        if (before.Scope != after.Scope)
            changes.Add(new("Scope", before.Scope.ToString().ToLowerInvariant(), after.Scope.ToString().ToLowerInvariant()));
        return changes;

        void Add(string setting, ActorPermissionState was, ActorPermissionState now)
        {
            if (was != now)
                changes.Add(new(setting, was.ToString().ToLowerInvariant(), now.ToString().ToLowerInvariant()));
        }
    }
}
