using ILD.Data.Enums;

namespace ILD.Data.Entities;

/// <summary>
/// The six actor permissions and the scope (ADR-0047, ADR-0050), held by a chat, an external-agent grant and a
/// chat schedule. Owned by each of them and read from its row at every check, never carried in a token.
/// A new instance has everything <see cref="ActorPermissionState.Off"/> and the scope <see cref="ActorScope.Own"/>.
/// </summary>
public class ActorPermissions
{
    /// <summary>Every act a work item permission covers: edit, pull request comments, issue comments and merge.</summary>
    public ActorPermissionState ActOnWorkItems { get; set; }
    public ActorPermissionState CreateWorkItems { get; set; }

    /// <summary>Start, queue, reorder, pause, resume and stop.</summary>
    public ActorPermissionState ControlRuns { get; set; }

    /// <summary>Answer the Human node of a waiting run and use its halt controls.</summary>
    public ActorPermissionState AnswerRuns { get; set; }
    public ActorPermissionState ChangeGlobalVariables { get; set; }
    public ActorPermissionState ChangeLoopTemplates { get; set; }
    public ActorScope Scope { get; set; }

    public static ActorPermissions AllOff() => new();

    /// <summary>Every actor permission is off, so the actor writes nothing and asks for nothing.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool WritesNothing
        => ActOnWorkItems == ActorPermissionState.Off && CreateWorkItems == ActorPermissionState.Off && ControlRuns == ActorPermissionState.Off
            && AnswerRuns == ActorPermissionState.Off && ChangeGlobalVariables == ActorPermissionState.Off && ChangeLoopTemplates == ActorPermissionState.Off;

    /// <summary>What a chat starts with (ADR-0050): its own items, acting and creating allowed, everything else asked.</summary>
    public static ActorPermissions ForNewChat() => new()
    {
        ActOnWorkItems = ActorPermissionState.Allow,
        CreateWorkItems = ActorPermissionState.Allow,
        ControlRuns = ActorPermissionState.Ask,
        AnswerRuns = ActorPermissionState.Ask,
        ChangeGlobalVariables = ActorPermissionState.Ask,
        ChangeLoopTemplates = ActorPermissionState.Ask,
        Scope = ActorScope.Own,
    };

    /// <summary>
    /// The tool groups an actor with these permissions is listed, by the names ILD.McpServer's ToolPermissions gives them: each is on while
    /// the permission or scope that decides its calls is not off, since a tool whose every call would be refused is not listed.
    /// </summary>
    public string[] ToolGroups()
    {
        var groups = new List<string>();
        if (ActOnWorkItems != ActorPermissionState.Off) groups.Add("act");
        if (CreateWorkItems != ActorPermissionState.Off) groups.Add("create");
        if (ControlRuns != ActorPermissionState.Off) groups.Add("control");
        if (AnswerRuns != ActorPermissionState.Off) groups.Add("answer");
        if (ChangeGlobalVariables != ActorPermissionState.Off) groups.Add("variables");
        if (ChangeLoopTemplates != ActorPermissionState.Off) groups.Add("templates");
        if (Scope != ActorScope.Own) groups.Add("follow");
        return [.. groups];
    }

    public ActorPermissions Copy() => (ActorPermissions)MemberwiseClone();

    public void CopyFrom(ActorPermissions other)
    {
        ActOnWorkItems = other.ActOnWorkItems;
        CreateWorkItems = other.CreateWorkItems;
        ControlRuns = other.ControlRuns;
        AnswerRuns = other.AnswerRuns;
        ChangeGlobalVariables = other.ChangeGlobalVariables;
        ChangeLoopTemplates = other.ChangeLoopTemplates;
        Scope = other.Scope;
    }

    public bool SameAs(ActorPermissions other)
        => ActOnWorkItems == other.ActOnWorkItems && CreateWorkItems == other.CreateWorkItems
            && ControlRuns == other.ControlRuns && AnswerRuns == other.AnswerRuns
            && ChangeGlobalVariables == other.ChangeGlobalVariables && ChangeLoopTemplates == other.ChangeLoopTemplates
            && Scope == other.Scope;
}
