using System.Net;
using ILD.Api.Controllers;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.RemoteProviders;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Core.Services.RunHosts.Local;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Tests.Fakes;
using Moq;

namespace ILD.Tests;

/// <summary>
/// A work item's link to an issue, the edit proposals that change it, and the comment proposals that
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
    private readonly IssueCommentProposalService _comments;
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
        var linkStore = new WorkItemIssueLinkStore(_db.Context);
        var commentStore = new IssueCommentProposalStore(_db.Context);
        var tracker = new IssueTracker(_db.Providers, [new GitHubRemoteGitProviderAdapter(), new ForgejoRemoteGitProviderAdapter()], new HttpClient(_http));
        _links = new IssueLinkService(tracker, linkStore, commentStore, _notifier.Object, new WorkItemIssueLinkLocks());
        _manager = new WorkItemManager(
            new Mock<IRepositoryManager>().Object, _db.Providers, new Mock<IEventLogService>().Object, _db.LoopRuns,
            _db.ServerClient, _db.ServerOptions, TestActors.Instance, runHost: LocalRunHost.Shared, issueLinks: _links,
            notifier: _notifier.Object);
        _comments = new IssueCommentProposalService(commentStore, _manager, _links, tracker, _notifier.Object);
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

        Assert.Equal("This issue is not on GitHub, the provider of main-repo.", error.Message);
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
    public async Task Moving_a_linked_item_to_a_repository_on_another_provider_is_refused_until_the_link_is_changed()
    {
        var id = await CreateAsync(Linked);
        var otherProvider = new RemoteProvider { Id = Guid.NewGuid(), Name = "Forge", Type = "Forgejo", Url = "https://forge.test", ApiKey = "k" };
        var otherRepository = Guid.NewGuid();
        _db.Context.RemoteProviders.Add(otherProvider);
        _db.Context.Repositories.Add(new Repository { Id = otherRepository, Name = "forge-repo", CloneUrl = "https://forge.test/o/r.git", RemoteProviderId = otherProvider.Id });
        await _db.Context.SaveChangesAsync(Ct);

        var error = await Assert.ThrowsAsync<IssueLinkRefusedException>(
            () => _manager.UpdateAsync(TestActors.Human, id, "Fix it", "body", repositoryId: otherRepository));

        Assert.Contains("not on Forge, the provider of forge-repo", error.Message);
        Assert.Equal(_repositoryId, (await ReadAsync(id)).RepositoryId);
    }

    [Fact]
    public async Task Deleting_the_work_item_drops_its_link_and_stales_what_was_pending()
    {
        var id = await CreateAsync(Linked);
        var proposed = await _comments.ProposeAsync(id, "hello", _runId, null, null, Ct);

        await _manager.DeleteAsync(TestActors.Human, id);

        Assert.Null(await new WorkItemIssueLinkStore(_db.Context).GetUrlAsync(id, Ct));
        Assert.Equal(IssueCommentProposalStatus.Stale, (await new IssueCommentProposalStore(_db.Context).GetAsync(proposed.Proposal!.Id, Ct))!.Status);
    }

    // ---- edit proposals that carry the link ----

    private async Task<RemoteWorkItemEditProposal> ProposeEditAsync(string id, string? issueUrl, string? title = null)
    {
        var result = await _manager.ProposeEditAsync(TestActors.Human, id, new RemoteCreateEditProposalRequest { IssueUrl = issueUrl, Title = title, CreatedByLoopRunId = _runId }, Ct);
        Assert.Equal(EditProposalCreateOutcome.Created, result.Outcome);
        return result.Proposal!;
    }

    [Fact]
    public async Task A_proposal_that_only_changes_the_link_shows_the_old_and_new_url_and_applies_on_approval()
    {
        var id = await CreateAsync(Linked);

        var proposal = await ProposeEditAsync(id, Other);

        var listed = Assert.Single((await _manager.ListEditProposalsAsync(id, Ct))!);
        Assert.Equal((Other, Linked), (listed.Proposed.IssueUrl, listed.Snapshot.IssueUrl));
        Assert.Equal(Linked, (await ReadAsync(id)).IssueUrl);

        var approval = await _manager.ApproveEditProposalAsync(TestActors.Human, id, proposal.Id, Ct);

        Assert.Equal(EditProposalDecisionOutcome.Applied, approval.Outcome);
        Assert.Equal(Other, (await ReadAsync(id)).IssueUrl);
    }

    [Fact]
    public async Task A_proposal_that_unlinks_applies_with_the_other_fields_it_carries()
    {
        var id = await CreateAsync(Linked);
        var proposal = await ProposeEditAsync(id, "", title: "Retitled");

        var approval = await _manager.ApproveEditProposalAsync(TestActors.Human, id, proposal.Id, Ct);

        Assert.Equal(EditProposalDecisionOutcome.Applied, approval.Outcome);
        var view = await ReadAsync(id);
        Assert.Equal(("Retitled", null), (view.Title, view.IssueUrl));
    }

    [Fact]
    public async Task A_link_a_human_changed_since_the_proposal_makes_it_stale_and_applies_none_of_it()
    {
        var id = await CreateAsync(Linked);
        var proposal = await ProposeEditAsync(id, Other, title: "Retitled");
        await _manager.UpdateAsync(TestActors.Human, id, "Fix it", "body", issueUrl: "https://github.com/o/tracker/issues/99");

        var approval = await _manager.ApproveEditProposalAsync(TestActors.Human, id, proposal.Id, Ct);

        Assert.Equal(EditProposalDecisionOutcome.Stale, approval.Outcome);
        Assert.Equal(RemoteEditProposalStatus.Stale, approval.Proposal!.Status);
        var view = await ReadAsync(id);
        Assert.Equal(("Fix it", "https://github.com/o/tracker/issues/99"), (view.Title, view.IssueUrl));
    }

    [Fact]
    public async Task A_field_a_human_changed_since_the_proposal_leaves_the_link_alone_too()
    {
        var id = await CreateAsync(Linked);
        var proposal = await ProposeEditAsync(id, Other, title: "Retitled");
        await _manager.UpdateAsync(TestActors.Human, id, "Human title", "body");

        var approval = await _manager.ApproveEditProposalAsync(TestActors.Human, id, proposal.Id, Ct);

        Assert.Equal(EditProposalDecisionOutcome.Stale, approval.Outcome);
        Assert.Equal(Linked, (await ReadAsync(id)).IssueUrl);
    }

    [Fact]
    public async Task A_proposed_url_that_is_no_longer_on_the_repositorys_provider_is_refused_and_stays_pending()
    {
        var id = await CreateAsync(Linked);
        var proposal = await ProposeEditAsync(id, Other);
        var provider = _db.Context.RemoteProviders.Single();
        provider.Url = "https://ghe.example";
        _db.Context.Repositories.Single().CloneUrl = "https://ghe.example/o/r.git";
        await _db.Context.SaveChangesAsync(Ct);

        var approval = await _manager.ApproveEditProposalAsync(TestActors.Human, id, proposal.Id, Ct);

        Assert.Equal(EditProposalDecisionOutcome.Refused, approval.Outcome);
        Assert.Contains("main-repo", approval.Error);
        Assert.Equal(RemoteEditProposalStatus.Pending, (await _manager.ListEditProposalsAsync(id, Ct))!.Single().Status);
        Assert.Equal(Linked, (await ReadAsync(id)).IssueUrl);
    }

    // ---- comment proposals ----

    [Fact]
    public async Task Proposing_a_comment_for_an_unlinked_work_item_is_refused()
    {
        var id = await CreateAsync();

        var result = await _comments.ProposeAsync(id, "hello", _runId, null, null, Ct);

        Assert.Equal(IssueCommentProposalOutcome.NotLinked, result.Outcome);
    }

    [Fact]
    public async Task A_newer_proposal_from_the_same_source_supersedes_the_earlier_one()
    {
        var id = await CreateAsync(Linked);
        var first = (await _comments.ProposeAsync(id, "one", _runId, null, null, Ct)).Proposal!;
        var second = (await _comments.ProposeAsync(id, "two", _runId, null, null, Ct)).Proposal!;
        var fromAChat = (await _comments.ProposeAsync(id, "three", null, Guid.NewGuid(), null, Ct)).Proposal!;

        var store = new IssueCommentProposalStore(_db.Context);
        Assert.Equal(IssueCommentProposalStatus.Superseded, (await store.GetAsync(first.Id, Ct))!.Status);
        Assert.Equal(IssueCommentProposalStatus.Pending, (await store.GetAsync(second.Id, Ct))!.Status);
        Assert.Equal(IssueCommentProposalStatus.Pending, (await store.GetAsync(fromAChat.Id, Ct))!.Status);
        Assert.Equal(2, (await ReadAsync(id)).PendingIssueCommentProposalCount);
    }

    [Fact]
    public async Task Approving_posts_the_comment_exactly_as_proposed_once_and_keeps_where_it_landed()
    {
        var id = await CreateAsync(Linked);
        AnswerComments();
        var proposal = (await _comments.ProposeAsync(id, "Tested on 2.1: fixed.", _runId, null, null, Ct)).Proposal!;
        Assert.Equal(0, Posts);

        var decision = await _comments.ApproveAsync(proposal.Id, "alice", Ct);

        Assert.Equal(IssueCommentDecisionOutcome.Approved, decision.Outcome);
        Assert.Equal(("alice", "https://github.com/o/tracker/issues/12#issuecomment-1"), (decision.Proposal!.DecidedBy, decision.Proposal.PostedCommentUrl));
        var post = Assert.Single(_http.Bodies, c => c.Method == HttpMethod.Post);
        Assert.Contains("\"body\":\"Tested on 2.1: fixed.\"", post.Body);
    }

    [Fact]
    public async Task Two_approvals_started_together_post_once()
    {
        var id = await CreateAsync(Linked);
        AnswerComments();
        var proposal = (await _comments.ProposeAsync(id, "once", _runId, null, null, Ct)).Proposal!;

        var decisions = await Task.WhenAll(_comments.ApproveAsync(proposal.Id, "a", Ct), _comments.ApproveAsync(proposal.Id, "b", Ct));

        Assert.Equal(1, Posts);
        Assert.Equal([IssueCommentDecisionOutcome.Approved, IssueCommentDecisionOutcome.NotPending], decisions.Select(d => d.Outcome).Order());
    }

    [Fact]
    public async Task A_refused_post_gives_the_claim_back_as_stale_with_the_reason_and_nothing_reads_approved()
    {
        var id = await CreateAsync(Linked);
        AnswerComments(HttpStatusCode.Forbidden);
        var proposal = (await _comments.ProposeAsync(id, "nope", _runId, null, null, Ct)).Proposal!;

        var decision = await _comments.ApproveAsync(proposal.Id, "alice", Ct);

        Assert.Equal(IssueCommentDecisionOutcome.Stale, decision.Outcome);
        Assert.Contains("HTTP 403", decision.Error);
        Assert.Equal(IssueCommentProposalStatus.Stale, decision.Proposal!.Status);
        Assert.Contains("HTTP 403", decision.Proposal.FailureMessage);
        Assert.Null(decision.Proposal.DecidedBy);
    }

    [Fact]
    public async Task Rejecting_posts_nothing_and_keeps_the_reason()
    {
        var id = await CreateAsync(Linked);
        var proposal = (await _comments.ProposeAsync(id, "no", _runId, null, null, Ct)).Proposal!;

        var decision = await _comments.RejectAsync(proposal.Id, "  not now ", "alice", Ct);

        Assert.Equal(IssueCommentDecisionOutcome.Rejected, decision.Outcome);
        Assert.Equal("not now", decision.Proposal!.RejectionReason);
        Assert.Equal(0, Posts);
        Assert.Equal(IssueCommentDecisionOutcome.NotPending, (await _comments.ApproveAsync(proposal.Id, "alice", Ct)).Outcome);
    }

    [Fact]
    public async Task Changing_or_removing_the_link_makes_a_pending_proposal_stale_and_it_can_no_longer_be_posted()
    {
        var id = await CreateAsync(Linked);
        AnswerComments();
        var changed = (await _comments.ProposeAsync(id, "a", _runId, null, null, Ct)).Proposal!;
        var removed = (await _comments.ProposeAsync(id, "b", null, Guid.NewGuid(), null, Ct)).Proposal!;

        await _manager.UpdateAsync(TestActors.Human, id, "Fix it", "body", issueUrl: Other);

        var store = new IssueCommentProposalStore(_db.Context);
        Assert.Equal(IssueCommentProposalStatus.Stale, (await store.GetAsync(changed.Id, Ct))!.Status);
        Assert.Equal(IssueCommentProposalStatus.Stale, (await store.GetAsync(removed.Id, Ct))!.Status);
        Assert.Equal(IssueCommentDecisionOutcome.NotPending, (await _comments.ApproveAsync(changed.Id, "alice", Ct)).Outcome);
        Assert.Equal(0, Posts);
        _notifier.Verify(n => n.IssueCommentProposalsChangedAsync(id), Times.AtLeastOnce);

        var afterRemoval = (await _comments.ProposeAsync(id, "c", _runId, null, null, Ct)).Proposal!;
        await _manager.UpdateAsync(TestActors.Human, id, "Fix it", "body", issueUrl: "");
        Assert.Equal(IssueCommentProposalStatus.Stale, (await store.GetAsync(afterRemoval.Id, Ct))!.Status);
    }

    [Fact]
    public async Task Setting_the_same_link_again_leaves_a_pending_proposal_pending()
    {
        var id = await CreateAsync(Linked);
        var proposal = (await _comments.ProposeAsync(id, "still worth it", _runId, null, null, Ct)).Proposal!;

        await _manager.UpdateAsync(TestActors.Human, id, "Fix it", "body", issueUrl: Linked);

        Assert.Equal(IssueCommentProposalStatus.Pending, (await new IssueCommentProposalStore(_db.Context).GetAsync(proposal.Id, Ct))!.Status);
    }

    [Fact]
    public async Task An_approval_that_lost_the_claim_to_another_approver_between_its_read_and_its_claim_posts_nothing()
    {
        var id = await CreateAsync(Linked);
        AnswerComments();
        var proposal = (await _comments.ProposeAsync(id, "once", _runId, null, null, Ct)).Proposal!;
        var store = new IssueCommentProposalStore(_db.Context);
        var racing = new ClaimedAfterRead(store, "the other approver");
        var service = new IssueCommentProposalService(
            racing, _manager, _links,
            new IssueTracker(_db.Providers, [new GitHubRemoteGitProviderAdapter()], new HttpClient(_http)), _notifier.Object);

        var decision = await service.ApproveAsync(proposal.Id, "me", Ct);

        Assert.Equal(IssueCommentDecisionOutcome.NotPending, decision.Outcome);
        Assert.Equal(0, Posts);
        var stored = (await store.GetAsync(proposal.Id, Ct))!;
        Assert.Equal((IssueCommentProposalStatus.Approved, "the other approver"), (stored.Status, stored.DecidedBy));
    }

    /// <summary>Hands out the proposal as it was, then lets another approver claim it before the caller does.</summary>
    private sealed class ClaimedAfterRead(IssueCommentProposalStore inner, string rival) : ILD.Data.Stores.Interfaces.IIssueCommentProposalStore
    {
        public async Task<IssueCommentProposal?> GetAsync(Guid id, CancellationToken ct)
        {
            var seen = await inner.GetAsync(id, ct);
            var snapshot = seen is null ? null : new IssueCommentProposal { Id = seen.Id, WorkItemId = seen.WorkItemId, IssueUrl = seen.IssueUrl, Body = seen.Body, Status = seen.Status };
            await inner.ClaimApprovalAsync(id, rival, ct);
            return snapshot;
        }

        public Task<IssueCommentProposal> ProposeAsync(IssueCommentProposal proposal, CancellationToken ct) => inner.ProposeAsync(proposal, ct);
        public Task<IReadOnlyList<IssueCommentProposal>> ListForWorkItemAsync(string workItemId, IssueCommentProposalStatus? status, CancellationToken ct) => inner.ListForWorkItemAsync(workItemId, status, ct);
        public Task<IReadOnlyList<IssueCommentProposal>> ListPendingForWorkItemsAsync(IReadOnlyCollection<string> workItemIds, CancellationToken ct) => inner.ListPendingForWorkItemsAsync(workItemIds, ct);
        public Task<int> ClaimApprovalAsync(Guid id, string decidedBy, CancellationToken ct) => inner.ClaimApprovalAsync(id, decidedBy, ct);
        public Task<int> RecordPostedAsync(Guid id, string? commentUrl, CancellationToken ct) => inner.RecordPostedAsync(id, commentUrl, ct);
        public Task<int> RevertToStaleAsync(Guid id, string? failureMessage, CancellationToken ct) => inner.RevertToStaleAsync(id, failureMessage, ct);
        public Task<int> RejectAsync(Guid id, string? reason, string decidedBy, CancellationToken ct) => inner.RejectAsync(id, reason, decidedBy, ct);
        public Task<int> StalePendingExceptForUrlAsync(string workItemId, string? currentUrl, CancellationToken ct) => inner.StalePendingExceptForUrlAsync(workItemId, currentUrl, ct);
    }

    [Fact]
    public async Task An_approved_proposal_writes_the_link_it_checked_without_asking_the_provider_again()
    {
        var id = await CreateAsync(Linked);
        var proposal = await ProposeEditAsync(id, Other, title: "Retitled");
        var reads = 0;
        _http.MapUrl(u => u.EndsWith("/issues/13", StringComparison.Ordinal),
            _ => new HttpResponseMessage(++reads == 1 ? HttpStatusCode.OK : HttpStatusCode.NotFound)
            {
                Content = new StringContent("""{"number":13,"state":"open"}"""),
            }, HttpMethod.Get);

        var approval = await _manager.ApproveEditProposalAsync(TestActors.Human, id, proposal.Id, Ct);

        Assert.Equal(EditProposalDecisionOutcome.Applied, approval.Outcome);
        Assert.Equal(1, reads);
        var view = await ReadAsync(id);
        Assert.Equal(("Retitled", Other), (view.Title, view.IssueUrl));
    }

    [Fact]
    public async Task A_link_given_on_create_or_update_is_written_as_checked_without_asking_the_provider_again()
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

        var updated = await CreateAsync();
        reads = 0;
        await _manager.UpdateAsync(TestActors.Human, updated, "Fix it", "body", issueUrl: "https://github.com/o/tracker/issues/77");
        Assert.Equal(1, reads);
        Assert.Equal("https://github.com/o/tracker/issues/77", (await ReadAsync(updated)).IssueUrl);
    }

    [Fact]
    public async Task An_update_that_names_no_link_and_no_repository_makes_no_server_read_and_no_link_update_or_write()
    {
        var links = new Mock<IIssueLinkService>();
        var server = new Mock<IWorkItemServerClient>();
        server.Setup(s => s.UpdateAsync(It.IsAny<WorkItemServerOptions>(), "WI-1", It.IsAny<RemoteUpdateWorkItemRequest>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteWorkItem { Id = "WI-1" });
        var manager = new WorkItemManager(
            new Mock<IRepositoryManager>().Object, _db.Providers, new Mock<IEventLogService>().Object, _db.LoopRuns,
            server.Object, _db.ServerOptions, TestActors.Instance, runHost: LocalRunHost.Shared, issueLinks: links.Object);

        Assert.True(await manager.UpdateAsync(TestActors.Human, "WI-1", "Fix it", "body"));

        server.Verify(s => s.GetAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        links.Verify(l => l.UpdateAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<Func<Task<Guid?>>>(), It.IsAny<Func<Task<RemoteWorkItem?>>>(), It.IsAny<Func<RemoteWorkItem?, bool>>(), It.IsAny<CancellationToken>()), Times.Never);
        links.Verify(l => l.StoreAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ---- the people's side of comment proposals ----

    private IssueCommentProposalsController Decisions()
        => new(_comments, new IssueCommentProposalStore(_db.Context))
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
    public async Task The_list_needs_a_work_item_and_a_known_status_and_the_decisions_answer_as_a_person_would_expect()
    {
        var id = await CreateAsync(Linked);
        AnswerComments();
        var proposal = (await _comments.ProposeAsync(id, "text", _runId, null, null, Ct)).Proposal!;
        var controller = Decisions();

        Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestObjectResult>(await controller.List(null, null, Ct));
        Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestObjectResult>(await controller.List(id, "Nonsense", Ct));
        var listed = Body(await controller.List(id, "pending", Ct));
        Assert.Equal("text", Assert.Single(listed.EnumerateArray()).GetProperty("body").GetString());

        var approved = Body(await controller.Approve(proposal.Id, Ct));
        Assert.Equal("ada", approved.GetProperty("proposal").GetProperty("decidedBy").GetString());
        Assert.Equal("https://github.com/o/tracker/issues/12#issuecomment-1", approved.GetProperty("proposal").GetProperty("postedCommentUrl").GetString());

        var again = Assert.IsType<Microsoft.AspNetCore.Mvc.ConflictObjectResult>(await controller.Approve(proposal.Id, Ct));
        Assert.Contains("already decided", Body(again).GetProperty("error").GetString());
        Assert.IsType<Microsoft.AspNetCore.Mvc.ConflictObjectResult>(await controller.Reject(proposal.Id, new RejectIssueCommentRequest(), Ct));
        Assert.IsType<Microsoft.AspNetCore.Mvc.NotFoundObjectResult>(await controller.Approve(Guid.NewGuid(), Ct));
        Assert.Equal(1, Posts);
    }

    [Fact]
    public async Task Approving_a_comment_the_provider_refuses_is_a_conflict_with_the_reason_and_leaves_it_stale()
    {
        var id = await CreateAsync(Linked);
        AnswerComments(HttpStatusCode.Forbidden);
        var proposal = (await _comments.ProposeAsync(id, "text", _runId, null, null, Ct)).Proposal!;

        var result = Assert.IsType<Microsoft.AspNetCore.Mvc.ConflictObjectResult>(await Decisions().Approve(proposal.Id, Ct));

        Assert.Contains("HTTP 403", Body(result).GetProperty("error").GetString());
        Assert.Equal("Stale", Body(result).GetProperty("proposal").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Rejecting_through_the_endpoint_keeps_the_reason_and_posts_nothing()
    {
        var id = await CreateAsync(Linked);
        var proposal = (await _comments.ProposeAsync(id, "text", _runId, null, null, Ct)).Proposal!;

        var result = Body(await Decisions().Reject(proposal.Id, new RejectIssueCommentRequest { Reason = "Not now" }, Ct));

        Assert.Equal(("Rejected", "Not now", "ada"), (result.GetProperty("status").GetString(), result.GetProperty("rejectionReason").GetString(), result.GetProperty("decidedBy").GetString()));
        Assert.Equal(0, Posts);
    }

    // ---- what happens after the server has committed ----

    [Fact]
    public async Task An_approved_link_is_still_written_when_the_approver_goes_away_once_the_server_has_applied()
    {
        var id = await CreateAsync(Linked);
        AnswerComments();
        var comment = (await _comments.ProposeAsync(id, "about the old link", _runId, null, null, Ct)).Proposal!;
        var proposal = await ProposeEditAsync(id, Other);
        using var gone = new CancellationTokenSource();

        var approval = await _links.ApproveAsync(
            new IssueLinkApprovalRequest(id, proposal.Id, Other, "ada"),
            () => Task.FromResult(new ApprovedItemState(_repositoryId, true)),
            () =>
            {
                gone.Cancel();
                return Task.FromResult(true);
            },
            applied => applied, gone.Token);

        Assert.Equal(IssueLinkApprovalVerdict.Approved, approval.Verdict);
        Assert.Equal(Other, (await ReadAsync(id)).IssueUrl);
        Assert.Equal(IssueCommentProposalStatus.Stale, (await new IssueCommentProposalStore(_db.Context).GetAsync(comment.Id, Ct))!.Status);
    }

    [Fact]
    public async Task An_update_writes_its_link_even_when_the_caller_goes_away_after_the_server_applied_it()
    {
        var id = await CreateAsync();
        using var gone = new CancellationTokenSource();

        var updated = await _links.UpdateAsync(
            id, null, Linked, "ada", () => Task.FromResult<Guid?>(_repositoryId),
            () =>
            {
                gone.Cancel();
                return Task.FromResult(true);
            },
            applied => applied, gone.Token);

        Assert.True(updated);
        Assert.Equal(Linked, (await ReadAsync(id)).IssueUrl);
    }

    [Fact]
    public async Task An_update_checks_its_link_against_the_repository_it_reads_at_update_time()
    {
        var id = await CreateAsync();
        var otherProvider = new RemoteProvider { Id = Guid.NewGuid(), Name = "Forge", Type = "Forgejo", Url = "https://forge.test", ApiKey = "k" };
        var otherRepository = Guid.NewGuid();
        _db.Context.RemoteProviders.Add(otherProvider);
        _db.Context.Repositories.Add(new Repository { Id = otherRepository, Name = "forge-repo", CloneUrl = "https://forge.test/o/r.git", RemoteProviderId = otherProvider.Id });
        await _db.Context.SaveChangesAsync(Ct);
        var ran = false;

        var error = await Assert.ThrowsAsync<IssueLinkRefusedException>(() => _links.UpdateAsync(
            id, null, Linked, "ada", () => Task.FromResult<Guid?>(otherRepository), () => { ran = true; return Task.FromResult(true); }, applied => applied, Ct));

        Assert.Contains("not on Forge", error.Message);
        Assert.False(ran);
        Assert.Null((await ReadAsync(id)).IssueUrl);
    }

    [Fact]
    public async Task An_invalid_proposed_url_on_an_item_whose_fields_changed_is_stale_not_refused()
    {
        var id = await CreateAsync(Linked);
        var proposal = await ProposeEditAsync(id, Other, title: "Retitled");
        await _manager.UpdateAsync(TestActors.Human, id, "Changed by a person", "body");
        _db.Context.RemoteProviders.Single().Url = "https://ghe.example";
        _db.Context.Repositories.Single().CloneUrl = "https://ghe.example/o/r.git";
        await _db.Context.SaveChangesAsync(Ct);

        var approval = await _manager.ApproveEditProposalAsync(TestActors.Human, id, proposal.Id, Ct);

        Assert.Equal(EditProposalDecisionOutcome.Stale, approval.Outcome);
        Assert.Equal(RemoteEditProposalStatus.Stale, (await _manager.ListEditProposalsAsync(id, Ct))!.Single().Status);
        Assert.Equal(("Changed by a person", Linked), ((await ReadAsync(id)).Title, (await ReadAsync(id)).IssueUrl));
    }

    [Fact]
    public async Task A_proposal_whose_link_record_cannot_be_written_is_marked_stale_so_it_cannot_be_approved_without_its_link()
    {
        var id = await CreateAsync(Linked);
        var store = new Mock<ILD.Data.Stores.Interfaces.IWorkItemIssueLinkStore>();
        store.Setup(s => s.GetUrlAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(Linked);
        store.Setup(s => s.AddProposalLinkAsync(It.IsAny<WorkItemEditProposalIssueLink>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("disk full"));
        var failing = new IssueLinkService(
            new IssueTracker(_db.Providers, [new GitHubRemoteGitProviderAdapter()], new HttpClient(_http)),
            store.Object, new IssueCommentProposalStore(_db.Context), _notifier.Object, new WorkItemIssueLinkLocks());
        var manager = new WorkItemManager(
            new Mock<IRepositoryManager>().Object, _db.Providers, new Mock<IEventLogService>().Object, _db.LoopRuns,
            _db.ServerClient, _db.ServerOptions, TestActors.Instance, runHost: LocalRunHost.Shared, issueLinks: failing);
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ProposeEditAsync(
            TestActors.Human, id, new RemoteCreateEditProposalRequest { IssueUrl = Other, Title = "Retitled", CreatedByLoopRunId = _runId }, Ct));

        var left = Assert.Single((await _manager.ListEditProposalsAsync(id, Ct))!);
        Assert.Equal(RemoteEditProposalStatus.Stale, left.Status);
        var approval = await _manager.ApproveEditProposalAsync(TestActors.Human, id, left.Id, Ct);
        Assert.NotEqual(EditProposalDecisionOutcome.Applied, approval.Outcome);
        Assert.Equal("Fix it", (await ReadAsync(id)).Title);
    }

    // ---- a request that is cancelled while the server commits ----

    /// <summary>Forwards every call to <see cref="Inner"/>, except those <see cref="Intercept"/> answers.</summary>
    public class ForwardingServer : System.Reflection.DispatchProxy
    {
        public IWorkItemServerClient Inner { get; set; } = null!;

        public Func<System.Reflection.MethodInfo, object?[], object?>? Intercept { get; set; }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
            => Intercept?.Invoke(targetMethod!, args!) ?? targetMethod!.Invoke(Inner, args);
    }

    private WorkItemManager ManagerOver(IWorkItemServerClient server)
        => new(
            new Mock<IRepositoryManager>().Object, _db.Providers, new Mock<IEventLogService>().Object, _db.LoopRuns,
            server, _db.ServerOptions, TestActors.Instance, runHost: LocalRunHost.Shared, issueLinks: _links, notifier: _notifier.Object);

    [Fact]
    public async Task An_approval_the_server_applied_keeps_its_link_when_the_caller_is_cancelled_while_the_server_commits()
    {
        var id = await CreateAsync(Linked);
        var proposal = await ProposeEditAsync(id, Other, title: "Retitled");
        using var gone = new CancellationTokenSource();
        var server = Forwarding(_db.ServerClient, (method, args) =>
        {
            if (method.Name != nameof(IWorkItemServerClient.ApproveEditProposalAsync)) return null;
            var token = (CancellationToken)args[^1]!;
            args[^1] = CancellationToken.None;
            var applied = (Task<EditProposalDecisionResult>)method.Invoke(_db.ServerClient, args)!;
            return Task.Run(async () =>
            {
                var result = await applied;
                gone.Cancel();
                token.ThrowIfCancellationRequested();
                return result;
            });
        });

        var approval = await ManagerOver(server).ApproveEditProposalAsync(TestActors.Human, id, proposal.Id, gone.Token);

        Assert.Equal(EditProposalDecisionOutcome.Applied, approval.Outcome);
        Assert.Equal(("Retitled", Other), ((await ReadAsync(id)).Title, (await ReadAsync(id)).IssueUrl));
    }

    [Fact]
    public async Task A_proposal_the_server_created_gets_its_link_record_when_the_caller_is_cancelled_while_the_server_commits()
    {
        var id = await CreateAsync(Linked);
        using var gone = new CancellationTokenSource();
        var server = Forwarding(_db.ServerClient, (method, args) =>
        {
            if (method.Name != nameof(IWorkItemServerClient.CreateEditProposalAsync)) return null;
            var token = (CancellationToken)args[^1]!;
            args[^1] = CancellationToken.None;
            var created = (Task<EditProposalCreateResult>)method.Invoke(_db.ServerClient, args)!;
            return Task.Run(async () =>
            {
                var result = await created;
                gone.Cancel();
                token.ThrowIfCancellationRequested();
                return result;
            });
        });

        var result = await ManagerOver(server).ProposeEditAsync(
            TestActors.Human, id, new RemoteCreateEditProposalRequest { IssueUrl = Other, Title = "Retitled", CreatedByLoopRunId = _runId }, gone.Token);

        Assert.Equal(EditProposalCreateOutcome.Created, result.Outcome);
        var listed = Assert.Single((await _manager.ListEditProposalsAsync(id, Ct))!);
        Assert.Equal((RemoteEditProposalStatus.Pending, Other, Linked), (listed.Status, listed.Proposed.IssueUrl, listed.Snapshot.IssueUrl));
    }

    [Fact]
    public async Task When_the_link_record_cannot_be_written_and_staling_the_proposal_fails_too_both_errors_are_thrown()
    {
        var store = new Mock<ILD.Data.Stores.Interfaces.IWorkItemIssueLinkStore>();
        store.Setup(s => s.GetUrlAsync("WI-1", It.IsAny<CancellationToken>())).ReturnsAsync((string?)null);
        store.Setup(s => s.AddProposalLinkAsync(It.IsAny<WorkItemEditProposalIssueLink>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("disk full"));
        var service = new IssueLinkService(
            new IssueTracker(_db.Providers, [new GitHubRemoteGitProviderAdapter()], new HttpClient(_http)),
            store.Object, new IssueCommentProposalStore(_db.Context), _notifier.Object, new WorkItemIssueLinkLocks());

        var error = await Assert.ThrowsAsync<AggregateException>(() => service.RecordProposalAsync(
            "WI-1", Other, () => Task.FromResult(Guid.NewGuid()), created => created,
            _ => throw new HttpRequestException("server away"), Ct));

        Assert.Collection(error.InnerExceptions, e => Assert.Equal("disk full", e.Message), e => Assert.Equal("server away", e.Message));
    }

    private static IWorkItemServerClient Forwarding(IWorkItemServerClient inner, Func<System.Reflection.MethodInfo, object?[], object?> intercept)
    {
        var proxy = System.Reflection.DispatchProxy.Create<IWorkItemServerClient, ForwardingServer>();
        var forwarding = (ForwardingServer)(object)proxy;
        forwarding.Inner = inner;
        forwarding.Intercept = intercept;
        return proxy;
    }
}
