using System.Text.Json;
using ILD.Api.Controllers;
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
/// One tool, one action (ADR-0050) for what a grant does to a work item: editing it, changing its dependencies, commenting on its
/// issue and merging its pull request. Each acts at once under Allow, creates a request and says it is waiting under Ask, and is
/// refused under Off with nothing stored.
/// </summary>
public sealed class ActorOneToolPerActionTests : IDisposable
{
    private const string Item = "WI-1";
    private const string Other = "WI-2";

    private readonly Guid _runId = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly Mock<IWorkItemManager> _manager = new();
    private readonly Mock<IIssueTracker> _tracker = new();
    private readonly RequestStore _store;
    private readonly RequestService _requests;
    private RequestAsker Asker => new(_requests, AgentSessions.Resolver(_db, _manager.Object), _db.LoopRuns);
    private readonly WorkItemEditRequestService _editRequests;

    public ActorOneToolPerActionTests()
    {
        _store = new RequestStore(_db.Context);
        var events = new RequestEvents(_store, new Mock<IWorkItemNotifier>().Object);
        _requests = new RequestService(
            _store, events, _manager.Object, _tracker.Object, new Mock<IGlobalVariableStore>().Object, new Mock<ILoopTemplateManager>().Object, _db.LoopRuns);
        _editRequests = new WorkItemEditRequestService(
            _manager.Object, new RequestAsker(_requests, AgentSessions.Resolver(_db, _manager.Object), _db.LoopRuns), NoIssueLinks.Instance);

        var allow = RemoteWorkItemPermissionState.Allow;
        _manager.Setup(m => m.GetWorkItemAsync(Item)).ReturnsAsync(new WorkItemView
        {
            Id = Item, Title = "Fix it", Description = "body", Tags = [], CurrentLoopRunId = _runId, IssueUrl = "https://example.test/i/1", PrUrl = "https://example.test/pr/1",
            Permissions = new RemoteWorkItemPermissions { OpenPr = allow, Merge = allow, PrComments = allow, IssueComments = allow, CreateWorkItems = allow },
        });
        _manager.Setup(m => m.GetWorkItemAsync(Other)).ReturnsAsync(new WorkItemView { Id = Other, Title = "Other" });
        _manager.Setup(m => m.GetDependenciesAsync(It.IsAny<string>())).ReturnsAsync([]);
        _manager.Setup(m => m.UpdateAsync(It.IsAny<WorkItemActor>(), Item, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IEnumerable<string>?>(),
            It.IsAny<RemoteAiProviderOverrideMode?>(), It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<bool?>(), It.IsAny<string?>()))
            .ReturnsAsync(true);
        _manager.Setup(m => m.AddDependencyAsync(It.IsAny<WorkItemActor>(), Item, Other)).ReturnsAsync(true);
        _manager.Setup(m => m.RemoveDependencyAsync(It.IsAny<WorkItemActor>(), Item, Other)).ReturnsAsync(true);
        _manager.Setup(m => m.MergeGreenPullRequestAsync(It.IsAny<WorkItemActor>(), Item, true)).ReturnsAsync(new MergePullRequestResult(true, null, true, null));
        _manager.Setup(m => m.ReadPullRequestHeadAsync(Item)).ReturnsAsync(new PullRequestHeadRead("https://example.test/pr/1", "abc", null));
        _tracker.Setup(t => t.CommentAsync(It.IsAny<Guid?>(), "https://example.test/i/1", "hello", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteIssueCommentResult(true, "https://example.test/c/9", null));
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<AgentControllers> GrantAsync(ActorPermissionState acting)
    {
        var grant = new ExternalAgentGrant
        {
            Id = Guid.NewGuid(), Name = "ext", TokenHash = Guid.NewGuid().ToString(), CreatedBy = "ada", CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(1), Permissions = new ActorPermissions { EditWorkItems = acting, ManageRuns = acting, Scope = ActorScope.All },
        };
        _db.Context.ExternalAgentGrants.Add(grant);
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1, CreatedAt = DateTime.UtcNow };
        _db.Context.AddRange(template, version, new LoopRun
        {
            Id = _runId, WorkItemId = Item, LoopTemplateVersionId = version.Id, Status = LoopRunStatus.WaitingHuman,
            HumanFeedbackReason = HumanFeedbackReasons.PrAwaitingMerge, RecoveryPolicy = RecoveryPolicy.AutoResume,
        });
        await _db.Context.SaveChangesAsync(Ct);
        var controller = new AgentControllers(
            _manager.Object, new Mock<ILoopTemplateManager>().Object, _db.LoopRuns, _db.Context, new Mock<IWorkItemPreview>().Object,
            AgentSessions.Resolver(_db, _manager.Object),
            AgentSessions.Actors(_db, _manager.Object))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { User = AgentTokenTestExtensions.AgentPrincipal(AgentTokenSource.Grant, grant.Id) },
            },
        };
        return controller;
    }

    private static int StatusOf(IActionResult result) => result switch
    {
        ObjectResult o => o.StatusCode ?? 200,
        _ => throw new InvalidOperationException(result.GetType().Name),
    };

    private static JsonElement Json(IActionResult result) => JsonSerializer.SerializeToElement(((ObjectResult)result).Value);

    private Task<IReadOnlyList<Request>> PendingAsync(string kind)
        => _store.ListAsync(new RequestQuery(Item, Kind: kind, State: RequestStates.Pending), Ct);

    private async Task AssertAskedAsync(IActionResult result, string kind, int status = 202)
    {
        Assert.Equal(status, StatusOf(result));
        var pending = Assert.Single(await PendingAsync(kind));
        Assert.Equal(pending.Id, Json(result).GetProperty("requestId").GetGuid());
    }

    private async Task AssertNothingStoredAsync() => Assert.Empty(await _store.ListAsync(new RequestQuery(Item), Ct));

    // ---- update_workitem ----

    private static AgentWorkItemUpdateRequest Rename() => new() { Title = "Renamed", Rationale = "clearer" };

    [Fact]
    public async Task Editing_a_work_item_is_refused_under_Off_and_nothing_changes_or_is_stored()
    {
        var result = await (await GrantAsync(ActorPermissionState.Off)).WorkItems.UpdateWorkItem(Item, Rename(), _editRequests, Ct);

        Assert.Equal(403, StatusOf(result));
        await AssertNothingStoredAsync();
        _manager.Verify(m => m.UpdateAsync(It.IsAny<WorkItemActor>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IEnumerable<string>?>(),
            It.IsAny<RemoteAiProviderOverrideMode?>(), It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<bool?>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task Editing_a_work_item_under_Ask_creates_a_request_with_its_id_and_changes_nothing()
    {
        var result = await (await GrantAsync(ActorPermissionState.Ask)).WorkItems.UpdateWorkItem(Item, Rename(), _editRequests, Ct);

        await AssertAskedAsync(result, RequestKinds.WorkItemEdit);
        _manager.Verify(m => m.UpdateAsync(It.IsAny<WorkItemActor>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IEnumerable<string>?>(),
            It.IsAny<RemoteAiProviderOverrideMode?>(), It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<bool?>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task Editing_a_work_item_under_Allow_changes_it_at_once_and_stores_no_request()
    {
        var result = await (await GrantAsync(ActorPermissionState.Allow)).WorkItems.UpdateWorkItem(Item, Rename(), _editRequests, Ct);

        Assert.IsType<OkObjectResult>(result);
        _manager.Verify(m => m.UpdateAsync(It.IsAny<WorkItemActor>(), Item, "Renamed", "body", It.IsAny<IEnumerable<string>?>(),
            It.IsAny<RemoteAiProviderOverrideMode?>(), It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<bool?>(), It.IsAny<string?>()), Times.Once);
        await AssertNothingStoredAsync();
    }

    // ---- add_workitem_dependency and remove_workitem_dependency ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_dependency_change_is_refused_under_Off_and_nothing_changes_or_is_stored(bool adding)
    {
        var agent = await GrantAsync(ActorPermissionState.Off);

        var result = adding
            ? await agent.WorkItems.AddWorkItemDependency(Item, new AgentWorkItemDependencyRequest { DependsOnWorkItemId = Other }, _editRequests, Ct)
            : await agent.WorkItems.RemoveWorkItemDependency(Item, Other, _editRequests, Ct);

        Assert.Equal(403, StatusOf(result));
        await AssertNothingStoredAsync();
        _manager.Verify(m => m.AddDependencyAsync(It.IsAny<WorkItemActor>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        _manager.Verify(m => m.RemoveDependencyAsync(It.IsAny<WorkItemActor>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Adding_a_dependency_under_Ask_creates_a_request_with_its_id_and_changes_nothing()
    {
        var result = await (await GrantAsync(ActorPermissionState.Ask)).WorkItems.AddWorkItemDependency(
            Item, new AgentWorkItemDependencyRequest { DependsOnWorkItemId = Other }, _editRequests, Ct);

        await AssertAskedAsync(result, RequestKinds.WorkItemEdit);
        _manager.Verify(m => m.AddDependencyAsync(It.IsAny<WorkItemActor>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Removing_a_dependency_under_Ask_creates_a_request_with_its_id_and_changes_nothing()
    {
        _manager.Setup(m => m.GetDependenciesAsync(Item)).ReturnsAsync([new WorkItemView { Id = Other, Title = "Other" }]);

        var result = await (await GrantAsync(ActorPermissionState.Ask)).WorkItems.RemoveWorkItemDependency(Item, Other, _editRequests, Ct);

        await AssertAskedAsync(result, RequestKinds.WorkItemEdit);
        _manager.Verify(m => m.RemoveDependencyAsync(It.IsAny<WorkItemActor>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Adding_a_dependency_under_Allow_changes_it_at_once_and_stores_no_request()
    {
        var result = await (await GrantAsync(ActorPermissionState.Allow)).WorkItems.AddWorkItemDependency(
            Item, new AgentWorkItemDependencyRequest { DependsOnWorkItemId = Other }, _editRequests, Ct);

        Assert.True(Json(result).GetProperty("changed").GetBoolean());
        _manager.Verify(m => m.AddDependencyAsync(It.IsAny<WorkItemActor>(), Item, Other), Times.Once);
        await AssertNothingStoredAsync();
    }

    [Fact]
    public async Task Removing_a_dependency_under_Allow_changes_it_at_once_and_stores_no_request()
    {
        _manager.Setup(m => m.GetDependenciesAsync(Item)).ReturnsAsync([new WorkItemView { Id = Other, Title = "Other" }]);

        var result = await (await GrantAsync(ActorPermissionState.Allow)).WorkItems.RemoveWorkItemDependency(Item, Other, _editRequests, Ct);

        Assert.True(Json(result).GetProperty("changed").GetBoolean());
        _manager.Verify(m => m.RemoveDependencyAsync(It.IsAny<WorkItemActor>(), Item, Other), Times.Once);
        await AssertNothingStoredAsync();
    }

    // ---- comment_on_issue ----

    private static AgentIssueCommentRequest Hello() => new() { Body = "hello" };

    [Fact]
    public async Task Commenting_on_the_issue_is_refused_under_Off_and_nothing_is_posted_or_stored()
    {
        var result = await (await GrantAsync(ActorPermissionState.Off)).Issues.CommentOnIssue(Item, Hello(), Asker, _tracker.Object, Ct);

        Assert.Equal(403, StatusOf(result));
        await AssertNothingStoredAsync();
        _tracker.Verify(t => t.CommentAsync(It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Commenting_on_the_issue_under_Ask_creates_a_request_with_its_id_and_posts_nothing()
    {
        var result = await (await GrantAsync(ActorPermissionState.Ask)).Issues.CommentOnIssue(Item, Hello(), Asker, _tracker.Object, Ct);

        await AssertAskedAsync(result, RequestKinds.IssueComment);
        _tracker.Verify(t => t.CommentAsync(It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Commenting_on_the_issue_under_Allow_posts_it_at_once_and_stores_no_request()
    {
        var result = await (await GrantAsync(ActorPermissionState.Allow)).Issues.CommentOnIssue(Item, Hello(), Asker, _tracker.Object, Ct);

        Assert.Equal("https://example.test/c/9", Json(result).GetProperty("url").GetString());
        await AssertNothingStoredAsync();
    }

    // ---- merge_pull_request ----

    [Fact]
    public async Task Merging_is_refused_under_Off_and_nothing_is_merged_or_stored()
    {
        var result = await (await GrantAsync(ActorPermissionState.Off)).RunControl.MergePullRequest(Item, Asker);

        Assert.Equal(403, StatusOf(result));
        await AssertNothingStoredAsync();
        _manager.Verify(m => m.MergeGreenPullRequestAsync(It.IsAny<WorkItemActor>(), It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public async Task Merging_under_Ask_creates_a_request_with_its_id_and_merges_nothing()
    {
        var result = await (await GrantAsync(ActorPermissionState.Ask)).RunControl.MergePullRequest(Item, Asker);

        await AssertAskedAsync(result, RequestKinds.Merge, status: 202);
        _manager.Verify(m => m.MergeGreenPullRequestAsync(It.IsAny<WorkItemActor>(), It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public async Task Merging_under_Allow_merges_at_once_and_stores_no_request()
    {
        var result = await (await GrantAsync(ActorPermissionState.Allow)).RunControl.MergePullRequest(Item, Asker);

        Assert.IsType<OkObjectResult>(result);
        _manager.Verify(m => m.MergeGreenPullRequestAsync(It.IsAny<WorkItemActor>(), Item, true), Times.Once);
        await AssertNothingStoredAsync();
    }
}
