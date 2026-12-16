using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Enums;

namespace ILD.Tests;

internal static class AgentSessions
{
    public static IAgentSessionResolver Resolver(TestDb db, IWorkItemManager workItems)
        => new AgentSessionResolver(db.Context, db.LoopRuns, workItems, TestActors.Instance);

    /// <summary>What a Full grant became: creating and editing allowed, managing runs off, on its own items.</summary>
    public static ActorPermissions FullGrant() => new()
    {
        EditWorkItems = ActorPermissionState.Allow, CreateWorkItems = ActorPermissionState.Allow,
    };

    public static IActorPolicy Actors(TestDb db, IWorkItemManager workItems)
        => new ActorPolicy(db.Context, Resolver(db, workItems), workItems);
}

/// <summary>The three rights a grant used to be created with, as the permissions the operator now sends.</summary>
internal static class GrantPresets
{
    public static object Of(string preset) => preset switch
    {
        "ReadOnly" => new { createWorkItems = "off", editWorkItems = "off", manageRuns = "off", scope = "own" },
        "Control" => new { createWorkItems = "allow", editWorkItems = "allow", manageRuns = "allow", scope = "all" },
        _ => new { createWorkItems = "allow", editWorkItems = "allow", manageRuns = "off", scope = "own" },
    };
}
