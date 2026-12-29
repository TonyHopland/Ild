using System.Text.Json;
using ILD.Api.Controllers;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.RemoteProviders;
using ILD.Core.Services.Interfaces;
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
/// What an agent sees of the linked issue through the agent surface (ADR-0046): the refusals on an item
/// with no link, who may propose a comment, and the issueUrl of create, update and propose-edit.
/// </summary>
public sealed class AgentIssueEndpointsTests : IDisposable
{
    private const string Issue = "https://github.com/o/tracker/issues/12";

    private readonly TestDb _db = new();
    private readonly RoutingHttpHandler _http = new();
    private readonly WorkItemManager _manager;
    private readonly RequestService _requests;
    private RequestAsker Asker => new(_requests, _sessions, _db.LoopRuns);
    private readonly RequestStore _requestStore;
    private readonly WorkItemEditRequestService _editRequests;
    private readonly IssueTracker _tracker;
    private readonly IAgentSessionResolver _sessions;
    private readonly IssueLinkService _links;
    private readonly Guid _repositoryId = Guid.NewGuid();
    private readonly Guid _runId = Guid.NewGuid();
    private readonly Guid _otherRunId = Guid.NewGuid();
    private string _runItem = string.Empty;

    public AgentIssueEndpointsTests()
    {
        var provider = new RemoteProvider { Id = Guid.NewGuid(), Name = "GitHub", Type = "GitHub", Url = "https://github.com", ApiKey = "k" };
        _db.Context.RemoteProviders.Add(provider);
        _db.Context.Repositories.Add(new Repository
        {
            Id = _repositoryId, Name = "main-repo", CloneUrl = "https://github.com/o/main-repo.git", RemoteProviderId = provider.Id,
        });
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1, CreatedAt = DateTime.UtcNow };
        _db.Context.LoopTemplates.Add(template);
        _db.Context.LoopTemplateVersions.Add(version);
        _db.Context.SaveChanges();

        var notifier = new Mock<IWorkItemNotifier>().Object;
        _http.Map(u => System.Text.RegularExpressions.Regex.IsMatch(u, @"/repos/[^/]+/[^/]+/issues/\d+$"), () => """{"number":1,"state":"open"}""");
        _requestStore = new RequestStore(_db.Context);
        var events = new RequestEvents(_requestStore, notifier);
        _tracker = new IssueTracker(_db.Providers, [new GitHubRemoteGitProviderAdapter(), new ForgejoRemoteGitProviderAdapter()], new HttpClient(_http));
        _links = new IssueLinkService(_tracker, _requestStore, events);
        _manager = new WorkItemManagerBuilder(_db)
        {
            IssueLinks = _links,
            Notifier = notifier,
        }.Build();
        _requests = new RequestService(
            _requestStore, events, _manager, _tracker, new Mock<IGlobalVariableStore>().Object, new Mock<ILoopTemplateManager>().Object, _db.LoopRuns);
        _sessions = AgentSessions.Resolver(_db, _manager);
        _editRequests = new WorkItemEditRequestService(_manager, new RequestAsker(_requests, _sessions, _db.LoopRuns), _links, _db.Providers);

        // A run works on an item that exists: a run whose item cannot be read asks before it creates.
        var ownItem = _manager.CreateWorkItemAsync(TestActors.Human, "The run's own", "", _repositoryId).GetAwaiter().GetResult();
        var otherItem = _manager.CreateWorkItemAsync(TestActors.Human, "The other run's own", "", _repositoryId).GetAwaiter().GetResult();
        _db.Context.LoopRuns.Add(Run(_runId, ownItem, version.Id));
        _db.Context.LoopRuns.Add(Run(_otherRunId, otherItem, version.Id));
        _db.Context.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static LoopRun Run(Guid id, string workItemId, Guid versionId) => new()
    {
        Id = id, WorkItemId = workItemId, LoopTemplateVersionId = versionId, Status = LoopRunStatus.Running, RecoveryPolicy = RecoveryPolicy.AutoResume,
    };

    private AgentControllers As(Guid runId)
    {
        var controller = new AgentControllers(
            _manager, new Mock<ILoopTemplateManager>().Object, _db.LoopRuns, _db.Context, new Mock<IWorkItemPreview>().Object,
            _sessions, AgentSessions.Actors(_db, _manager));
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { User = AgentTokenTestExtensions.AgentPrincipal(AgentTokenSource.Run, runId) },
        };
        return controller;
    }

    private async Task<string> MakeItemAsync(string? issueUrl = null)
        => await _manager.CreateWorkItemAsync(TestActors.Human, "Fix it", "body", _repositoryId, null, true, issueUrl: issueUrl);

    private async Task<string> RunOwnedItemAsync(string? issueUrl = null)
    {
        var result = Assert.IsType<CreatedAtActionResult>(await As(_runId).WorkItems.CreateWorkItem(
            new AgentWorkItemCreateRequest { Title = "Mine", RepositoryId = _repositoryId.ToString(), IssueUrl = issueUrl }, Mock.Of<IRequestAsker>(), _links));
        return Json(result.Value).GetProperty("id").GetString()!;
    }

    private static JsonElement Json(object? value) => JsonSerializer.SerializeToElement(value);

    private static string ErrorOf(IActionResult result)
        => Json(Assert.IsAssignableFrom<ObjectResult>(result).Value).GetProperty("error").GetString()!;

    private async Task PointRunAtAsync(Guid runId, string workItemId)
    {
        _db.Context.LoopRuns.Single(r => r.Id == runId).WorkItemId = workItemId;
        await _db.Context.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task get_issue_refuses_an_item_with_no_linked_issue_and_says_how_to_read_one_anyway()
    {
        var id = await MakeItemAsync();
        await PointRunAtAsync(_runId, id);

        var result = await As(_runId).Issues.GetIssue(_tracker, workItemId: id, cancellationToken: Ct);

        Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
        Assert.Contains("has no linked issue", ErrorOf(result));
        Assert.Contains("issueUrl", ErrorOf(result));
        Assert.Empty(_http.Calls);
    }

    [Fact]
    public async Task comment_on_issue_refuses_an_item_with_no_linked_issue_and_stores_nothing()
    {
        var id = await MakeItemAsync();
        await PointRunAtAsync(_runId, id);

        var result = await As(_runId).Issues.CommentOnIssue(id, new AgentIssueCommentRequest { Body = "hello" }, Asker, _tracker, Ct);

        Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
        Assert.Contains("no linked issue", ErrorOf(result));
        Assert.Empty(await _requestStore.ListAsync(new RequestQuery(id), Ct));
    }

    [Fact]
    public async Task An_issue_is_linked_through_the_repository_of_the_run_while_the_items_own_is_unknown_here()
    {
        var id = await _manager.CreateWorkItemAsync(TestActors.Human, "Fix it", "body", null, null, true);
        await PointRunAtAsync(_runId, id);
        _db.Context.LoopRuns.Single(r => r.Id == _runId).RepositoryId = _repositoryId;
        await _db.Context.SaveChangesAsync(Ct);
        const string other = "https://github.com/o/tracker/issues/13";

        Assert.True(await _manager.UpdateAsync(TestActors.Human, id, issueUrl: Issue, issueUrlByPerson: true));
        Assert.True(await _manager.UpdateAsync(TestActors.Human, id, "Fix it", "body", issueUrl: other));
        var asked = await _editRequests.AskAsync(
            id, new AgentWorkItemEditRequest { IssueUrl = Issue, Rationale = "the right one" }, new AgentRequester(_runId, null, null), Ct);
        Assert.Null(asked.Error);
        var decision = await _requests.ApproveAsync(Assert.Single(await _requestStore.ListAsync(new RequestQuery(id), Ct)).Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Approved, decision.Outcome);
        Assert.Equal(Issue, (await _manager.GetWorkItemAsync(id))!.IssueUrl);
    }

    [Fact]
    public async Task A_run_may_propose_a_comment_only_for_its_own_work_item()
    {
        var own = await MakeItemAsync(Issue);
        var someoneElses = await MakeItemAsync(Issue);
        await PointRunAtAsync(_runId, own);
        var calls = _http.Calls.Count;

        var refused = await As(_runId).Issues.CommentOnIssue(someoneElses, new AgentIssueCommentRequest { Body = "hello" }, Asker, _tracker, Ct);
        var accepted = await As(_runId).Issues.CommentOnIssue(own, new AgentIssueCommentRequest { Body = "hello" }, Asker, _tracker, Ct);

        Assert.Equal(403, Assert.IsAssignableFrom<ObjectResult>(refused).StatusCode);
        Assert.Contains("another run", ErrorOf(refused));
        Assert.Equal(202, Assert.IsAssignableFrom<ObjectResult>(accepted).StatusCode);
        Assert.Contains("nothing was posted", Json(((ObjectResult)accepted).Value).GetProperty("note").GetString());
        Assert.Empty(await _requestStore.ListAsync(new RequestQuery(someoneElses), Ct));
        Assert.Equal(calls, _http.Calls.Count);
    }

    [Fact]
    public async Task A_run_cannot_read_the_linked_issue_of_another_runs_work_item()
    {
        var someoneElses = await MakeItemAsync(Issue);
        var calls = _http.Calls.Count;

        var result = await As(_runId).Issues.GetIssue(_tracker, workItemId: someoneElses, cancellationToken: Ct);

        Assert.Equal(403, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
        Assert.Equal(calls, _http.Calls.Count);
    }

    [Fact]
    public async Task A_grant_cannot_read_and_only_asks_to_comment_on_a_work_item_outside_its_scope()
    {
        var grant = new ExternalAgentGrant
        {
            Id = Guid.NewGuid(), Name = "ext", TokenHash = "h", CreatedBy = "ada", CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(1), Permissions = AgentSessions.FullGrant(),
        };
        grant.Permissions.ManageRuns = ActorPermissionState.Ask;
        _db.Context.ExternalAgentGrants.Add(grant);
        await _db.Context.SaveChangesAsync(Ct);
        var id = await MakeItemAsync(Issue);
        var controller = As(_runId);
        controller.ControllerContext.HttpContext!.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [
                new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, ILD.Api.Authentication.IldAuthentication.ExternalAgentRole),
                new System.Security.Claims.Claim(ILD.Api.Authentication.IldAuthentication.SessionSourceClaim, "grant"),
                new System.Security.Claims.Claim(ILD.Api.Authentication.IldAuthentication.SessionIdClaim, grant.Id.ToString()),
            ],
            "ILD", System.Security.Claims.ClaimTypes.Name, System.Security.Claims.ClaimTypes.Role));

        var read = await controller.Issues.GetIssue(_tracker, workItemId: id, cancellationToken: Ct);
        var proposed = await controller.Issues.CommentOnIssue(id, new AgentIssueCommentRequest { Body = "hello" }, Asker, _tracker, Ct);

        Assert.Equal(403, Assert.IsAssignableFrom<ObjectResult>(read).StatusCode);
        // Outside its scope the comment is not posted: it is asked for, and a person decides.
        Assert.Equal(202, Assert.IsAssignableFrom<ObjectResult>(proposed).StatusCode);
        Assert.Single(await _requestStore.ListAsync(new RequestQuery(id), Ct));
    }

    [Fact]
    public async Task get_issue_reads_an_issue_by_address_through_the_repository_and_needs_that_repository()
    {
        _http.MapMethod(HttpMethod.Get, u => u.EndsWith("/repos/o/tracker/issues/12", StringComparison.Ordinal),
            () => """{"number":12,"title":"Crash","body":"b","state":"open","html_url":"https://github.com/o/tracker/issues/12","user":{"login":"alice"},"labels":[{"name":"bug"}]}""");
        _http.MapMethod(HttpMethod.Get, u => u.Contains("/issues/12/comments?", StringComparison.Ordinal), () => "[]");

        var read = await As(_runId).Issues.GetIssue(_tracker, issueUrl: Issue, repositoryId: _repositoryId.ToString(), cancellationToken: Ct);
        var noRepository = await As(_runId).Issues.GetIssue(_tracker, issueUrl: Issue, cancellationToken: Ct);
        var both = await As(_runId).Issues.GetIssue(_tracker, workItemId: "WI-1", issueUrl: Issue, cancellationToken: Ct);
        var elsewhere = await As(_runId).Issues.GetIssue(_tracker, issueUrl: "https://other.test/o/tracker/issues/12", repositoryId: _repositoryId.ToString(), cancellationToken: Ct);

        Assert.Equal("Crash", Json(Assert.IsType<OkObjectResult>(read).Value).GetProperty("title").GetString());
        Assert.Equal(400, Assert.IsAssignableFrom<ObjectResult>(noRepository).StatusCode);
        Assert.Equal(400, Assert.IsAssignableFrom<ObjectResult>(both).StatusCode);
        Assert.Equal(422, Assert.IsAssignableFrom<ObjectResult>(elsewhere).StatusCode);
        Assert.Contains("not on a provider of main-repo", ErrorOf(elsewhere));
    }

    [Fact]
    public async Task create_workitem_with_an_issue_url_creates_the_item_already_linked()
    {
        var id = await RunOwnedItemAsync(Issue);

        Assert.Equal(Issue, (await _manager.GetWorkItemAsync(id))!.IssueUrl);
    }

    [Theory]
    [InlineData("https://gitlab.test/o/tracker/issues/12", "not on a provider of main-repo")]
    [InlineData("https://github.com/o/tracker/pull/12", "not the address of an issue on GitHub")]
    public async Task A_link_outside_the_repositorys_provider_is_refused_by_create_update_and_an_update_that_asks(string url, string refusal)
    {
        var created = await As(_runId).WorkItems.CreateWorkItem(
            new AgentWorkItemCreateRequest { Title = "Mine", RepositoryId = _repositoryId.ToString(), IssueUrl = url }, Mock.Of<IRequestAsker>(), _links);
        Assert.Equal(400, Assert.IsAssignableFrom<ObjectResult>(created).StatusCode);
        Assert.Contains(refusal, ErrorOf(created));

        var own = await RunOwnedItemAsync();
        var updated = await As(_runId).WorkItems.UpdateWorkItem(own, new AgentWorkItemUpdateRequest { Title = "Mine", IssueUrl = url }, _editRequests, Ct);
        Assert.Equal(400, Assert.IsAssignableFrom<ObjectResult>(updated).StatusCode);
        Assert.Contains(refusal, ErrorOf(updated));

        var other = await MakeItemAsync();
        var proposed = await As(_runId).WorkItems.UpdateWorkItem(other, new AgentWorkItemUpdateRequest { IssueUrl = url }, _editRequests, Ct);
        Assert.Equal(400, Assert.IsAssignableFrom<ObjectResult>(proposed).StatusCode);
        Assert.Contains(refusal, ErrorOf(proposed));
        Assert.Null((await _manager.GetWorkItemAsync(own))!.IssueUrl);
        Assert.Empty(await _requestStore.ListAsync(new RequestQuery(other, Kind: RequestKinds.WorkItemEdit), Ct));
    }

    [Fact]
    public async Task update_workitem_with_an_empty_issue_url_removes_the_link_and_omitting_it_keeps_it()
    {
        var id = await RunOwnedItemAsync(Issue);

        Assert.IsType<OkObjectResult>(await As(_runId).WorkItems.UpdateWorkItem(id, new AgentWorkItemUpdateRequest { Title = "Renamed" }, _editRequests, Ct));
        Assert.Equal(Issue, (await _manager.GetWorkItemAsync(id))!.IssueUrl);

        Assert.IsType<OkObjectResult>(await As(_runId).WorkItems.UpdateWorkItem(id, new AgentWorkItemUpdateRequest { Title = "Renamed", IssueUrl = "" }, _editRequests, Ct));
        Assert.Null((await _manager.GetWorkItemAsync(id))!.IssueUrl);
    }

    [Fact]
    public async Task An_update_with_an_issue_url_on_another_item_waits_for_a_human_and_leaves_the_link_alone()
    {
        var id = await MakeItemAsync();

        var result = await As(_runId).WorkItems.UpdateWorkItem(id, new AgentWorkItemUpdateRequest { IssueUrl = Issue }, _editRequests, Ct);

        Assert.Equal(202, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
        Assert.Null((await _manager.GetWorkItemAsync(id))!.IssueUrl);
        Assert.Single(await _requestStore.ListAsync(new RequestQuery(id, Kind: RequestKinds.WorkItemEdit), Ct));
    }

    [Fact]
    public async Task An_agent_reaches_a_third_provider_only_through_the_link_a_person_set()
    {
        _db.Context.RemoteProviders.Add(new RemoteProvider { Id = Guid.NewGuid(), Name = "Customer", Type = "Forgejo", Url = "https://forge.test", ApiKey = "k" });
        await _db.Context.SaveChangesAsync(Ct);
        const string theirs = "https://forge.test/o/tracker/issues/5";

        var passed = await As(_runId).Issues.GetIssue(_tracker, issueUrl: theirs, repositoryId: _repositoryId.ToString(), cancellationToken: Ct);
        var asked = await As(_runId).WorkItems.CreateWorkItem(
            new AgentWorkItemCreateRequest { Title = "Mine", RepositoryId = _repositoryId.ToString(), IssueUrl = theirs },
            Mock.Of<IRequestAsker>(), _links);
        Assert.Equal(422, Assert.IsAssignableFrom<ObjectResult>(passed).StatusCode);
        Assert.Contains(theirs, ErrorOf(passed));
        Assert.Contains("\"Issues\"", ErrorOf(passed));
        Assert.Equal(400, Assert.IsAssignableFrom<ObjectResult>(asked).StatusCode);
        Assert.Empty(_http.Calls);

        var id = await MakeItemAsync();
        Assert.True(await _manager.UpdateAsync(TestActors.Human, id, issueUrl: theirs, issueUrlByPerson: true));
        await PointRunAtAsync(_runId, id);
        _http.Calls.Clear();

        await As(_runId).Issues.GetIssue(_tracker, workItemId: id, cancellationToken: Ct);
        // Sending back the link the item already has changes nothing, so it is not refused.
        var resent = await As(_runId).WorkItems.UpdateWorkItem(id, new AgentWorkItemUpdateRequest { Title = "Renamed", IssueUrl = theirs }, _editRequests, Ct);

        Assert.NotEmpty(_http.Calls);
        Assert.All(_http.Calls, c => Assert.StartsWith("https://forge.test/api/v1/repos/o/tracker/issues/5", c.Url));
        // The run did not create the item, so its new title is asked for.
        Assert.Equal(202, Assert.IsAssignableFrom<ObjectResult>(resent).StatusCode);

        var commented = await As(_runId).Issues.CommentOnIssue(id, new AgentIssueCommentRequest { Body = "hello" }, Asker, _tracker, Ct);
        Assert.Equal(202, Assert.IsAssignableFrom<ObjectResult>(commented).StatusCode);

        // Once no provider covers the link there is nothing a person could approve.
        Assert.True(await _manager.UpdateAsync(TestActors.Human, id, issueUrl: "https://jira.test/browse/ABC-1", issueUrlByPerson: true));
        var uncovered = await As(_runId).Issues.CommentOnIssue(id, new AgentIssueCommentRequest { Body = "hello" }, Asker, _tracker, Ct);
        Assert.Equal(422, Assert.IsAssignableFrom<ObjectResult>(uncovered).StatusCode);
        Assert.Contains("no provider", ErrorOf(uncovered));
    }

    [Fact]
    public async Task A_run_cannot_reach_another_customers_provider_through_their_repository_or_a_request_approved_too_late()
    {
        var customer = new RemoteProvider { Id = Guid.NewGuid(), Name = "Customer", Type = "Forgejo", Url = "https://forge.test", ApiKey = "k" };
        var theirs = new Repository { Id = Guid.NewGuid(), Name = "theirs", CloneUrl = "https://forge.test/o/r.git", RemoteProviderId = customer.Id };
        _db.Context.RemoteProviders.Add(customer);
        _db.Context.Repositories.Add(theirs);
        await _db.Context.SaveChangesAsync(Ct);
        const string url = "https://forge.test/o/tracker/issues/5";

        var read = await As(_runId).Issues.GetIssue(_tracker, issueUrl: url, repositoryId: theirs.Id.ToString(), cancellationToken: Ct);
        var listed = await As(_runId).Issues.ListIssues(_tracker, repositoryId: theirs.Id.ToString(), cancellationToken: Ct);

        Assert.Contains("does not use Customer", ErrorOf(read));
        Assert.Contains("does not use Customer", ErrorOf(listed));
        Assert.Empty(_http.Calls);

        var repository = _db.Context.Repositories.Single(r => r.Id == _repositoryId);
        (repository.IssueProviderId, repository.IssueProject) = (customer.Id, "o/tracker");
        await _db.Context.SaveChangesAsync(Ct);
        var id = await MakeItemAsync();
        var asked = await _editRequests.AskAsync(id, new AgentWorkItemEditRequest { IssueUrl = url }, new AgentRequester(_runId, null, null), Ct);
        (repository.IssueProviderId, repository.IssueProject) = (null, null);
        await _db.Context.SaveChangesAsync(Ct);

        var approval = await _requests.ApproveAsync(asked.Request!.Id, TestActors.Human, Ct);

        Assert.Contains("not on a provider of main-repo", approval.Error);
        Assert.Null((await _manager.GetWorkItemAsync(id))!.IssueUrl);
    }
}
