using System.Net;
using ILD.Api.Controllers;
using ILD.Api.Services;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.RemoteProviders;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using ILD.Tests.Fakes;
using Moq;

namespace ILD.Tests;

/// <summary>
/// A work item's link to an issue, the edit proposals that change it, and the comment requests that
/// target it (ADR-0046), through the real manager and services over the in-memory WorkItem server.
/// </summary>
public sealed class IssueLinkTests : IDisposable
{
    private const string Linked = "https://github.com/o/tracker/issues/12";
    private const string Other = "https://github.com/o/tracker/issues/13";

    private readonly TestDb _db = new();
    private readonly RoutingHttpHandler _http = new();
    private readonly Mock<IWorkItemNotifier> _notifier = new();
    private readonly WorkItemManager _manager;
    private readonly IssueLinkService _links;
    private readonly RequestService _requests;
    private readonly RequestStore _requestStore;
    private readonly Guid _repositoryId = Guid.NewGuid();
    private readonly Guid _runId = Guid.NewGuid();

    public IssueLinkTests()
    {
        var provider = new RemoteProvider { Id = Guid.NewGuid(), Name = "GitHub", Type = "GitHub", Url = "https://github.com", ApiKey = "k" };
        _db.Context.RemoteProviders.Add(provider);
        _db.Context.Repositories.Add(new Repository
        {
            Id = _repositoryId, Name = "main-repo", CloneUrl = "https://github.com/o/main-repo.git", RemoteProviderId = provider.Id,
        });
        _db.Context.SaveChanges();

        _http.Map(u => System.Text.RegularExpressions.Regex.IsMatch(u, @"/repos/[^/]+/[^/]+/issues/\d+$"), () => """{"number":1,"state":"open"}""");
        _requestStore = new RequestStore(_db.Context);
        var events = new RequestEvents(_requestStore, _notifier.Object);
        var tracker = new IssueTracker(_db.Providers, [new GitHubRemoteGitProviderAdapter(), new ForgejoRemoteGitProviderAdapter()], new HttpClient(_http));
        _links = new IssueLinkService(tracker, _requestStore, events);
        _manager = new WorkItemManagerBuilder(_db)
        {
            IssueLinks = _links,
            Requests = _requestStore,
            Notifier = _notifier.Object,
        }.Build();
        _requests = new RequestService(
            _requestStore, events, _manager, tracker, new Mock<IGlobalVariableStore>().Object, new Mock<ILoopTemplateManager>().Object, _db.LoopRuns);
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<string> CreateAsync(string? issueUrl = null, string title = "Fix it")
        => _manager.CreateWorkItemAsync(TestActors.Human, title, "body", _repositoryId, null, true, issueUrl: issueUrl);

    private async Task<WorkItemView> ReadAsync(string id) => (await _manager.GetWorkItemAsync(id))!;

    private void AnswerComments(HttpStatusCode status = HttpStatusCode.Created)
        => _http.MapUrl(u => u.EndsWith("/issues/12/comments", StringComparison.Ordinal),
            _ => new HttpResponseMessage(status)
            {
                Content = new StringContent("""{"id":1,"html_url":"https://github.com/o/tracker/issues/12#issuecomment-1"}"""),
            }, HttpMethod.Post);

    private int Posts => _http.Calls.Count(c => c.Method == HttpMethod.Post);

    // ---- linking ----

    [Fact]
    public async Task A_work_item_created_with_an_issue_url_is_linked_to_its_canonical_form_and_the_list_shows_it()
    {
        var id = await CreateAsync(Linked + "#issuecomment-4");

        Assert.Equal(Linked, (await ReadAsync(id)).IssueUrl);
        var listed = await _manager.ListSummariesAsync(new WorkItemListQuery());
        Assert.Equal(Linked, listed.Single(w => w.Id == id).IssueUrl);
    }

    [Fact]
    public async Task A_url_on_another_provider_is_refused_on_create_and_no_work_item_is_made()
    {
        var error = await Assert.ThrowsAsync<IssueLinkRefusedException>(() => CreateAsync("https://elsewhere.test/o/r/issues/1"));

        Assert.StartsWith("https://elsewhere.test/o/r/issues/1 is not on a provider of main-repo", error.Message);
        Assert.Empty(await _manager.ListSummariesAsync(new WorkItemListQuery()));
    }

    [Fact]
    public async Task Update_leaves_the_link_when_it_is_omitted_replaces_it_and_removes_it_with_an_empty_string()
    {
        var id = await CreateAsync(Linked);

        await _manager.UpdateAsync(TestActors.Human, id, "T2", "d");
        Assert.Equal(Linked, (await ReadAsync(id)).IssueUrl);

        await _manager.UpdateAsync(TestActors.Human, id, "T2", "d", issueUrl: Other);
        Assert.Equal(Other, (await ReadAsync(id)).IssueUrl);

        await _manager.UpdateAsync(TestActors.Human, id, "T2", "d", issueUrl: "");
        Assert.Null((await ReadAsync(id)).IssueUrl);
    }

    [Fact]
    public async Task LinkIssue_replaces_the_link_and_removes_it_with_an_empty_string_leaving_the_rest_alone()
    {
        var id = await CreateAsync(Linked);

        Assert.True(await _manager.LinkIssueAsync(TestActors.Human, id, Other));
        var view = await ReadAsync(id);
        Assert.Equal(Other, view.IssueUrl);
        Assert.Equal("Fix it", view.Title);

        Assert.True(await _manager.LinkIssueAsync(TestActors.Human, id, ""));
        Assert.Null((await ReadAsync(id)).IssueUrl);
    }

    [Fact]
    public async Task LinkIssue_with_a_covered_address_that_is_no_issue_is_refused_and_keeps_the_link()
    {
        var id = await CreateAsync(Linked);

        await Assert.ThrowsAsync<IssueLinkRefusedException>(
            () => _manager.LinkIssueAsync(TestActors.Human, id, "https://github.com/o/tracker/pull/12"));

        Assert.Equal(Linked, (await ReadAsync(id)).IssueUrl);
    }

    [Fact]
    public async Task LinkIssue_for_an_unknown_work_item_is_false()
    {
        Assert.False(await _manager.LinkIssueAsync(TestActors.Human, "no-such-item", Linked));
    }

    [Fact]
    public async Task An_update_with_a_url_on_another_provider_is_refused_before_anything_is_written()
    {
        var id = await CreateAsync(Linked);

        await Assert.ThrowsAsync<IssueLinkRefusedException>(
            () => _manager.UpdateAsync(TestActors.Human, id, "Changed title", "d", issueUrl: "https://elsewhere.test/o/r/issues/1"));

        var view = await ReadAsync(id);
        Assert.Equal("Fix it", view.Title);
        Assert.Equal(Linked, view.IssueUrl);
    }

    [Fact]
    public async Task Moving_a_linked_item_to_a_repository_on_another_provider_keeps_the_link()
    {
        var id = await CreateAsync(Linked);
        var otherProvider = new RemoteProvider { Id = Guid.NewGuid(), Name = "Forge", Type = "Forgejo", Url = "https://forge.test", ApiKey = "k" };
        var otherRepository = Guid.NewGuid();
        _db.Context.RemoteProviders.Add(otherProvider);
        _db.Context.Repositories.Add(new Repository { Id = otherRepository, Name = "forge-repo", CloneUrl = "https://forge.test/o/r.git", RemoteProviderId = otherProvider.Id });
        await _db.Context.SaveChangesAsync(Ct);

        Assert.True(await _manager.UpdateAsync(TestActors.Human, id, "Fix it", "body", repositoryId: otherRepository));

        var view = await ReadAsync(id);
        Assert.Equal((otherRepository, Linked), (view.RepositoryId, view.IssueUrl));
    }

    [Fact]
    public async Task A_person_may_link_an_address_no_provider_covers_and_no_provider_is_called()
    {
        const string unknown = "https://jira.test/browse/ABC-1";

        var id = await _manager.CreateWorkItemAsync(TestActors.Human, "Fix it", "body", _repositoryId, null, true, issueUrl: unknown, issueUrlByPerson: true);

        Assert.Equal(unknown, (await ReadAsync(id)).IssueUrl);
        Assert.Empty(_http.Calls);
    }

    [Fact]
    public async Task Deleting_the_work_item_stales_the_comments_that_were_pending()
    {
        var id = await CreateAsync(Linked);
        var proposed = await AskAsync(id, "hello", run: _runId);

        await _manager.DeleteAsync(TestActors.Human, id);

        Assert.Equal(RequestStates.Stale, (await StoredAsync(proposed.Id)).State);
    }

    // ---- edit requests that carry the link ----


    [Fact]
    public async Task A_work_item_counts_its_pending_requests_of_every_kind()
    {
        var id = await CreateAsync(Linked);
        await AskAsync(id, "a comment", run: _runId);
        await AskEditAsync(id, Other);

        Assert.Equal(2, (await ReadAsync(id)).PendingRequestCount);
    }

    private async Task<Request> AskEditAsync(string id, string? issueUrl, string? title = null)
    {
        var item = await ReadAsync(id);
        var payload = new RequestPayloads.WorkItemEdit(title, null, null, null, null, issueUrl, null, null, null);
        var snapshot = new RequestPayloads.WorkItemEditSnapshot(
            item.Title, item.Description, item.Tags.ToList(), item.BranchNameOverride, item.BaseBranchOverride, item.IssueUrl, null);
        var created = await _requests.CreateAsync(new NewRequest(
            RequestKinds.WorkItemEdit, id, RequestTargets.WorkItemEdit(id), payload.ToJson(), snapshot.ToJson(),
            RequesterKinds.Run, _runId, null), Ct);
        return created.Request!;
    }

    [Fact]
    public async Task An_edit_request_that_only_changes_the_link_applies_on_approval()
    {
        var id = await CreateAsync(Linked);

        var request = await AskEditAsync(id, Other);

        Assert.Equal(Linked, (await ReadAsync(id)).IssueUrl);
        var approval = await _requests.ApproveAsync(request.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Approved, approval.Outcome);
        Assert.Equal(Other, (await ReadAsync(id)).IssueUrl);
    }

    [Fact]
    public async Task An_edit_request_that_unlinks_applies_with_the_other_fields_it_carries()
    {
        var id = await CreateAsync(Linked);
        var request = await AskEditAsync(id, "", title: "Retitled");

        var approval = await _requests.ApproveAsync(request.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Approved, approval.Outcome);
        var view = await ReadAsync(id);
        Assert.Equal(("Retitled", null), (view.Title, view.IssueUrl));
    }

    [Fact]
    public async Task A_link_a_human_changed_since_the_request_makes_it_stale_and_applies_none_of_it()
    {
        var id = await CreateAsync(Linked);
        var request = await AskEditAsync(id, Other, title: "Retitled");
        await _manager.UpdateAsync(TestActors.Human, id, "Fix it", "body", issueUrl: "https://github.com/o/tracker/issues/99");

        var approval = await _requests.ApproveAsync(request.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Stale, approval.Outcome);
        Assert.Equal(RequestStates.Stale, (await StoredAsync(request.Id)).State);
        var view = await ReadAsync(id);
        Assert.Equal(("Fix it", "https://github.com/o/tracker/issues/99"), (view.Title, view.IssueUrl));
    }

    [Fact]
    public async Task A_field_a_human_changed_since_the_request_leaves_the_link_alone_too()
    {
        var id = await CreateAsync(Linked);
        var request = await AskEditAsync(id, Other, title: "Retitled");
        await _manager.UpdateAsync(TestActors.Human, id, "Human title", "body");

        var approval = await _requests.ApproveAsync(request.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Stale, approval.Outcome);
        Assert.Equal(Linked, (await ReadAsync(id)).IssueUrl);
    }

    [Fact]
    public async Task A_requested_url_that_is_no_longer_on_the_repositorys_provider_is_refused_and_stays_pending()
    {
        var id = await CreateAsync(Linked);
        var request = await AskEditAsync(id, Other);
        var provider = _db.Context.RemoteProviders.Single();
        provider.Url = "https://ghe.example";
        _db.Context.Repositories.Single().CloneUrl = "https://ghe.example/o/r.git";
        await _db.Context.SaveChangesAsync(Ct);

        var approval = await _requests.ApproveAsync(request.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.StillPending, approval.Outcome);
        Assert.Contains("main-repo", approval.Error);
        Assert.Equal(RequestStates.Pending, (await StoredAsync(request.Id)).State);
        Assert.Equal(Linked, (await ReadAsync(id)).IssueUrl);
    }

    // ---- comment requests ----

    private async Task<Request> AskAsync(string id, string body, Guid? run = null, Guid? chat = null)
    {
        var url = (await ReadAsync(id)).IssueUrl!;
        var created = await _requests.CreateAsync(new NewRequest(
            RequestKinds.IssueComment, id, $"{RequestKinds.IssueComment}:{id}", new RequestPayloads.IssueComment(url, body).ToJson(), null,
            chat is null ? RequesterKinds.Run : RequesterKinds.Chat, chat ?? run ?? Guid.NewGuid(), null), Ct);
        return created.Request!;
    }

    private async Task<Request> StoredAsync(Guid id) => (await _requestStore.GetAsync(id, Ct))!;

    [Fact]
    public async Task A_newer_request_from_the_same_requester_supersedes_the_earlier_one()
    {
        var id = await CreateAsync(Linked);
        var first = await AskAsync(id, "one", run: _runId);
        var second = await AskAsync(id, "two", run: _runId);
        var fromAChat = await AskAsync(id, "three", chat: Guid.NewGuid());

        Assert.Equal(RequestStates.Stale, (await StoredAsync(first.Id)).State);
        Assert.Contains("Superseded", (await StoredAsync(first.Id)).Reason);
        Assert.Equal(RequestStates.Pending, (await StoredAsync(second.Id)).State);
        Assert.Equal(RequestStates.Pending, (await StoredAsync(fromAChat.Id)).State);
        Assert.Equal(2, (await ReadAsync(id)).PendingRequestCount);
    }

    [Fact]
    public async Task Approving_posts_the_comment_exactly_as_requested_once_and_keeps_where_it_landed()
    {
        var id = await CreateAsync(Linked);
        AnswerComments();
        var request = await AskAsync(id, "Tested on 2.1: fixed.", run: _runId);
        Assert.Equal(0, Posts);

        var decision = await _requests.ApproveAsync(request.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Approved, decision.Outcome);
        Assert.Equal((TestActors.Human.Username, "https://github.com/o/tracker/issues/12#issuecomment-1"), (decision.Request!.DecidedBy, decision.Request.Outcome));
        var post = Assert.Single(_http.Bodies, c => c.Method == HttpMethod.Post);
        Assert.Contains("\"body\":\"Tested on 2.1: fixed.\"", post.Body);
    }

    [Fact]
    public async Task Two_approvals_started_together_post_once()
    {
        var id = await CreateAsync(Linked);
        AnswerComments();
        var request = await AskAsync(id, "once", run: _runId);

        var decisions = await Task.WhenAll(
            _requests.ApproveAsync(request.Id, TestActors.Human, Ct), _requests.ApproveAsync(request.Id, TestActors.Human, Ct));

        Assert.Equal(1, Posts);
        Assert.Equal([RequestDecisionOutcome.Approved, RequestDecisionOutcome.NotPending], decisions.Select(d => d.Outcome).Order());
    }

    [Fact]
    public async Task A_refused_post_gives_the_claim_back_as_stale_with_the_reason_and_nothing_reads_approved()
    {
        var id = await CreateAsync(Linked);
        AnswerComments(HttpStatusCode.Forbidden);
        var request = await AskAsync(id, "nope", run: _runId);

        var decision = await _requests.ApproveAsync(request.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Stale, decision.Outcome);
        Assert.Contains("HTTP 403", decision.Error);
        Assert.Equal(RequestStates.Stale, decision.Request!.State);
        Assert.Contains("HTTP 403", decision.Request.FailureMessage);
        Assert.Null(decision.Request.DecidedBy);
    }

    [Fact]
    public async Task Rejecting_posts_nothing_and_keeps_the_reason()
    {
        var id = await CreateAsync(Linked);
        var request = await AskAsync(id, "no", run: _runId);

        var decision = await _requests.RejectAsync(request.Id, "  not now ", TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Rejected, decision.Outcome);
        Assert.Equal("not now", decision.Request!.Reason);
        Assert.Equal(0, Posts);
        Assert.Equal(RequestDecisionOutcome.NotPending, (await _requests.ApproveAsync(request.Id, TestActors.Human, Ct)).Outcome);
    }

    [Fact]
    public async Task Changing_or_removing_the_link_makes_a_pending_request_stale_and_it_can_no_longer_be_posted()
    {
        var id = await CreateAsync(Linked);
        AnswerComments();
        var changed = await AskAsync(id, "a", run: _runId);
        var removed = await AskAsync(id, "b", chat: Guid.NewGuid());

        await _manager.UpdateAsync(TestActors.Human, id, "Fix it", "body", issueUrl: Other);

        Assert.Equal(RequestStates.Stale, (await StoredAsync(changed.Id)).State);
        Assert.Equal(RequestStates.Stale, (await StoredAsync(removed.Id)).State);
        Assert.Equal(RequestDecisionOutcome.NotPending, (await _requests.ApproveAsync(changed.Id, TestActors.Human, Ct)).Outcome);
        Assert.Equal(0, Posts);
        _notifier.Verify(n => n.RequestDecidedAsync(changed.Id, RequestKinds.IssueComment, id, RequestStates.Stale), Times.Once);

        var afterRemoval = await AskAsync(id, "c", run: _runId);
        await _manager.UpdateAsync(TestActors.Human, id, "Fix it", "body", issueUrl: "");
        Assert.Equal(RequestStates.Stale, (await StoredAsync(afterRemoval.Id)).State);
    }

    [Fact]
    public async Task Setting_the_same_link_again_leaves_a_pending_request_pending()
    {
        var id = await CreateAsync(Linked);
        var request = await AskAsync(id, "still worth it", run: _runId);

        await _manager.UpdateAsync(TestActors.Human, id, "Fix it", "body", issueUrl: Linked);

        Assert.Equal(RequestStates.Pending, (await StoredAsync(request.Id)).State);
    }

    [Fact]
    public async Task An_approval_that_lost_the_claim_to_another_approver_between_its_read_and_its_claim_posts_nothing()
    {
        var id = await CreateAsync(Linked);
        AnswerComments();
        var request = await AskAsync(id, "once", run: _runId);
        var racing = new ClaimedAfterRead(_requestStore, "the other approver");
        var service = new RequestService(
            racing, new RequestEvents(_requestStore, _notifier.Object), _manager,
            new IssueTracker(_db.Providers, [new GitHubRemoteGitProviderAdapter()], new HttpClient(_http)),
            new Mock<IGlobalVariableStore>().Object, new Mock<ILoopTemplateManager>().Object, _db.LoopRuns);

        var decision = await service.ApproveAsync(request.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.NotPending, decision.Outcome);
        Assert.Equal(0, Posts);
        var stored = await StoredAsync(request.Id);
        Assert.Equal((RequestStates.Approved, "the other approver"), (stored.State, stored.DecidedBy));
    }

    /// <summary>Hands out the request as it was, then lets another approver claim it before the caller does.</summary>
    private sealed class ClaimedAfterRead(RequestStore inner, string rival) : IRequestStore
    {
        public Task<IReadOnlyList<Guid>> ImportAsync(IReadOnlyList<Request> requests, CancellationToken ct) => inner.ImportAsync(requests, ct);

        public async Task<Request?> GetAsync(Guid id, CancellationToken ct)
        {
            var seen = await inner.GetAsync(id, ct);
            await inner.ClaimApprovalAsync(id, rival, null, ct);
            return seen;
        }

        public Task<bool> IsOfAnotherServerAsync(Request request, CancellationToken ct) => inner.IsOfAnotherServerAsync(request, ct);
        public Task<RequestCreation> CreateAsync(Request request, CancellationToken ct) => inner.CreateAsync(request, ct);
        public Task<IReadOnlyList<Request>> ListAsync(RequestQuery query, CancellationToken ct) => inner.ListAsync(query, ct);
        public Task<IReadOnlyDictionary<string, int>> PendingCountsAsync(IReadOnlyCollection<string> workItemIds, CancellationToken ct) => inner.PendingCountsAsync(workItemIds, ct);
        public Task<int> ClaimApprovalAsync(Guid id, string decidedBy, string? approvedPayload, CancellationToken ct, string decidedByKind = DeciderKinds.Human) => inner.ClaimApprovalAsync(id, decidedBy, approvedPayload, ct, decidedByKind);
        public Task<int> RecordOutcomeAsync(Guid id, string? outcome, CancellationToken ct) => inner.RecordOutcomeAsync(id, outcome, ct);
        public Task<int> RevertToStaleAsync(Guid id, string? failureMessage, CancellationToken ct) => inner.RevertToStaleAsync(id, failureMessage, ct);
        public Task<int> MarkWriteUnansweredAsync(Guid id, DateTime at, CancellationToken ct) => inner.MarkWriteUnansweredAsync(id, at, ct);
        public Task<int> MarkWriteUnansweredAsync(Guid id, DateTime at, string payload, CancellationToken ct) => inner.MarkWriteUnansweredAsync(id, at, payload, ct);
        public Task<int> RevertToPendingAsync(Guid id, string? reason, CancellationToken ct) => inner.RevertToPendingAsync(id, reason, ct);
        public Task<int> ReopenRejectedAsync(Guid id, string? reason, CancellationToken ct) => inner.ReopenRejectedAsync(id, reason, ct);
        public Task<int> RejectAsync(Guid id, string? reason, string decidedBy, CancellationToken ct, string decidedByKind = DeciderKinds.Human) => inner.RejectAsync(id, reason, decidedBy, ct, decidedByKind);
        public Task<int> WithdrawAsync(Guid id, string requesterKind, Guid requesterId, CancellationToken ct) => inner.WithdrawAsync(id, requesterKind, requesterId, ct);
        public Task<IReadOnlyList<Request>> StalePendingAsync(string kind, string? workItemId, Func<Request, bool> movedOn, string reason, CancellationToken ct) => inner.StalePendingAsync(kind, workItemId, movedOn, reason, ct);
    }


    [Fact]
    public async Task Approving_a_link_proposal_asks_the_provider_once_and_the_server_applies_the_link_with_the_other_fields()
    {
        var id = await CreateAsync(Linked);
        var proposal = await AskEditAsync(id, Other, title: "Retitled");
        var reads = 0;
        _http.MapUrl(u => u.EndsWith("/issues/13", StringComparison.Ordinal),
            _ => new HttpResponseMessage(++reads == 1 ? HttpStatusCode.OK : HttpStatusCode.NotFound)
            {
                Content = new StringContent("""{"number":13,"state":"open"}"""),
            }, HttpMethod.Get);

        var approval = await _requests.ApproveAsync(proposal.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Approved, approval.Outcome);
        Assert.Equal(1, reads);
        var view = await ReadAsync(id);
        Assert.Equal(("Retitled", Other), (view.Title, view.IssueUrl));
    }

    [Fact]
    public async Task A_link_given_on_create_or_update_is_checked_once_and_stored_on_the_work_item_server()
    {
        var reads = 0;
        _http.MapUrl(u => u.EndsWith("/issues/77", StringComparison.Ordinal),
            _ => new HttpResponseMessage(++reads == 1 ? HttpStatusCode.OK : HttpStatusCode.NotFound)
            {
                Content = new StringContent("""{"number":77,"state":"open"}"""),
            }, HttpMethod.Get);
        var created = await CreateAsync("https://github.com/o/tracker/issues/77");
        Assert.Equal(1, reads);
        Assert.Equal("https://github.com/o/tracker/issues/77", (await ReadAsync(created)).IssueUrl);
        Assert.Equal("https://github.com/o/tracker/issues/77", (await _db.ServerClient.GetAsync(await _db.ServerOptions.ResolveForWorkItemAsync(created, Ct), created, Ct))!.LinkedIssueUrl);

        var updated = await CreateAsync();
        reads = 0;
        await _manager.UpdateAsync(TestActors.Human, updated, "Fix it", "body", issueUrl: "https://github.com/o/tracker/issues/77");
        Assert.Equal(1, reads);
        Assert.Equal("https://github.com/o/tracker/issues/77", (await ReadAsync(updated)).IssueUrl);
    }

    [Fact]
    public async Task An_update_that_names_no_link_and_no_repository_reads_nothing_from_the_server_and_checks_no_link()
    {
        var links = new Mock<IIssueLinkService>();
        var server = new Mock<IWorkItemServerClient>();
        server.Setup(s => s.UpdateAsync(It.IsAny<WorkItemServerOptions>(), "WI-1", It.IsAny<RemoteUpdateWorkItemRequest>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteWorkItem { Id = "WI-1" });
        var manager = new WorkItemManagerBuilder(_db)
        {
            Server = server.Object,
            IssueLinks = links.Object,
        }.Build();

        Assert.True(await manager.UpdateAsync(TestActors.Human, "WI-1", "Fix it", "body"));

        server.Verify(s => s.GetAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        links.Verify(l => l.CheckUpdateAsync(It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }


    // ---- the people's side of comment requests ----

    private RequestsController Decisions()
        => new(_requests, _requestStore, _db.LoopRuns, new RequestViewer(_db.Context, _db.LoopTemplates, _manager, Microsoft.Extensions.Logging.Abstractions.NullLogger<RequestViewer>.Instance), _manager)
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext
            {
                HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext
                {
                    User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                        [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, "ada")], "ILD")),
                },
            },
        };

    private static System.Text.Json.JsonElement Body(Microsoft.AspNetCore.Mvc.IActionResult result)
        => System.Text.Json.JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<Microsoft.AspNetCore.Mvc.ObjectResult>(result).Value);

    [Fact]
    public async Task The_list_needs_a_filter_and_a_known_state_and_the_decisions_answer_as_a_person_would_expect()
    {
        var id = await CreateAsync(Linked);
        AnswerComments();
        var request = await AskAsync(id, "text", run: _runId);
        var controller = Decisions();

        Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestObjectResult>(await controller.List(null, null, null, null, null, null, Ct));
        Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestObjectResult>(await controller.List(id, null, null, "Nonsense", null, null, Ct));
        var listed = Body(await controller.List(id, null, null, "pending", RequestKinds.IssueComment, null, Ct));
        Assert.Equal("text", Assert.Single(listed.EnumerateArray()).GetProperty("payload").GetProperty("body").GetString());
        var pending = Assert.Single(Body(await controller.List(null, null, null, "pending", null, null, Ct)).EnumerateArray());
        Assert.Equal(_repositoryId, pending.GetProperty("repositoryId").GetGuid());

        var approved = Body(await controller.Approve(request.Id, null, Ct));
        Assert.Equal("ada", approved.GetProperty("decidedBy").GetProperty("name").GetString());
        Assert.Equal("https://github.com/o/tracker/issues/12#issuecomment-1", approved.GetProperty("outcome").GetString());

        var again = Assert.IsType<Microsoft.AspNetCore.Mvc.ConflictObjectResult>(await controller.Approve(request.Id, null, Ct));
        Assert.Contains("no longer waiting for an answer", Body(again).GetProperty("error").GetString());
        Assert.IsType<Microsoft.AspNetCore.Mvc.ConflictObjectResult>(await controller.Reject(request.Id, new ILD.Api.Contracts.RejectRequestRequest(), Ct));
        Assert.IsType<Microsoft.AspNetCore.Mvc.NotFoundObjectResult>(await controller.Approve(Guid.NewGuid(), null, Ct));
        Assert.Equal(1, Posts);
    }

    [Fact]
    public async Task A_brief_list_is_only_each_requests_id_kind_work_item_and_time()
    {
        var id = await CreateAsync(Linked);
        AnswerComments();
        var request = await AskAsync(id, "text", run: _runId);

        var listed = Assert.Single(Body(await Decisions().List(null, null, null, "pending", null, null, Ct, brief: true)).EnumerateArray());

        Assert.Equal(["CreatedAt", "Id", "Kind", "WorkItemId"], listed.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(request.Id, listed.GetProperty("Id").GetGuid());
    }

    [Fact]
    public async Task Approving_a_comment_the_provider_refuses_is_a_conflict_with_the_reason_and_leaves_it_stale()
    {
        var id = await CreateAsync(Linked);
        AnswerComments(HttpStatusCode.Forbidden);
        var request = await AskAsync(id, "text", run: _runId);

        var result = Assert.IsType<Microsoft.AspNetCore.Mvc.ConflictObjectResult>(await Decisions().Approve(request.Id, null, Ct));

        Assert.Contains("HTTP 403", Body(result).GetProperty("error").GetString());
        Assert.Equal("stale", Body(result).GetProperty("request").GetProperty("state").GetString());
    }

    [Fact]
    public async Task Rejecting_through_the_endpoint_keeps_the_reason_and_posts_nothing()
    {
        var id = await CreateAsync(Linked);
        var request = await AskAsync(id, "text", run: _runId);

        var result = Body(await Decisions().Reject(request.Id, new ILD.Api.Contracts.RejectRequestRequest { Reason = "Not now" }, Ct));

        Assert.Equal(("rejected", "Not now", "ada"), (result.GetProperty("state").GetString(), result.GetProperty("reason").GetString(), result.GetProperty("decidedBy").GetProperty("name").GetString()));
        Assert.Equal(0, Posts);
    }

    [Fact]
    public async Task Approving_a_proposal_that_changes_the_link_makes_the_pending_comments_stale_and_keeps_the_ones_for_the_new_link()
    {
        var id = await CreateAsync(Linked);
        var comment = await AskAsync(id, "about the old link", run: _runId);
        var proposal = await AskEditAsync(id, Other);

        var approval = await _requests.ApproveAsync(proposal.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Approved, approval.Outcome);
        Assert.Equal(RequestStates.Stale, (await StoredAsync(comment.Id)).State);
        Assert.Equal(0, (await ReadAsync(id)).PendingRequestCount);
        var next = await AskAsync(id, "about the new one", run: _runId);
        Assert.Equal(Other, RequestPayloads.IssueComment.Read(next.Payload).IssueUrl);
    }

    [Fact]
    public async Task A_comment_requested_before_the_link_changed_is_not_posted_even_if_it_was_still_pending()
    {
        var id = await CreateAsync(Linked);
        AnswerComments();
        var comment = await AskAsync(id, "old", run: _runId);
        await _db.ServerClient.UpdateAsync(await _db.ServerOptions.ResolveForWorkItemAsync(id, Ct), id, new RemoteUpdateWorkItemRequest { LinkedIssueUrl = Other }, TestActors.Human, Ct);

        var decision = await _requests.ApproveAsync(comment.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Stale, decision.Outcome);
        Assert.Contains("linked issue changed", decision.Error);
        Assert.Equal(0, Posts);
    }

    // ---- the rules where the link is set ----

    [Fact]
    public async Task A_link_given_with_a_move_is_checked_against_the_repository_the_item_moves_to()
    {
        var id = await CreateAsync();
        var otherProvider = new RemoteProvider { Id = Guid.NewGuid(), Name = "Forge", Type = "Forgejo", Url = "https://forge.test", ApiKey = "k" };
        var otherRepository = Guid.NewGuid();
        _db.Context.RemoteProviders.Add(otherProvider);
        _db.Context.Repositories.Add(new Repository { Id = otherRepository, Name = "forge-repo", CloneUrl = "https://forge.test/o/r.git", RemoteProviderId = otherProvider.Id });
        await _db.Context.SaveChangesAsync(Ct);

        var error = await Assert.ThrowsAsync<IssueLinkRefusedException>(
            () => _manager.UpdateAsync(TestActors.Human, id, "Fix it", "body", repositoryId: otherRepository, issueUrl: Linked));

        Assert.Contains("not on a provider of forge-repo", error.Message);
        Assert.Equal(_repositoryId, (await ReadAsync(id)).RepositoryId);
        Assert.Null((await ReadAsync(id)).IssueUrl);
    }

    [Fact]
    public async Task An_invalid_proposed_url_on_an_item_whose_fields_changed_is_stale_not_refused()
    {
        var id = await CreateAsync(Linked);
        var proposal = await AskEditAsync(id, Other, title: "Retitled");
        await _manager.UpdateAsync(TestActors.Human, id, "Changed by a person", "body");
        _db.Context.RemoteProviders.Single().Url = "https://ghe.example";
        _db.Context.Repositories.Single().CloneUrl = "https://ghe.example/o/r.git";
        await _db.Context.SaveChangesAsync(Ct);

        var approval = await _requests.ApproveAsync(proposal.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Stale, approval.Outcome);
        Assert.Equal(RequestStates.Stale, (await StoredAsync(proposal.Id)).State);
        Assert.Equal(("Changed by a person", Linked), ((await ReadAsync(id)).Title, (await ReadAsync(id)).IssueUrl));
    }

}
