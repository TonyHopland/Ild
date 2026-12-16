using ILD.Data.Enums;

namespace ILD.Data.Entities;

/// <summary>
/// The three actor permissions and the scope (ADR-0047, ADR-0050, ADR-0051), held by a chat, an external-agent grant and a
/// chat schedule. Owned by each of them and read from its row at every check, never carried in a token.
/// A new instance has everything <see cref="ActorPermissionState.Off"/> and the scope <see cref="ActorScope.Own"/>.
/// </summary>
public class ActorPermissions
{
    /// <summary>New work items in the Backlog.</summary>
    public ActorPermissionState CreateWorkItems { get; set; }

    /// <summary>Title, description, tags and dependencies of a work item, and deleting one the actor created.</summary>
    public ActorPermissionState EditWorkItems { get; set; }

    /// <summary>
    /// Queue, start, reorder, pause, resume and stop; answer a waiting run; merge and comment on the pull request and the issue;
    /// pull the run branch; start and stop the preview and its services and change the preview config.
    /// </summary>
    public ActorPermissionState ManageRuns { get; set; }
    public ActorScope Scope { get; set; }

    public static ActorPermissions AllOff() => new();

    /// <summary>What a chat or a schedule starts with (ADR-0051): its own items, creating and editing allowed, managing runs asked.</summary>
    public static ActorPermissions ForNewChat() => new()
    {
        CreateWorkItems = ActorPermissionState.Allow,
        EditWorkItems = ActorPermissionState.Allow,
        ManageRuns = ActorPermissionState.Ask,
        Scope = ActorScope.Own,
    };

    /// <summary>
    /// The tool groups an actor with these permissions is listed, by the names ILD.McpServer's ToolPermissions gives them: each is on while
    /// the permission or scope that decides its calls is not off, since a tool whose every call would be refused is not listed.
    /// </summary>
    public string[] ToolGroups()
    {
        var groups = new List<string>();
        if (CreateWorkItems != ActorPermissionState.Off) groups.Add("create");
        if (EditWorkItems != ActorPermissionState.Off) groups.Add("edit");
        if (ManageRuns != ActorPermissionState.Off) groups.Add("manage");
        if (Scope != ActorScope.Own) groups.Add("follow");
        return [.. groups];
    }

    public ActorPermissions Copy() => (ActorPermissions)MemberwiseClone();

    public void CopyFrom(ActorPermissions other)
    {
        CreateWorkItems = other.CreateWorkItems;
        EditWorkItems = other.EditWorkItems;
        ManageRuns = other.ManageRuns;
        Scope = other.Scope;
    }

    public bool SameAs(ActorPermissions other)
        => CreateWorkItems == other.CreateWorkItems && EditWorkItems == other.EditWorkItems
            && ManageRuns == other.ManageRuns && Scope == other.Scope;
}
