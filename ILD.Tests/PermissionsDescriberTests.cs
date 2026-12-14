using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Enums;
using Moq;

namespace ILD.Tests;

/// <summary>get_permissions (ADR-0050): a run, a chat and a grant each read what they may do, and what each action means for them on a work item now.</summary>
public sealed class PermissionsDescriberTests : IDisposable
{
    private const string Item = "WI-1";

    private readonly TestDb _db = new();
    private readonly Mock<IWorkItemManager> _manager = new();

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private PermissionsDescriber Describer()
        => new(AgentSessions.Actors(_db, _manager.Object), AgentSessions.Resolver(_db, _manager.Object), _db.LoopRuns, _manager.Object);

    private static WorkItemView ItemOf(Guid? run = null, RemoteWorkItemPermissionState issueComments = RemoteWorkItemPermissionState.Ask, RemoteWorkItemPermissionState edit = RemoteWorkItemPermissionState.Ask)
        => new()
        {
            Id = Item, Title = "Fix it", CurrentLoopRunId = run,
            Permissions = new RemoteWorkItemPermissions
            {
                OpenPr = RemoteWorkItemPermissionState.Allow, Merge = RemoteWorkItemPermissionState.Ask,
                PrComments = RemoteWorkItemPermissionState.Allow, IssueComments = issueComments, Edit = edit,
            },
        };

    private async Task<AgentCaller> GrantAsync(ActorPermissions permissions)
    {
        var grant = new ExternalAgentGrant
        {
            Id = Guid.NewGuid(), Name = "ext", TokenHash = Guid.NewGuid().ToString(), CreatedBy = "ada", CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(1), Permissions = permissions,
        };
        _db.Context.ExternalAgentGrants.Add(grant);
        await _db.Context.SaveChangesAsync(Ct);
        return new AgentCaller(true, true, "grant", grant.Id, null);
    }

    private async Task<AgentCaller> ChatAsync(ActorPermissions permissions)
    {
        var session = new ChatSession
        {
            Id = Guid.NewGuid(), UserId = "ada", AiProviderId = Guid.NewGuid(), ProviderType = "claude-code", ToolAllowlistCsv = "ild",
            ScratchPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), CreatedAt = DateTime.UtcNow, Permissions = permissions,
        };
        _db.Context.ChatSessions.Add(session);
        await _db.Context.SaveChangesAsync(Ct);
        return new AgentCaller(true, false, "chat", session.Id, null);
    }

    private async Task<(AgentCaller Caller, Guid RunId)> RunAsync()
    {
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1, CreatedAt = DateTime.UtcNow };
        var run = new LoopRun
        {
            Id = Guid.NewGuid(), WorkItemId = Item, LoopTemplateVersionId = version.Id, Status = LoopRunStatus.Running, RecoveryPolicy = RecoveryPolicy.AutoResume,
        };
        _db.Context.AddRange(template, version, run);
        await _db.Context.SaveChangesAsync(Ct);
        return (new AgentCaller(true, false, "run", run.Id, null), run.Id);
    }

    [Fact]
    public async Task A_grant_reads_its_six_permissions_and_scope_and_no_work_item_when_none_is_asked_about()
    {
        var caller = await GrantAsync(new ActorPermissions
        {
            ActOnWorkItems = ActorPermissionState.Allow, CreateWorkItems = ActorPermissionState.Off, ControlRuns = ActorPermissionState.Ask,
            AnswerRuns = ActorPermissionState.Off, ChangeGlobalVariables = ActorPermissionState.Ask, ChangeLoopTemplates = ActorPermissionState.Allow, Scope = ActorScope.Selected,
        });

        var report = (await Describer().DescribeAsync(caller, null, Ct))!;

        Assert.Equal("grant", report.Caller);
        Assert.Equal(new ActorPermissionStatesReport("allow", "off", "ask", "off", "ask", "allow", "selected"), report.Actor);
        Assert.Null(report.WorkItem);
    }

    [Fact]
    public async Task A_chat_reads_what_each_action_means_on_a_work_item_it_did_not_create()
    {
        var caller = await ChatAsync(new ActorPermissions { ActOnWorkItems = ActorPermissionState.Allow, ControlRuns = ActorPermissionState.Ask, Scope = ActorScope.Own });

        var report = (await Describer().DescribeAsync(caller, ItemOf(), Ct))!;

        Assert.Equal("chat", report.Caller);
        var item = report.WorkItem!;
        Assert.False(item.InScope);
        Assert.Equal("ask", item.Actions["edit"].Outcome);
        Assert.Contains("outside your scope", item.Actions["edit"].Meaning);
        Assert.Equal("ask", item.Actions["controlRuns"].Outcome);
        Assert.Equal("refused", item.Actions["answerRun"].Outcome);
    }

    [Fact]
    public async Task A_grant_that_may_act_on_everything_acts_where_the_item_allows_it_and_asks_where_it_does_not()
    {
        var caller = await GrantAsync(new ActorPermissions { ActOnWorkItems = ActorPermissionState.Allow, Scope = ActorScope.All });
        var item = ItemOf(issueComments: RemoteWorkItemPermissionState.Allow);

        var report = (await Describer().DescribeAsync(caller, item, Ct))!;

        Assert.True(report.WorkItem!.InScope);
        Assert.Equal("act", report.WorkItem.Actions["issueComment"].Outcome);
        Assert.Equal("ask", report.WorkItem.Actions["edit"].Outcome);
        Assert.Contains("work item's own permission", report.WorkItem.Actions["edit"].Meaning);
        Assert.Equal(("allow", "ask"), (report.WorkItem.Permissions!.IssueComments, report.WorkItem.Permissions.Edit));
    }

    [Fact]
    public async Task Describing_a_work_item_the_caller_holds_does_not_fetch_it_again()
    {
        var caller = await GrantAsync(new ActorPermissions { ActOnWorkItems = ActorPermissionState.Allow, Scope = ActorScope.Selected });

        await Describer().DescribeAsync(caller, ItemOf(), Ct);

        _manager.Verify(m => m.GetWorkItemAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task A_grant_whose_acting_is_off_is_refused_every_action_on_a_work_item()
    {
        var caller = await GrantAsync(ActorPermissions.AllOff());

        var report = (await Describer().DescribeAsync(caller, ItemOf(), Ct))!;

        Assert.All(new[] { "edit", "prComment", "issueComment", "merge", "controlRuns", "answerRun" }, a => Assert.Equal("refused", report.WorkItem!.Actions[a].Outcome));
    }

    [Fact]
    public async Task A_run_has_no_permissions_of_its_own_and_reads_those_of_its_work_item()
    {
        var (caller, runId) = await RunAsync();
        _manager.Setup(m => m.GetWorkItemAsync(Item)).ReturnsAsync(ItemOf(runId, issueComments: RemoteWorkItemPermissionState.Allow));

        var report = (await Describer().DescribeAsync(caller, null, Ct))!;

        Assert.Equal("run", report.Caller);
        Assert.Null(report.Actor);
        Assert.Equal("act", report.WorkItem!.Actions["issueComment"].Outcome);
        Assert.Equal("ask", report.WorkItem.Actions["edit"].Outcome);
        Assert.Equal("ask", report.WorkItem.Actions["answerRun"].Outcome);
    }

    [Fact]
    public async Task A_run_is_refused_the_issue_comment_of_a_work_item_that_is_not_its_own()
    {
        var (caller, _) = await RunAsync();

        var report = (await Describer().DescribeAsync(caller, new WorkItemView { Id = "WI-2", Title = "Other" }, Ct))!;

        Assert.Equal("refused", report.WorkItem!.Actions["issueComment"].Outcome);
        Assert.Equal("ask", report.WorkItem.Actions["edit"].Outcome);
    }

    [Fact]
    public async Task A_caller_that_is_not_a_run_a_chat_or_a_grant_has_nothing_to_read()
    {
        Assert.Null(await Describer().DescribeAsync(new AgentCaller(true, false, "run", Guid.NewGuid(), null), null, Ct));
        Assert.Null(await Describer().DescribeAsync(new AgentCaller(false, false, null, null, "ada"), null, Ct));
    }

    [Fact]
    public async Task A_change_of_permission_shows_on_the_next_read()
    {
        var caller = await ChatAsync(new ActorPermissions { CreateWorkItems = ActorPermissionState.Off });
        Assert.Equal("off", (await Describer().DescribeAsync(caller, null, Ct))!.Actor!.CreateWorkItems);

        var session = _db.Context.ChatSessions.Single(s => s.Id == caller.SessionId);
        session.Permissions.CreateWorkItems = ActorPermissionState.Allow;
        await _db.Context.SaveChangesAsync(Ct);

        Assert.Equal("allow", (await Describer().DescribeAsync(caller, null, Ct))!.Actor!.CreateWorkItems);
    }
}
