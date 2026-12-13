using System.Text.Json;
using ILD.Api.Controllers;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Core.Services.RunHosts.Local;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using ILD.Tests.Fakes;
using ILD.Tests.Integration;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace ILD.Tests;

/// <summary>
/// <c>PUT agent/workitems/{id}</c> and the Edit permission (ADR-0047): an AI edits what it created, a run edits its own item as
/// the item's Edit permission says, and it asks for every other edit.
/// </summary>
public sealed class AgentEditPermissionTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly WorkItemManager _manager;
    private readonly RequestStore _store;
    private readonly IAgentSessionResolver _sessions;
    private readonly WorkItemEditRequestService _editRequests;
    private readonly Repository _repository;
    private readonly Guid _runId = Guid.NewGuid();

    public AgentEditPermissionTests()
    {
        var provider = new RemoteProvider { Id = Guid.NewGuid(), Name = "r", Type = "Forgejo", Url = "https://example" };
        _repository = new Repository { Id = Guid.NewGuid(), Name = "repo", RemoteProviderId = provider.Id, CloneUrl = "https://example/repo.git" };
        _db.Context.RemoteProviders.Add(provider);
        _db.Context.Repositories.Add(_repository);
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1, CreatedAt = DateTime.UtcNow };
        _db.Context.LoopTemplates.Add(template);
        _db.Context.LoopTemplateVersions.Add(version);
        _db.Context.LoopRuns.Add(new LoopRun
        {
            Id = _runId, WorkItemId = Guid.NewGuid().ToString(), LoopTemplateVersionId = version.Id, Status = LoopRunStatus.Running, RecoveryPolicy = RecoveryPolicy.AutoResume,
        });
        _db.Context.SaveChanges();

        var notifier = new Mock<IWorkItemNotifier>().Object;
        _store = new RequestStore(_db.Context);
        var events = new RequestEvents(_store, notifier);
        _manager = new WorkItemManager(
            new Mock<IRepositoryManager>().Object, _db.Providers, new Mock<IEventLogService>().Object, _db.LoopRuns,
            _db.ServerClient, _db.ServerOptions, TestActors.Instance, runHost: LocalRunHost.Shared, issueLinks: NoIssueLinks.Instance,
            notifier: notifier, requests: _store);
        var requests = new RequestService(
            _store, events, _manager, new Mock<IIssueTracker>().Object, new Mock<IGlobalVariableStore>().Object, new Mock<ILoopTemplateManager>().Object, _db.LoopRuns);
        _sessions = AgentSessions.Resolver(_db, _manager);
        _editRequests = new WorkItemEditRequestService(_manager, new RequestAsker(requests, _sessions, _db.LoopRuns), NoIssueLinks.Instance);
        _requests = requests;
    }

    private readonly RequestService _requests;

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private AgentController Agent()
    {
        var controller = new AgentController(
            _manager, new Mock<ILoopTemplateManager>().Object, _db.LoopRuns, _db.Context, new Mock<IWorkItemPreview>().Object,
            new Mock<IChatLoopScratchpad>().Object, new Mock<IChatNotifier>().Object, _sessions, new Mock<IWorkControlPolicy>().Object);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { User = AgentTokenTestExtensions.AgentPrincipal(AgentTokenSource.Run, _runId) },
        };
        return controller;
    }

    private static JsonElement Json(object? value) => JsonSerializer.SerializeToElement(value);

    private async Task<string> HumanItemAsync(RemoteWorkItemPermissionState edit)
    {
        var id = await _manager.CreateWorkItemAsync(TestActors.Human, "Theirs", "body", _repository.Id);
        var all = RemoteWorkItemPermissionState.Ask;
        await _manager.SetPermissionsAsync(TestActors.Human, id, new RemoteWorkItemPermissions
        {
            OpenPr = all, Merge = all, PrComments = all, IssueComments = all, Edit = edit,
        });
        return id;
    }

    private async Task PointRunAtAsync(string workItemId)
    {
        _db.Context.LoopRuns.Single(r => r.Id == _runId).WorkItemId = workItemId;
        await _db.Context.SaveChangesAsync(Ct);
    }

    private Task<IReadOnlyList<Request>> PendingEditsAsync(string id)
        => _store.ListAsync(new RequestQuery(id, Kind: RequestKinds.WorkItemEdit, State: RequestStates.Pending), Ct);

    private Task<IActionResult> UpdateAsync(string id, string title = "Renamed", string description = "body")
        => Agent().UpdateWorkItem(id, new AgentWorkItemUpdateRequest { Title = title, Description = description }, _editRequests, Ct);

    [Fact]
    public async Task A_run_edits_an_item_it_created_directly_whatever_its_edit_permission_says()
    {
        var created = Assert.IsType<CreatedAtActionResult>(await Agent().CreateWorkItem(
            new AgentWorkItemCreateRequest { Title = "Mine", RepositoryId = _repository.Id.ToString() },
            Mock.Of<IChatControlPolicy>(c => c.MayCreateWorkItemsAsync(It.IsAny<AgentCaller>()) == Task.FromResult(true))));
        var id = Json(created.Value).GetProperty("id").GetString()!;
        await _manager.SetPermissionsAsync(TestActors.Human, id, new RemoteWorkItemPermissions
        {
            OpenPr = RemoteWorkItemPermissionState.Ask, Merge = RemoteWorkItemPermissionState.Ask, PrComments = RemoteWorkItemPermissionState.Ask,
            IssueComments = RemoteWorkItemPermissionState.Ask, Edit = RemoteWorkItemPermissionState.Ask,
        });

        Assert.IsType<OkObjectResult>(await UpdateAsync(id));

        Assert.Equal("Renamed", (await _manager.GetWorkItemAsync(id))!.Title);
        Assert.Empty(await PendingEditsAsync(id));
    }

    [Fact]
    public async Task A_run_edits_its_own_item_directly_when_its_edit_permission_is_Allow()
    {
        var id = await HumanItemAsync(RemoteWorkItemPermissionState.Allow);
        await PointRunAtAsync(id);

        Assert.IsType<OkObjectResult>(await UpdateAsync(id));

        Assert.Equal("Renamed", (await _manager.GetWorkItemAsync(id))!.Title);
        Assert.Empty(await PendingEditsAsync(id));
    }

    [Fact]
    public async Task A_run_asking_to_edit_its_own_item_under_Ask_creates_a_request_and_changes_nothing()
    {
        var id = await HumanItemAsync(RemoteWorkItemPermissionState.Ask);
        await PointRunAtAsync(id);

        var result = Assert.IsType<ObjectResult>(await UpdateAsync(id));

        Assert.Equal(201, result.StatusCode);
        var body = Json(result.Value);
        Assert.Contains("request created", body.GetProperty("note").GetString());
        var pending = Assert.Single(await PendingEditsAsync(id));
        Assert.Equal(pending.Id, body.GetProperty("id").GetGuid());
        Assert.Equal(("Renamed", RequesterKinds.Run, _runId), (RequestPayloads.WorkItemEdit.Read(pending.Payload).Title, pending.RequesterKind, pending.RequesterId));
        Assert.Equal("Theirs", (await _manager.GetWorkItemAsync(id))!.Title);
    }

    [Fact]
    public async Task A_request_made_under_Ask_changes_the_item_when_a_person_approves_it()
    {
        var id = await HumanItemAsync(RemoteWorkItemPermissionState.Ask);
        await PointRunAtAsync(id);
        await UpdateAsync(id);
        var pending = Assert.Single(await PendingEditsAsync(id));

        var decision = await _requests.ApproveAsync(pending.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Approved, decision.Outcome);
        Assert.Equal("Renamed", (await _manager.GetWorkItemAsync(id))!.Title);
    }

    [Theory]
    [InlineData(RemoteWorkItemPermissionState.Allow)]
    [InlineData(RemoteWorkItemPermissionState.Ask)]
    public async Task A_run_always_asks_to_edit_an_item_that_is_not_its_own_whatever_the_items_permission_says(RemoteWorkItemPermissionState edit)
    {
        var id = await HumanItemAsync(edit);

        var result = Assert.IsType<ObjectResult>(await UpdateAsync(id));

        Assert.Equal(201, result.StatusCode);
        Assert.Single(await PendingEditsAsync(id));
        Assert.Equal("Theirs", (await _manager.GetWorkItemAsync(id))!.Title);
    }

    [Fact]
    public async Task Nothing_to_change_answers_ok_and_creates_no_request()
    {
        var id = await HumanItemAsync(RemoteWorkItemPermissionState.Ask);

        var result = await UpdateAsync(id, title: "Theirs", description: "body");

        Assert.IsType<OkObjectResult>(result);
        Assert.Empty(await PendingEditsAsync(id));
    }

    [Fact]
    public async Task Only_what_differs_goes_into_the_request()
    {
        var id = await HumanItemAsync(RemoteWorkItemPermissionState.Ask);

        await UpdateAsync(id, title: "Theirs", description: "a new body");

        var payload = RequestPayloads.WorkItemEdit.Read(Assert.Single(await PendingEditsAsync(id)).Payload);
        Assert.Equal((null, "a new body"), (payload.Title, payload.Description));
    }

    [Fact]
    public async Task An_edit_nobody_may_make_any_more_is_not_refused_with_a_403()
    {
        var id = await HumanItemAsync(RemoteWorkItemPermissionState.Ask);

        var result = Assert.IsAssignableFrom<ObjectResult>(await UpdateAsync(id));

        Assert.NotEqual(403, result.StatusCode);
    }
}
