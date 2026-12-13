using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Enums;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace ILD.Tests;

/// <summary>
/// What an external-agent grant may do (ADR-0050): each of the six permissions in each state, and inside or outside its scope. A
/// chat is held to the same policy; its own cases are in <see cref="ChatControlTests"/>.
/// </summary>
public sealed class ActorPolicyGrantTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<AgentCaller> GrantAsync(Action<ActorPermissions> set, params string[] selected)
    {
        var permissions = ActorPermissions.AllOff();
        set(permissions);
        var grant = new ExternalAgentGrant
        {
            Id = Guid.NewGuid(), Name = "ext", TokenHash = Guid.NewGuid().ToString(), CreatedBy = "ada", CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(1), Permissions = permissions,
        };
        _db.Context.ExternalAgentGrants.Add(grant);
        foreach (var id in selected)
            _db.Context.ActorSelectedWorkItems.Add(new ActorSelectedWorkItem { Id = Guid.NewGuid(), ExternalAgentGrantId = grant.Id, WorkItemId = id, AddedAt = DateTime.UtcNow });
        await _db.Context.SaveChangesAsync(Ct);
        return new AgentCaller(true, true, "grant", grant.Id, null);
    }

    private ActorPolicy Policy()
    {
        var workItems = Mock.Of<IWorkItemManager>();
        return new ActorPolicy(_db.Context, new AgentSessionResolver(_db.Context, _db.LoopRuns, workItems, TestActors.Instance), workItems);
    }

    private static RemoteWorkItemPermissions Allowing() => new()
    {
        Edit = RemoteWorkItemPermissionState.Allow, Merge = RemoteWorkItemPermissionState.Allow,
        PrComments = RemoteWorkItemPermissionState.Allow, IssueComments = RemoteWorkItemPermissionState.Allow,
    };

    private static void Set(ActorPermissions permissions, ActorAction action, ActorPermissionState state)
    {
        switch (action)
        {
            case ActorAction.CreateWorkItem: permissions.CreateWorkItems = state; break;
            case ActorAction.ControlRuns: permissions.ControlRuns = state; break;
            case ActorAction.AnswerRun: permissions.AnswerRuns = state; break;
            case ActorAction.ChangeGlobalVariable: permissions.ChangeGlobalVariables = state; break;
            case ActorAction.ChangeLoopTemplate: permissions.ChangeLoopTemplates = state; break;
            default: permissions.ActOnWorkItems = state; break;
        }
    }

    public static TheoryData<ActorAction, ActorPermissionState, ActorDecisionKind> EveryPermissionInEveryState()
    {
        var data = new TheoryData<ActorAction, ActorPermissionState, ActorDecisionKind>();
        foreach (var action in new[]
        {
            ActorAction.CreateWorkItem, ActorAction.ControlRuns, ActorAction.AnswerRun, ActorAction.ChangeGlobalVariable,
            ActorAction.ChangeLoopTemplate, ActorAction.Edit, ActorAction.PrComment, ActorAction.IssueComment, ActorAction.Merge,
        })
        {
            data.Add(action, ActorPermissionState.Off, ActorDecisionKind.Refuse);
            data.Add(action, ActorPermissionState.Ask, ActorDecisionKind.Request);
            data.Add(action, ActorPermissionState.Allow, ActorDecisionKind.Act);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(EveryPermissionInEveryState))]
    public async Task A_grant_refuses_asks_or_acts_by_the_state_of_each_permission_on_an_item_in_its_scope(ActorAction action, ActorPermissionState state, ActorDecisionKind expected)
    {
        var grant = await GrantAsync(p => { Set(p, action, state); p.Scope = ActorScope.All; });

        var decision = await Policy().DecideAsync(grant, action, new WorkItemView { Id = "WI-1", Permissions = Allowing() });

        Assert.Equal(expected, decision.Kind);
    }

    [Theory]
    [InlineData(ActorScope.Own, "own", ActorDecisionKind.Act)]
    [InlineData(ActorScope.Own, "listed", ActorDecisionKind.Request)]
    [InlineData(ActorScope.Own, "other", ActorDecisionKind.Request)]
    [InlineData(ActorScope.Selected, "own", ActorDecisionKind.Act)]
    [InlineData(ActorScope.Selected, "listed", ActorDecisionKind.Act)]
    [InlineData(ActorScope.Selected, "other", ActorDecisionKind.Request)]
    [InlineData(ActorScope.All, "own", ActorDecisionKind.Act)]
    [InlineData(ActorScope.All, "listed", ActorDecisionKind.Act)]
    [InlineData(ActorScope.All, "other", ActorDecisionKind.Act)]
    public async Task Inside_the_scope_the_items_permission_applies_and_outside_it_the_act_becomes_a_request(ActorScope scope, string kind, ActorDecisionKind expected)
    {
        var grant = await GrantAsync(p => { p.ActOnWorkItems = ActorPermissionState.Allow; p.Scope = scope; }, "WI-1");
        var item = kind switch
        {
            "own" => new WorkItemView { Id = "WI-2", CreatedByExternalGrantId = grant.GrantId, Permissions = Allowing() },
            "listed" => new WorkItemView { Id = "WI-1", Permissions = Allowing() },
            _ => new WorkItemView { Id = "WI-3", Permissions = Allowing() },
        };

        Assert.Equal(expected, (await Policy().DecideAsync(grant, ActorAction.PrComment, item)).Kind);
    }

    [Fact]
    public async Task Inside_the_scope_an_item_that_asks_makes_the_grant_ask()
    {
        var grant = await GrantAsync(p => { p.ActOnWorkItems = ActorPermissionState.Allow; p.Scope = ActorScope.All; });
        var item = new WorkItemView { Id = "WI-1", Permissions = new RemoteWorkItemPermissions { Merge = RemoteWorkItemPermissionState.Ask } };

        Assert.Equal(ActorDecisionKind.Request, (await Policy().DecideAsync(grant, ActorAction.Merge, item)).Kind);
    }

    [Fact]
    public async Task A_grant_with_every_permission_off_neither_acts_nor_asks()
    {
        var grant = await GrantAsync(_ => { });
        var item = new WorkItemView { Id = "WI-1", CreatedByExternalGrantId = grant.GrantId };

        foreach (var action in Enum.GetValues<ActorAction>())
            Assert.Equal(ActorDecisionKind.Refuse, (await Policy().DecideAsync(grant, action, item)).Kind);
    }

    [Fact]
    public async Task A_change_to_the_grant_applies_at_the_next_call()
    {
        var grant = await GrantAsync(p => p.CreateWorkItems = ActorPermissionState.Allow);
        var policy = Policy();

        Assert.Equal(ActorDecisionKind.Act, (await policy.DecideAsync(grant, ActorAction.CreateWorkItem)).Kind);
        await _db.Context.ExternalAgentGrants.Where(g => g.Id == grant.GrantId)
            .ExecuteUpdateAsync(s => s.SetProperty(g => g.Permissions.CreateWorkItems, ActorPermissionState.Ask), Ct);
        Assert.Equal(ActorDecisionKind.Request, (await policy.DecideAsync(grant, ActorAction.CreateWorkItem)).Kind);
        await _db.Context.ExternalAgentGrants.Where(g => g.Id == grant.GrantId)
            .ExecuteUpdateAsync(s => s.SetProperty(g => g.Permissions.CreateWorkItems, ActorPermissionState.Off), Ct);
        Assert.Equal(ActorDecisionKind.Refuse, (await policy.DecideAsync(grant, ActorAction.CreateWorkItem)).Kind);
    }

    [Fact]
    public async Task A_deleted_grant_is_refused()
    {
        var grant = await GrantAsync(p => p.CreateWorkItems = ActorPermissionState.Allow);
        await _db.Context.ExternalAgentGrants.Where(g => g.Id == grant.GrantId).ExecuteDeleteAsync(Ct);

        Assert.Equal(ActorDecisionKind.Refuse, (await Policy().DecideAsync(grant, ActorAction.CreateWorkItem)).Kind);
    }

    [Fact]
    public void Each_control_tool_group_follows_the_permission_or_scope_that_decides_it()
    {
        Assert.Empty(ActorPermissions.AllOff().ToolGroups());
        Assert.Equal(["act"], new ActorPermissions { ActOnWorkItems = ActorPermissionState.Ask }.ToolGroups());
        Assert.Equal(["create"], new ActorPermissions { CreateWorkItems = ActorPermissionState.Allow }.ToolGroups());
        Assert.Equal(["control"], new ActorPermissions { ControlRuns = ActorPermissionState.Allow }.ToolGroups());
        Assert.Equal(["answer"], new ActorPermissions { AnswerRuns = ActorPermissionState.Ask }.ToolGroups());
        Assert.Equal(["variables"], new ActorPermissions { ChangeGlobalVariables = ActorPermissionState.Ask }.ToolGroups());
        Assert.Equal(["templates"], new ActorPermissions { ChangeLoopTemplates = ActorPermissionState.Allow }.ToolGroups());
        Assert.Equal(["follow"], new ActorPermissions { Scope = ActorScope.Selected }.ToolGroups());
        Assert.Equal(["act", "create", "control", "answer", "variables", "templates"], ActorPermissions.ForNewChat().ToolGroups());
    }

    [Fact]
    public void The_tool_groups_an_actor_is_listed_are_the_ones_the_mcp_server_knows()
    {
        var every = new ActorPermissions
        {
            ActOnWorkItems = ActorPermissionState.Allow, CreateWorkItems = ActorPermissionState.Allow, ControlRuns = ActorPermissionState.Allow,
            AnswerRuns = ActorPermissionState.Allow, ChangeGlobalVariables = ActorPermissionState.Allow, ChangeLoopTemplates = ActorPermissionState.Ask, Scope = ActorScope.All,
        };

        Assert.Equal(ILD.McpServer.ExternalAgentTools.AllGroups.Order(), every.ToolGroups().Order());
    }
}
