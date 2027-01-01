using System.Text.Json;
using ILD.Api.Controllers;
using ILD.Core.Services.Attachments;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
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
/// A run creates follow-up work items and edits the ones it created as the Create follow-up work items permission of its own item says
/// (ADR-0051): Allow acts, Ask makes a request with the run as requester. It asks for every other edit.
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
        _manager = new WorkItemManagerBuilder(_db)
        {
            Notifier = notifier,
            Requests = _store,
        }.Build();
        var requests = new RequestService(
            _store, events, _manager, new Mock<IIssueTracker>().Object, new Mock<IGlobalVariableStore>().Object, new Mock<ILoopTemplateManager>().Object, _db.LoopRuns);
        _sessions = AgentSessions.Resolver(_db, _manager);
        _editRequests = new WorkItemEditRequestService(_manager, new RequestAsker(requests, _sessions, _db.LoopRuns), NoIssueLinks.Instance, _db.Providers);
        _requests = requests;
    }

    private readonly RequestService _requests;

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private AgentControllers Agent(System.Security.Claims.ClaimsPrincipal? principal = null)
    {
        var controller = new AgentControllers(
            _manager, new Mock<ILoopTemplateManager>().Object, _db.LoopRuns, _db.Context, new Mock<IWorkItemPreview>().Object,
            _sessions, AgentSessions.Actors(_db, _manager));
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { User = principal ?? AgentTokenTestExtensions.AgentPrincipal(AgentTokenSource.Run, _runId) },
        };
        return controller;
    }

    private static JsonElement Json(object? value) => JsonSerializer.SerializeToElement(value);

    private async Task<string> HumanItemAsync(RemoteWorkItemPermissionState createWorkItems)
    {
        var id = await _manager.CreateWorkItemAsync(TestActors.Human, "Theirs", "body", _repository.Id);
        var all = RemoteWorkItemPermissionState.Ask;
        await _manager.SetPermissionsAsync(TestActors.Human, id, new RemoteWorkItemPermissions
        {
            OpenPr = all, Merge = all, PrComments = all, IssueComments = all, CreateWorkItems = createWorkItems,
        });
        return id;
    }

    private async Task PointRunAtAsync(string workItemId)
    {
        _db.Context.LoopRuns.Single(r => r.Id == _runId).WorkItemId = workItemId;
        await _db.Context.SaveChangesAsync(Ct);
    }

    private Task<IReadOnlyList<Request>> PendingAsync(string kind, string? id = null)
        => _store.ListAsync(new RequestQuery(id, Kind: kind, State: RequestStates.Pending), Ct);

    private Task<IReadOnlyList<Request>> PendingEditsAsync(string id) => PendingAsync(RequestKinds.WorkItemEdit, id);

    private Task<IActionResult> UpdateAsync(string id, string title = "Renamed", string description = "body")
        => Agent().WorkItems.UpdateWorkItem(id, new AgentWorkItemUpdateRequest { Title = title, Description = description }, _editRequests, Ct);

    private Task<IActionResult> CreateAsync(string title = "Mine")
        => Agent().WorkItems.CreateWorkItem(
            new AgentWorkItemCreateRequest { Title = title, RepositoryId = _repository.Id.ToString() },
            new RequestAsker(_requests, _sessions, _db.LoopRuns), NoIssueLinks.Instance);

    /// <summary>A grant with every item in its scope, so that under Allow only the deletion itself makes it ask.</summary>
    private async Task<System.Security.Claims.ClaimsPrincipal> GrantAsync(ActorPermissionState editWorkItems)
    {
        var grant = new ExternalAgentGrant
        {
            Id = Guid.NewGuid(), Name = "ext", TokenHash = "h", CreatedBy = "ada", CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddDays(1),
            Permissions = new ActorPermissions { EditWorkItems = editWorkItems, Scope = ActorScope.All },
        };
        _db.Context.ExternalAgentGrants.Add(grant);
        await _db.Context.SaveChangesAsync(Ct);
        return new(new System.Security.Claims.ClaimsIdentity(
            [
                new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, ILD.Api.Authentication.IldAuthentication.ExternalAgentRole),
                new System.Security.Claims.Claim(ILD.Api.Authentication.IldAuthentication.SessionSourceClaim, "grant"),
                new System.Security.Claims.Claim(ILD.Api.Authentication.IldAuthentication.SessionIdClaim, grant.Id.ToString()),
            ],
            "ILD", System.Security.Claims.ClaimTypes.Name, System.Security.Claims.ClaimTypes.Role));
    }

    private Task<IActionResult> DeleteAsync(string id, System.Security.Claims.ClaimsPrincipal? caller = null, string? rationale = null)
        => Agent(caller).WorkItems.DeleteWorkItem(id, new AgentWorkItemDeleteRequest { Rationale = rationale }, new RequestAsker(_requests, _sessions, _db.LoopRuns), Ct);

    private async Task<string> RunCreatesAsync()
        => Json(Assert.IsType<CreatedAtActionResult>(await CreateAsync()).Value).GetProperty("id").GetString()!;

    /// <summary>The run creates an item while its own item allows it, as it can only when that item exists and says so.</summary>
    private async Task<string> RunCreatesUnderAllowAsync()
    {
        await PointRunAtAsync(await HumanItemAsync(RemoteWorkItemPermissionState.Allow));
        return await RunCreatesAsync();
    }

    [Fact]
    public async Task A_run_creates_a_follow_up_item_at_once_when_its_own_item_allows_it()
    {
        await PointRunAtAsync(await HumanItemAsync(RemoteWorkItemPermissionState.Allow));

        var id = await RunCreatesAsync();

        var created = (await _manager.GetWorkItemAsync(id))!;
        Assert.Equal(("Mine", _runId), (created.Title, created.CreatedByLoopRunId));
        Assert.Empty(await PendingAsync(RequestKinds.CreateWorkItem));
    }

    [Fact]
    public async Task A_run_asking_to_create_a_follow_up_item_under_Ask_makes_a_request_with_itself_as_requester_and_creates_nothing()
    {
        await PointRunAtAsync(await HumanItemAsync(RemoteWorkItemPermissionState.Ask));

        var result = Assert.IsType<ObjectResult>(await CreateAsync());

        Assert.Equal(202, result.StatusCode);
        var pending = Assert.Single(await PendingAsync(RequestKinds.CreateWorkItem));
        Assert.Equal((RequesterKinds.Run, _runId), (pending.RequesterKind, pending.RequesterId));
        Assert.Equal("Mine", RequestPayloads.CreateWorkItem.Read(pending.Payload).Title);
    }

    [Fact]
    public async Task A_create_request_of_a_run_makes_the_item_stamped_with_the_run_when_a_person_approves_it()
    {
        await PointRunAtAsync(await HumanItemAsync(RemoteWorkItemPermissionState.Ask));
        await CreateAsync();
        var pending = Assert.Single(await PendingAsync(RequestKinds.CreateWorkItem));

        var decision = await _requests.ApproveAsync(pending.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Approved, decision.Outcome);
        var outcome = (await _store.GetAsync(pending.Id, Ct))!.Outcome!;
        Assert.StartsWith("Created work item ", outcome);
        var created = (await _manager.GetWorkItemAsync(outcome["Created work item ".Length..]))!;
        Assert.Equal(("Mine", _runId), (created.Title, created.CreatedByLoopRunId));
    }

    [Fact]
    public async Task A_run_edits_an_item_it_created_directly_when_its_own_item_allows_creating()
    {
        var id = await RunCreatesUnderAllowAsync();
        await PointRunAtAsync(await HumanItemAsync(RemoteWorkItemPermissionState.Allow));

        Assert.IsType<OkObjectResult>(await UpdateAsync(id));

        Assert.Equal("Renamed", (await _manager.GetWorkItemAsync(id))!.Title);
        Assert.Empty(await PendingEditsAsync(id));
    }

    [Fact]
    public async Task A_run_asks_to_edit_an_item_it_created_when_its_own_item_asks_before_creating()
    {
        var id = await RunCreatesUnderAllowAsync();
        await PointRunAtAsync(await HumanItemAsync(RemoteWorkItemPermissionState.Ask));

        var result = Assert.IsType<ObjectResult>(await UpdateAsync(id));

        Assert.Equal(202, result.StatusCode);
        var body = Json(result.Value);
        Assert.Contains("request created", body.GetProperty("note").GetString());
        var pending = Assert.Single(await PendingEditsAsync(id));
        Assert.Equal(pending.Id, body.GetProperty("requestId").GetGuid());
        Assert.Equal(("Renamed", RequesterKinds.Run, _runId), (RequestPayloads.WorkItemEdit.Read(pending.Payload).Title, pending.RequesterKind, pending.RequesterId));
        Assert.Equal("Mine", (await _manager.GetWorkItemAsync(id))!.Title);
    }

    [Theory]
    [InlineData(RemoteWorkItemPermissionState.Allow, true)]
    [InlineData(RemoteWorkItemPermissionState.Ask, false)]
    public async Task A_run_deletes_an_item_it_created_only_when_its_own_item_allows_creating(RemoteWorkItemPermissionState createWorkItems, bool deleted)
    {
        var id = await RunCreatesUnderAllowAsync();
        await PointRunAtAsync(await HumanItemAsync(createWorkItems));

        var result = await DeleteAsync(id);

        Assert.Equal(deleted, result is NoContentResult);
        if (!deleted) Assert.Equal(202, Assert.IsType<ObjectResult>(result).StatusCode);
        Assert.Equal(!deleted, await _manager.GetWorkItemAsync(id) is not null);
    }

    [Theory]
    [InlineData(ActorPermissionState.Allow, 202)]
    [InlineData(ActorPermissionState.Ask, 202)]
    [InlineData(ActorPermissionState.Off, 403)]
    public async Task Another_items_deletion_is_only_ever_asked_for_and_refused_under_Off(ActorPermissionState edit, int status)
    {
        var id = await HumanItemAsync(RemoteWorkItemPermissionState.Allow);
        var grant = await GrantAsync(edit);

        var result = Assert.IsType<ObjectResult>(await DeleteAsync(id, grant, "a duplicate"));

        Assert.Equal(status, result.StatusCode);
        Assert.NotNull(await _manager.GetWorkItemAsync(id));
        var pending = await PendingAsync(RequestKinds.WorkItemDelete, id);
        if (status == 403)
        {
            Assert.Empty(pending);
            return;
        }
        var request = Assert.Single(pending);
        Assert.Equal(request.Id, Json(result.Value).GetProperty("requestId").GetGuid());
        Assert.Equal(("a duplicate", "Theirs"), (RequestPayloads.WorkItemDelete.Read(request.Payload).Rationale, RequestPayloads.WorkItemDeleteSnapshot.Read(request.Snapshot!).Title));
    }

    private async Task<Request> AskToDeleteAsync(string id, System.Security.Claims.ClaimsPrincipal? caller = null)
    {
        var asked = Assert.IsType<ObjectResult>(await DeleteAsync(id, caller));
        Assert.Equal(202, asked.StatusCode);
        return (await _store.GetAsync(Json(asked.Value).GetProperty("requestId").GetGuid(), Ct))!;
    }

    [Fact]
    public async Task Approving_a_deletion_deletes_the_item()
    {
        var id = await HumanItemAsync(RemoteWorkItemPermissionState.Allow);
        var request = await AskToDeleteAsync(id);

        var decision = await _requests.ApproveAsync(request.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Approved, decision.Outcome);
        Assert.Null(await _manager.GetWorkItemAsync(id));
    }

    [Fact]
    public async Task A_deletion_stays_pending_while_something_depends_on_the_item_or_its_run_has_not_ended()
    {
        var id = await HumanItemAsync(RemoteWorkItemPermissionState.Allow);
        var dependent = await HumanItemAsync(RemoteWorkItemPermissionState.Allow);
        await _manager.AddDependencyAsync(TestActors.Human, dependent, id);
        var request = await AskToDeleteAsync(id);

        var decision = await _requests.ApproveAsync(request.Id, TestActors.Human, Ct);

        Assert.Equal((RequestDecisionOutcome.StillPending, "Other work items depend on this one, so it was not deleted: Theirs."), (decision.Outcome, decision.Error));

        await _manager.RemoveDependencyAsync(TestActors.Human, dependent, id);
        await PointRunAtAsync(id);
        decision = await _requests.ApproveAsync(request.Id, TestActors.Human, Ct);

        Assert.Equal((RequestDecisionOutcome.StillPending, "The work item has a run that has not ended, so it was not deleted."), (decision.Outcome, decision.Error));
        Assert.NotNull(await _manager.GetWorkItemAsync(id));
    }

    [Fact]
    public async Task A_deletion_whose_answer_was_lost_is_finished_by_approving_again()
    {
        var id = await HumanItemAsync(RemoteWorkItemPermissionState.Allow);
        var request = await AskToDeleteAsync(id);
        var other = await AskToDeleteAsync(id, await GrantAsync(ActorPermissionState.Allow));
        ((FakeWorkItemServerClient)_db.ServerClient).LoseDeleteAnswer = true;

        var decision = await _requests.ApproveAsync(request.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.StillPending, decision.Outcome);
        Assert.Contains("may have been deleted", decision.Error);

        decision = await _requests.ApproveAsync(request.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Approved, decision.Outcome);
        Assert.Equal(RequestStates.Stale, (await _store.GetAsync(other.Id, Ct))!.State);
    }

    [Fact]
    public async Task A_deletion_of_an_item_that_is_already_gone_goes_stale_and_says_so()
    {
        var id = await HumanItemAsync(RemoteWorkItemPermissionState.Allow);
        var request = await AskToDeleteAsync(id);
        // Deleted on the server, as another ILD would: nothing here hears of it.
        await _db.ServerClient.DeleteAsync(new WorkItemServerOptions(), id, TestActors.Human, Ct);

        var decision = await _requests.ApproveAsync(request.Id, TestActors.Human, Ct);

        Assert.Equal((RequestDecisionOutcome.Stale, "The work item no longer exists."), (decision.Outcome, decision.Error));
    }

    [Fact]
    public async Task Deleting_an_item_makes_the_pending_requests_to_delete_it_stale()
    {
        var id = await HumanItemAsync(RemoteWorkItemPermissionState.Allow);
        var request = await AskToDeleteAsync(id);

        await _manager.DeleteAsync(TestActors.Human, id);

        Assert.Equal(RequestStates.Stale, (await _store.GetAsync(request.Id, Ct))!.State);
    }

    [Fact]
    public async Task An_edit_request_made_under_Ask_changes_the_item_when_a_person_approves_it()
    {
        var id = await RunCreatesUnderAllowAsync();
        await PointRunAtAsync(await HumanItemAsync(RemoteWorkItemPermissionState.Ask));
        await UpdateAsync(id);
        var pending = Assert.Single(await PendingEditsAsync(id));

        var decision = await _requests.ApproveAsync(pending.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Approved, decision.Outcome);
        Assert.Equal("Renamed", (await _manager.GetWorkItemAsync(id))!.Title);
    }

    [Theory]
    [InlineData(RemoteWorkItemPermissionState.Allow, true)]
    [InlineData(RemoteWorkItemPermissionState.Ask, true)]
    [InlineData(RemoteWorkItemPermissionState.Allow, false)]
    [InlineData(RemoteWorkItemPermissionState.Ask, false)]
    public async Task A_run_always_asks_to_edit_an_item_it_did_not_create_its_own_included_whatever_createWorkItems_says(RemoteWorkItemPermissionState createWorkItems, bool itsOwnItem)
    {
        var id = await HumanItemAsync(createWorkItems);
        if (itsOwnItem) await PointRunAtAsync(id);

        var result = Assert.IsType<ObjectResult>(await UpdateAsync(id));

        Assert.Equal(202, result.StatusCode);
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

    private async Task<string> RunCreatesThenItsItemAsksAsync()
    {
        var id = await RunCreatesUnderAllowAsync();
        await PointRunAtAsync(await HumanItemAsync(RemoteWorkItemPermissionState.Ask));
        return id;
    }

    [Fact]
    public async Task A_run_whose_item_asks_before_creating_cannot_add_or_delete_attachments_on_an_item_it_created()
    {
        var created = await RunCreatesThenItsItemAsksAsync();
        var store = new Mock<IAgentAttachmentStore>();

        var upload = Assert.IsAssignableFrom<ObjectResult>(await Agent().Attachments.UploadWorkItemAttachments(created, AttachmentLimits.FromEnvironment(_ => null), store.Object, Ct));
        var delete = Assert.IsAssignableFrom<ObjectResult>(await Agent().Attachments.DeleteWorkItemAttachment(created, Guid.NewGuid(), store.Object, Ct));

        Assert.Equal(403, upload.StatusCode);
        Assert.Equal(403, delete.StatusCode);
        Assert.Contains("asks before it creates", Json(upload.Value).GetProperty("error").GetString());
        store.Verify(s => s.IsAgentUploadedAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_run_asks_before_creating_when_its_item_cannot_be_loaded()
    {
        // The run's work item (a random id) does not exist on the server.
        var result = Assert.IsType<ObjectResult>(await CreateAsync());

        Assert.Equal(202, result.StatusCode);
        Assert.Single(await PendingAsync(RequestKinds.CreateWorkItem));
    }
}
