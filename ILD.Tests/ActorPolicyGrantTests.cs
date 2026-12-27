using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Enums;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace ILD.Tests;

/// <summary>
/// What an external-agent grant may do (ADR-0050, ADR-0051): each of the three switches in each state, and inside or outside its scope (ADR-0051). A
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
        OpenPr = RemoteWorkItemPermissionState.Allow, CreateWorkItems = RemoteWorkItemPermissionState.Allow, Merge = RemoteWorkItemPermissionState.Allow,
        PrComments = RemoteWorkItemPermissionState.Allow, IssueComments = RemoteWorkItemPermissionState.Allow,
    };

    private static void Set(ActorPermissions permissions, ActorAction action, ActorPermissionState state)
    {
        switch (action)
        {
            case ActorAction.CreateWorkItem: permissions.CreateWorkItems = state; break;
            case ActorAction.Edit: permissions.EditWorkItems = state; break;
            default: permissions.ManageRuns = state; break;
        }
    }

    public static TheoryData<ActorAction, ActorPermissionState, ActorDecisionKind> EveryPermissionInEveryState()
    {
        var data = new TheoryData<ActorAction, ActorPermissionState, ActorDecisionKind>();
        foreach (var action in new[]
        {
            ActorAction.CreateWorkItem, ActorAction.Edit, ActorAction.ControlRuns, ActorAction.AnswerRun,
            ActorAction.PrComment, ActorAction.IssueComment, ActorAction.Merge, ActorAction.OpenPr,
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

    [Fact]
    public async Task A_grant_never_opens_a_pull_request_the_item_asks_about_for_it_has_no_override()
    {
        var grant = await GrantAsync(p => { p.ManageRuns = ActorPermissionState.Allow; p.Scope = ActorScope.All; });
        var item = new WorkItemView { Id = "WI-1", Permissions = new RemoteWorkItemPermissions { OpenPr = RemoteWorkItemPermissionState.Ask } };

        Assert.Equal(ActorDecisionKind.Request, (await Policy().DecideAsync(grant, ActorAction.OpenPr, item)).Kind);
    }

    public static TheoryData<ActorAction, ActorScope, string, ActorDecisionKind> EveryActionInEveryScope()
    {
        var data = new TheoryData<ActorAction, ActorScope, string, ActorDecisionKind>();
        foreach (var action in new[] { ActorAction.Edit, ActorAction.ControlRuns, ActorAction.AnswerRun, ActorAction.Merge, ActorAction.OpenPr, ActorAction.PrComment, ActorAction.IssueComment })
        {
            data.Add(action, ActorScope.Own, "own", ActorDecisionKind.Act);
            data.Add(action, ActorScope.Own, "listed", ActorDecisionKind.Request);
            data.Add(action, ActorScope.Own, "other", ActorDecisionKind.Request);
            data.Add(action, ActorScope.Selected, "own", ActorDecisionKind.Act);
            data.Add(action, ActorScope.Selected, "listed", ActorDecisionKind.Act);
            data.Add(action, ActorScope.Selected, "other", ActorDecisionKind.Request);
            data.Add(action, ActorScope.All, "own", ActorDecisionKind.Act);
            data.Add(action, ActorScope.All, "listed", ActorDecisionKind.Act);
            data.Add(action, ActorScope.All, "other", ActorDecisionKind.Act);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(EveryActionInEveryScope))]
    public async Task On_allow_an_act_inside_the_scope_is_done_and_outside_it_becomes_a_request(ActorAction action, ActorScope scope, string kind, ActorDecisionKind expected)
    {
        var grant = await GrantAsync(p => { Set(p, action, ActorPermissionState.Allow); p.Scope = scope; }, "WI-1");
        var item = kind switch
        {
            "own" => new WorkItemView { Id = "WI-2", CreatedByExternalGrantId = grant.GrantId, Permissions = Allowing() },
            "listed" => new WorkItemView { Id = "WI-1", Permissions = Allowing() },
            _ => new WorkItemView { Id = "WI-3", Permissions = Allowing() },
        };

        Assert.Equal(expected, (await Policy().DecideAsync(grant, action, item)).Kind);
    }

    public static TheoryData<ActorAction, ActorPermissionState, ActorScope, string> EveryOffAndAskInEveryScope()
    {
        var data = new TheoryData<ActorAction, ActorPermissionState, ActorScope, string>();
        foreach (var action in new[] { ActorAction.Edit, ActorAction.ControlRuns, ActorAction.AnswerRun, ActorAction.Merge, ActorAction.PrComment, ActorAction.IssueComment })
            foreach (var state in new[] { ActorPermissionState.Off, ActorPermissionState.Ask })
                foreach (var scope in Enum.GetValues<ActorScope>())
                    foreach (var kind in new[] { "own", "listed", "other" })
                        data.Add(action, state, scope, kind);
        return data;
    }

    [Theory]
    [MemberData(nameof(EveryOffAndAskInEveryScope))]
    public async Task Off_refuses_and_Ask_asks_whatever_the_scope_and_whatever_item_it_is_about(ActorAction action, ActorPermissionState state, ActorScope scope, string kind)
    {
        var grant = await GrantAsync(p => { Set(p, action, state); p.Scope = scope; }, "WI-1");
        var item = kind switch
        {
            "own" => new WorkItemView { Id = "WI-2", CreatedByExternalGrantId = grant.GrantId, Permissions = Allowing() },
            "listed" => new WorkItemView { Id = "WI-1", Permissions = Allowing() },
            _ => new WorkItemView { Id = "WI-3", Permissions = Allowing() },
        };

        var expected = state == ActorPermissionState.Off ? ActorDecisionKind.Refuse : ActorDecisionKind.Request;
        Assert.Equal(expected, (await Policy().DecideAsync(grant, action, item)).Kind);
    }

    [Theory]
    [InlineData(ActorAction.Merge)]
    [InlineData(ActorAction.PrComment)]
    [InlineData(ActorAction.IssueComment)]
    public async Task Inside_the_scope_on_allow_the_items_own_switch_for_merge_and_the_two_comments_decides(ActorAction action)
    {
        var grant = await GrantAsync(p => { p.ManageRuns = ActorPermissionState.Allow; p.Scope = ActorScope.All; });
        var asking = new WorkItemView { Id = "WI-1", Permissions = new RemoteWorkItemPermissions() };

        Assert.Equal(ActorDecisionKind.Request, (await Policy().DecideAsync(grant, action, asking)).Kind);
        Assert.Equal(ActorDecisionKind.Act, (await Policy().DecideAsync(grant, action, new WorkItemView { Id = "WI-1", Permissions = Allowing() })).Kind);
    }

    [Theory]
    [InlineData(ActorAction.Edit)]
    [InlineData(ActorAction.ControlRuns)]
    [InlineData(ActorAction.AnswerRun)]
    public async Task The_items_own_switches_do_not_decide_edit_control_or_answer(ActorAction action)
    {
        var grant = await GrantAsync(p => { Set(p, action, ActorPermissionState.Allow); p.Scope = ActorScope.All; });
        var asking = new WorkItemView { Id = "WI-1", Permissions = new RemoteWorkItemPermissions() };

        Assert.Equal(ActorDecisionKind.Act, (await Policy().DecideAsync(grant, action, asking)).Kind);
    }

    [Fact]
    public async Task There_is_no_creator_exception_an_actor_on_ask_asks_for_an_item_it_created_too()
    {
        var grant = await GrantAsync(p => { p.EditWorkItems = ActorPermissionState.Ask; p.Scope = ActorScope.Own; });
        var created = new WorkItemView { Id = "WI-2", CreatedByExternalGrantId = grant.GrantId, Permissions = Allowing() };

        Assert.Equal(ActorDecisionKind.Request, (await Policy().DecideAsync(grant, ActorAction.Edit, created)).Kind);
    }

    [Fact]
    public async Task An_edit_of_an_item_the_actor_did_not_create_asks_whatever_the_items_switches_say()
    {
        var grant = await GrantAsync(p => { p.EditWorkItems = ActorPermissionState.Allow; p.Scope = ActorScope.Own; });

        Assert.Equal(ActorDecisionKind.Request, (await Policy().DecideAsync(grant, ActorAction.Edit, new WorkItemView { Id = "WI-3", Permissions = Allowing() })).Kind);
    }

    [Theory]
    [InlineData(ActorPermissionState.Off, ActorScope.Own, ActorDecisionKind.Refuse)]
    [InlineData(ActorPermissionState.Off, ActorScope.Selected, ActorDecisionKind.Refuse)]
    [InlineData(ActorPermissionState.Off, ActorScope.All, ActorDecisionKind.Refuse)]
    [InlineData(ActorPermissionState.Ask, ActorScope.Own, ActorDecisionKind.Request)]
    [InlineData(ActorPermissionState.Ask, ActorScope.Selected, ActorDecisionKind.Request)]
    [InlineData(ActorPermissionState.Ask, ActorScope.All, ActorDecisionKind.Request)]
    [InlineData(ActorPermissionState.Allow, ActorScope.Own, ActorDecisionKind.Act)]
    [InlineData(ActorPermissionState.Allow, ActorScope.Selected, ActorDecisionKind.Act)]
    [InlineData(ActorPermissionState.Allow, ActorScope.All, ActorDecisionKind.Act)]
    public async Task Creating_work_items_is_decided_by_its_switch_alone_whatever_the_scope(ActorPermissionState state, ActorScope scope, ActorDecisionKind expected)
    {
        var grant = await GrantAsync(p => { p.CreateWorkItems = state; p.Scope = scope; });

        Assert.Equal(expected, (await Policy().DecideAsync(grant, ActorAction.CreateWorkItem)).Kind);
    }

    [Theory]
    [InlineData(ActorScope.Own)]
    [InlineData(ActorScope.Selected)]
    [InlineData(ActorScope.All)]
    public async Task Manage_runs_off_refuses_the_acts_no_request_can_stand_in_for_but_not_taking_back_its_own_write_whatever_the_scope(ActorScope scope)
    {
        var grant = await GrantAsync(p => { p.ManageRuns = ActorPermissionState.Off; p.Scope = scope; });

        Assert.Equal(ActorDecisionKind.Refuse, (await Policy().DecideDirectAsync(grant, "WI-1")).Kind);
        Assert.Equal(ActorDecisionKind.Act, (await Policy().DecideDirectAsync(grant, "WI-1", takingBackOwnWrite: true)).Kind);
    }

    [Fact]
    public async Task A_caller_that_is_not_an_actor_is_left_to_the_run_rules()
    {
        Assert.Equal(ActorDecisionKind.NotAnActor, (await Policy().DecideDirectAsync(new AgentCaller(true, false, null, null, null), "WI-1")).Kind);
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
    public async Task A_selected_item_gives_no_right_to_the_item_with_its_number_on_another_server_and_does_again_after_switching_back()
    {
        var (one, another) = (Guid.NewGuid(), Guid.NewGuid());
        await _db.Settings.UpsertAsync(LoopRun.ServerIdSetting, one.ToString(), Ct);
        var grant = await GrantAsync(p => (p.EditWorkItems, p.Scope) = (ActorPermissionState.Allow, ActorScope.Selected), "166");
        var item = new WorkItemView { Id = "166", Permissions = Allowing() };

        await _db.Settings.UpsertAsync(LoopRun.ServerIdSetting, another.ToString(), Ct);
        Assert.Equal(ActorDecisionKind.Request, (await Policy().DecideAsync(grant, ActorAction.Edit, item)).Kind);

        await _db.Settings.UpsertAsync(LoopRun.ServerIdSetting, one.ToString(), Ct);
        Assert.Equal(ActorDecisionKind.Act, (await Policy().DecideAsync(grant, ActorAction.Edit, item)).Kind);
    }

    [Fact]
    public async Task A_deleted_grant_is_refused()
    {
        var grant = await GrantAsync(p => p.CreateWorkItems = ActorPermissionState.Allow);
        await _db.Context.ExternalAgentGrants.Where(g => g.Id == grant.GrantId).ExecuteDeleteAsync(Ct);

        Assert.Equal(ActorDecisionKind.Refuse, (await Policy().DecideAsync(grant, ActorAction.CreateWorkItem)).Kind);
    }

    [Fact]
    public void Each_tool_group_follows_the_permission_or_scope_that_decides_it()
    {
        Assert.Empty(ActorPermissions.AllOff().ToolGroups());
        Assert.Equal(["create"], new ActorPermissions { CreateWorkItems = ActorPermissionState.Allow }.ToolGroups());
        Assert.Equal(["edit"], new ActorPermissions { EditWorkItems = ActorPermissionState.Ask }.ToolGroups());
        Assert.Equal(["manage"], new ActorPermissions { ManageRuns = ActorPermissionState.Allow }.ToolGroups());
        Assert.Equal(["follow"], new ActorPermissions { Scope = ActorScope.Selected }.ToolGroups());
        Assert.Equal(["create", "edit", "manage"], ActorPermissions.ForNewChat().ToolGroups());
    }

    [Fact]
    public void The_tool_groups_an_actor_is_listed_are_the_ones_the_mcp_server_knows()
    {
        var every = new ActorPermissions
        {
            CreateWorkItems = ActorPermissionState.Allow, EditWorkItems = ActorPermissionState.Allow, ManageRuns = ActorPermissionState.Ask, Scope = ActorScope.All,
        };

        Assert.Equal(ILD.McpServer.ExternalAgentTools.AllGroups.Order(), every.ToolGroups().Order());
    }
}
