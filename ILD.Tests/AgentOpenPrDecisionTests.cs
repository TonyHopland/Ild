using System.Text.Json;
using ILD.Api.Controllers;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using ILD.Tests.Integration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace ILD.Tests;

/// <summary>
/// What a chat or a grant does with a run parked on the ask to open its pull request (ADR-0048, amended): sending it back is an answer to
/// the run and follows Manage runs; approving it opens a pull request, so the item's Open PR permission applies too, and a chat may override it.
/// </summary>
public sealed class AgentOpenPrDecisionTests : IDisposable
{
    private const string Item = "WI-1";

    private readonly TestDb _db = new();
    private readonly Mock<IWorkItemManager> _manager = new();
    private readonly RequestStore _store;
    private readonly ServiceProvider _services;
    private Guid _run, _visit;
    private Request _asked = null!;

    public AgentOpenPrDecisionTests()
    {
        _store = new RequestStore(_db.Context);
        var events = new RequestEvents(_store, new Mock<IWorkItemNotifier>().Object);
        var requests = new RequestService(
            _store, events, _manager.Object, new Mock<IIssueTracker>().Object, new Mock<IGlobalVariableStore>().Object,
            new Mock<ILoopTemplateManager>().Object, _db.LoopRuns);
        var asker = new RequestAsker(requests, AgentSessions.Resolver(_db, _manager.Object), _db.LoopRuns);
        _services = new ServiceCollection()
            .AddSingleton<IRequestService>(requests)
            .AddSingleton<IRequestAsker>(asker)
            .AddSingleton<IHumanInputRequestService>(new HumanInputRequestService(asker, _db.LoopRuns, _manager.Object))
            .BuildServiceProvider();
        _manager.Setup(m => m.GetWorkItemAsync(Item)).ReturnsAsync(new WorkItemView
        {
            Id = Item, Title = "t", Permissions = new RemoteWorkItemPermissions { OpenPr = RemoteWorkItemPermissionState.Ask },
        });
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<WorkItemActor?>(), It.IsAny<bool>()))
            .ReturnsAsync(true);
    }

    public void Dispose()
    {
        _services.Dispose();
        _db.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task ParkAsync()
    {
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1, CreatedAt = DateTime.UtcNow };
        var pr = new LoopNode { Id = Guid.NewGuid(), LoopTemplateVersionId = version.Id, NodeType = NodeType.PR, Label = "Open PR" };
        var fix = new LoopNode { Id = Guid.NewGuid(), LoopTemplateVersionId = version.Id, NodeType = NodeType.Human, Label = "Fix" };
        var run = new LoopRun
        {
            Id = Guid.NewGuid(), WorkItemId = Item, LoopTemplateVersionId = version.Id, Status = LoopRunStatus.WaitingHuman, CurrentNodeId = pr.Id,
            HumanFeedbackReason = HumanFeedbackReasons.OpenPrAwaitingApproval, RecoveryPolicy = RecoveryPolicy.AutoResume,
        };
        var visit = new LoopRunNode { Id = Guid.NewGuid(), LoopRunId = run.Id, LoopNodeId = pr.Id, Status = LoopRunNodeStatus.WaitingHuman, StartedAt = DateTime.UtcNow };
        _db.Context.AddRange(template, version, pr, fix, run, visit,
            new LoopNodeEdge { Id = Guid.NewGuid(), SourceNodeId = pr.Id, TargetNodeId = fix.Id, EdgeType = EdgeType.Custom, Name = LoopOutputs.OnRejected });
        await _db.Context.SaveChangesAsync(Ct);
        (_run, _visit) = (run.Id, visit.Id);
        _asked = (await new RequestService(_store, new RequestEvents(_store, new Mock<IWorkItemNotifier>().Object), _manager.Object,
            new Mock<IIssueTracker>().Object, new Mock<IGlobalVariableStore>().Object, new Mock<ILoopTemplateManager>().Object, _db.LoopRuns)
            .CreateAsync(new NewRequest(RequestKinds.OpenPr, Item, $"{RequestKinds.OpenPr}:{Item}",
                new RequestPayloads.OpenPr(run.Id, "b", "main", "t", "d").ToJson(), null, RequesterKinds.Run, run.Id, null, RunNodeId: visit.Id), Ct)).Request!;
    }

    private AgentController ControllerFor(AgentTokenSource source, Guid id)
        => new(_manager.Object, new Mock<ILoopTemplateManager>().Object, _db.LoopRuns, _db.Context, new Mock<IWorkItemPreview>().Object,
            new Mock<IChatLoopScratchpad>().Object, new Mock<IChatNotifier>().Object, AgentSessions.Resolver(_db, _manager.Object), AgentSessions.Actors(_db, _manager.Object))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = AgentTokenTestExtensions.AgentPrincipal(source, id), RequestServices = _services },
            },
        };

    private async Task<AgentController> ChatAsync(ActorPermissionState manageRuns, bool overrides = false, ActorScope scope = ActorScope.All)
    {
        var chat = new ChatSession
        {
            Id = Guid.NewGuid(), UserId = "alice", Name = "Follow 806", AiProviderId = Guid.NewGuid(), ProviderType = "claude-code", ToolAllowlistCsv = "ild",
            ScratchPath = "/tmp/ild-test-chat", CreatedAt = DateTime.UtcNow, OverrideWorkItemPermissions = overrides,
            Permissions = new ActorPermissions { ManageRuns = manageRuns, Scope = scope },
        };
        _db.Context.ChatSessions.Add(chat);
        await _db.Context.SaveChangesAsync(Ct);
        return ControllerFor(AgentTokenSource.Chat, chat.Id);
    }

    private async Task<AgentController> GrantAsync(ActorPermissionState manageRuns)
    {
        var grant = new ExternalAgentGrant
        {
            Id = Guid.NewGuid(), Name = "ext", TokenHash = Guid.NewGuid().ToString(), CreatedBy = "ada", CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(1), Permissions = new ActorPermissions { ManageRuns = manageRuns, Scope = ActorScope.All },
        };
        _db.Context.ExternalAgentGrants.Add(grant);
        await _db.Context.SaveChangesAsync(Ct);
        return ControllerFor(AgentTokenSource.Grant, grant.Id);
    }

    private Task<IActionResult> SendBackAsync(AgentController c) => c.HumanFeedbackReject(Item, new() { RunId = _run, Input = "fix the test" });
    private Task<IActionResult> ApproveAsync(AgentController c) => c.HumanFeedbackInput(Item, new() { RunId = _run, Input = "go" });

    private async Task<Request> StoredAsync(Guid id) => await _db.Context.Requests.AsNoTracking().SingleAsync(r => r.Id == id, Ct);

    private static int StatusOf(IActionResult result) => result is IStatusCodeActionResult { StatusCode: { } code } ? code : 200;

    private void VerifyDelivered(string output, Times times)
        => _manager.Verify(m => m.SubmitHumanFeedbackAnswerAsync(Item, _run, _visit, output, It.IsAny<string>(), It.IsAny<WorkItemActor?>(), true), times);

    [Fact]
    public async Task Sending_back_with_manage_runs_allow_rejects_the_request_as_the_chat_and_continues_along_on_failure()
    {
        await ParkAsync();

        var result = await SendBackAsync(await ChatAsync(ActorPermissionState.Allow));

        Assert.Equal(200, StatusOf(result));
        var stored = await StoredAsync(_asked.Id);
        Assert.Equal((RequestStates.Rejected, DeciderKinds.Chat, "Follow 806 (chat)", "fix the test"), (stored.State, stored.DecidedByKind, stored.DecidedBy, stored.Reason));
        _manager.Verify(m => m.SubmitHumanFeedbackAnswerAsync(Item, _run, _visit, "OnFailure", "fix the test", It.Is<WorkItemActor?>(a => a!.Kind == RemoteWorkItemActorKind.Chat), true), Times.Once);
    }

    [Fact]
    public async Task Sending_back_the_ask_with_on_rejected_unwired_is_refused_and_the_request_stays_pending()
    {
        await ParkAsync();
        _db.Context.LoopNodeEdges.RemoveRange(_db.Context.LoopNodeEdges.Where(e => e.Name == LoopOutputs.OnRejected));
        await _db.Context.SaveChangesAsync(Ct);

        var result = await SendBackAsync(await ChatAsync(ActorPermissionState.Allow));

        Assert.Equal(409, StatusOf(result));
        Assert.Contains("has no 'OnFailure' connection", Assert.IsType<ConflictObjectResult>(result).Value!.ToString());
        Assert.Equal(RequestStates.Pending, (await StoredAsync(_asked.Id)).State);
    }

    [Fact]
    public async Task Sending_back_by_the_edge_route_with_on_failure_is_the_same()
    {
        await ParkAsync();

        var result = await (await ChatAsync(ActorPermissionState.Allow)).HumanFeedbackEdge(Item, new() { RunId = _run, Name = "OnFailure", Input = "fix" });

        Assert.Equal(200, StatusOf(result));
        Assert.Equal(RequestStates.Rejected, (await StoredAsync(_asked.Id)).State);
    }

    [Theory]
    [InlineData(ActorPermissionState.Ask, ActorScope.All)]
    [InlineData(ActorPermissionState.Allow, ActorScope.Own)]
    public async Task Sending_back_on_ask_or_outside_the_scope_makes_a_request_and_leaves_the_ask_pending(ActorPermissionState manageRuns, ActorScope scope)
    {
        await ParkAsync();

        var result = await SendBackAsync(await ChatAsync(manageRuns, scope: scope));

        Assert.Equal(202, StatusOf(result));
        Assert.Equal(RequestStates.Pending, (await StoredAsync(_asked.Id)).State);
        var created = Assert.Single(await _store.ListAsync(new RequestQuery(Item, Kind: RequestKinds.AnswerRun, State: RequestStates.Pending), Ct));
        var payload = RequestPayloads.AnswerRun.Read(created.Payload);
        Assert.Equal(("OnFailure", "fix the test", _visit), (payload.Output, payload.Text, payload.RunNodeId));
        VerifyDelivered("OnFailure", Times.Never());
    }

    [Fact]
    public async Task Both_are_refused_when_manage_runs_is_off()
    {
        await ParkAsync();
        var chat = await ChatAsync(ActorPermissionState.Off);

        Assert.Equal(403, StatusOf(await SendBackAsync(chat)));
        Assert.Equal(403, StatusOf(await ApproveAsync(chat)));
        Assert.Equal(RequestStates.Pending, (await StoredAsync(_asked.Id)).State);
        Assert.Empty(await _store.ListAsync(new RequestQuery(Item, Kind: RequestKinds.AnswerRun), Ct));
    }

    [Fact]
    public async Task Approving_with_manage_runs_allow_and_the_item_asking_is_the_pending_request_not_done()
    {
        await ParkAsync();

        var result = await ApproveAsync(await ChatAsync(ActorPermissionState.Allow));

        Assert.Equal(202, StatusOf(result));
        var body = JsonSerializer.SerializeToElement(((ObjectResult)result).Value);
        Assert.Equal(_asked.Id, body.GetProperty("requestId").GetGuid());
        Assert.StartsWith("nothing was done: the run's own request", body.GetProperty("note").GetString());
        Assert.Equal(RequestStates.Pending, (await StoredAsync(_asked.Id)).State);
        VerifyDelivered("OnSuccess", Times.Never());
    }

    [Fact]
    public async Task Approving_with_the_override_on_opens_the_pull_request_recorded_as_approved_by_the_chat()
    {
        await ParkAsync();

        var result = await ApproveAsync(await ChatAsync(ActorPermissionState.Allow, overrides: true));

        Assert.Equal(200, StatusOf(result));
        var stored = await StoredAsync(_asked.Id);
        Assert.Equal((RequestStates.Approved, DeciderKinds.Chat, "Follow 806 (chat)"), (stored.State, stored.DecidedByKind, stored.DecidedBy));
        VerifyDelivered("OnSuccess", Times.Once());
    }

    [Fact]
    public async Task Approving_by_a_grant_is_always_a_request()
    {
        await ParkAsync();

        Assert.Equal(202, StatusOf(await ApproveAsync(await GrantAsync(ActorPermissionState.Allow))));
        Assert.Equal(RequestStates.Pending, (await StoredAsync(_asked.Id)).State);
    }

    [Fact]
    public async Task A_send_back_after_the_run_left_the_ask_is_kept_and_nothing_is_delivered()
    {
        await ParkAsync();
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, _run, _visit, "OnFailure", It.IsAny<string>(), It.IsAny<WorkItemActor?>(), true))
            .ThrowsAsync(new HumanFeedbackRefusedException("The question this answer is for is no longer open."));

        var result = await SendBackAsync(await ChatAsync(ActorPermissionState.Allow));

        // The run left the ask, so the no is kept and nothing else is sent.
        Assert.Equal(200, StatusOf(result));
    }

    [Fact]
    public async Task An_approval_by_a_chat_with_the_override_after_the_run_left_the_ask_is_a_conflict_and_the_request_goes_stale()
    {
        await ParkAsync();
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, _run, _visit, "OnSuccess", It.IsAny<string>(), It.IsAny<WorkItemActor?>(), true))
            .ThrowsAsync(new HumanFeedbackRefusedException("The question this answer is for is no longer open."));

        var result = await ApproveAsync(await ChatAsync(ActorPermissionState.Allow, overrides: true));

        Assert.Equal(409, StatusOf(result));
        Assert.Equal(RequestStates.Stale, (await StoredAsync(_asked.Id)).State);
    }

    [Fact]
    public async Task A_decision_while_the_work_item_server_is_unreachable_is_unavailable_and_keeps_the_ask_pending()
    {
        await ParkAsync();
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, _run, _visit, "OnFailure", It.IsAny<string>(), It.IsAny<WorkItemActor?>(), true))
            .ThrowsAsync(new HttpRequestException("down"));

        var result = await SendBackAsync(await ChatAsync(ActorPermissionState.Allow));

        Assert.Equal(503, StatusOf(result));
        Assert.Equal(RequestStates.Pending, (await StoredAsync(_asked.Id)).State);
    }

    private void ParkedItem(Guid runId, string actions)
    {
        _manager.Setup(m => m.GetDependenciesAsync(Item)).ReturnsAsync([]);
        _manager.Setup(m => m.GetDependentsAsync(Item)).ReturnsAsync([]);
        SetItem(runId, actions);
    }

    private void SetItem(Guid runId, string actions)
        => _manager.Setup(m => m.GetWorkItemAsync(Item)).ReturnsAsync(new WorkItemView
        {
            Id = Item, Title = "t", Status = RemoteWorkItemStatus.HumanFeedback, CurrentLoopRunId = runId, HumanFeedbackActions = actions,
        });

    private async Task<JsonElement?> AwaitingAnswerAsync(AgentController agent)
    {
        var ok = Assert.IsType<OkObjectResult>(await agent.GetWorkItem(Item, new Mock<IRunConversationService>().Object));
        var json = JsonSerializer.SerializeToElement(ok.Value, JsonSerializerOptions.Web).GetProperty("awaitingAnswer");
        return json.ValueKind == JsonValueKind.Null ? null : json;
    }

    [Fact]
    public async Task At_the_ask_to_open_the_pull_request_an_approval_opens_it_and_a_no_leaves_through_on_rejected()
    {
        await ParkAsync();
        ParkedItem(_run, "OnSuccess,OnFailure");

        var awaiting = (await AwaitingAnswerAsync(await ChatAsync(ActorPermissionState.Allow)))!.Value;

        Assert.Equal("Open PR", awaiting.GetProperty("nodeLabel").GetString());
        Assert.Equal(["OnSuccess:opens the pull request", "OnFailure:Fix"],
            awaiting.GetProperty("outputs").EnumerateArray().Select(o => $"{o.GetProperty("name").GetString()}:{o.GetProperty("leadsTo").GetString()}"));
    }

    [Fact]
    public async Task A_human_node_lists_only_its_wired_outputs_in_awaiting_answer_and_the_field_is_null_when_not_parked()
    {
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1, CreatedAt = DateTime.UtcNow };
        var human = new LoopNode { Id = Guid.NewGuid(), LoopTemplateVersionId = version.Id, NodeType = NodeType.Human, Label = "Approve PR" };
        var develop = new LoopNode { Id = Guid.NewGuid(), LoopTemplateVersionId = version.Id, NodeType = NodeType.Cleanup, Label = "Develop" };
        var run = new LoopRun
        {
            Id = Guid.NewGuid(), WorkItemId = Item, LoopTemplateVersionId = version.Id, Status = LoopRunStatus.WaitingHuman, CurrentNodeId = human.Id,
            HumanFeedbackReason = HumanFeedbackReasons.HumanInputNeeded, RecoveryPolicy = RecoveryPolicy.AutoResume,
        };
        _db.Context.AddRange(template, version, human, develop, run,
            new LoopNodeEdge { Id = Guid.NewGuid(), SourceNodeId = human.Id, TargetNodeId = develop.Id, EdgeType = EdgeType.Custom, Name = "send_back" },
            new LoopNodeEdge { Id = Guid.NewGuid(), SourceNodeId = human.Id, TargetNodeId = develop.Id, EdgeType = EdgeType.OnSuccess });
        await _db.Context.SaveChangesAsync(Ct);
        var agent = await ChatAsync(ActorPermissionState.Allow);

        ParkedItem(run.Id, "send_back,OnSuccess");
        var awaiting = (await AwaitingAnswerAsync(agent))!.Value;
        _manager.Setup(m => m.GetWorkItemAsync(Item)).ReturnsAsync(new WorkItemView { Id = Item, Title = "t", Status = RemoteWorkItemStatus.Running });
        var notParked = await AwaitingAnswerAsync(agent);

        Assert.Equal(("Approve PR", run.Id), (awaiting.GetProperty("nodeLabel").GetString(), awaiting.GetProperty("runId").GetGuid()));
        Assert.Equal(["OnSuccess:Develop", "send_back:Develop"],
            awaiting.GetProperty("outputs").EnumerateArray().Select(o => $"{o.GetProperty("name").GetString()}:{o.GetProperty("leadsTo").GetString()}").Order(StringComparer.Ordinal));
        Assert.Null(notParked);
    }
}
