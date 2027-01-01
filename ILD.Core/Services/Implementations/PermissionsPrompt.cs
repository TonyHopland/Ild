using ILD.Core.Services.Interfaces;
using System.Text;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Enums;

namespace ILD.Core.Services.Implementations;

/// <summary>
/// The short block of plain words that opens the prompt of every chat turn and every AI node (ADR-0050, ADR-0051): each permission and its
/// state. It is built from the rows when the turn or node starts, so a change shows from the next one; the get_permissions tool
/// reads the same rows fresh.
/// </summary>
public static class PermissionsPrompt
{
    private const string Meaning = "allow: you do it. ask: your call creates a request a person decides; nothing has happened yet, and that is not an error. off: refused, do not try it.";

    /// <summary>The block for a chat: the three actor permissions and the scope, and the permissions of the work item it has open, when it has one.</summary>
    public static string ForActor(ActorPermissions permissions, WorkItemView? openItem = null, bool overrideItemPermissions = false)
    {
        var block = new StringBuilder("Your permissions (operator-set; holds from next call):\n");
        block.Append("- Creating new work items: ").AppendLine(Actor(permissions.CreateWorkItems));
        block.Append("- Editing work items: ").AppendLine(Actor(permissions.EditWorkItems));
        block.Append("- Managing runs (start, answer, merge, comment, preview): ").AppendLine(Actor(permissions.ManageRuns));
        block.Append("- Changing variables and loop templates")
            .Append(permissions.EditWorkItems == ActorPermissionState.Off ? "" : ", deleting others' items")
            .AppendLine(": always a request.");
        block.Append("- Scope: ").AppendLine(permissions.Scope switch
        {
            ActorScope.All => "every work item",
            ActorScope.Selected => "the work items you created and the ones the operator selected; elsewhere a call that would act creates a request",
            _ => "the work items you created; elsewhere a call that would act creates a request",
        });
        if (openItem?.Permissions is { } item)
            block.Append("- Open work item ").Append(openItem.Id).Append("'s own: ").AppendLine(ItemStates(item));
        if (overrideItemPermissions)
            block.AppendLine("- Override of work item permissions: ON (set by the operator). While managing runs is allow, merging the pull request and commenting on it and on the issue act at once on a work item in your scope even when the item's own permission says ask. Off and scope still apply, and a merge still needs CI green with no conflict or requested changes.");
        block.AppendLine("- Branch pull and preview cannot be asked for: refused if managing runs is off or out of scope (a chat on allow: any item).");
        block.Append(Meaning).Append(" get_permissions reads this again; list_requests shows what became of your requests.");
        return block.ToString();
    }

    /// <summary>The block for an AI node: the five permissions of the run's own work item. A missing block reads as the defaults of ADR-0047.</summary>
    public static string ForRun(RemoteWorkItemPermissions? permissions)
    {
        permissions ??= RemoteWorkItemPermissions.ReadAsDefaults();
        var block = new StringBuilder("Permissions of this work item (set by the operator):\n");
        block.Append("- Opening the pull request: ").AppendLine(Item(permissions.OpenPr));
        block.Append("- Merging the pull request: ").AppendLine(Item(permissions.Merge));
        block.Append("- Commenting on the pull request: ").AppendLine(Item(permissions.PrComments));
        block.Append("- Commenting on the linked issue: ").AppendLine(Item(permissions.IssueComments));
        block.Append("- Creating follow-up work items: ").AppendLine(Item(permissions.CreateWorkItems));
        block.Append("allow: you act at once. ask: your call creates a request a person decides; nothing has happened yet, and that is not an error. get_permissions reads this again.");
        return block.ToString();
    }

    private static string Actor(ActorPermissionState state) => state switch
    {
        ActorPermissionState.Allow => "allow",
        ActorPermissionState.Ask => "ask",
        _ => "off",
    };

    private static string ItemStates(RemoteWorkItemPermissions p)
        => $"open PR {Item(p.OpenPr)}, merge {Item(p.Merge)}, PR comments {Item(p.PrComments)}, issue comments {Item(p.IssueComments)}, create follow-up items {Item(p.CreateWorkItems)}.";

    private static string Item(RemoteWorkItemPermissionState state) => state == RemoteWorkItemPermissionState.Allow ? "allow" : "ask";
}
