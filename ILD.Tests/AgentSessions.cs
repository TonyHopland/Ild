using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Enums;

namespace ILD.Tests;

internal static class AgentSessions
{
    public static IAgentSessionResolver Resolver(TestDb db, IWorkItemManager workItems)
        => new AgentSessionResolver(db.Context, db.LoopRuns, workItems, TestActors.Instance);

    /// <summary>What a Full grant became: acting and creating allowed, the rest asked or off, on its own items.</summary>
    public static ActorPermissions FullGrant() => new()
    {
        ActOnWorkItems = ActorPermissionState.Allow, CreateWorkItems = ActorPermissionState.Allow,
        ChangeGlobalVariables = ActorPermissionState.Ask, ChangeLoopTemplates = ActorPermissionState.Ask,
    };

    public static IActorPolicy Actors(TestDb db, IWorkItemManager workItems)
        => new ActorPolicy(db.Context, Resolver(db, workItems), workItems);
}

/// <summary>The three rights a grant used to be created with, as the permissions the operator now sends.</summary>
internal static class GrantPresets
{
    public static object Of(string preset) => preset switch
    {
        "ReadOnly" => new { actOnWorkItems = "off", createWorkItems = "off", controlRuns = "off", answerRuns = "off", changeGlobalVariables = "off", changeLoopTemplates = "off", scope = "own" },
        "Control" => new { actOnWorkItems = "allow", createWorkItems = "allow", controlRuns = "allow", answerRuns = "allow", changeGlobalVariables = "ask", changeLoopTemplates = "ask", scope = "all" },
        _ => new { actOnWorkItems = "allow", createWorkItems = "allow", controlRuns = "off", answerRuns = "off", changeGlobalVariables = "ask", changeLoopTemplates = "ask", scope = "own" },
    };
}
